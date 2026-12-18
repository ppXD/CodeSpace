using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

public sealed class BoardAssignCardNode : INodeRuntime
{
    private readonly IBoardService _boardService;

    public BoardAssignCardNode(IBoardService boardService)
    {
        _boardService = boardService;
    }

    public string TypeKey => "board.assign_card";

    public NodeManifest Manifest { get; } = new()
    {
        DisplayName = "Assign card",
        Category = "Board",
        Kind = NodeKind.Regular,
        IconKey = "board-assign",
        Description = "Assigns a card to a team member (or clears assignment back to the team pool) so matching local agents can claim it.",
        IsSideEffecting = true,
        ConfigSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {},
              "x-intent": "Assign card {cardId} to {assigneeUserId}.",
              "x-intentPlaceholders": { "cardId": "a card", "assigneeUserId": "team pool" }
            }
            """),
        InputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "cardId": { "type": "string", "format": "uuid", "description": "Card UUID." },
                "assigneeUserId": { "type": "string", "format": "uuid", "x-selector": "user", "description": "Optional team member UUID. Omit to return the card to the team pool." }
              },
              "required": ["cardId"]
            }
            """),
        OutputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "card": { "type": "object" }
              }
            }
            """),
    };

    public async Task<NodeResult> RunAsync(NodeRunContext context, CancellationToken cancellationToken)
    {
        if (!NodeScopeReader.TryReadTeamId(context, out var teamId))
            return NodeResult.Fail("This run has no team context.");
        if (!BoardNodeHelpers.TryReadGuid(context, "cardId", out var cardId))
            return NodeResult.Fail("Input 'cardId' is required and must be a UUID.");
        if (!BoardNodeHelpers.TryReadOptionalGuid(context, "assigneeUserId", out var assigneeUserId, out var assigneeError, failOnBoundEmpty: true))
            return NodeResult.Fail(assigneeError!);

        try
        {
            var card = await _boardService.AssignCardAsync(
                teamId,
                cardId,
                assigneeUserId,
                BoardNodeHelpers.WorkflowActor(context),
                cancellationToken).ConfigureAwait(false);

            return NodeResult.Ok(new Dictionary<string, JsonElement>
            {
                ["card"] = BoardNodeHelpers.ToElement(card),
            });
        }
        catch (BoardException ex)
        {
            return NodeResult.Fail(ex.Message);
        }
    }
}
