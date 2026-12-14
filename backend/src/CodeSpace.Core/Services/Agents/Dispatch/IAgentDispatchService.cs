using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed record ClaimDispatchCommand(Guid ExecutionRequestId, Guid ClaimRequestId, string Mode)
    : ClaimRequest(ExecutionRequestId, ClaimRequestId, Mode);
public sealed record ClaimDispatchResult(string? Error, DispatchLease? Lease = null, AgentTask? Task = null)
    : ClaimAck(Error, Lease, Task);
public sealed record GrantStartCommand(Guid AgentRunId, Guid LeaseId, long LeaseGeneration)
    : GrantStartRequest(AgentRunId, LeaseId, LeaseGeneration);
public sealed record GrantStartResult(string? Error, DateTimeOffset? StartGrantedAt = null)
    : StartGrantedAck(Error, StartGrantedAt);
public sealed record ReleaseBeforeStartCommand(Guid AgentRunId, Guid LeaseId, long LeaseGeneration, string Reason)
    : ReleaseBeforeStartRequest(AgentRunId, LeaseId, LeaseGeneration, Reason);
public sealed record ReleaseBeforeStartResult(string? Error);

public interface IAgentDispatchService
{
    Task<ClaimDispatchResult> ClaimAsync(AuthenticatedAgentInstance instance, ClaimDispatchCommand command, CancellationToken cancellationToken = default);
    Task<GrantStartResult> GrantStartAsync(AuthenticatedAgentInstance instance, GrantStartCommand command, CancellationToken cancellationToken = default);
    Task<ReleaseBeforeStartResult> ReleaseBeforeStartAsync(AuthenticatedAgentInstance instance, ReleaseBeforeStartCommand command, CancellationToken cancellationToken = default);
}
