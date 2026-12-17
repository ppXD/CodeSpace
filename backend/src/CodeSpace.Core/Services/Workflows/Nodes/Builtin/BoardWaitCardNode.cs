using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

/// <summary>
/// Parks the workflow run on a <see cref="WorkflowWaitKinds.BoardCard"/> wait until the specified card
/// reaches the target condition (default <see cref="BoardCardWaitCondition.Delivered"/> — i.e., agent
/// reported Delivered and moved the card to PendingReview or Done). Woken directly by
/// <see cref="IBoardCardWaitNotifier"/> with zero polling.
/// </summary>
public sealed class BoardWaitCardNode : INodeRuntime
{
    private readonly IBoardService _boardService;

    public BoardWaitCardNode(IBoardService boardService)
    {
        _boardService = boardService;
    }

    public string TypeKey => "board.wait_card";

    public NodeManifest Manifest { get; } = new()
    {
        DisplayName = "Wait for card",
        Category = "Board",
        Kind = NodeKind.Regular,
        CanSuspend = true,
        IconKey = "board-wait",
        Description = "Suspends the workflow until a board card is delivered or reaches the target status (woken by BoardService without polling).",
        ConfigSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {},
              "x-intent": "Wait until card {cardId} is {waitFor}.",
              "x-intentPlaceholders": { "cardId": "a card", "waitFor": "Delivered" }
            }
            """),
        InputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "cardId": { "type": "string", "format": "uuid", "description": "Card UUID to wait on." },
                "waitFor": { "type": "string", "enum": ["Delivered", "PendingReview", "Done"], "default": "Delivered", "x-control": "segmented", "x-enumLabels": { "Delivered": "Delivered", "PendingReview": "Pending review", "Done": "Done" }, "description": "Condition that wakes this workflow." },
                "timeoutMinutes": { "type": "integer", "minimum": 1, "description": "Optional deadline in minutes. If reached before the card satisfies waitFor, resumes with timedOut=true." }
              },
              "required": ["cardId"]
            }
            """),
        OutputSchema = SchemaBuilder.Parse("""
            {
              "type": "object",
              "properties": {
                "card": { "type": ["object", "null"] },
                "status": { "type": ["string", "null"] },
                "prUrl": { "type": ["string", "null"] },
                "deliverySummary": { "type": ["string", "null"] },
                "timedOut": { "type": "boolean" }
              }
            }
            """),
    };

    public async Task<NodeResult> RunAsync(NodeRunContext context, CancellationToken cancellationToken)
    {
        // Resumed pass: BoardCardWaitNotifier, deadline, or reconciler resolved the wait.
        if (context.ResumePayload.HasValue)
        {
            var payload = context.ResumePayload.Value;
            if (BoardCardWaitPayload.TryReadTerminalError(payload, out var terminalError))
                return NodeResult.Fail(terminalError);

            var timedOut = payload.TryGetProperty("timedOut", out var timedOutEl) && timedOutEl.ValueKind == JsonValueKind.True;

            if (timedOut)
            {
                // Re-hydrate the live card state at timeout so the workflow never observes a stale t=0
                // park-time snapshot. Flip timedOut to false ONLY when the card actually satisfied waitFor
                // on or before the persisted deadline (e.g. a lost post-commit notification before deadline);
                // a delivery or status transition that happened AFTER deadlineAt stays timedOut=true.
                if (NodeScopeReader.TryReadTeamId(context, out var resumeTeamId)
                    && TryResolveResumeCardId(context, payload, out var resumeCardId))
                {
                    if (!TryResolveResumeWaitCondition(context, payload, out var resumeWaitFor, out var invalidWaitRaw))
                        return NodeResult.Fail($"Invalid waitFor '{invalidWaitRaw}'. Expected Delivered, PendingReview, or Done.");

                    var eval = await _boardService.GetCardForWaitEvaluationAsync(resumeTeamId, resumeCardId, cancellationToken).ConfigureAwait(false);
                    var hasDeadline = BoardCardWaitPayload.TryReadDeadlineAt(payload, out var persistedDeadline);
                    if (eval != null && hasDeadline)
                    {
                        var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(
                            eval.Card.Status, eval.Card.DeliveredAt, eval.Card.CompletedAt, eval.Card.LastModifiedDate,
                            eval.TransitionEvents, resumeWaitFor);
                        if (BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAt, persistedDeadline))
                        {
                            return NodeResult.Ok(BoardCardWaitPayload.ToNodeOutputs(eval.Card, timedOut: false));
                        }
                    }

                    // Keep the timeout-resume contract consistent with BoardCardWaitNotifier and StuckRunReconciler:
                    // a missing card or one that became unavailable (archived / board deleted / group deleted) on or
                    // before the deadline must fail terminally instead of silently succeeding with timedOut=true.
                    if (eval == null)
                        return NodeResult.Fail($"Board card '{resumeCardId}' no longer exists and cannot reach '{resumeWaitFor}'.");

                    var becameUnavailableBeforeOrAtDeadline = !eval.BoardLive && !eval.UnavailableAt.HasValue
                        || (eval.UnavailableAt.HasValue && (!hasDeadline || eval.UnavailableAt.Value <= persistedDeadline));
                    if (becameUnavailableBeforeOrAtDeadline)
                    {
                        var reason = eval.GroupDeletedAt.HasValue && eval.GroupDeletedAt == eval.UnavailableAt
                            ? $"Board group for card #{eval.Card.CardNumber} ('{eval.Card.Title}') was deleted and can no longer reach '{resumeWaitFor}'."
                            : (eval.BoardDeletedAt.HasValue && eval.BoardDeletedAt == eval.UnavailableAt) || (!eval.BoardLive && !eval.UnavailableAt.HasValue)
                                ? $"Board for card #{eval.Card.CardNumber} ('{eval.Card.Title}') was deleted and can no longer reach '{resumeWaitFor}'."
                                : $"Board card #{eval.Card.CardNumber} ('{eval.Card.Title}') was archived and can no longer reach '{resumeWaitFor}'.";
                        return NodeResult.Fail(reason);
                    }

                    var liveCard = eval.BoardLive ? eval.Card : null;
                    return NodeResult.Ok(BoardCardWaitPayload.ToNodeOutputs(liveCard, timedOut: true));
                }
            }

            var outputs = new Dictionary<string, JsonElement>
            {
                ["card"] = payload.TryGetProperty("card", out var cardEl) ? cardEl : JsonSerializer.SerializeToElement<object?>(null),
                ["status"] = payload.TryGetProperty("status", out var statusEl) ? statusEl : JsonSerializer.SerializeToElement<object?>(null),
                ["prUrl"] = payload.TryGetProperty("prUrl", out var prEl) ? prEl : JsonSerializer.SerializeToElement<object?>(null),
                ["deliverySummary"] = payload.TryGetProperty("deliverySummary", out var summaryEl) ? summaryEl : JsonSerializer.SerializeToElement<object?>(null),
                ["timedOut"] = JsonSerializer.SerializeToElement(timedOut),
            };
            return NodeResult.Ok(outputs);
        }

        if (!NodeScopeReader.TryReadTeamId(context, out var teamId))
            return NodeResult.Fail("This run has no team context.");
        if (!BoardNodeHelpers.TryReadGuid(context, "cardId", out var cardId))
            return NodeResult.Fail("Input 'cardId' is required and must be a UUID.");
        if (!BoardNodeHelpers.TryReadOptionalPositiveInt(context, "timeoutMinutes", out var timeoutMinutes, out var timeoutError))
            return NodeResult.Fail(timeoutError!);

        if (!BoardNodeHelpers.TryReadOptionalEnumToken(context, "waitFor", out var waitForRaw, out var waitForTypeError))
            return NodeResult.Fail(waitForTypeError!);
        var effectiveWaitForRaw = waitForRaw ?? nameof(BoardCardWaitCondition.Delivered);
        if (!BoardCardStateMachine.TryParseWaitCondition(effectiveWaitForRaw, out var waitFor))
            return NodeResult.Fail($"Invalid waitFor '{effectiveWaitForRaw}'. Expected Delivered, PendingReview, or Done.");

        var card = await _boardService.GetCardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);
        if (card == null)
            return NodeResult.Fail($"Board card '{cardId}' not found.");

        // If the card already satisfies the condition, return immediately without parking.
        if (BoardCardStateMachine.SatisfiesWaitCondition(card.Status, card.DeliveredAt, waitFor))
        {
            return NodeResult.Ok(BoardCardWaitPayload.ToNodeOutputs(card, timedOut: false));
        }

        if (card.ArchivedAt.HasValue)
            return NodeResult.Fail($"Board card '{cardId}' is archived and cannot reach '{waitFor}'.");

        DateTimeOffset? deadlineAt = null;
        JsonElement? timeoutPayload = null;
        if (timeoutMinutes.HasValue)
        {
            deadlineAt = DateTimeOffset.UtcNow.AddMinutes(timeoutMinutes.Value);
            // Store only a lightweight timeout marker plus the authoritative deadline; the resumed pass
            // re-hydrates live card state and checks satisfaction timestamps against deadlineAt.
            timeoutPayload = BoardNodeHelpers.ToElement(new
            {
                cardId = card.Id,
                waitFor = waitFor.ToString(),
                timedOut = true,
                deadlineAt = deadlineAt.Value,
            });
        }

        return NodeResult.Suspend(new SuspensionToken
        {
            Kind = WorkflowWaitKinds.BoardCard,
            CorrelationToken = card.Id.ToString(),
            DeadlineAt = deadlineAt,
            TimeoutPayload = timeoutPayload,
            Payload = BoardNodeHelpers.ToElement(new
            {
                cardId = card.Id,
                cardNumber = card.CardNumber,
                boardId = card.BoardId,
                title = card.Title,
                waitFor = waitFor.ToString(),
                deadlineAt,
            }),
        });
    }

    private static bool TryResolveResumeCardId(NodeRunContext context, JsonElement payload, out Guid cardId)
    {
        if (BoardNodeHelpers.TryReadGuid(context, "cardId", out cardId)) return true;
        if (payload.TryGetProperty("cardId", out var idEl) && idEl.ValueKind == JsonValueKind.String
            && Guid.TryParse(idEl.GetString(), out cardId) && cardId != Guid.Empty)
        {
            return true;
        }
        if (payload.TryGetProperty("card", out var cardEl) && cardEl.ValueKind == JsonValueKind.Object
            && cardEl.TryGetProperty("id", out var nestedId) && nestedId.ValueKind == JsonValueKind.String
            && Guid.TryParse(nestedId.GetString(), out cardId) && cardId != Guid.Empty)
        {
            return true;
        }
        cardId = Guid.Empty;
        return false;
    }

    private static bool TryResolveResumeWaitCondition(NodeRunContext context, JsonElement payload, out BoardCardWaitCondition condition, out string? invalidRaw)
    {
        invalidRaw = null;
        if (!BoardNodeHelpers.TryReadOptionalEnumToken(context, "waitFor", out var inputRaw, out _))
        {
            invalidRaw = context.Inputs.TryGetValue("waitFor", out var rawEl) ? rawEl.GetRawText() : "<invalid>";
            condition = default;
            return false;
        }
        if (!string.IsNullOrEmpty(inputRaw))
        {
            if (BoardCardStateMachine.TryParseWaitCondition(inputRaw, out condition)) return true;
            invalidRaw = inputRaw;
            condition = default;
            return false;
        }
        if (payload.TryGetProperty("waitFor", out var waitEl) && waitEl.ValueKind != JsonValueKind.Null)
        {
            if (waitEl.ValueKind == JsonValueKind.String && BoardCardStateMachine.TryParseWaitCondition(waitEl.GetString(), out condition))
                return true;
            invalidRaw = waitEl.ValueKind == JsonValueKind.String ? waitEl.GetString() : waitEl.GetRawText();
            condition = default;
            return false;
        }
        condition = BoardCardWaitCondition.Delivered;
        return true;
    }
}
