using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

public sealed class BoardArchiveCardNode : INodeRuntime
{
    private readonly IBoardService _boardService;

    public BoardArchiveCardNode(IBoardService boardService)
    {
        _boardService = boardService;
    }

    public string TypeKey => "board.archive_card";

    public NodeManifest Manifest { get; } = new()
    {
        DisplayName = "Archive card",
        Category = "Board",
        Kind = NodeKind.Regular,
        IconKey = "board-archive",
        Description = "Soft-archives a board card (recoverable; revokes any active lease first).",
        IsSideEffecting = true,
        ConfigSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {},
              "x-intent": "Archive board card {cardId}.",
              "x-intentPlaceholders": { "cardId": "a card" }
            }
            """),
        InputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "cardId": { "type": "string", "format": "uuid", "description": "Card UUID." },
                "reason": { "type": "string", "description": "Optional reason written to timeline." }
              },
              "required": ["cardId"]
            }
            """),
        OutputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "card": { "type": "object" },
                "cardId": { "type": "string", "format": "uuid" },
                "archivedAt": { "type": ["string", "null"] }
              }
            }
            """),
    };

    public async Task<NodeResult> RunAsync(NodeRunContext context, CancellationToken cancellationToken)
    {
        if (!NodeScopeReader.TryReadTeamId(context, out var teamId))
            return NodeResult.Fail("This run has no team context.");
        if (!BoardNodeHelpers.TryEnsureNoSecretsInFields(context, ["reason"], out var secretError))
            return NodeResult.Fail(secretError!);
        if (!BoardNodeHelpers.TryReadGuid(context, "cardId", out var cardId))
            return NodeResult.Fail("Input 'cardId' is required and must be a UUID.");
        if (!BoardNodeHelpers.TryReadOptionalString(context, "reason", out var reason, out var reasonError, failOnBoundEmpty: false))
            return NodeResult.Fail(reasonError!);

        try
        {
            var card = await _boardService.ArchiveCardAsync(
                teamId,
                cardId,
                reason,
                BoardNodeHelpers.WorkflowActor(context),
                cancellationToken).ConfigureAwait(false);

            return NodeResult.Ok(new Dictionary<string, JsonElement>
            {
                ["card"] = BoardNodeHelpers.ToElement(card),
                ["cardId"] = BoardNodeHelpers.ToElement(card.Id),
                ["archivedAt"] = BoardNodeHelpers.ToElement(card.ArchivedAt),
            });
        }
        catch (BoardException ex)
        {
            return NodeResult.Fail(ex.Message);
        }
    }
}
