using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Workflows;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Resolves pending <see cref="WorkflowWaitKinds.BoardCard"/> waits whose condition is now met
/// (e.g. an agent reported Delivered or a workflow marked the card Done) OR can no longer be met
/// (e.g. the card was archived or its board/group was deleted).
/// Always invoked post-commit (via <c>IPostCommitActions</c>) or from a reconciler sweep so
/// workers never observe uncommitted card state.
/// </summary>
public interface IBoardCardWaitNotifier
{
    Task NotifyCardChangedAsync(BoardCardDto card, CancellationToken cancellationToken);
    Task NotifyCardArchivedAsync(BoardCardDto card, CancellationToken cancellationToken);
    Task NotifyBoardsDeletedAsync(Guid teamId, IReadOnlyList<Guid> boardIds, string reason, CancellationToken cancellationToken);
}

public sealed class BoardCardWaitNotifier : IBoardCardWaitNotifier, IScopedDependency
{
    private static readonly WorkflowRunStatus[] TerminalRunStatuses =
        Enum.GetValues<WorkflowRunStatus>().Where(WorkflowRunState.IsTerminal).ToArray();

    private readonly CodeSpaceDbContext _db;
    private readonly Lazy<IWorkflowResumeService> _resumeService;
    private readonly ILogger<BoardCardWaitNotifier> _logger;

    public BoardCardWaitNotifier(CodeSpaceDbContext db, Lazy<IWorkflowResumeService> resumeService, ILogger<BoardCardWaitNotifier> logger)
    {
        _db = db;
        _resumeService = resumeService;
        _logger = logger;
    }

    public async Task NotifyCardChangedAsync(BoardCardDto card, CancellationToken cancellationToken)
    {
        var token = card.Id.ToString();
        var pendingWaits = await (
                from w in _db.WorkflowRunWait.AsNoTracking()
                join r in _db.WorkflowRun.AsNoTracking() on w.RunId equals r.Id
                where w.WaitKind == WorkflowWaitKinds.BoardCard
                    && w.Token == token
                    && w.Status == WorkflowWaitStatuses.Pending
                    && r.TeamId == card.TeamId
                    && !TerminalRunStatuses.Contains(r.Status)
                select new { w.Id, w.RunId, w.PayloadJson, w.WakeAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (pendingWaits.Count == 0) return;

        // Re-read the committed live card AFTER querying candidate waits so a delayed post-commit callback
        // from an earlier delivery round can never wake a new wait created after rework to PendingDispatch
        // with a stale PendingReview snapshot.
        var liveEntity = await _db.BoardCard.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == card.Id && c.TeamId == card.TeamId && c.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false);
        if (liveEntity == null) return;

        var liveCard = (await BoardCardHydrator.HydrateAsync(_db, card.TeamId, [liveEntity], cancellationToken).ConfigureAwait(false))[0];
        var eventsByCard = await BoardCardWaitEvaluator.LoadTransitionEventsByCardAsync(_db, [card.Id], cancellationToken).ConfigureAwait(false);
        var cardEvents = eventsByCard.TryGetValue(card.Id, out var foundEvents) ? foundEvents : null;

        var resumePayloadJson = BoardCardWaitPayload.Serialize(liveCard, timedOut: false);
        var now = DateTimeOffset.UtcNow;

        foreach (var wait in pendingWaits)
        {
            if (!TryParseWaitCondition(wait.PayloadJson, out var waitFor, out var invalidRaw))
            {
                var errPayload = BoardCardWaitPayload.SerializeTerminalFailure(
                    liveCard,
                    "invalid_wait_condition",
                    $"Invalid waitFor condition '{invalidRaw}'. Expected Delivered, PendingReview, or Done.");
                await TryResumeWaitAsync(wait.RunId, wait.Id, liveCard.Id, errPayload, "invalid_wait_condition", cancellationToken).ConfigureAwait(false);
                continue;
            }

            var parkedAtSeq = BoardCardWaitPayload.ReadParkedAtEventSequence(wait.PayloadJson);
            var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(
                liveCard.Status, liveCard.DeliveredAt, liveCard.CompletedAt, liveCard.LastModifiedDate, cardEvents, waitFor, wait.WakeAt, parkedAtSeq);
            if (!satisfiedAt.HasValue)
            {
                // Bounded wait whose deadline already elapsed without pre-deadline satisfaction.
                if (wait.WakeAt.HasValue && wait.WakeAt.Value <= now)
                {
                    var currentSatisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(
                        liveCard.Status, liveCard.DeliveredAt, liveCard.CompletedAt, liveCard.LastModifiedDate, cardEvents, waitFor, deadlineAt: null, afterEventSequence: parkedAtSeq);
                    if (currentSatisfiedAt.HasValue)
                    {
                        var timeoutPayload = BoardCardWaitPayload.Serialize(
                            liveCard,
                            timedOut: true,
                            deadlineAt: wait.WakeAt,
                            cardId: liveCard.Id,
                            waitFor: waitFor,
                            parkedAtEventSequence: parkedAtSeq);
                        await TryResumeByDeadlineAsync(wait.RunId, wait.Id, liveCard.Id, timeoutPayload, cancellationToken).ConfigureAwait(false);
                    }
                }
                continue;
            }

            if (!BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAt, wait.WakeAt))
            {
                // Card satisfied waitFor only AFTER the wait's deadline; honor deadline semantics instead of
                // returning timedOut=false when a Hangfire timeout job is delayed.
                if (wait.WakeAt.HasValue && wait.WakeAt.Value <= now)
                {
                    var timeoutPayload = BoardCardWaitPayload.Serialize(
                        liveCard,
                        timedOut: true,
                        deadlineAt: wait.WakeAt,
                        cardId: liveCard.Id,
                        waitFor: waitFor,
                        parkedAtEventSequence: parkedAtSeq);
                    await TryResumeByDeadlineAsync(wait.RunId, wait.Id, liveCard.Id, timeoutPayload, cancellationToken).ConfigureAwait(false);
                }
                continue;
            }

            await TryResumeWaitAsync(wait.RunId, wait.Id, liveCard.Id, resumePayloadJson, liveCard.Status.ToString(), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task NotifyCardArchivedAsync(BoardCardDto card, CancellationToken cancellationToken)
    {
        var token = card.Id.ToString();
        var pendingWaits = await (
                from w in _db.WorkflowRunWait.AsNoTracking()
                join r in _db.WorkflowRun.AsNoTracking() on w.RunId equals r.Id
                where w.WaitKind == WorkflowWaitKinds.BoardCard
                    && w.Token == token
                    && w.Status == WorkflowWaitStatuses.Pending
                    && r.TeamId == card.TeamId
                    && !TerminalRunStatuses.Contains(r.Status)
                select new { w.Id, w.RunId, w.PayloadJson, w.WakeAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (pendingWaits.Count == 0) return;

        var liveEntity = await _db.BoardCard.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == card.Id && c.TeamId == card.TeamId && c.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false);
        if (liveEntity == null) return;

        var liveCard = (await BoardCardHydrator.HydrateAsync(_db, card.TeamId, [liveEntity], cancellationToken).ConfigureAwait(false))[0];
        var eventsByCard = await BoardCardWaitEvaluator.LoadTransitionEventsByCardAsync(_db, [card.Id], cancellationToken).ConfigureAwait(false);
        var cardEvents = eventsByCard.TryGetValue(card.Id, out var foundEvents) ? foundEvents : null;
        var now = DateTimeOffset.UtcNow;

        string? satisfiedPayloadJson = null;

        foreach (var wait in pendingWaits)
        {
            if (!TryParseWaitCondition(wait.PayloadJson, out var waitFor, out var invalidRaw))
            {
                var errPayload = BoardCardWaitPayload.SerializeTerminalFailure(
                    liveCard,
                    "invalid_wait_condition",
                    $"Invalid waitFor condition '{invalidRaw}'. Expected Delivered, PendingReview, or Done.");
                await TryResumeWaitAsync(wait.RunId, wait.Id, liveCard.Id, errPayload, "invalid_wait_condition", cancellationToken).ConfigureAwait(false);
                continue;
            }

            var parkedAtSeq = BoardCardWaitPayload.ReadParkedAtEventSequence(wait.PayloadJson);
            var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(
                liveCard.Status, liveCard.DeliveredAt, liveCard.CompletedAt, liveCard.LastModifiedDate, cardEvents, waitFor, wait.WakeAt, parkedAtSeq);
            if (BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAt, wait.WakeAt))
            {
                satisfiedPayloadJson ??= BoardCardWaitPayload.Serialize(liveCard, timedOut: false);
                await TryResumeWaitAsync(wait.RunId, wait.Id, liveCard.Id, satisfiedPayloadJson, liveCard.Status.ToString(), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (wait.WakeAt.HasValue && wait.WakeAt.Value <= now && (!liveCard.ArchivedAt.HasValue || wait.WakeAt.Value < liveCard.ArchivedAt.Value))
            {
                var timeoutPayload = BoardCardWaitPayload.Serialize(
                    liveCard,
                    timedOut: true,
                    deadlineAt: wait.WakeAt,
                    cardId: liveCard.Id,
                    waitFor: waitFor,
                    parkedAtEventSequence: parkedAtSeq);
                await TryResumeByDeadlineAsync(wait.RunId, wait.Id, liveCard.Id, timeoutPayload, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!liveCard.ArchivedAt.HasValue)
                continue;

            var archivedPayload = BoardCardWaitPayload.SerializeTerminalFailure(
                liveCard,
                "archived",
                $"Board card '{liveCard.Id}' was archived before reaching '{waitFor}'.");
            await TryResumeWaitAsync(wait.RunId, wait.Id, liveCard.Id, archivedPayload, "archived", cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task NotifyBoardsDeletedAsync(Guid teamId, IReadOnlyList<Guid> boardIds, string reason, CancellationToken cancellationToken)
    {
        if (boardIds.Count == 0) return;

        // Query pending BoardCard waits for this team's suspended runs first (bounded by active waits,
        // NOT by total cards on the deleted boards), then load only the cards referenced by those waits.
        var teamWaits = await (
                from w in _db.WorkflowRunWait.AsNoTracking()
                join r in _db.WorkflowRun.AsNoTracking() on w.RunId equals r.Id
                where w.WaitKind == WorkflowWaitKinds.BoardCard
                    && w.Status == WorkflowWaitStatuses.Pending
                    && r.TeamId == teamId
                    && !TerminalRunStatuses.Contains(r.Status)
                select new { w.Id, w.RunId, w.Token, w.PayloadJson, w.WakeAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (teamWaits.Count == 0) return;

        var waitCardIds = teamWaits
            .Select(w => Guid.TryParse(w.Token, out var id) ? id : (Guid?)null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        if (waitCardIds.Count == 0) return;

        var affectedEntities = await _db.BoardCard.AsNoTracking()
            .Where(c => c.TeamId == teamId && boardIds.Contains(c.BoardId) && waitCardIds.Contains(c.Id) && c.DeletedDate == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (affectedEntities.Count == 0) return;

        var cardsById = affectedEntities.ToDictionary(c => c.Id);
        var hydratedById = (await BoardCardHydrator.HydrateAsync(_db, teamId, affectedEntities, cancellationToken).ConfigureAwait(false))
            .ToDictionary(c => c.Id);
        var eventsByCard = await BoardCardWaitEvaluator.LoadTransitionEventsByCardAsync(_db, cardsById.Keys, cancellationToken).ConfigureAwait(false);
        var boardDeletionTimes = teamWaits.Any(w => w.WakeAt.HasValue)
            ? await (
                    from b in _db.Board.AsNoTracking()
                    join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                    where boardIds.Contains(b.Id)
                    select new { b.Id, b.DeletedDate, GroupDeletedDate = g.DeletedDate })
                .ToDictionaryAsync(x => x.Id, cancellationToken).ConfigureAwait(false)
            : null;
        var now = DateTimeOffset.UtcNow;

        var terminalCode = string.Equals(reason, "group_deleted", StringComparison.OrdinalIgnoreCase)
            ? "group_deleted"
            : "board_deleted";
        var reasonLabel = terminalCode == "group_deleted" ? "board group was deleted" : "board was deleted";

        foreach (var wait in teamWaits)
        {
            if (!Guid.TryParse(wait.Token, out var cardId) || !cardsById.TryGetValue(cardId, out var entity))
                continue;
            hydratedById.TryGetValue(entity.Id, out var cardDto);

            if (!TryParseWaitCondition(wait.PayloadJson, out var waitFor, out var invalidRaw))
            {
                var errPayload = BoardCardWaitPayload.SerializeTerminalFailure(
                    cardDto,
                    "invalid_wait_condition",
                    $"Invalid waitFor condition '{invalidRaw}'. Expected Delivered, PendingReview, or Done.");
                await TryResumeWaitAsync(wait.RunId, wait.Id, entity.Id, errPayload, "invalid_wait_condition", cancellationToken).ConfigureAwait(false);
                continue;
            }

            var cardEvents = eventsByCard.TryGetValue(entity.Id, out var evs) ? evs : null;
            var parkedAtSeq = BoardCardWaitPayload.ReadParkedAtEventSequence(wait.PayloadJson);
            var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(
                entity.Status, entity.DeliveredAt, entity.CompletedAt, entity.LastModifiedDate, cardEvents, waitFor, wait.WakeAt, parkedAtSeq);
            if (cardDto != null && BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAt, wait.WakeAt))
            {
                var satisfiedPayload = BoardCardWaitPayload.Serialize(cardDto, timedOut: false);
                await TryResumeWaitAsync(wait.RunId, wait.Id, entity.Id, satisfiedPayload, entity.Status.ToString(), cancellationToken).ConfigureAwait(false);
                continue;
            }

            DateTimeOffset? unavailableAt = entity.ArchivedAt;
            if (boardDeletionTimes != null && boardDeletionTimes.TryGetValue(entity.BoardId, out var del))
            {
                if (del.DeletedDate.HasValue && (!unavailableAt.HasValue || del.DeletedDate.Value < unavailableAt.Value))
                    unavailableAt = del.DeletedDate.Value;
                if (del.GroupDeletedDate.HasValue && (!unavailableAt.HasValue || del.GroupDeletedDate.Value < unavailableAt.Value))
                    unavailableAt = del.GroupDeletedDate.Value;
            }

            if (wait.WakeAt.HasValue && wait.WakeAt.Value <= now
                && unavailableAt.HasValue && wait.WakeAt.Value < unavailableAt.Value)
            {
                var timeoutPayload = BoardCardWaitPayload.Serialize(
                    cardDto,
                    timedOut: true,
                    deadlineAt: wait.WakeAt,
                    cardId: entity.Id,
                    waitFor: waitFor,
                    parkedAtEventSequence: parkedAtSeq);
                await TryResumeByDeadlineAsync(wait.RunId, wait.Id, entity.Id, timeoutPayload, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var deletedPayload = BoardCardWaitPayload.SerializeTerminalFailure(
                cardDto,
                terminalCode,
                $"Board card '{entity.Id}' cannot reach '{waitFor}' because its {reasonLabel}.");
            await TryResumeWaitAsync(wait.RunId, wait.Id, entity.Id, deletedPayload, terminalCode, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TryResumeWaitAsync(Guid runId, Guid waitId, Guid cardId, string payloadJson, string outcome, CancellationToken cancellationToken)
    {
        try
        {
            var resumed = await _resumeService.Value.ResumeWaitAsync(runId, waitId, payloadJson, cancellationToken).ConfigureAwait(false);
            if (resumed)
            {
                _logger.LogInformation("BoardCardWaitNotifier: woke workflow run {RunId} wait {WaitId} on card {CardId} ({Outcome})",
                    runId, waitId, cardId, outcome);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "BoardCardWaitNotifier: failed to wake workflow run {RunId} wait {WaitId} on card {CardId} ({Outcome}); reconciler will retry",
                runId, waitId, cardId, outcome);
        }
    }

    private async Task TryResumeByDeadlineAsync(Guid runId, Guid waitId, Guid cardId, string payloadJson, CancellationToken cancellationToken)
    {
        try
        {
            var resumed = await _resumeService.Value.ResumeByDeadlineAsync(waitId, payloadJson, cancellationToken).ConfigureAwait(false);
            if (resumed)
            {
                _logger.LogInformation("BoardCardWaitNotifier: resolved expired workflow run {RunId} wait {WaitId} on card {CardId} as timed out",
                    runId, waitId, cardId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "BoardCardWaitNotifier: failed to resolve expired workflow run {RunId} wait {WaitId} on card {CardId}; reconciler will retry",
                runId, waitId, cardId);
        }
    }

    /// <summary>
    /// Parses the wait's <c>waitFor</c> condition from persisted wait payload JSON.
    /// Absent or null <c>waitFor</c> defaults to <see cref="BoardCardWaitCondition.Delivered"/>;
    /// any present value that is not a defined <see cref="BoardCardWaitCondition"/> (such as <c>"999"</c>)
    /// returns <c>false</c> with <paramref name="invalidRaw"/> populated so callers can terminate the wait cleanly.
    /// </summary>
    public static bool TryParseWaitCondition(string? payloadJson, out BoardCardWaitCondition condition, out string? invalidRaw)
    {
        invalidRaw = null;
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            condition = BoardCardWaitCondition.Delivered;
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("waitFor", out var prop)
                || prop.ValueKind == JsonValueKind.Null)
            {
                condition = BoardCardWaitCondition.Delivered;
                return true;
            }

            if (prop.ValueKind == JsonValueKind.String)
            {
                var raw = prop.GetString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    condition = BoardCardWaitCondition.Delivered;
                    return true;
                }
                if (BoardCardStateMachine.TryParseWaitCondition(raw, out condition))
                    return true;

                invalidRaw = raw;
                condition = default;
                return false;
            }

            invalidRaw = prop.GetRawText();
            condition = default;
            return false;
        }
        catch (JsonException)
        {
            invalidRaw = "<invalid json>";
            condition = default;
            return false;
        }
    }

    public static BoardCardWaitCondition ParseWaitCondition(string? payloadJson) =>
        TryParseWaitCondition(payloadJson, out var parsed, out _) ? parsed : BoardCardWaitCondition.Delivered;
}
