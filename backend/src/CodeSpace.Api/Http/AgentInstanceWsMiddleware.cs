using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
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

    public async Task InvokeAsync(HttpContext context)
    {
        if (!AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header)
            || !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(header.Parameter)
            || await VerifyAsync(header.Parameter, context.RequestAborted) is not { LifecycleStatus: "Active" } instance)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var stopped = lifetime.Token;
        var gate = new SemaphoreSlim(1, 1);
        async Task SendAsync(WsEnvelope frame, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopped, cancellationToken);
            await gate.WaitAsync(linked.Token);
            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, JsonSerializerOptions.Web);
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, linked.Token);
            }
            finally { gate.Release(); }
        }

        using var registration = _registry.Register(instance.AgentInstanceId, SendAsync, socket.Abort);
        try
        {
            await using (var scope = _scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
                var pending = await db.AgentRunDispatch.Where(row => row.TeamId == instance.TeamId
                        && row.AgentInstanceId == instance.AgentInstanceId && row.CancelRequestedAt != null
                        && row.DispatchState != AgentDispatchStates.Settled)
                    .Select(row => row.AgentRunId).ToListAsync(stopped);
                foreach (var runId in pending)
                    await SendAsync(WsEnvelope.Create("CancelRequested", Guid.NewGuid().ToString(), new CancelRequestedNotice(runId)), stopped);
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
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, stopped);
                        return;
                    }
                    if (part.MessageType != WebSocketMessageType.Text)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.InvalidMessageType, null, stopped);
                        return;
                    }
                    count += part.Count;
                    if (count == buffer.Length && !part.EndOfMessage)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, null, stopped);
                        return;
                    }
                } while (!part.EndOfMessage);

                var frame = JsonSerializer.Deserialize<WsEnvelope>(buffer.AsSpan(0, count), JsonSerializerOptions.Web);
                if (frame is not { ProtocolVersion: 1, Payload.ValueKind: JsonValueKind.Object }
                    || string.IsNullOrWhiteSpace(frame.RequestId) || string.IsNullOrWhiteSpace(frame.Type)) throw new JsonException();
                await using var message = _scopes.CreateAsyncScope();
                var services = message.ServiceProvider;
                var active = await services.GetRequiredService<IAgentInstanceAuthVerifier>().VerifyTokenAsync(header.Parameter, stopped);
                if (active is not { LifecycleStatus: "Active" } || active.AgentInstanceId != instance.AgentInstanceId
                    || active.TeamId != instance.TeamId || active.OwnerUserId != instance.OwnerUserId)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, null, stopped);
                    return;
                }
                var response = await DispatchAsync(services, active, frame, stopped);
                await SendAsync(response, stopped);
            }
        }
        catch (JsonException) when (socket.State == WebSocketState.Open)
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.InvalidPayloadData, null, stopped);
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested || socket.State == WebSocketState.Aborted) { }
        catch (WebSocketException) { }
        finally { await lifetime.CancelAsync(); }
    }

    private static async Task<WsEnvelope> DispatchAsync(IServiceProvider services, AuthenticatedAgentInstance instance,
        WsEnvelope frame, CancellationToken cancellationToken)
    {
        var service = services.GetRequiredService<IAgentDispatchService>();
        T Read<T>() => frame.Payload.Deserialize<T>(AgentJson.Options) ?? throw new JsonException();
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
