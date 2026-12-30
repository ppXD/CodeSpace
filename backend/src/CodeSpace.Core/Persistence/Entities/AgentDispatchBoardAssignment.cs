namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentDispatchBoardAssignment
{
    public Guid ExecutionRequestId { get; set; }
    public Guid TeamId { get; set; }
    public Guid BoardId { get; set; }
    public Guid CardId { get; set; }
    public long AssignmentRevision { get; set; }
    public required string DispatchMode { get; set; }
    public Guid? TargetAssigneeUserId { get; set; }
    public Guid? TargetAgentInstanceId { get; set; }
    public Guid? TargetAgentPoolId { get; set; }
    public string? DispatchSelectorJson { get; set; }
    public DateTimeOffset DispatchDeadlineAt { get; set; }
    public string? CommitSha { get; set; }
    public string? AcceptanceCriteria { get; set; }
    public Guid? CurrentAgentRunId { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? CloseReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
