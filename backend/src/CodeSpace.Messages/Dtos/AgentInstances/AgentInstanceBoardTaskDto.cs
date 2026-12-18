namespace CodeSpace.Messages.Dtos.AgentInstances;

public sealed record AgentInstanceBoardTaskDto
{
    public required Guid ExecutionRequestId { get; init; }
    public required Guid CardId { get; init; }
    public required Guid BoardId { get; init; }
    public required string Title { get; init; }
    public Guid? RepositoryId { get; init; }
    public string? CommitSha { get; init; }
    public required string AssignmentRevision { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public required int CardNumber { get; init; }
    public required string BoardName { get; init; }
    public string? RepositoryFullPath { get; init; }
    public required bool CanClaim { get; init; }
    public string? IneligibleReason { get; init; }
}

public sealed record AgentInstanceBoardTaskPage(
    IReadOnlyList<AgentInstanceBoardTaskDto> Items,
    string? NextCursor)
{
    public bool HasMore => NextCursor != null;
}
