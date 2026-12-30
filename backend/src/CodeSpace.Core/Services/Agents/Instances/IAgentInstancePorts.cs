using CodeSpace.Messages.Agents;

namespace CodeSpace.Core.Services.Agents.Instances;

public sealed record AuthenticatedAgentInstance(Guid AgentInstanceId, Guid TeamId, Guid OwnerUserId,
    string AgentHostType, string Harness, string DriverKey, string Os, string? Model, string LifecycleStatus,
    bool AutoAcceptEnabled)
{
    public bool CanClaim => LifecycleStatus == "Active";
    public bool CanMaintainLease => CanClaim || LifecycleStatus == "Paused";
}

public sealed record AgentInstanceEligibilityQuery(AuthenticatedAgentInstance Instance, Guid ExecutionRequestId, string Mode);
public sealed record DispatchAssignment(string SourceKind, Guid SourceId, Guid? BoardId, long? AssignmentRevision,
    AgentTask Task, DateTimeOffset DispatchDeadlineAt, Guid? RetryOfAgentRunId = null);
public sealed record AgentInstanceEligibilityResult(DispatchAssignment? Assignment, string? Error = null);
public sealed record AgentInstanceHeartbeatRecord(Guid TeamId, Guid AgentInstanceId, DateTimeOffset ReceivedAt,
    string? DeviceLabel = null, IReadOnlyList<Guid>? MappedRepositoryIds = null);

public interface IAgentInstanceAuthVerifier
{
    Task<AuthenticatedAgentInstance?> VerifyTokenAsync(string rawToken, CancellationToken cancellationToken);
}

public interface IAgentInstanceEligibilityReader
{
    Task<AgentInstanceEligibilityResult> CheckAsync(AgentInstanceEligibilityQuery query, CancellationToken cancellationToken);
}

public interface IAgentInstancePresenceRecorder
{
    Task RecordHeartbeatAsync(AgentInstanceHeartbeatRecord record, CancellationToken cancellationToken);
}

internal sealed class UnavailableInstancePorts : IAgentInstanceAuthVerifier,
    IAgentInstanceEligibilityReader, IAgentInstancePresenceRecorder
{
    public Task<AuthenticatedAgentInstance?> VerifyTokenAsync(string rawToken, CancellationToken cancellationToken) =>
        Task.FromResult<AuthenticatedAgentInstance?>(null);

    public Task<AgentInstanceEligibilityResult> CheckAsync(AgentInstanceEligibilityQuery query, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentInstanceEligibilityResult(null, "Ineligible"));

    public Task RecordHeartbeatAsync(AgentInstanceHeartbeatRecord record, CancellationToken cancellationToken) => Task.CompletedTask;
}
