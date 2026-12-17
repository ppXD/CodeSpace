using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Queries.Boards;
using MediatR;

namespace CodeSpace.Core.Handlers.QueryHandlers.Boards;

public sealed class ListBoardGroupsQueryHandler : IRequestHandler<ListBoardGroupsQuery, IReadOnlyList<BoardGroupSummary>>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    public ListBoardGroupsQueryHandler(IBoardService service, ICurrentTeam team) { _service = service; _team = team; }
    public Task<IReadOnlyList<BoardGroupSummary>> Handle(ListBoardGroupsQuery request, CancellationToken ct) =>
        _service.ListGroupsAsync(_team.Id!.Value, ct);
}

public sealed class GetBoardGroupByRefQueryHandler : IRequestHandler<GetBoardGroupByRefQuery, BoardGroupDetail?>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    public GetBoardGroupByRefQueryHandler(IBoardService service, ICurrentTeam team) { _service = service; _team = team; }
    public Task<BoardGroupDetail?> Handle(GetBoardGroupByRefQuery request, CancellationToken ct) =>
        _service.GetGroupByRefAsync(_team.Id!.Value, request.IdOrSlug, ct);
}

public sealed class ListBoardsQueryHandler : IRequestHandler<ListBoardsQuery, IReadOnlyList<BoardSummary>>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    public ListBoardsQueryHandler(IBoardService service, ICurrentTeam team) { _service = service; _team = team; }
    public Task<IReadOnlyList<BoardSummary>> Handle(ListBoardsQuery request, CancellationToken ct) =>
        _service.ListBoardsAsync(_team.Id!.Value, request.GroupId, ct);
}

public sealed class ListBoardCardsQueryHandler : IRequestHandler<ListBoardCardsQuery, IReadOnlyList<BoardCardDto>>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    public ListBoardCardsQueryHandler(IBoardService service, ICurrentTeam team) { _service = service; _team = team; }
    public Task<IReadOnlyList<BoardCardDto>> Handle(ListBoardCardsQuery request, CancellationToken ct) =>
        _service.ListCardsAsync(_team.Id!.Value, new ListBoardCardsFilter
        {
            BoardId = request.BoardId,
            GroupId = request.GroupId,
            Status = request.Status,
            SourceId = request.SourceId,
            PrUrl = request.PrUrl,
            Labels = request.Labels,
            MatchAnyLabel = request.MatchAnyLabel,
            Search = request.Search,
            IncludeArchived = request.IncludeArchived,
            Cursor = request.Cursor,
            Limit = request.Limit,
        }, ct);
}

public sealed class ListBoardCardsPageQueryHandler : IRequestHandler<ListBoardCardsPageQuery, BoardCardPage>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    public ListBoardCardsPageQueryHandler(IBoardService service, ICurrentTeam team) { _service = service; _team = team; }
    public Task<BoardCardPage> Handle(ListBoardCardsPageQuery request, CancellationToken ct) =>
        _service.ListCardsPageAsync(_team.Id!.Value, new ListBoardCardsFilter
        {
            BoardId = request.BoardId,
            GroupId = request.GroupId,
            Status = request.Status,
            SourceId = request.SourceId,
            PrUrl = request.PrUrl,
            Labels = request.Labels,
            MatchAnyLabel = request.MatchAnyLabel,
            Search = request.Search,
            IncludeArchived = request.IncludeArchived,
            Cursor = request.Cursor,
            Limit = request.Limit,
        }, ct);
}

public sealed class GetBoardCardDetailQueryHandler : IRequestHandler<GetBoardCardDetailQuery, BoardCardDetailDto?>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    public GetBoardCardDetailQueryHandler(IBoardService service, ICurrentTeam team) { _service = service; _team = team; }
    public Task<BoardCardDetailDto?> Handle(GetBoardCardDetailQuery request, CancellationToken ct) =>
        _service.GetCardDetailAsync(_team.Id!.Value, request.CardId, ct);
}

public sealed class StreamBoardCardEventsQueryHandler : IRequestHandler<StreamBoardCardEventsQuery, IAsyncEnumerable<BoardCardEventDto?>?>
{
    private readonly IBoardCardEventStreamer _streamer;
    private readonly ICurrentTeam _team;
    public StreamBoardCardEventsQueryHandler(IBoardCardEventStreamer streamer, ICurrentTeam team) { _streamer = streamer; _team = team; }
    public Task<IAsyncEnumerable<BoardCardEventDto?>?> Handle(StreamBoardCardEventsQuery request, CancellationToken ct) =>
        _streamer.OpenTailAsync(_team.Id!.Value, request.CardId, request.AfterSequence, ct);
}
