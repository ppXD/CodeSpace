using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using MediatR;

namespace CodeSpace.Messages.Queries.Boards;

public sealed record ListBoardGroupsQuery : IRequest<IReadOnlyList<BoardGroupSummary>>, IRequireTeamMembership;

public sealed record GetBoardGroupByRefQuery : IRequest<BoardGroupDetail?>, IRequireTeamMembership
{
    public required string IdOrSlug { get; init; }
}

public sealed record ListBoardsQuery : IRequest<IReadOnlyList<BoardSummary>>, IRequireTeamMembership
{
    public Guid? GroupId { get; init; }
}

public sealed record ListBoardCardsQuery : IRequest<IReadOnlyList<BoardCardDto>>, IRequireTeamMembership
{
    public Guid? BoardId { get; init; }
    public Guid? GroupId { get; init; }
    public BoardCardStatus? Status { get; init; }
    public string? SourceId { get; init; }
    public string? PrUrl { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }
    public bool MatchAnyLabel { get; init; }
    public string? Search { get; init; }
    public bool IncludeArchived { get; init; }
    public string? Cursor { get; init; }
    public int? Limit { get; init; }
}

public sealed record ListBoardCardsPageQuery : IRequest<BoardCardPage>, IRequireTeamMembership
{
    public Guid? BoardId { get; init; }
    public Guid? GroupId { get; init; }
    public BoardCardStatus? Status { get; init; }
    public string? SourceId { get; init; }
    public string? PrUrl { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }
    public bool MatchAnyLabel { get; init; }
    public string? Search { get; init; }
    public bool IncludeArchived { get; init; }
    public string? Cursor { get; init; }
    public int? Limit { get; init; }
}

public sealed record GetBoardCardDetailQuery : IRequest<BoardCardDetailDto?>, IRequireTeamMembership
{
    public required Guid CardId { get; init; }
}
