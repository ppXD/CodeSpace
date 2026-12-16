using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Mediation;
using MediatR;

namespace CodeSpace.Messages.Commands.Boards;

// ── Groups ─────────────────────────────────────────────────────────────────────

public sealed record CreateBoardGroupCommand : ICommand<BoardGroupSummary>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public required string Name { get; init; }
    public string? Description { get; init; }
    public int SortOrder { get; init; }
}

public sealed record UpdateBoardGroupCommand : ICommand<BoardGroupSummary>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid GroupId { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public int? SortOrder { get; init; }
}

public sealed record DeleteBoardGroupCommand : ICommand<Unit>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public required Guid GroupId { get; init; }
}

// ── Boards ─────────────────────────────────────────────────────────────────────

public sealed record CreateBoardCommand : ICommand<BoardSummary>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid GroupId { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public BoardCompletionPolicy DefaultCompletionPolicy { get; init; } = BoardCompletionPolicy.ExternalConfirm;
    public int DefaultLeaseTtlSeconds { get; init; } = 1800;
    public int? SortOrder { get; init; }
}

public sealed record UpdateBoardCommand : ICommand<BoardSummary>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid BoardId { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public BoardCompletionPolicy? DefaultCompletionPolicy { get; init; }
    public int? DefaultLeaseTtlSeconds { get; init; }
    public int? SortOrder { get; init; }
}

public sealed record DeleteBoardCommand : ICommand<Unit>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public required Guid BoardId { get; init; }
}

public sealed record ReorderBoardsCommand : ICommand<IReadOnlyList<BoardSummary>>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid GroupId { get; init; }
    public required IReadOnlyList<Guid> BoardIds { get; init; }
}

// ── Dispatch / Leases (Local Plugin) ───────────────────────────────────────────

public sealed record ClaimBoardCardLeaseCommand : ICommand<ClaimBoardCardLeaseResult?>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public required string ClientInstanceId { get; init; }
    public string? AgentName { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }
    public BoardDispatchScope Scope { get; init; } = BoardDispatchScope.OwnerAssignedOnly;
    public IReadOnlyList<Guid>? BoardIds { get; init; }
    public int? LeaseTtlSeconds { get; init; }
}

public sealed record HeartbeatBoardCardLeaseCommand : ICommand<BoardCardLeaseDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid LeaseId { get; init; }
    public required string LeaseToken { get; init; }
    public int? ExtendTtlSeconds { get; init; }
}

public sealed record ReleaseBoardCardLeaseCommand : ICommand<BoardCardDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid LeaseId { get; init; }
    public required string LeaseToken { get; init; }
    public string? Reason { get; init; }
}

public sealed record DeliverBoardCardLeaseCommand : ICommand<DeliverBoardCardLeaseResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid LeaseId { get; init; }
    public required string LeaseToken { get; init; }
    public required string Summary { get; init; }
    public string? PrUrl { get; init; }
}
