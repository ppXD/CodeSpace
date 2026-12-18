using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

public sealed class BoardListCardsNode : INodeRuntime
{
    private readonly IBoardService _boardService;

    public BoardListCardsNode(IBoardService boardService)
    {
        _boardService = boardService;
    }

    public string TypeKey => "board.list_cards";

    public NodeManifest Manifest { get; } = new()
    {
        DisplayName = "List cards",
        Category = "Board",
        Kind = NodeKind.Regular,
        IconKey = "board-list",
        Description = "Queries AI Board cards by board/group, sourceId (for deduplication), PR URL, status, or labels.",
        IsSideEffecting = false,
        ConfigSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {},
              "x-intent": "List cards on {boardId} matching filters.",
              "x-intentPlaceholders": { "boardId": "any board" }
            }
            """),
        InputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "boardId": { "type": "string", "format": "uuid", "x-selector": "board", "description": "Optional board filter." },
                "groupId": { "type": "string", "format": "uuid", "x-selector": "boardGroup", "description": "Optional group filter." },
                "sourceId": { "type": "string", "description": "Exact external source event ID (for deduplication)." },
                "prUrl": { "type": "string", "description": "Exact PR URL (e.g. from trigger.pr.merged)." },
                "status": { "type": "string", "enum": ["PendingDispatch", "InProgress", "PendingReview", "Done"], "x-enumLabels": { "PendingDispatch": "Pending dispatch", "InProgress": "In progress", "PendingReview": "Pending review", "Done": "Done" }, "description": "Optional status filter." },
                "labels": { "type": "array", "items": { "type": "string" }, "description": "Optional required labels filter." },
                "search": { "type": "string", "description": "Optional substring filter across title, #cardNumber, sourceId, or labels." },
                "includeArchived": { "type": "boolean", "default": false, "description": "Include archived cards." },
                "cursor": { "type": "string", "description": "Opaque pagination cursor returned by a previous board.list_cards call (outputs.nextCursor)." },
                "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 500, "description": "Maximum cards to return in this page (1..500)." }
              }
            }
            """),
        OutputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "cards": { "type": "array", "items": { "type": "object" } },
                "count": { "type": "integer", "description": "Number of cards returned in this page." },
                "firstCard": { "type": ["object", "null"] },
                "nextCursor": { "type": ["string", "null"], "description": "Opaque cursor for the next page, or null when no further pages exist." },
                "hasMore": { "type": "boolean", "description": "True when additional matching cards exist beyond this page." }
              }
            }
            """),
    };

    public async Task<NodeResult> RunAsync(NodeRunContext context, CancellationToken cancellationToken)
    {
        if (!NodeScopeReader.TryReadTeamId(context, out var teamId))
            return NodeResult.Fail("This run has no team context.");

        if (!BoardNodeHelpers.TryReadOptionalGuid(context, "boardId", out var boardId, out var boardError, failOnBoundEmpty: true))
            return NodeResult.Fail(boardError!);
        if (!BoardNodeHelpers.TryReadOptionalGuid(context, "groupId", out var groupId, out var groupError, failOnBoundEmpty: true))
            return NodeResult.Fail(groupError!);

        if (!BoardNodeHelpers.TryReadOptionalPositiveInt(context, "limit", out var limit, out var limitError, failOnBoundEmpty: true))
            return NodeResult.Fail(limitError!);
        if (limit.HasValue && limit.Value > BoardInputRules.MaxCardPageSize)
            return NodeResult.Fail($"Input 'limit' cannot exceed {BoardInputRules.MaxCardPageSize}.");

        BoardCardStatus? status = null;
        if (!BoardNodeHelpers.TryReadOptionalEnumToken(context, "status", out var statusRaw, out var statusTypeError, failOnBoundEmpty: true))
            return NodeResult.Fail(statusTypeError!);
        if (!string.IsNullOrEmpty(statusRaw))
        {
            if (!BoardCardStateMachine.TryParseCardStatus(statusRaw, out var parsed))
                return NodeResult.Fail($"Invalid status '{statusRaw}'. Expected PendingDispatch, InProgress, PendingReview, or Done.");
            status = parsed;
        }

        if (!BoardNodeHelpers.TryReadOptionalSourceId(context, "sourceId", out var sourceId, out var sourceIdError))
            return NodeResult.Fail(sourceIdError!);
        if (!BoardNodeHelpers.TryReadOptionalHttpUrl(context, "prUrl", out var prUrl, out var prUrlError, failOnBoundEmpty: true))
            return NodeResult.Fail(prUrlError!);
        if (!BoardNodeHelpers.TryReadOptionalLabels(context, "labels", out var labels, out var labelsError, failOnBoundEmpty: true))
            return NodeResult.Fail(labelsError!);
        if (!BoardNodeHelpers.TryReadOptionalString(context, "search", out var search, out var searchError, failOnBoundEmpty: true))
            return NodeResult.Fail(searchError!);
        if (!BoardNodeHelpers.TryReadOptionalBool(context, "includeArchived", out var includeArchived, out var includeArchivedError, fallback: false, failOnBoundEmpty: true))
            return NodeResult.Fail(includeArchivedError!);
        if (!BoardNodeHelpers.TryReadOptionalString(context, "cursor", out var cursor, out var cursorError, failOnBoundEmpty: false))
            return NodeResult.Fail(cursorError!);

        try
        {
            var page = await _boardService.ListCardsPageAsync(teamId, new ListBoardCardsFilter
            {
                BoardId = boardId,
                GroupId = groupId,
                SourceId = sourceId,
                PrUrl = prUrl,
                Status = status,
                Labels = labels,
                Search = search,
                IncludeArchived = includeArchived,
                Cursor = cursor,
                Limit = limit ?? BoardInputRules.MaxCardPageSize,
            }, cancellationToken).ConfigureAwait(false);

            return NodeResult.Ok(new Dictionary<string, JsonElement>
            {
                ["cards"] = BoardNodeHelpers.ToElement(page.Items),
                ["count"] = BoardNodeHelpers.ToElement(page.Items.Count),
                ["firstCard"] = page.Items.Count > 0 ? BoardNodeHelpers.ToElement(page.Items[0]) : JsonSerializer.SerializeToElement<object?>(null),
                ["nextCursor"] = BoardNodeHelpers.ToElement(page.NextCursor),
                ["hasMore"] = BoardNodeHelpers.ToElement(page.HasMore),
            });
        }
        catch (BoardException ex)
        {
            return NodeResult.Fail(ex.Message);
        }
    }
}
