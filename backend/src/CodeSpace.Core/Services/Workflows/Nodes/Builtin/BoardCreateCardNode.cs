using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

public sealed class BoardCreateCardNode : INodeRuntime
{
    private readonly IBoardService _boardService;
    private readonly IBoardCardDispatchService? _dispatchService;

    public BoardCreateCardNode(IBoardService boardService, IBoardCardDispatchService? dispatchService = null)
    {
        _boardService = boardService;
        _dispatchService = dispatchService;
    }

    public string TypeKey => "board.create_card";

    public NodeManifest Manifest { get; } = new()
    {
        DisplayName = "Create card",
        Category = "Board",
        Kind = NodeKind.Regular,
        IconKey = "board-create",
        Description = "Creates one or more cards on an AI Board (supports splitting by label and overriding the completion policy).",
        IsSideEffecting = true,
        ConfigSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {},
              "x-intent": "Create card \"{title}\" on {boardId}.",
              "x-intentPlaceholders": { "title": "a new task", "boardId": "a board" }
            }
            """),
        InputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "boardId": { "type": "string", "format": "uuid", "x-selector": "board", "description": "Target AI Board." },
                "title": { "type": "string", "description": "Card title." },
                "description": { "type": "string", "x-long": true, "description": "Optional markdown description." },
                "labels": { "type": "array", "items": { "type": "string" }, "description": "Capability labels (e.g. frontend, backend)." },
                "splitMode": { "type": "string", "enum": ["by_label", "single"], "default": "by_label", "x-control": "segmented", "x-enumLabels": { "by_label": "Split by label", "single": "Single card" }, "description": "by_label splits multi-label cards for parallel agents; single keeps one card for a full-stack agent." },
                "completionPolicy": { "type": "string", "enum": ["inherit", "OnDelivery", "ExternalConfirm"], "default": "inherit", "x-control": "segmented", "x-enumLabels": { "inherit": "Board default", "OnDelivery": "On delivery", "ExternalConfirm": "External confirm" }, "description": "Override the board default completion policy for this card." },
                "sourceType": { "type": "string", "description": "External system identifier (e.g. jira, github, webhook)." },
                "sourceId": { "type": "string", "description": "Stable external event ID. Creating again with the same sourceType + sourceId returns the existing card(s) instead of duplicating them (deduplicated = true)." },
                "sourceUrl": { "type": "string", "description": "Optional link back to the external item." },
                "projectId": { "type": "string", "format": "uuid", "x-selector": "project", "description": "Optional linked project (overrides board default project)." },
                "repositoryId": { "type": "string", "format": "uuid", "x-selector": "repository", "description": "Optional linked repository." },
                "assigneeUserId": { "type": "string", "format": "uuid", "x-selector": "user", "description": "Optional assigned team member." },
                "dispatchMode": { "type": "string", "enum": ["Member", "Instance", "Builtin", "Pool"], "x-enumLabels": { "Member": "Member", "Instance": "Agent instance", "Builtin": "Built-in", "Pool": "Agent pool" }, "description": "Optional WP5 dispatch mode to atomically dispatch the created card(s)." },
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
                "executionRequestId": { "type": "string", "format": "uuid", "description": "Optional stable execution request ID for idempotent WP5 dispatch (single card only)." },
                "dispatchDeadlineAt": { "type": "string", "format": "date-time", "description": "Optional ISO-8601 dispatch deadline timestamp." },
                "dispatchTimeoutSeconds": { "type": "integer", "minimum": 1, "maximum": 604800, "description": "Optional WP5 dispatch window in seconds when dispatchDeadlineAt is omitted." },
                "commitSha": { "type": "string", "description": "Optional pinned git commit SHA (requires repositoryId)." },
                "acceptanceCriteria": { "type": "string", "x-long": true, "description": "Optional acceptance criteria forwarded to the WP5 executor." },
                "agentDefinitionId": { "type": "string", "format": "uuid", "x-selector": "agent", "description": "Select a team Agent with dispatchMode set to Builtin. Leave harness and model empty to use the Agent's configuration." },
                "harness": { "type": "string", "description": "Optional harness override for Builtin mode." },
                "model": { "type": "string", "description": "Optional model override for Builtin mode." }
              },
              "required": ["boardId", "title"]
            }
            """),
        OutputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "card": { "type": "object" },
                "cards": { "type": "array", "items": { "type": "object" } },
                "cardId": { "type": "string", "format": "uuid" },
                "cardIds": { "type": "array", "items": { "type": "string", "format": "uuid" } },
                "count": { "type": "integer" },
                "deduplicated": { "type": "boolean", "description": "True when cards for the same sourceType + sourceId already existed and were returned instead of created." },
                "dispatches": { "type": "array", "items": { "type": "object" } },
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
        if (!BoardNodeHelpers.TryEnsureNoSecretsInFields(context, ["title", "description", "labels", "sourceType", "sourceId", "sourceUrl"], out var secretError))
            return NodeResult.Fail(secretError!);
        if (!BoardNodeHelpers.TryReadGuid(context, "boardId", out var boardId))
            return NodeResult.Fail("Input 'boardId' is required and must be a UUID.");
        if (!BoardNodeHelpers.TryReadNonEmpty(context, "title", out var title))
            return NodeResult.Fail("Input 'title' is required.");

        BoardCompletionPolicy? policyOverride = null;
        if (!BoardNodeHelpers.TryReadOptionalEnumToken(context, "completionPolicy", out var policyRaw, out var policyTypeError, failOnBoundEmpty: true))
            return NodeResult.Fail(policyTypeError!);
        if (!string.IsNullOrEmpty(policyRaw) && !string.Equals(policyRaw, "inherit", StringComparison.OrdinalIgnoreCase))
        {
            if (!BoardCardStateMachine.TryParseCompletionPolicy(policyRaw, out var parsedPolicy))
                return NodeResult.Fail($"Invalid completionPolicy '{policyRaw}'. Expected inherit, OnDelivery, or ExternalConfirm.");
            policyOverride = parsedPolicy;
        }

        if (!BoardNodeHelpers.TryReadOptionalEnumToken(context, "splitMode", out var splitModeRaw, out var splitModeTypeError, failOnBoundEmpty: true))
            return NodeResult.Fail(splitModeTypeError!);
        var splitMode = splitModeRaw ?? "by_label";
        if (!string.Equals(splitMode, "by_label", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(splitMode, "single", StringComparison.OrdinalIgnoreCase))
        {
            return NodeResult.Fail($"Invalid splitMode '{splitMode}'. Expected by_label or single.");
        }

        if (!BoardNodeHelpers.TryReadOptionalGuid(context, "projectId", out var projectId, out var projectError, failOnBoundEmpty: true))
            return NodeResult.Fail(projectError!);
        if (!BoardNodeHelpers.TryReadOptionalGuid(context, "repositoryId", out var repositoryId, out var repoError, failOnBoundEmpty: true))
            return NodeResult.Fail(repoError!);
        if (!BoardNodeHelpers.TryReadOptionalGuid(context, "assigneeUserId", out var assigneeUserId, out var assigneeError, failOnBoundEmpty: true))
            return NodeResult.Fail(assigneeError!);
        if (!BoardNodeHelpers.TryReadOptionalString(context, "description", out var description, out var descError, failOnBoundEmpty: false, trim: false))
            return NodeResult.Fail(descError!);
        if (!BoardNodeHelpers.TryReadOptionalLabels(context, "labels", out var labels, out var labelsError, failOnBoundEmpty: true))
            return NodeResult.Fail(labelsError!);
        if (!BoardNodeHelpers.TryReadOptionalString(context, "sourceType", out var sourceType, out var sourceTypeError, failOnBoundEmpty: true))
            return NodeResult.Fail(sourceTypeError!);
        if (!BoardNodeHelpers.TryReadOptionalSourceId(context, "sourceId", out var sourceId, out var sourceIdError))
            return NodeResult.Fail(sourceIdError!);
        if (!BoardNodeHelpers.TryReadOptionalHttpUrl(context, "sourceUrl", out var sourceUrl, out var sourceUrlError, failOnBoundEmpty: true))
            return NodeResult.Fail(sourceUrlError!);
        if (!BoardDispatchInputReader.TryRead(context, assigneeUserId, out var dispatchInput, out var dispatchError))
            return NodeResult.Fail(dispatchError!);

        try
        {
            var createInput = new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = title,
                DescriptionMd = description,
                Labels = labels,
                SplitMode = splitMode,
                CompletionPolicyOverride = policyOverride,
                SourceType = sourceType,
                SourceId = sourceId,
                SourceUrl = sourceUrl,
                ProjectId = projectId,
                RepositoryId = repositoryId,
                AssigneeUserId = assigneeUserId,
            };

            if (dispatchInput != null)
            {
                if (_dispatchService == null)
                    return NodeResult.Fail("WP5 board dispatch service is not configured.");

                var combined = await _dispatchService.CreateAndDispatchCardsAsync(
                    teamId,
                    createInput,
                    dispatchInput,
                    BoardNodeHelpers.WorkflowActor(context),
                    cancellationToken).ConfigureAwait(false);
                var firstDispatch = combined.Dispatches.FirstOrDefault();
                return NodeResult.Ok(new Dictionary<string, JsonElement>
                {
                    ["card"] = BoardNodeHelpers.ToElement(combined.Created.Card),
                    ["cards"] = BoardNodeHelpers.ToElement(combined.Created.Cards),
                    ["cardId"] = BoardNodeHelpers.ToElement(combined.Created.Card.Id),
                    ["cardIds"] = BoardNodeHelpers.ToElement(combined.Created.Cards.Select(c => c.Id).ToList()),
                    ["count"] = BoardNodeHelpers.ToElement(combined.Created.Cards.Count),
                    ["deduplicated"] = BoardNodeHelpers.ToElement(combined.Created.Deduplicated),
                    ["dispatches"] = BoardNodeHelpers.ToElement(combined.Dispatches),
                    ["executionRequestId"] = BoardNodeHelpers.ToElement(firstDispatch?.ExecutionRequestId),
                    ["assignmentRevision"] = BoardNodeHelpers.ToElement(firstDispatch?.AssignmentRevision),
                    ["agentRunId"] = BoardNodeHelpers.ToElement(firstDispatch?.AgentRunId),
                });
            }

            var result = await _boardService.CreateCardAsync(teamId, createInput, BoardNodeHelpers.WorkflowActor(context), cancellationToken).ConfigureAwait(false);

            return NodeResult.Ok(new Dictionary<string, JsonElement>
            {
                ["card"] = BoardNodeHelpers.ToElement(result.Card),
                ["cards"] = BoardNodeHelpers.ToElement(result.Cards),
                ["cardId"] = BoardNodeHelpers.ToElement(result.Card.Id),
                ["cardIds"] = BoardNodeHelpers.ToElement(result.Cards.Select(c => c.Id).ToList()),
                ["count"] = BoardNodeHelpers.ToElement(result.Cards.Count),
                ["deduplicated"] = BoardNodeHelpers.ToElement(result.Deduplicated),
            });
        }
        catch (BoardException ex)
        {
            return NodeResult.Fail(ex.Message);
        }
    }
}
