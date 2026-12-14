using CodeSpace.Messages.Agents;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public interface IAgentInstanceConnectionRegistry
{
    IDisposable Register(Guid agentInstanceId, Func<WsEnvelope, CancellationToken, Task> send, Action disconnect);
    Task<bool> TryPushAsync(Guid agentInstanceId, WsEnvelope envelope, CancellationToken cancellationToken);
}
