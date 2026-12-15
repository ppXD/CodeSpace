using System.Net.WebSockets;
using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Api.Http;

public static class AgentInstanceWsExtensions
{
    public static void UseAgentInstanceWebSockets(this IApplicationBuilder app)
    {
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.MapWhen(context => context.Request.Path == "/ws/agent-instances",
            branch => branch.UseMiddleware<AgentInstanceWsMiddleware>());
    }
}

public sealed class AgentInstanceWsMiddleware
{
    private const int MaxMessageBytes = 64 * 1024;
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(3);
    private readonly IServiceScopeFactory _scopes;
    private readonly IAgentInstanceConnectionRegistry _registry;

    public AgentInstanceWsMiddleware(RequestDelegate next, IServiceScopeFactory scopes, IAgentInstanceConnectionRegistry registry)
    {
        _scopes = scopes;
        _registry = registry;
    }

    private async Task<AuthenticatedAgentInstance?> VerifyAsync(string token, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var verifier = scope.ServiceProvider.GetRequiredService<IAgentInstanceAuthVerifier>();
        return await verifier.VerifyTokenAsync(token, cancellationToken);
    }

    // 连接升级不代表认证成功。仅允许一条有大小和时间上限的认证消息。
    private async Task<(AuthenticatedAgentInstance Instance, string Token, string RequestId)?> AuthenticateAsync(
        WebSocket socket, CancellationToken aborted)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var buffer = new byte[4096];
        try
        {
            var count = 0;
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(count), ct);
                if (part.MessageType != WebSocketMessageType.Text) return null;
                count += part.Count;
                if (part.EndOfMessage) break;
                if (count == buffer.Length) return null;
            }
            var frame = JsonSerializer.Deserialize<WsEnvelope>(buffer.AsSpan(0, count), WsEnvelope.JsonOptions);
            if (frame is not { Type: "Authenticate", ProtocolVersion: 1, Payload.ValueKind: JsonValueKind.Object }
                || string.IsNullOrWhiteSpace(frame.RequestId) || frame.RequestId.Length > 128
                || !frame.Payload.TryGetProperty("token", out var value) || value.ValueKind != JsonValueKind.String
                || value.GetString() is not { Length: > 0 } token || string.IsNullOrWhiteSpace(token)
                || await VerifyAsync(token, ct) is not { CanMaintainLease: true } instance) return null;
            return (instance, token, frame.RequestId);
        }
        catch (JsonException) { return null; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (WebSocketException) { return null; }
        finally { Array.Clear(buffer); }
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var authenticated = await AuthenticateAsync(socket, context.RequestAborted);
        if (authenticated == null)
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var close = new CancellationTokenSource(DrainTimeout);
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Authentication required", close.Token); }
                catch (OperationCanceledException) when (close.IsCancellationRequested) { socket.Abort(); }
                catch (WebSocketException) { }
            }
            return;
        }
        var (instance, token, requestId) = authenticated.Value;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var stopped = lifetime.Token;
        var gate = new SemaphoreSlim(1, 1);
        var writers = new Lock();
        var activeSends = 0;
        TaskCompletionSource? draining = null;

        void FinishDrainingIfIdle()
        {
            if (activeSends != 0 || draining == null) return;
            gate.Dispose();
            draining.SetResult();
        }

        async Task SendAsync(WsEnvelope frame, CancellationToken cancellationToken)
        {
            lock (writers)
            {
                if (draining != null) throw new OperationCanceledException();
                activeSends++;
            }
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopped, cancellationToken);
                await gate.WaitAsync(linked.Token);
                try
                {
                    lock (writers)
                        if (draining != null) throw new OperationCanceledException();
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, WsEnvelope.JsonOptions);
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, true, linked.Token);
                }
                finally { gate.Release(); }
            }
            finally
            {
                lock (writers)
                {
                    activeSends--;
                    FinishDrainingIfIdle();
                }
            }
        }

        void Disconnect()
        {
            lock (writers)
                if (draining == null) socket.Abort();
        }

        var ack = WsEnvelope.Create("AuthenticateAck", requestId, new { error = (string?)null });
        var acknowledging = SendAsync(ack, stopped);
        var registration = _registry.Register(instance.AgentInstanceId, SendAsync, Disconnect);

        async Task CloseOutputSafeAsync(WebSocketCloseStatus? status)
        {
            lock (writers)
            {
                draining = new(TaskCreationOptions.RunContinuationsAsynchronously);
                FinishDrainingIfIdle();
            }
            registration.Dispose();
            if (status == null) await lifetime.CancelAsync();
            try
            {
                await draining.Task.WaitAsync(DrainTimeout);
            }
            catch (TimeoutException)
            {
                socket.Abort();
                await lifetime.CancelAsync();
                return;
            }
            if (status == null) return;

            using var closeTimeout = CancellationTokenSource.CreateLinkedTokenSource(stopped);
            closeTimeout.CancelAfter(DrainTimeout);
            try
            {
                await socket.CloseOutputAsync(status.Value, null, closeTimeout.Token).WaitAsync(closeTimeout.Token);
            }
            catch (OperationCanceledException) when (closeTimeout.IsCancellationRequested || socket.State == WebSocketState.Aborted)
            {
                if (!stopped.IsCancellationRequested && socket.State != WebSocketState.Aborted) socket.Abort();
            }
            catch (WebSocketException) { }
        }

        WebSocketCloseStatus? closeStatus = null;
        try
        {
            await acknowledging;
            await using (var scope = _scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
                var pending = await db.AgentRunDispatch.Where(row => row.TeamId == instance.TeamId
                        && row.AgentInstanceId == instance.AgentInstanceId && row.CancelRequestedAt != null
                        && row.LeaseGeneration > 0 && (row.DispatchState == AgentDispatchStates.Leased
                            || row.DispatchState == AgentDispatchStates.StartGranted || row.DispatchState == AgentDispatchStates.Started
                            || row.DispatchState == AgentDispatchStates.Uncertain))
                    .Select(row => row.AgentRunId).ToListAsync(stopped);
                foreach (var runId in pending)
                    await SendAsync(WsEnvelope.Create("CancelRequested", Guid.NewGuid().ToString(), new CancelRequestedNotice(runId)), stopped);

                if (instance.CanClaim)
                {
                    var now = DateTimeOffset.UtcNow;
                    var queued = await (from d in db.AgentRunDispatch
                        join run in db.AgentRun on d.AgentRunId equals run.Id
                        where d.TeamId == instance.TeamId && d.AgentInstanceId == instance.AgentInstanceId
                            && run.TeamId == d.TeamId && run.AgentInstanceId == d.AgentInstanceId && run.Status == AgentRunStatus.Queued
                            && d.SourceKind == AgentDispatchSourceKinds.Trial && d.DispatchState == AgentDispatchStates.Queued
                            && d.CancelRequestedAt == null && d.LeaseGeneration == 0 && d.DispatchDeadlineAt > now
                        orderby d.CreatedAt
                        select d.ExecutionRequestId).ToListAsync(stopped);
                    foreach (var execution in queued)
                        await SendAsync(WsEnvelope.Create("WorkAvailable", execution.ToString("N"), new WorkAvailableNotice(execution)), stopped);
                }
            }

            var buffer = new byte[MaxMessageBytes];
            while (socket.State == WebSocketState.Open && !stopped.IsCancellationRequested)
            {
                var count = 0;
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(count), stopped);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        closeStatus = WebSocketCloseStatus.NormalClosure;
                        return;
                    }
                    if (part.MessageType != WebSocketMessageType.Text)
                    {
                        closeStatus = WebSocketCloseStatus.InvalidMessageType;
                        return;
                    }
                    count += part.Count;
                    if (count == buffer.Length && !part.EndOfMessage)
                    {
                        closeStatus = WebSocketCloseStatus.MessageTooBig;
                        return;
                    }
                } while (!part.EndOfMessage);

                var frame = JsonSerializer.Deserialize<WsEnvelope>(buffer.AsSpan(0, count), WsEnvelope.JsonOptions);
                if (frame is not { ProtocolVersion: 1, Payload.ValueKind: JsonValueKind.Object }
                    || string.IsNullOrWhiteSpace(frame.RequestId) || string.IsNullOrWhiteSpace(frame.Type)) throw new JsonException();
                await using var message = _scopes.CreateAsyncScope();
                var services = message.ServiceProvider;
                var verified = await services.GetRequiredService<IAgentInstanceAuthVerifier>().VerifyTokenAsync(token, stopped);
                if (verified is not { CanMaintainLease: true } || verified.AgentInstanceId != instance.AgentInstanceId
                    || verified.TeamId != instance.TeamId || verified.OwnerUserId != instance.OwnerUserId)
                {
                    closeStatus = WebSocketCloseStatus.PolicyViolation;
                    return;
                }
                var response = await DispatchAsync(services, verified, frame, stopped);
                await SendAsync(response, stopped);
            }
        }
        catch (JsonException)
        {
            if (socket.State == WebSocketState.Open) closeStatus = WebSocketCloseStatus.InvalidPayloadData;
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested || socket.State == WebSocketState.Aborted) { }
        catch (WebSocketException) { }
        finally { await CloseOutputSafeAsync(closeStatus); }
    }

    private static async Task<WsEnvelope> DispatchAsync(IServiceProvider services, AuthenticatedAgentInstance instance,
        WsEnvelope frame, CancellationToken cancellationToken)
    {
        var service = services.GetRequiredService<IAgentDispatchService>();
        T Read<T>() => frame.Payload.Deserialize<T>(WsEnvelope.JsonOptions) ?? throw new JsonException();
        object result = frame.Type switch
        {
            "Claim" => await service.ClaimAsync(instance, Read<ClaimDispatchCommand>(), cancellationToken),
            "GrantStart" => await service.GrantStartAsync(instance, Read<GrantStartCommand>(), cancellationToken),
            "ReleaseBeforeStart" => await service.ReleaseBeforeStartAsync(instance, Read<ReleaseBeforeStartCommand>(), cancellationToken),
            "RunStarted" => await service.MarkStartedAsync(instance, Read<MarkRunStartedCommand>(), cancellationToken),
            "RunProgress" => await service.ReportProgressAsync(instance, Read<ReportProgressCommand>(), cancellationToken),
            "RunCompleted" => await service.CompleteAsync(instance, Read<CompleteRunCommand>(), cancellationToken),
            "Reconcile" => await service.ReconcileReconnectAsync(instance, Read<ReconcileReconnectCommand>(), cancellationToken),
            "Heartbeat" => await HeartbeatAsync(services, service, instance, Read<HeartbeatNotice>(), cancellationToken),
            _ => throw new JsonException()
        };
        var responseType = frame.Type == "GrantStart" && result is GrantStartResult { Error: null } ? "StartGranted" : frame.Type + "Ack";
        return WsEnvelope.Create(responseType, frame.RequestId, result);
    }

    private static async Task<HeartbeatAck> HeartbeatAsync(IServiceProvider services, IAgentDispatchService service,
        AuthenticatedAgentInstance instance, HeartbeatNotice heartbeat, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var recorder = services.GetRequiredService<IAgentInstancePresenceRecorder>();
        await recorder.RecordHeartbeatAsync(new(instance.TeamId, instance.AgentInstanceId, now), cancellationToken);
        if (heartbeat is (null, null, null)) return new(null, now, null);
        if (heartbeat is not (Guid runId, Guid leaseId, long generation)) return new("Invalid", now, null);
        var renewed = await service.RenewLeaseAsync(instance, new(runId, leaseId, generation), cancellationToken);
        return new(renewed.Error, now, renewed.LeaseExpiresAt);
    }
}
