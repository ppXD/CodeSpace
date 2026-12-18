using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

public sealed class BoardCreateCardNode : INodeRuntime
{
    private readonly IBoardService _boardService;

    public BoardCreateCardNode(IBoardService boardService)
    {
        _boardService = boardService;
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
                "repositoryId": { "type": "string", "format": "uuid", "x-selector": "repository", "description": "Optional linked repository." },
                "assigneeUserId": { "type": "string", "format": "uuid", "x-selector": "user", "description": "Optional assigned team member." }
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
                "deduplicated": { "type": "boolean", "description": "True when cards for the same sourceType + sourceId already existed and were returned instead of created." }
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

        try
        {
            var result = await _boardService.CreateCardAsync(teamId, new CreateBoardCardInput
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
                RepositoryId = repositoryId,
                AssigneeUserId = assigneeUserId,
            }, BoardNodeHelpers.WorkflowActor(context), cancellationToken).ConfigureAwait(false);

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
