using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

public sealed class BoardCommentCardNode : INodeRuntime
{
    private readonly IBoardService _boardService;

    public BoardCommentCardNode(IBoardService boardService)
    {
        _boardService = boardService;
    }

    public string TypeKey => "board.comment_card";

    public NodeManifest Manifest { get; } = new()
    {
        DisplayName = "Comment on card",
        Category = "Board",
        Kind = NodeKind.Regular,
        IconKey = "board-comment",
        Description = "Appends a comment entry to a card's timeline.",
        IsSideEffecting = true,
        ConfigSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {},
              "x-intent": "Comment on board card {cardId}.",
              "x-intentPlaceholders": { "cardId": "a card" }
            }
            """),
        InputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "cardId": { "type": "string", "format": "uuid", "description": "Card UUID." },
                "body": { "type": "string", "x-long": true, "description": "Comment markdown text." }
              },
              "required": ["cardId", "body"]
            }
            """),
        OutputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "eventId": { "type": "string", "format": "uuid" },
                "cardId": { "type": "string", "format": "uuid" }
              }
            }
            """),
    };

    public async Task<NodeResult> RunAsync(NodeRunContext context, CancellationToken cancellationToken)
    {
        if (!NodeScopeReader.TryReadTeamId(context, out var teamId))
            return NodeResult.Fail("This run has no team context.");
        if (!BoardNodeHelpers.TryEnsureNoSecretsInFields(context, ["body"], out var secretError))
            return NodeResult.Fail(secretError!);
        if (!BoardNodeHelpers.TryReadGuid(context, "cardId", out var cardId))
            return NodeResult.Fail("Input 'cardId' is required and must be a UUID.");
        if (!BoardNodeHelpers.TryReadNonEmpty(context, "body", out var body))
            return NodeResult.Fail("Input 'body' is required.");

        try
        {
            var ev = await _boardService.CommentCardAsync(teamId, cardId, body, BoardNodeHelpers.WorkflowActor(context), cancellationToken).ConfigureAwait(false);
            return NodeResult.Ok(new Dictionary<string, JsonElement>
            {
                ["eventId"] = BoardNodeHelpers.ToElement(ev.Id),
                ["cardId"] = BoardNodeHelpers.ToElement(ev.CardId),
            });
        }
        catch (BoardException ex)
        {
            return NodeResult.Fail(ex.Message);
        }
    }
}
