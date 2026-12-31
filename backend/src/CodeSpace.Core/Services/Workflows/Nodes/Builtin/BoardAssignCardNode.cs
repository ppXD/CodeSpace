using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

public sealed class BoardAssignCardNode : INodeRuntime
{
    private readonly IBoardService _boardService;
    private readonly IBoardCardDispatchService? _dispatchService;

    public BoardAssignCardNode(IBoardService boardService, IBoardCardDispatchService? dispatchService = null)
    {
        _boardService = boardService;
        _dispatchService = dispatchService;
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
                "assigneeUserId": { "type": "string", "format": "uuid", "x-selector": "user", "description": "Optional team member UUID. Omit to return the card to the team pool." },
                "dispatchMode": { "type": "string", "enum": ["Member", "Instance", "Builtin", "Pool"], "x-enumLabels": { "Member": "Member", "Instance": "Agent instance", "Builtin": "Built-in", "Pool": "Agent pool" }, "description": "Optional WP5 dispatch mode. When any WP5 dispatch parameter is provided, routes through WP5 board dispatch." },
                "targetAgentInstanceId": { "type": "string", "format": "uuid", "description": "Optional target agent instance UUID (required for Instance mode)." },
                "targetAgentPoolId": { "type": "string", "format": "uuid", "x-selector": "agentPool", "description": "Optional target agent pool UUID (required for Pool mode)." },
                "dispatchSelector": {
                  "type": "object",
                  "properties": {
                    "strategy": { "type": "string", "enum": ["least_busy"], "description": "Optional routing strategy override." },
                    "requiredLabels": { "type": "array", "items": { "type": "string" }, "description": "Extra capability labels merged with card labels." },
                    "preferredHarness": { "type": "string", "description": "Preferred harness prioritized before load ratio." },
                    "requiredCapabilities": { "type": "array", "items": { "type": "string" }, "description": "Required skill/MCP names (optional skill: or mcp: prefix)." }
                  },
                  "additionalProperties": false,
                  "description": "Optional selector override merged with the target pool default selector (Pool mode only)."
                },
                "executionRequestId": { "type": "string", "format": "uuid", "description": "Optional stable execution request ID for idempotent WP5 dispatch retries." },
                "dispatchDeadlineAt": { "type": "string", "format": "date-time", "description": "Optional ISO-8601 dispatch deadline timestamp." },
                "dispatchTimeoutSeconds": { "type": "integer", "minimum": 1, "maximum": 604800, "description": "Optional WP5 dispatch window in seconds when dispatchDeadlineAt is omitted." },
                "commitSha": { "type": "string", "description": "Optional pinned git commit SHA (requires card repositoryId)." },
                "acceptanceCriteria": { "type": "string", "x-long": true, "description": "Optional acceptance criteria forwarded to the WP5 executor." },
                "agentDefinitionId": { "type": "string", "format": "uuid", "x-selector": "agent", "description": "Select a team Agent with dispatchMode set to Builtin. Leave harness and model empty to use the Agent's configuration." },
                "harness": { "type": "string", "description": "Optional harness override for Builtin mode." },
                "model": { "type": "string", "description": "Optional model override for Builtin mode." }
              },
              "required": ["cardId"]
            }
            """),
        OutputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "card": { "type": "object" },
                "dispatch": { "type": ["object", "null"] },
                "executionRequestId": { "type": ["string", "null"], "format": "uuid" },
                "assignmentRevision": { "type": ["integer", "null"] },
                "agentRunId": { "type": ["string", "null"], "format": "uuid" }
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
        if (!BoardDispatchInputReader.TryRead(context, assigneeUserId, out var dispatchInput, out var dispatchError))
            return NodeResult.Fail(dispatchError!);

        try
        {
            if (dispatchInput != null)
            {
                if (_dispatchService == null)
                    return NodeResult.Fail("WP5 board dispatch service is not configured.");

                var dispatched = await _dispatchService.DispatchCardAsync(
                    teamId,
                    cardId,
                    dispatchInput,
                    BoardNodeHelpers.WorkflowActor(context),
                    cancellationToken).ConfigureAwait(false);

                return NodeResult.Ok(new Dictionary<string, JsonElement>
                {
                    ["card"] = BoardNodeHelpers.ToElement(dispatched.Card),
                    ["dispatch"] = BoardNodeHelpers.ToElement(dispatched),
                    ["executionRequestId"] = BoardNodeHelpers.ToElement(dispatched.ExecutionRequestId),
                    ["assignmentRevision"] = BoardNodeHelpers.ToElement(dispatched.AssignmentRevision),
                    ["agentRunId"] = BoardNodeHelpers.ToElement(dispatched.AgentRunId),
                });
            }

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
