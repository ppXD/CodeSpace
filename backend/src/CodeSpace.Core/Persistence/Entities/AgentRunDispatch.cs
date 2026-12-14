namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentRunDispatch
{
    public Guid AgentRunId { get; set; }
    public Guid TeamId { get; set; }
    public required string AgentHostType { get; set; }
    public Guid? AgentInstanceId { get; set; }
    public required string SourceKind { get; set; }
    public Guid SourceId { get; set; }
    public Guid? BoardId { get; set; }
    public Guid ExecutionRequestId { get; set; }
    public Guid? RetryOfAgentRunId { get; set; }
    public long? AssignmentRevision { get; set; }
    public required byte[] RequestFingerprint { get; set; }
    public required string DispatchState { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset DispatchDeadlineAt { get; set; }
    public long LeaseGeneration { get; set; }
    public Guid? LeaseId { get; set; }
    public Guid? ClaimRequestId { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset? StartGrantedAt { get; set; }
    public string? ExternalSessionRef { get; set; }
    public DateTimeOffset? CancelRequestedAt { get; set; }
}
