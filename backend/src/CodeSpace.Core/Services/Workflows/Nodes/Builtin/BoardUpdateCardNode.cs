using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

public sealed class BoardUpdateCardNode : INodeRuntime
{
    private readonly IBoardService _boardService;

    public BoardUpdateCardNode(IBoardService boardService)
    {
        _boardService = boardService;
    }

    public string TypeKey => "board.update_card";

    public NodeManifest Manifest { get; } = new()
    {
        DisplayName = "Update card",
        Category = "Board",
        Kind = NodeKind.Regular,
        IconKey = "board-update",
        Description = "Updates a card's title, description, labels, linked repository, or PR URL.",
        IsSideEffecting = true,
        ConfigSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {},
              "x-intent": "Update board card {cardId}.",
              "x-intentPlaceholders": { "cardId": "a card" }
            }
            """),
        InputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "cardId": { "type": "string", "format": "uuid", "description": "Card UUID to update." },
                "title": { "type": "string", "description": "Updated title." },
                "description": { "type": "string", "x-long": true, "description": "Updated markdown description." },
                "labels": { "type": "array", "items": { "type": "string" }, "description": "Replacement labels list." },
                "repositoryId": { "type": "string", "format": "uuid", "x-selector": "repository", "description": "Linked repository UUID." },
                "prUrl": { "type": "string", "description": "Linked PR URL." }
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
        if (!BoardNodeHelpers.TryEnsureNoSecretsInFields(context, ["title", "description", "labels", "prUrl"], out var secretError))
            return NodeResult.Fail(secretError!);
        if (!BoardNodeHelpers.TryReadGuid(context, "cardId", out var cardId))
            return NodeResult.Fail("Input 'cardId' is required and must be a UUID.");
        if (!BoardNodeHelpers.TryReadOptionalGuid(context, "repositoryId", out var repositoryId, out var repoError, failOnBoundEmpty: true))
            return NodeResult.Fail(repoError!);
        if (!BoardNodeHelpers.TryReadOptionalString(context, "title", out var titleInput, out var titleError, failOnBoundEmpty: true, trim: false, preserveEmptyString: true))
            return NodeResult.Fail(titleError!);
        if (!BoardNodeHelpers.TryReadOptionalString(context, "description", out var descInput, out var descError, failOnBoundEmpty: false, trim: false, preserveEmptyString: true))
            return NodeResult.Fail(descError!);
        if (!BoardNodeHelpers.TryReadOptionalLabels(context, "labels", out var labels, out var labelsError, failOnBoundEmpty: true))
            return NodeResult.Fail(labelsError!);
        if (!BoardNodeHelpers.TryReadOptionalHttpUrl(context, "prUrl", out var prUrlInput, out var prUrlError, failOnBoundEmpty: true, preserveEmptyString: true))
            return NodeResult.Fail(prUrlError!);

        try
        {
            var card = await _boardService.UpdateCardAsync(teamId, cardId, new UpdateBoardCardInput
            {
                Title = titleInput,
                DescriptionMd = descInput,
                Labels = labels,
                RepositoryId = repositoryId,
                PrUrl = prUrlInput,
            }, BoardNodeHelpers.WorkflowActor(context), cancellationToken).ConfigureAwait(false);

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
