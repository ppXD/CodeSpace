using System.Collections.Concurrent;
using System.Net.WebSockets;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Messages.Agents;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed class AgentInstanceConnectionRegistry : IAgentInstanceConnectionRegistry, ISingletonDependency
{
    private readonly ConcurrentDictionary<Guid, Registration> _connections = new();

    private sealed class Registration(AgentInstanceConnectionRegistry registry, Guid instanceId,
        Func<WsEnvelope, CancellationToken, Task> send, Action disconnect) : IDisposable
    {
        public Task SendAsync(WsEnvelope envelope, CancellationToken cancellationToken) => send(envelope, cancellationToken);
        public void Disconnect() => disconnect();
        public void Dispose() => registry._connections.TryRemove(new KeyValuePair<Guid, Registration>(instanceId, this));
    }

    public IDisposable Register(Guid agentInstanceId, Func<WsEnvelope, CancellationToken, Task> send, Action disconnect)
    {
        var registration = new Registration(this, agentInstanceId, send, disconnect);
        while (!_connections.TryAdd(agentInstanceId, registration))
        {
            if (!_connections.TryGetValue(agentInstanceId, out var previous)
                || !_connections.TryUpdate(agentInstanceId, registration, previous)) continue;
            previous.Disconnect();
            break;
        }
        return registration;
    }

    public async Task<bool> TryPushAsync(Guid agentInstanceId, WsEnvelope envelope, CancellationToken cancellationToken)
    {
        if (!_connections.TryGetValue(agentInstanceId, out var connection)) return false;
        try
        {
            await connection.SendAsync(envelope, cancellationToken);
            return true;
        }
        catch (Exception error) when (error is WebSocketException or ObjectDisposedException
            || error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            connection.Dispose();
            return false;
        }
    }
}
