using System.Text.Json;
using System.Text.Json.Serialization;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;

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
public sealed record MarkRunStartedCommand(Guid AgentRunId, Guid LeaseId, long LeaseGeneration, string ExternalSessionRef)
    : RunStartedNotice(AgentRunId, LeaseId, LeaseGeneration, ExternalSessionRef);
public sealed record DispatchActionResult(string? Error = null);
public sealed record ReportProgressCommand(Guid AgentRunId, Guid LeaseId, long LeaseGeneration, Guid ReportId, string Message)
    : RunProgressNotice(AgentRunId, LeaseId, LeaseGeneration, ReportId, Message);
public sealed record ReportProgressResult(string? Error, Guid ReportId, long? EventSeq = null) : RunProgressAck(Error, ReportId, EventSeq);
public sealed record RenewLeaseCommand(Guid AgentRunId, Guid LeaseId, long LeaseGeneration)
    : LeaseReference(AgentRunId, LeaseId, LeaseGeneration);
public sealed record RenewLeaseResult(string? Error, DateTimeOffset? LeaseExpiresAt = null, bool CancelRequested = false);
public sealed record CompleteRunCommand(Guid AgentRunId, Guid LeaseId, long LeaseGeneration, AgentRunStatus Status, JsonElement Result)
    : RunCompletedNotice(AgentRunId, LeaseId, LeaseGeneration, Status, Result);
public sealed record CompleteRunResult(string? Error = null) : RunCompletedAck(Error);
public sealed record ReconcileReconnectCommand(Guid AgentRunId, string? ExternalSessionRef)
    : ReconcileRequest(AgentRunId, ExternalSessionRef);
public sealed record ReconcileReconnectResult(string? Error, DispatchLease? Lease = null) : ReconcileAck(Error, Lease);
public sealed record OpenPullRequestCommand(Guid AgentRunId, Guid LeaseId, long LeaseGeneration,
    string SourceBranch, string Title, string? TargetBranch = null, string? Body = null, bool Draft = false)
    : OpenPullRequestRequest(AgentRunId, LeaseId, LeaseGeneration, SourceBranch, Title, TargetBranch, Body, Draft);
public sealed record OpenPullRequestResult(string? Error, string? PrUrl = null, int? Number = null,
    bool Reused = false, string? TargetBranch = null)
    : OpenPullRequestAck(Error, PrUrl, Number, Reused, TargetBranch);
public sealed record CancelDispatchResult(string? Error = null, Guid? NotifyInstanceId = null);
public sealed record ForceReleaseResult(string? Error = null);
public sealed record SubmitBuiltInDispatchCommand(Guid TeamId, Guid ExecutionRequestId, DispatchAssignment Assignment)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? WorkflowRunId { get; internal init; }
}
public sealed record SubmitBuiltInDispatchResult(string? Error, Guid? AgentRunId = null);

public interface IAgentDispatchService
{
    Task<DispatchActionResult> MarkStartedAsync(AuthenticatedAgentInstance instance, MarkRunStartedCommand command, CancellationToken cancellationToken = default);
    Task<ReportProgressResult> ReportProgressAsync(AuthenticatedAgentInstance instance, ReportProgressCommand command, CancellationToken cancellationToken = default);
    Task<RenewLeaseResult> RenewLeaseAsync(AuthenticatedAgentInstance instance, RenewLeaseCommand command, CancellationToken cancellationToken = default);
    Task<CompleteRunResult> CompleteAsync(AuthenticatedAgentInstance instance, CompleteRunCommand command, CancellationToken cancellationToken = default);
    Task<ClaimDispatchResult> ClaimAsync(AuthenticatedAgentInstance instance, ClaimDispatchCommand command, CancellationToken cancellationToken = default);
    Task<GrantStartResult> GrantStartAsync(AuthenticatedAgentInstance instance, GrantStartCommand command, CancellationToken cancellationToken = default);
    Task<ReleaseBeforeStartResult> ReleaseBeforeStartAsync(AuthenticatedAgentInstance instance, ReleaseBeforeStartCommand command, CancellationToken cancellationToken = default);
    Task<ReconcileReconnectResult> ReconcileReconnectAsync(AuthenticatedAgentInstance instance, ReconcileReconnectCommand command, CancellationToken cancellationToken = default);
    Task<OpenPullRequestResult> OpenPullRequestAsync(AuthenticatedAgentInstance instance, OpenPullRequestCommand command, CancellationToken cancellationToken = default);
    Task<CancelDispatchResult> RequestCancelAsync(Guid teamId, Guid agentRunId, CancellationToken cancellationToken = default);
    Task<ForceReleaseResult> ForceReleaseAsync(Guid teamId, Guid agentRunId, string reason, CancellationToken cancellationToken = default);
    Task<SubmitBuiltInDispatchResult> SubmitBuiltInDispatchAsync(SubmitBuiltInDispatchCommand command, CancellationToken cancellationToken = default);
    Task<int> SyncBuiltInDispatchesAsync(CancellationToken cancellationToken = default);
    Task<int> SyncBuiltInDispatchAsync(Guid agentRunId, CancellationToken cancellationToken = default);
}
