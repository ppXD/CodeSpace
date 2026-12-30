using System.Net.WebSockets;
using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
    private readonly ILogger<AgentInstanceWsMiddleware>? _logger;
    private readonly TimeSpan _heartbeatScanInterval;

    public AgentInstanceWsMiddleware(RequestDelegate next, IServiceScopeFactory scopes, IAgentInstanceConnectionRegistry registry,
        IConfiguration? configuration = null, ILogger<AgentInstanceWsMiddleware>? logger = null)
    {
        _scopes = scopes;
        _registry = registry;
        _logger = logger;
        var seconds = 2;
        if (int.TryParse(configuration?["AgentInstances:BoardTaskHeartbeatScanSeconds"], out var configured))
            seconds = Math.Max(0, configured);
        _heartbeatScanInterval = TimeSpan.FromSeconds(seconds);
    }

    private async Task<AuthenticatedAgentInstance?> VerifyAsync(string token, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var verifier = scope.ServiceProvider.GetRequiredService<IAgentInstanceAuthVerifier>();
        return await verifier.VerifyTokenAsync(token, cancellationToken);
    }

    // 连接升级不代表认证成功。仅允许一条有大小和时间上限的认证消息。
    private async Task<(AuthenticatedAgentInstance Instance, string Token, string RequestId, string? DeviceLabel)?> AuthenticateAsync(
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
                || value.GetString() is not { Length: > 0 } token || string.IsNullOrWhiteSpace(token)) return null;
            string? deviceLabel = null;
            if (frame.Payload.TryGetProperty("deviceLabel", out var labelElement) && labelElement.ValueKind != JsonValueKind.Null)
            {
                if (labelElement.ValueKind != JsonValueKind.String
                    || !AgentInstanceProfileMetadata.TryNormalizeDeviceLabel(labelElement.GetString(), out deviceLabel))
                    return null;
            }
            if (await VerifyAsync(token, ct) is not { CanMaintainLease: true } instance) return null;
            return (instance, token, frame.RequestId, deviceLabel);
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
        var (instance, token, requestId, authDeviceLabel) = authenticated.Value;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var stopped = lifetime.Token;
        var gate = new SemaphoreSlim(1, 1);
        var writers = new Lock();
        var activeSends = 0;
        TaskCompletionSource? draining = null;
        var pushedRequests = new HashSet<Guid>();
        var pushedLock = new object();
        var lastHeartbeatScanAt = DateTimeOffset.MinValue;
        string? boardCursor = null;
        IReadOnlyList<Guid>? lastMappedRepositoryIds = null;

        bool TryBeginPush(Guid workRequestId)
        {
            lock (pushedLock) return pushedRequests.Add(workRequestId);
        }

        void CancelPush(Guid workRequestId)
        {
            lock (pushedLock) pushedRequests.Remove(workRequestId);
        }

        void ResetPushWindow()
        {
            lock (pushedLock) pushedRequests.Clear();
            lastHeartbeatScanAt = DateTimeOffset.MinValue;
            boardCursor = null;
        }

        static bool SuccessfulAck(WsEnvelope frame) =>
            frame.Payload.ValueKind == JsonValueKind.Object
            && frame.Payload.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.Null;

        static bool RetryableClaimRejection(WsEnvelope frame) =>
            frame.Type == "ClaimAck"
            && frame.Payload.ValueKind == JsonValueKind.Object
            && frame.Payload.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.String
            && error.GetString() is "InstanceBusy" or "CapacityExceeded";

        static bool MappedRepositoryIdsEqual(IReadOnlyList<Guid>? left, IReadOnlyList<Guid>? right) =>
            left is null ? right is null : right is not null && left.SequenceEqual(right);

        static bool TryReadClaimRequestId(WsEnvelope frame, out Guid executionRequestId)
        {
            executionRequestId = Guid.Empty;
            return frame.Type == "Claim"
                && frame.Payload.ValueKind == JsonValueKind.Object
                && frame.Payload.TryGetProperty("executionRequestId", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out executionRequestId);
        }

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
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task SendLiveAsync(WsEnvelope frame, CancellationToken ct)
        {
            if (frame.Type == "WorkAvailable") await recovered.Task.WaitAsync(ct);
            await SendNoticeAsync(frame, ct);
        }

        async Task SendNoticeAsync(WsEnvelope frame, CancellationToken ct)
        {
            if (frame.BoardNotificationId is not { } workRequestId)
            {
                await SendAsync(frame, ct);
                return;
            }
            if (!TryBeginPush(workRequestId)) return;
            try
            {
                await SendAsync(frame, ct);
            }
            catch
            {
                CancelPush(workRequestId);
                throw;
            }
        }

        async Task SendBoardPageAsync(BoardDispatchLifecycleService dispatches, AuthenticatedAgentInstance verified,
            CancellationToken ct)
        {
            var page = await dispatches.ListPendingNotificationsAsync(verified, boardCursor, ct);
            foreach (var id in page.Ids)
                await SendNoticeAsync(WsEnvelope.BoardWorkAvailable(id), ct);
            boardCursor = page.NextCursor;
        }

        async Task ScanPendingBoardTasksAsync(IServiceProvider services, AuthenticatedAgentInstance instance,
            CancellationToken ct)
        {
            if (!instance.CanClaim || !instance.AutoAcceptEnabled) return;
            var now = DateTimeOffset.UtcNow;
            if (_heartbeatScanInterval > TimeSpan.Zero && lastHeartbeatScanAt != DateTimeOffset.MinValue
                && now - lastHeartbeatScanAt < _heartbeatScanInterval)
                return;
            var dispatches = services.GetService<BoardDispatchLifecycleService>();
            if (dispatches == null) return;
            try
            {
                await SendBoardPageAsync(dispatches, instance, ct);
                lastHeartbeatScanAt = now;
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger?.LogWarning(error, "WP5 看板待办空闲心跳补推失败：{AgentInstanceId}", instance.AgentInstanceId);
            }
        }
        var registration = _registry.Register(instance.AgentInstanceId, SendLiveAsync, Disconnect);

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
                var presenceRecorder = scope.ServiceProvider.GetService<IAgentInstancePresenceRecorder>();
                if (presenceRecorder != null)
                    await presenceRecorder.RecordHeartbeatAsync(new(instance.TeamId, instance.AgentInstanceId, DateTimeOffset.UtcNow, authDeviceLabel), stopped);

                var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
                var existingCapabilities = await db.AgentInstancePresence.AsNoTracking()
                    .Where(row => row.TeamId == instance.TeamId && row.AgentInstanceId == instance.AgentInstanceId)
                    .Select(row => row.ReportedCapabilitiesJson)
                    .SingleOrDefaultAsync(stopped);
                lastMappedRepositoryIds = AgentInstanceProfileMetadata.ParseMappedRepositoryIds(existingCapabilities) is { } existingSet
                    ? existingSet.Order().ToArray()
                    : null;
                var pending = await db.AgentRunDispatch.Where(row => row.TeamId == instance.TeamId
                        && row.AgentInstanceId == instance.AgentInstanceId && row.CancelRequestedAt != null
                        && row.LeaseGeneration > 0 && (row.DispatchState == AgentDispatchStates.Leased
                            || row.DispatchState == AgentDispatchStates.StartGranted || row.DispatchState == AgentDispatchStates.Started
                            || row.DispatchState == AgentDispatchStates.Uncertain))
                    .Select(row => row.AgentRunId).ToListAsync(stopped);
                foreach (var runId in pending)
                    await SendAsync(WsEnvelope.Create("CancelRequested", Guid.NewGuid().ToString(), new CancelRequestedNotice(runId)), stopped);

                var trials = scope.ServiceProvider.GetRequiredService<AgentInstanceTrialStore>();
                await trials.ReplayAsync(instance, SendAsync, stopped);

                var boardDispatches = scope.ServiceProvider.GetService<BoardDispatchLifecycleService>();
                if (boardDispatches != null)
                {
                    try
                    {
                        await SendBoardPageAsync(boardDispatches, instance, stopped);
                    }
                    catch (Exception error) when (error is not OperationCanceledException || !stopped.IsCancellationRequested)
                    {
                        _logger?.LogWarning(error, "WP5 看板待办认证补推失败：{AgentInstanceId}", instance.AgentInstanceId);
                    }
                }
            }
            recovered.SetResult();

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
                if (frame.Type == "Heartbeat")
                {
                    var notice = frame.Payload.Deserialize<HeartbeatNotice>(WsEnvelope.JsonOptions) ?? throw new JsonException();
                    var (heartbeatAck, cancelRunId, normalizedMappedRepositoryIds) =
                        await HeartbeatAsync(services, verified, notice, stopped);
                    if (normalizedMappedRepositoryIds is not null
                        && !MappedRepositoryIdsEqual(lastMappedRepositoryIds, normalizedMappedRepositoryIds))
                    {
                        lastMappedRepositoryIds = normalizedMappedRepositoryIds;
                        ResetPushWindow();
                    }
                    if (heartbeatAck.Error == null)
                        await ScanPendingBoardTasksAsync(services, verified, stopped);
                    await SendAsync(WsEnvelope.Create("HeartbeatAck", frame.RequestId, heartbeatAck), stopped);
                    if (cancelRunId is { } runId)
                        await SendAsync(WsEnvelope.Create("CancelRequested", Guid.NewGuid().ToString(), new CancelRequestedNotice(runId)), stopped);
                    continue;
                }
                var response = await DispatchAsync(services, verified, frame, stopped);
                if (TryReadClaimRequestId(frame, out var rejectedRequestId)
                    && RetryableClaimRejection(response))
                {
                    CancelPush(rejectedRequestId);
                }
                else if ((frame.Type is "RunCompleted" or "ReleaseBeforeStart") && SuccessfulAck(response))
                {
                    ResetPushWindow();
                }
                await SendAsync(response, stopped);
            }
        }
        catch (JsonException)
        {
            if (socket.State == WebSocketState.Open) closeStatus = WebSocketCloseStatus.InvalidPayloadData;
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested || socket.State == WebSocketState.Aborted) { }
        catch (WebSocketException) { }
        finally
        {
            recovered.TrySetCanceled();
            await CloseOutputSafeAsync(closeStatus);
        }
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
            "OpenPullRequest" => await service.OpenPullRequestAsync(instance, Read<OpenPullRequestCommand>(), cancellationToken),
            _ => throw new JsonException()
        };
        var responseType = frame.Type == "GrantStart" && result is GrantStartResult { Error: null } ? "StartGranted" : frame.Type + "Ack";
        return WsEnvelope.Create(responseType, frame.RequestId, result);
    }

    private static async Task<(HeartbeatAck Ack, Guid? CancelRunId, IReadOnlyList<Guid>? MappedRepositoryIds)> HeartbeatAsync(
        IServiceProvider services, AuthenticatedAgentInstance instance, HeartbeatNotice heartbeat, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (!AgentInstanceProfileMetadata.TryNormalizeDeviceLabel(heartbeat.DeviceLabel, out var deviceLabel))
            return (new("Invalid", now, null), null, null);
        if (!AgentInstanceProfileMetadata.TryNormalizeMappedRepositoryIds(heartbeat.MappedRepositoryIds, out var mappedRepositoryIds))
            return (new("Invalid", now, null), null, null);
        if (heartbeat is not { AgentRunId: null, LeaseId: null, LeaseGeneration: null }
            and not { AgentRunId: Guid, LeaseId: Guid, LeaseGeneration: long })
            return (new("Invalid", now, null), null, null);
        var recorder = services.GetRequiredService<IAgentInstancePresenceRecorder>();
        await recorder.RecordHeartbeatAsync(new(instance.TeamId, instance.AgentInstanceId, now, deviceLabel, mappedRepositoryIds), cancellationToken);
        if (heartbeat is { AgentRunId: null, LeaseId: null, LeaseGeneration: null })
            return (new(null, now, null), null, mappedRepositoryIds);
        var runId = heartbeat.AgentRunId!.Value;
        var leaseId = heartbeat.LeaseId!.Value;
        var generation = heartbeat.LeaseGeneration!.Value;
        var service = services.GetRequiredService<IAgentDispatchService>();
        var renewed = await service.RenewLeaseAsync(instance, new(runId, leaseId, generation), cancellationToken);
        return (new(renewed.Error, now, renewed.LeaseExpiresAt), renewed.CancelRequested ? runId : null, mappedRepositoryIds);
    }
}
