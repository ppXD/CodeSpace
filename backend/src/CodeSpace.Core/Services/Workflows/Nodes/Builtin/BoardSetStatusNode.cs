using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

public sealed class BoardSetStatusNode : INodeRuntime
{
    private readonly IBoardService _boardService;

    public BoardSetStatusNode(IBoardService boardService)
    {
        _boardService = boardService;
    }

    public string TypeKey => "board.set_status";

    public NodeManifest Manifest { get; } = new()
    {
        DisplayName = "Set card status",
        Category = "Board",
        Kind = NodeKind.Regular,
        IconKey = "board-status",
        Description = "Transitions a card through the BoardService state machine (revokes any active lease first; completion is idempotent).",
        IsSideEffecting = true,
        ConfigSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {},
              "x-intent": "Move card {cardId} to {status}.",
              "x-intentPlaceholders": { "cardId": "a card", "status": "a status" }
            }
            """),
        InputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "cardId": { "type": "string", "format": "uuid", "description": "Card UUID." },
                "status": { "type": "string", "enum": ["PendingDispatch", "PendingReview", "Done"], "x-control": "segmented", "x-enumLabels": { "PendingDispatch": "Pending dispatch", "PendingReview": "Pending review", "Done": "Done" }, "description": "Target status. In progress is set only when an agent claims the card." },
                "reason": { "type": "string", "description": "Optional audit reason written to the card timeline." },
                "expectedPrUrl": { "type": "string", "description": "Optional PR URL guard (e.g. {{trigger.webUrl}} from trigger.pr.merged). When provided, applies only if the card is still bound to this PR without an active lease (and in PendingReview when completing), preventing stale merge events from completing reworked cards or revoking a new lease." }
              },
              "required": ["cardId", "status"]
            }
            """),
        OutputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "card": { "type": "object" },
                "previousStatus": { "type": "string" },
                "alreadyCompleted": { "type": "boolean" },
                "leaseRevoked": { "type": "boolean" }
              }
            }
            """),
    };

    public async Task<NodeResult> RunAsync(NodeRunContext context, CancellationToken cancellationToken)
    {
        if (!NodeScopeReader.TryReadTeamId(context, out var teamId))
            return NodeResult.Fail("This run has no team context.");
        if (!BoardNodeHelpers.TryEnsureNoSecretsInFields(context, ["reason", "expectedPrUrl"], out var secretError))
            return NodeResult.Fail(secretError!);
        if (!BoardNodeHelpers.TryReadGuid(context, "cardId", out var cardId))
            return NodeResult.Fail("Input 'cardId' is required and must be a UUID.");
        if (!BoardNodeHelpers.TryReadNonEmpty(context, "status", out var statusRaw)
            || !BoardCardStateMachine.TryParseCardStatus(statusRaw, out var targetStatus))
        {
            return NodeResult.Fail("Input 'status' must be PendingDispatch, PendingReview, or Done.");
        }
        if (!BoardNodeHelpers.TryReadOptionalString(context, "reason", out var reason, out var reasonError, failOnBoundEmpty: false))
            return NodeResult.Fail(reasonError!);
        if (!BoardNodeHelpers.TryReadOptionalHttpUrl(context, "expectedPrUrl", out var expectedPrUrl, out var expectedPrError, failOnBoundEmpty: true))
            return NodeResult.Fail(expectedPrError!);

        try
        {
            var result = await _boardService.SetCardStatusAsync(
                teamId,
                cardId,
                targetStatus,
                reason,
                BoardNodeHelpers.WorkflowActor(context),
                expectedPrUrl,
                cancellationToken).ConfigureAwait(false);

            return NodeResult.Ok(new Dictionary<string, JsonElement>
            {
                ["card"] = BoardNodeHelpers.ToElement(result.Card),
                ["previousStatus"] = BoardNodeHelpers.ToElement(result.PreviousStatus.ToString()),
                ["alreadyCompleted"] = BoardNodeHelpers.ToElement(result.AlreadyCompleted),
                ["leaseRevoked"] = BoardNodeHelpers.ToElement(result.LeaseRevoked),
            });
        }
        catch (BoardException ex)
        {
            return NodeResult.Fail(ex.Message);
        }
    }
}
