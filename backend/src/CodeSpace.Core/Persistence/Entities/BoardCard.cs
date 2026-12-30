using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Persistence.Entities;

/// <summary>
/// One work item on an AI Board. Lives in one of the fixed 4 columns (<see cref="BoardCardStatus"/>).
/// All status transitions go through <c>BoardCardStateMachine</c>; completion is idempotent via <see cref="CompletedAt"/>.
/// </summary>
public class BoardCard : IEntity<Guid>, IAuditable
{
    public Guid Id { get; set; }
    public Guid TeamId { get; set; }
    public Guid BoardId { get; set; }
    public int CardNumber { get; set; }

    public string Title { get; set; } = default!;
    public string DescriptionMd { get; set; } = string.Empty;

    public BoardCardStatus Status { get; set; } = BoardCardStatus.PendingDispatch;
    public BoardCompletionPolicy CompletionPolicy { get; set; } = BoardCompletionPolicy.ExternalConfirm;

    /// <summary>Normalized capability labels as jsonb string array (e.g. ["frontend"]).</summary>
    public string LabelsJson { get; set; } = "[]";

    public string? SourceType { get; set; }
    public string? SourceId { get; set; }
    public string? SourceUrl { get; set; }
    public Guid? SplitBatchId { get; set; }

    public Guid? ProjectId { get; set; }
    public Guid? RepositoryId { get; set; }
    public string? ProducedBranch { get; set; }
    public int? ChangedFilesCount { get; set; }
    public string? PrUrl { get; set; }
    public string? DeliverySummary { get; set; }

    public Guid? AssigneeUserId { get; set; }
    public Guid? ActiveLeaseId { get; set; }

    public bool DispatchManaged { get; set; }
    public Guid? CurrentExecutionRequestId { get; set; }
    public long AssignmentRevision { get; set; }
    public string? DispatchMode { get; set; }
    public Guid? TargetAssigneeUserId { get; set; }
    public Guid? TargetAgentInstanceId { get; set; }
    public Guid? TargetAgentPoolId { get; set; }
    public string? DispatchSelectorJson { get; set; }
    public DateTimeOffset? DispatchDeadlineAt { get; set; }
    public string? DispatchCommitSha { get; set; }
    public string? DispatchAcceptanceCriteria { get; set; }
    public Guid? CurrentAgentRunId { get; set; }
    public DateTimeOffset? DispatchClosedAt { get; set; }
    public string? DispatchClosedReason { get; set; }

    public DateTimeOffset? DeliveredAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }

    public DateTimeOffset CreatedDate { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public Guid LastModifiedBy { get; set; }
    public DateTimeOffset? DeletedDate { get; set; }

    /// <summary>Npgsql xmin optimistic-concurrency token.</summary>
    public uint Xmin { get; set; }

    public Board? Board { get; set; }
}
