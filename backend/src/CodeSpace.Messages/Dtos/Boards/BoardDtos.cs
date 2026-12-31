using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Messages.Dtos.Boards;

public sealed record BoardGroupSummary
{
    public required Guid Id { get; init; }
    public required Guid TeamId { get; init; }
    public required string Slug { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required int SortOrder { get; init; }
    public required int BoardCount { get; init; }
    public required int PendingDispatchCount { get; init; }
    public required int InProgressCount { get; init; }
    public required int PendingReviewCount { get; init; }
    public required int DoneCount { get; init; }
    public required DateTimeOffset CreatedDate { get; init; }
}

public sealed record BoardSummary
{
    public required Guid Id { get; init; }
    public required Guid TeamId { get; init; }
    public required Guid GroupId { get; init; }
    public required string GroupSlug { get; init; }
    public required string GroupName { get; init; }
    public Guid? ProjectId { get; init; }
    public string? ProjectSlug { get; init; }
    public string? ProjectName { get; init; }
    public required string Slug { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required BoardCompletionPolicy DefaultCompletionPolicy { get; init; }
    public required int DefaultLeaseTtlSeconds { get; init; }
    public required int SortOrder { get; init; }
    public required int CardCount { get; init; }
    public required DateTimeOffset CreatedDate { get; init; }
}

public sealed record BoardGroupDetail
{
    public required BoardGroupSummary Group { get; init; }
    public required IReadOnlyList<BoardSummary> Boards { get; init; }
}

public sealed record BoardCardLeaseDto
{
    public required Guid Id { get; init; }
    public required Guid CardId { get; init; }
    public string? AgentName { get; init; }
    public required Guid OwnerUserId { get; init; }
    public string? OwnerUserName { get; init; }
    public required string ClientInstanceId { get; init; }
    public required BoardLeaseStatus Status { get; init; }
    public required DateTimeOffset LeasedAt { get; init; }
    public required DateTimeOffset HeartbeatAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? ClosedAt { get; init; }
    public string? CloseReason { get; init; }
}

public sealed record BoardCardDto
{
    public required Guid Id { get; init; }
    public required Guid TeamId { get; init; }
    public required Guid BoardId { get; init; }
    public required int CardNumber { get; init; }
    public required string Title { get; init; }
    public required string DescriptionMd { get; init; }
    public required BoardCardStatus Status { get; init; }
    public required BoardCompletionPolicy CompletionPolicy { get; init; }
    public required IReadOnlyList<string> Labels { get; init; }
    public string? SourceType { get; init; }
    public string? SourceId { get; init; }
    public string? SourceUrl { get; init; }
    public Guid? SplitBatchId { get; init; }
    public Guid? ProjectId { get; init; }
    public string? ProjectSlug { get; init; }
    public string? ProjectName { get; init; }
    public Guid? RepositoryId { get; init; }
    public string? RepositoryFullPath { get; init; }
    public string? RepositoryDefaultBranch { get; init; }
    public string? ProducedBranch { get; init; }
    public int? ChangedFilesCount { get; init; }
    public string? PrUrl { get; init; }
    public string? DeliverySummary { get; init; }
    public Guid? AssigneeUserId { get; init; }
    public string? AssigneeUserName { get; init; }
    public Guid? ActiveLeaseId { get; init; }
    public BoardCardLeaseDto? ActiveLease { get; init; }
    public bool DispatchManaged { get; init; }
    public Guid? CurrentExecutionRequestId { get; init; }
    public long AssignmentRevision { get; init; }
    public string? DispatchMode { get; init; }
    public Guid? TargetAgentInstanceId { get; init; }
    public string? TargetAgentInstanceName { get; init; }
    public Guid? TargetAgentPoolId { get; init; }
    public string? TargetAgentPoolName { get; init; }
    public BoardDispatchSelector? DispatchSelector { get; init; }
    public Guid? TargetAssigneeUserId { get; init; }
    public string? TargetAssigneeUserName { get; init; }
    public Guid? AgentDefinitionId { get; init; }
    public string? AgentDefinitionName { get; init; }
    public DateTimeOffset? DispatchDeadlineAt { get; init; }
    public DateTimeOffset? DispatchClosedAt { get; init; }
    public string? DispatchClosedReason { get; init; }
    /// <summary>Harness frozen into the latest Builtin dispatch task (Custom executor), exposed so a re-dispatch can prefill it.</summary>
    public string? DispatchHarness { get; init; }
    /// <summary>Model frozen into the latest Builtin dispatch task (Custom executor), exposed so a re-dispatch can prefill it.</summary>
    public string? DispatchModel { get; init; }
    public Guid? CurrentAgentRunId { get; init; }
    public Guid? LastAgentRunId { get; init; }
    public string? LastAgentName { get; init; }
    public long LatestEventSequence { get; init; }
    public DateTimeOffset? DeliveredAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
    public required DateTimeOffset CreatedDate { get; init; }
    public required DateTimeOffset LastModifiedDate { get; init; }
}

public sealed record BoardCardEventDto
{
    public required Guid Id { get; init; }
    public required Guid CardId { get; init; }
    public required long Sequence { get; init; }
    public required string EventType { get; init; }
    public required BoardEventActorType ActorType { get; init; }
    public Guid? ActorId { get; init; }
    public string? ActorNameSnapshot { get; init; }
    public string? BodyMd { get; init; }
    public required string PayloadJson { get; init; }
    public required DateTimeOffset CreatedDate { get; init; }
}

public sealed record BoardCardDetailDto
{
    public required BoardCardDto Card { get; init; }
    public required IReadOnlyList<BoardCardEventDto> Timeline { get; init; }
}

public sealed record BoardCardPage
{
    public required IReadOnlyList<BoardCardDto> Items { get; init; }
    public string? NextCursor { get; init; }
    public bool HasMore => NextCursor != null;

    /// <summary>
    /// Highest <c>board_card_event.sequence</c> across all non-deleted cards on the queried board
    /// when scoped to a specific <c>BoardId</c>. Seeds the first-visit unread watermark so historical
    /// cards loaded on page 2+ never falsely show as unread.
    /// </summary>
    public long? LatestEventSequence { get; init; }
}

public sealed record CreateBoardCardResult
{
    public required BoardCardDto Card { get; init; }
    public required IReadOnlyList<BoardCardDto> Cards { get; init; }
    public Guid? SplitBatchId { get; init; }

    /// <summary>True when cards for the same (sourceType, sourceId) already existed and were returned instead of created.</summary>
    public bool Deduplicated { get; init; }
}

public sealed record SetBoardCardStatusResult
{
    public required BoardCardDto Card { get; init; }
    public required BoardCardStatus PreviousStatus { get; init; }
    public required bool AlreadyCompleted { get; init; }
    public required bool LeaseRevoked { get; init; }
}

public sealed record ClaimBoardCardLeaseResult
{
    public required BoardCardLeaseDto Lease { get; init; }
    public required string LeaseToken { get; init; }
    public required BoardCardDto Card { get; init; }
}

public sealed record DeliverBoardCardLeaseResult
{
    public required BoardCardDto Card { get; init; }
    public required BoardCardLeaseDto Lease { get; init; }
    public required bool CompletedImmediately { get; init; }
}

public sealed record ReportBoardCardProgressResult
{
    public required BoardCardEventDto Event { get; init; }
    public required BoardCardLeaseDto Lease { get; init; }
}

public sealed record DispatchBoardCardResult
{
    public required BoardCardDto Card { get; init; }
    public required Guid ExecutionRequestId { get; init; }
    public required long AssignmentRevision { get; init; }
    public required string DispatchMode { get; init; }
    public Guid? TargetAssigneeUserId { get; init; }
    public Guid? TargetAgentInstanceId { get; init; }
    public Guid? TargetAgentPoolId { get; init; }
    public BoardDispatchSelector? DispatchSelector { get; init; }
    public required DateTimeOffset DispatchDeadlineAt { get; init; }
    public string? CommitSha { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public Guid? AgentRunId { get; init; }
}

public sealed record CloseBoardCardDispatchResult
{
    public required BoardCardDto Card { get; init; }
    public required Guid ExecutionRequestId { get; init; }
    public required long AssignmentRevision { get; init; }
    public required DateTimeOffset ClosedAt { get; init; }
    public required string CloseReason { get; init; }
}

public sealed record CreateAndDispatchBoardCardResult
{
    public required BoardCardDto Card { get; init; }
    public required Guid ExecutionRequestId { get; init; }
    public required long AssignmentRevision { get; init; }
    public required string DispatchMode { get; init; }
    public Guid? TargetAssigneeUserId { get; init; }
    public Guid? TargetAgentInstanceId { get; init; }
    public Guid? TargetAgentPoolId { get; init; }
    public BoardDispatchSelector? DispatchSelector { get; init; }
    public required DateTimeOffset DispatchDeadlineAt { get; init; }
    public string? CommitSha { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public Guid? AgentRunId { get; init; }
    public bool Deduplicated { get; init; }
}

public sealed record ConfirmBoardCardReviewResult
{
    public required BoardCardDto Card { get; init; }
    public required BoardCardStatus PreviousStatus { get; init; }
    public required bool AlreadyCompleted { get; init; }
}

public sealed record ReturnBoardCardReviewResult
{
    public required BoardCardDto Card { get; init; }
    public required BoardCardStatus PreviousStatus { get; init; }
    public required bool AlreadyReturned { get; init; }
}
