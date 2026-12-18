using CodeSpace.Core.Services.Boards;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CodeSpace.Core.Services.Workflows.Reconciliation;

public sealed partial class StuckRunReconcilerService
{
    /// <summary>
    /// Threshold for "BoardCard deadline lost" — a bounded <see cref="WorkflowWaitKinds.BoardCard"/> wait
    /// (created with <c>timeoutMinutes</c>) still Pending past its <c>wake_at</c> deadline by this grace
    /// on a Suspended run. Mirrors <see cref="TimerWakeLostAfter"/> and <see cref="SupervisorInfraParkWakeLostAfter"/>
    /// so a healthy just-due Hangfire deadline job is never raced, while a lost/purged/failed deadline job
    /// still resolves with <c>timedOut=true</c>.
    /// </summary>
    public static readonly TimeSpan BoardCardDeadlineLostAfter = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Backstop for <c>board.wait_card</c>:
    /// <list type="number">
    ///   <item>Satisfied waits whose post-commit notification was lost (or card settled in the park window):
    ///         hydrate the full <see cref="BoardCardDto"/> and wake with <c>timedOut=false</c>.</item>
    ///   <item>Unresolvable waits whose target card was archived, whose board/group was deleted, whose card is
    ///         missing/cross-team, or whose persisted <c>waitFor</c> condition is invalid/undefined:
    ///         wake via <c>ResumeWaitAsync</c> with a diagnostic terminal failure payload so the run never
    ///         stays Suspended forever (and error branches can run).</item>
    ///   <item>Expired bounded waits whose scheduled Hangfire deadline job was lost/failed:
    ///         select independently by <c>wake_at &lt; threshold</c> (so non-expired waits never starve expired
    ///         ones), hydrate the full <see cref="BoardCardDto"/>, and wake via <c>ResumeByDeadlineAsync</c>
    ///         with <c>timedOut=true</c>.</item>
    /// </list>
    /// </summary>
    internal async Task<int> RecoverStrandedBoardCardWaitsAsync(CancellationToken cancellationToken)
    {
        var recovered = 0;
        var resolvedWaitIds = new HashSet<Guid>();

        // 1. Satisfied waits (card already reached a valid waitFor on or before any deadline) — evaluated first so a pre-deadline completion always wins.
        try
        {
            var satisfiedWaits = await SelectSatisfiedBoardCardWaitsAsync(cancellationToken).ConfigureAwait(false);
            if (satisfiedWaits.Count > 0)
            {
                var cardDtos = await LoadHydratedCardsByTokenAsync(satisfiedWaits, cancellationToken).ConfigureAwait(false);
                var eventsByCard = await BoardCardWaitEvaluator.LoadTransitionEventsByCardAsync(_db, cardDtos.Keys, cancellationToken).ConfigureAwait(false);

                foreach (var wait in satisfiedWaits)
                {
                    if (!Guid.TryParse(wait.Token, out var cardId)
                        || !cardDtos.TryGetValue(cardId, out var cardDto)
                        || cardDto.TeamId != wait.TeamId)
                        continue;

                    if (!BoardCardWaitNotifier.TryParseWaitCondition(wait.PayloadJson, out var condition, out _))
                        continue;

                    var cardEvents = eventsByCard.TryGetValue(cardId, out var evs) ? evs : null;
                    var parkedAtSeq = BoardCardWaitPayload.ReadParkedAtEventSequence(wait.PayloadJson);
                    var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(
                        cardDto.Status, cardDto.DeliveredAt, cardDto.CompletedAt, cardDto.LastModifiedDate, cardEvents, condition, wait.WakeAt, parkedAtSeq);
                    if (!BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAt, wait.WakeAt))
                    {
                        // Safety belt: if a post-deadline wait slipped past the SQL pre-filter and is past grace,
                        // resolve it as timed out immediately so it can never starve subsequent Sweep 1 batches.
                        if (wait.WakeAt.HasValue && wait.WakeAt.Value <= DateTimeOffset.UtcNow - BoardCardDeadlineLostAfter)
                        {
                            try
                            {
                                var timeoutPayload = BoardCardWaitPayload.Serialize(
                                    cardDto,
                                    timedOut: true,
                                    deadlineAt: wait.WakeAt,
                                    cardId: cardId,
                                    waitFor: condition,
                                    parkedAtEventSequence: parkedAtSeq);
                                if (await _resumeService.ResumeByDeadlineAsync(wait.Id, timeoutPayload, cancellationToken).ConfigureAwait(false))
                                {
                                    resolvedWaitIds.Add(wait.Id);
                                    recovered++;
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                _logger.LogWarning(ex, "StuckRunReconciler: post-deadline BoardCard wait {WaitId} fallback resolution failed; will retry next tick", wait.Id);
                            }
                        }
                        continue;
                    }

                    try
                    {
                        var payload = BoardCardWaitPayload.Serialize(cardDto, timedOut: false);
                        if (await _resumeService.ResumeWaitAsync(wait.RunId, wait.Id, payload, cancellationToken).ConfigureAwait(false))
                        {
                            resolvedWaitIds.Add(wait.Id);
                            recovered++;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "StuckRunReconciler: stranded BoardCard wait {WaitId} recovery failed; will retry next tick", wait.Id);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sweep isolation: a board-specific query failure must never abort the remaining sweeps (including CancelUnwaitedChildRunsAsync).
            _logger.LogWarning(ex, "StuckRunReconciler: satisfied BoardCard wait sweep failed; will retry next tick");
        }

        // 2. Unresolvable waits (archived card, deleted board/group, missing card, or invalid persisted waitFor).
        try
        {
            var unresolvableWaits = await SelectUnresolvableBoardCardWaitsAsync(cancellationToken).ConfigureAwait(false);
            if (unresolvableWaits.Count > 0)
            {
                var remainingUnresolvable = unresolvableWaits.Where(w => !resolvedWaitIds.Contains(w.Id)).ToList();
                if (remainingUnresolvable.Count > 0)
                {
                    var cardDtos = await LoadHydratedCardsByTokenAsync(remainingUnresolvable, cancellationToken).ConfigureAwait(false);
                    var cardLiveness = await LoadCardLivenessAsync(remainingUnresolvable, cancellationToken).ConfigureAwait(false);
                    var eventsByCard = await BoardCardWaitEvaluator.LoadTransitionEventsByCardAsync(_db, cardDtos.Keys, cancellationToken).ConfigureAwait(false);
                    var now = DateTimeOffset.UtcNow;

                    foreach (var wait in remainingUnresolvable)
                    {
                        try
                        {
                            BoardCardDto? cardDto = Guid.TryParse(wait.Token, out var cardId)
                                && cardDtos.TryGetValue(cardId, out var found)
                                && found.TeamId == wait.TeamId
                                    ? found
                                    : null;

                            if (!BoardCardWaitNotifier.TryParseWaitCondition(wait.PayloadJson, out var condition, out var invalidRaw))
                            {
                                var invalidPayload = BoardCardWaitPayload.SerializeTerminalFailure(
                                    cardDto,
                                    "invalid_wait_condition",
                                    $"Invalid waitFor condition '{invalidRaw}'. Expected Delivered, PendingReview, or Done.");
                                if (await _resumeService.ResumeWaitAsync(wait.RunId, wait.Id, invalidPayload, cancellationToken).ConfigureAwait(false))
                                {
                                    resolvedWaitIds.Add(wait.Id);
                                    recovered++;
                                }
                                continue;
                            }

                            var parkedAtSeq = BoardCardWaitPayload.ReadParkedAtEventSequence(wait.PayloadJson);

                            // Safety belt: if the card actually satisfied the condition on or before the deadline, wake as success instead of failing.
                            if (cardDto != null)
                            {
                                var cardEvents = eventsByCard.TryGetValue(cardId, out var evs) ? evs : null;
                                var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(
                                    cardDto.Status, cardDto.DeliveredAt, cardDto.CompletedAt, cardDto.LastModifiedDate, cardEvents, condition, wait.WakeAt, parkedAtSeq);
                                if (BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAt, wait.WakeAt))
                                {
                                    var satisfiedPayload = BoardCardWaitPayload.Serialize(cardDto, timedOut: false);
                                    if (await _resumeService.ResumeWaitAsync(wait.RunId, wait.Id, satisfiedPayload, cancellationToken).ConfigureAwait(false))
                                    {
                                        resolvedWaitIds.Add(wait.Id);
                                        recovered++;
                                    }
                                    continue;
                                }
                            }

                            // If the wait's deadline genuinely elapsed BEFORE an existing card was archived or its
                            // board/group was deleted, resolve as timed out. Missing/soft-deleted cards (cardDto == null)
                            // must always fail with card_not_found instead of reporting a silent timeout.
                            if (cardDto != null
                                && wait.WakeAt.HasValue && wait.WakeAt.Value <= now
                                && cardLiveness.TryGetValue(cardId, out var livenessInfo)
                                && livenessInfo.UnavailableAt.HasValue
                                && wait.WakeAt.Value < livenessInfo.UnavailableAt.Value)
                            {
                                var timeoutPayload = BoardCardWaitPayload.Serialize(
                                    cardDto,
                                    timedOut: true,
                                    deadlineAt: wait.WakeAt,
                                    cardId: cardId,
                                    waitFor: condition,
                                    parkedAtEventSequence: parkedAtSeq);
                                if (await _resumeService.ResumeByDeadlineAsync(wait.Id, timeoutPayload, cancellationToken).ConfigureAwait(false))
                                {
                                    resolvedWaitIds.Add(wait.Id);
                                    recovered++;
                                }
                                continue;
                            }

                            var (reasonCode, message) = DescribeUnresolvableWait(wait.Token, cardDto, cardId, cardLiveness, condition);
                            var failurePayload = BoardCardWaitPayload.SerializeTerminalFailure(cardDto, reasonCode, message);
                            if (await _resumeService.ResumeWaitAsync(wait.RunId, wait.Id, failurePayload, cancellationToken).ConfigureAwait(false))
                            {
                                resolvedWaitIds.Add(wait.Id);
                                recovered++;
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogWarning(ex, "StuckRunReconciler: unresolvable BoardCard wait {WaitId} recovery failed; will retry next tick", wait.Id);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "StuckRunReconciler: unresolvable BoardCard wait sweep failed; will retry next tick");
        }

        // 3. Expired bounded waits (WakeAt past grace, card not satisfied before deadline, Hangfire deadline job lost/failed).
        try
        {
            var expiredWaits = await SelectExpiredBoardCardWaitsAsync(cancellationToken).ConfigureAwait(false);
            if (expiredWaits.Count > 0)
            {
                var remainingExpired = expiredWaits.Where(w => !resolvedWaitIds.Contains(w.Id)).ToList();
                if (remainingExpired.Count > 0)
                {
                    var cardDtos = await LoadHydratedCardsByTokenAsync(remainingExpired, cancellationToken).ConfigureAwait(false);
                    var cardLiveness = await LoadCardLivenessAsync(remainingExpired, cancellationToken).ConfigureAwait(false);
                    var eventsByCard = await BoardCardWaitEvaluator.LoadTransitionEventsByCardAsync(_db, cardDtos.Keys, cancellationToken).ConfigureAwait(false);

                    foreach (var wait in remainingExpired)
                    {
                        try
                        {
                            BoardCardDto? cardDto = Guid.TryParse(wait.Token, out var cardId)
                                && cardDtos.TryGetValue(cardId, out var found)
                                && found.TeamId == wait.TeamId
                                    ? found
                                    : null;

                            if (!BoardCardWaitNotifier.TryParseWaitCondition(wait.PayloadJson, out var condition, out var invalidRaw))
                            {
                                var invalidPayload = BoardCardWaitPayload.SerializeTerminalFailure(
                                    cardDto,
                                    "invalid_wait_condition",
                                    $"Invalid waitFor condition '{invalidRaw}'. Expected Delivered, PendingReview, or Done.");
                                if (await _resumeService.ResumeWaitAsync(wait.RunId, wait.Id, invalidPayload, cancellationToken).ConfigureAwait(false))
                                    recovered++;
                                continue;
                            }

                            var parkedAtSeq = BoardCardWaitPayload.ReadParkedAtEventSequence(wait.PayloadJson);

                            // Only wake as satisfied if the card actually reached the condition on or before WakeAt.
                            if (cardDto != null)
                            {
                                var cardEvents = eventsByCard.TryGetValue(cardId, out var evs) ? evs : null;
                                var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(
                                    cardDto.Status, cardDto.DeliveredAt, cardDto.CompletedAt, cardDto.LastModifiedDate, cardEvents, condition, wait.WakeAt, parkedAtSeq);
                                if (BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAt, wait.WakeAt))
                                {
                                    var satisfiedPayload = BoardCardWaitPayload.Serialize(cardDto, timedOut: false);
                                    if (await _resumeService.ResumeWaitAsync(wait.RunId, wait.Id, satisfiedPayload, cancellationToken).ConfigureAwait(false))
                                        recovered++;
                                    continue;
                                }
                            }

                            // Even if Sweep 2 was saturated or threw transiently, missing cards and cards that became
                            // unavailable (archived / board deleted / group deleted) on or before WakeAt must fail
                            // terminally instead of silently resolving as timedOut=true.
                            var becameUnavailableBeforeOrAtDeadline = cardDto == null
                                || (wait.WakeAt.HasValue
                                    && cardLiveness.TryGetValue(cardId, out var livenessInfo)
                                    && livenessInfo.UnavailableAt.HasValue
                                    && livenessInfo.UnavailableAt.Value <= wait.WakeAt.Value);
                            if (becameUnavailableBeforeOrAtDeadline)
                            {
                                var (reasonCode, message) = DescribeUnresolvableWait(wait.Token, cardDto, cardId, cardLiveness, condition);
                                var failurePayload = BoardCardWaitPayload.SerializeTerminalFailure(cardDto, reasonCode, message);
                                if (await _resumeService.ResumeWaitAsync(wait.RunId, wait.Id, failurePayload, cancellationToken).ConfigureAwait(false))
                                    recovered++;
                                continue;
                            }

                            var timeoutPayload = BoardCardWaitPayload.Serialize(
                                cardDto,
                                timedOut: true,
                                deadlineAt: wait.WakeAt,
                                cardId: cardId,
                                waitFor: condition,
                                parkedAtEventSequence: parkedAtSeq);
                            if (await _resumeService.ResumeByDeadlineAsync(wait.Id, timeoutPayload, cancellationToken).ConfigureAwait(false))
                                recovered++;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogWarning(ex, "StuckRunReconciler: expired BoardCard wait {WaitId} recovery failed; will retry next tick", wait.Id);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "StuckRunReconciler: expired BoardCard wait sweep failed; will retry next tick");
        }

        return recovered;
    }

    private sealed record CardLivenessInfo(bool BoardDeleted, bool GroupDeleted, bool Archived, DateTimeOffset? UnavailableAt);

    private static (string ReasonCode, string ErrorMessage) DescribeUnresolvableWait(
        string token,
        BoardCardDto? cardDto,
        Guid cardId,
        IReadOnlyDictionary<Guid, CardLivenessInfo> liveness,
        BoardCardWaitCondition condition)
    {
        if (cardDto == null)
            return ("card_not_found", $"Board card '{token}' no longer exists and cannot reach '{condition}'.");

        if (liveness.TryGetValue(cardId, out var info))
        {
            if (info.GroupDeleted)
                return ("group_deleted", $"Board card '{cardId}' cannot reach '{condition}' because its board group was deleted.");
            if (info.BoardDeleted)
                return ("board_deleted", $"Board card '{cardId}' cannot reach '{condition}' because its board was deleted.");
        }

        return ("archived", $"Board card '{cardId}' was archived before reaching '{condition}'.");
    }

    private async Task<Dictionary<Guid, CardLivenessInfo>> LoadCardLivenessAsync(
        IReadOnlyList<StrandedBoardCardWaitRow> waits,
        CancellationToken cancellationToken)
    {
        var cardIds = waits
            .Select(w => Guid.TryParse(w.Token, out var id) ? id : (Guid?)null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        if (cardIds.Count == 0) return new Dictionary<Guid, CardLivenessInfo>();

        var cards = await _db.BoardCard.AsNoTracking()
            .Where(c => cardIds.Contains(c.Id) && c.DeletedDate == null)
            .Select(c => new { c.Id, c.BoardId, c.ArchivedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (cards.Count == 0) return new Dictionary<Guid, CardLivenessInfo>();

        var boardIds = cards.Select(c => c.BoardId).Distinct().ToList();
        var boards = await _db.Board.AsNoTracking()
            .Where(b => boardIds.Contains(b.Id))
            .Select(b => new { b.Id, b.GroupId, b.DeletedDate })
            .ToDictionaryAsync(b => b.Id, cancellationToken)
            .ConfigureAwait(false);

        var groupIds = boards.Values.Select(b => b.GroupId).Distinct().ToList();
        var groups = await _db.BoardGroup.AsNoTracking()
            .Where(g => groupIds.Contains(g.Id))
            .Select(g => new { g.Id, g.DeletedDate })
            .ToDictionaryAsync(g => g.Id, cancellationToken)
            .ConfigureAwait(false);

        var result = new Dictionary<Guid, CardLivenessInfo>(cards.Count);
        foreach (var c in cards)
        {
            var boardFound = boards.TryGetValue(c.BoardId, out var b);
            DateTimeOffset? groupDeletedDate = null;
            var groupFound = false;
            if (boardFound && groups.TryGetValue(b!.GroupId, out var g))
            {
                groupFound = true;
                groupDeletedDate = g.DeletedDate;
            }

            var boardDeleted = !boardFound || b!.DeletedDate.HasValue;
            var groupDeleted = !groupFound || groupDeletedDate.HasValue;

            DateTimeOffset? unavailableAt = c.ArchivedAt;
            if (boardFound && b!.DeletedDate.HasValue && (!unavailableAt.HasValue || b.DeletedDate.Value < unavailableAt.Value))
                unavailableAt = b.DeletedDate.Value;
            if (groupDeletedDate.HasValue && (!unavailableAt.HasValue || groupDeletedDate.Value < unavailableAt.Value))
                unavailableAt = groupDeletedDate.Value;

            result[c.Id] = new CardLivenessInfo(boardDeleted, groupDeleted, c.ArchivedAt.HasValue, unavailableAt);
        }
        return result;
    }

    private async Task<Dictionary<Guid, BoardCardDto>> LoadHydratedCardsByTokenAsync(
        IReadOnlyList<StrandedBoardCardWaitRow> waits,
        CancellationToken cancellationToken)
    {
        var cardIds = waits
            .Select(w => Guid.TryParse(w.Token, out var id) ? id : (Guid?)null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        if (cardIds.Count == 0) return new Dictionary<Guid, BoardCardDto>();

        var entities = await _db.BoardCard.AsNoTracking()
            .Where(c => cardIds.Contains(c.Id) && c.DeletedDate == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var result = new Dictionary<Guid, BoardCardDto>(entities.Count);
        foreach (var group in entities.GroupBy(c => c.TeamId))
        {
            var hydrated = await BoardCardHydrator.HydrateAsync(_db, group.Key, group.ToList(), cancellationToken).ConfigureAwait(false);
            foreach (var dto in hydrated) result[dto.Id] = dto;
        }

        return result;
    }

    private sealed record StrandedBoardCardWaitRow(Guid Id, Guid RunId, Guid TeamId, string Token, string? PayloadJson, DateTimeOffset? WakeAt);

    private static readonly string[] TerminalRunStatusNames =
        Enum.GetValues<WorkflowRunStatus>().Where(WorkflowRunState.IsTerminal).Select(s => s.ToString()).ToArray();

    private const string ValidWaitForSqlPredicate = """
        (
            w.payload_jsonb IS NULL
         OR w.payload_jsonb->'waitFor' IS NULL
         OR jsonb_typeof(w.payload_jsonb->'waitFor') = 'null'
         OR (jsonb_typeof(w.payload_jsonb->'waitFor') = 'string'
             AND (btrim(w.payload_jsonb->>'waitFor') = ''
                  OR lower(btrim(w.payload_jsonb->>'waitFor')) IN ('delivered', 'pendingreview', 'done')))
        )
        """;

    private const string NormalizedWaitForSql =
        "lower(btrim(COALESCE(NULLIF(btrim(w.payload_jsonb->>'waitFor'), ''), 'Delivered')))";

    private const string ParkedAtSequenceSql = """
        (CASE
            WHEN w.payload_jsonb IS NOT NULL
             AND jsonb_typeof(w.payload_jsonb->'parkedAtEventSequence') = 'number'
             AND (w.payload_jsonb->>'parkedAtEventSequence') ~ '^[0-9]+$'
            THEN (w.payload_jsonb->>'parkedAtEventSequence')::bigint
            ELSE 0
        END)
        """;

    private const string UnreworkedDoneEventAnyTimeSql = """
        (
            e.event_type = 'Completed'
         OR (e.event_type = 'StatusChanged' AND lower(COALESCE(e.payload_jsonb->>'to', '')) = 'done')
         OR (e.event_type = 'Delivered' AND lower(COALESCE(e.payload_jsonb->>'resultingStatus', '')) = 'done')
        )
        AND NOT EXISTS (
            SELECT 1
            FROM board_card_event rwk
            WHERE rwk.card_id = c.id
              AND rwk.team_id = c.team_id
              AND rwk.event_type = 'StatusChanged'
              AND lower(COALESCE(rwk.payload_jsonb->>'to', '')) = 'pendingdispatch'
              AND (rwk.sequence > e.sequence OR (rwk.sequence = e.sequence AND rwk.created_date > e.created_date))
        )
        """;

    private const string UnreworkedPendingReviewOrDoneEventAnyTimeSql = """
        (
            e.event_type IN ('Delivered', 'Completed')
         OR (e.event_type = 'StatusChanged'
             AND lower(COALESCE(e.payload_jsonb->>'to', '')) IN ('pendingreview', 'done'))
        )
        AND NOT EXISTS (
            SELECT 1
            FROM board_card_event rwk
            WHERE rwk.card_id = c.id
              AND rwk.team_id = c.team_id
              AND rwk.event_type = 'StatusChanged'
              AND lower(COALESCE(rwk.payload_jsonb->>'to', '')) = 'pendingdispatch'
              AND (rwk.sequence > e.sequence OR (rwk.sequence = e.sequence AND rwk.created_date > e.created_date))
        )
        """;

    private static readonly string UnreworkedDoneEventInWindowSql = $"""
        (
            e.event_type = 'Completed'
         OR (e.event_type = 'StatusChanged' AND lower(COALESCE(e.payload_jsonb->>'to', '')) = 'done')
         OR (e.event_type = 'Delivered' AND lower(COALESCE(e.payload_jsonb->>'resultingStatus', '')) = 'done')
        )
        AND e.sequence > {ParkedAtSequenceSql}
        AND NOT EXISTS (
            SELECT 1
            FROM board_card_event rwk
            WHERE rwk.card_id = c.id
              AND rwk.team_id = c.team_id
              AND rwk.event_type = 'StatusChanged'
              AND lower(COALESCE(rwk.payload_jsonb->>'to', '')) = 'pendingdispatch'
              AND (w.wake_at IS NULL OR rwk.created_date <= w.wake_at)
              AND (rwk.sequence > e.sequence OR (rwk.sequence = e.sequence AND rwk.created_date > e.created_date))
        )
        """;

    private static readonly string UnreworkedPendingReviewOrDoneEventInWindowSql = $"""
        (
            e.event_type IN ('Delivered', 'Completed')
         OR (e.event_type = 'StatusChanged'
             AND lower(COALESCE(e.payload_jsonb->>'to', '')) IN ('pendingreview', 'done'))
        )
        AND e.sequence > {ParkedAtSequenceSql}
        AND NOT EXISTS (
            SELECT 1
            FROM board_card_event rwk
            WHERE rwk.card_id = c.id
              AND rwk.team_id = c.team_id
              AND rwk.event_type = 'StatusChanged'
              AND lower(COALESCE(rwk.payload_jsonb->>'to', '')) = 'pendingdispatch'
              AND (w.wake_at IS NULL OR rwk.created_date <= w.wake_at)
              AND (rwk.sequence > e.sequence OR (rwk.sequence = e.sequence AND rwk.created_date > e.created_date))
        )
        """;

    /// <summary>
    /// Shared PostgreSQL predicate mirroring <see cref="BoardCardWaitEvaluator.ResolveSatisfiedAt"/> and
    /// <see cref="BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline"/> so Sweep 1 (positive) and Sweep 2
    /// (negated) stay in strict parity with each other and with the C# evaluator — including reconstructing
    /// bounded waits strictly within <c>&lt;= w.wake_at</c> so post-deadline rework never erases pre-deadline satisfaction.
    /// </summary>
    private static readonly string SatisfiedBeforeDeadlineSqlPredicate = $"""
        (
            (
                w.wake_at IS NULL
                AND (
                      c.status = 'Done'
                   OR (c.status = 'PendingReview' AND {NormalizedWaitForSql} IN ('delivered', 'pendingreview'))
                   OR (c.delivered_at IS NOT NULL AND {NormalizedWaitForSql} = 'delivered')
                )
                AND (
                      ({NormalizedWaitForSql} = 'done'
                       AND (
                             NOT EXISTS (
                                   SELECT 1
                                   FROM board_card_event e
                                   WHERE e.card_id = c.id
                                     AND e.team_id = c.team_id
                                     AND {UnreworkedDoneEventAnyTimeSql}
                             )
                          OR EXISTS (
                                   SELECT 1
                                   FROM board_card_event e
                                   WHERE e.card_id = c.id
                                     AND e.team_id = c.team_id
                                     AND {UnreworkedDoneEventInWindowSql}
                             )
                       ))
                   OR ({NormalizedWaitForSql} IN ('delivered', 'pendingreview')
                       AND (
                             NOT EXISTS (
                                   SELECT 1
                                   FROM board_card_event e
                                   WHERE e.card_id = c.id
                                     AND e.team_id = c.team_id
                                     AND {UnreworkedPendingReviewOrDoneEventAnyTimeSql}
                             )
                          OR EXISTS (
                                   SELECT 1
                                   FROM board_card_event e
                                   WHERE e.card_id = c.id
                                     AND e.team_id = c.team_id
                                     AND {UnreworkedPendingReviewOrDoneEventInWindowSql}
                             )
                       ))
                )
            )
         OR (
                w.wake_at IS NOT NULL
                AND (
                      ({NormalizedWaitForSql} = 'done'
                       AND (
                             EXISTS (
                                   SELECT 1
                                   FROM board_card_event e
                                   WHERE e.card_id = c.id
                                     AND e.team_id = c.team_id
                                     AND e.created_date <= w.wake_at
                                     AND {UnreworkedDoneEventInWindowSql}
                             )
                          OR (
                                c.status = 'Done'
                            AND COALESCE(c.completed_at, c.last_modified_date) <= w.wake_at
                            AND NOT EXISTS (
                                      SELECT 1
                                      FROM board_card_event e
                                      WHERE e.card_id = c.id
                                        AND e.team_id = c.team_id
                                        AND {UnreworkedDoneEventAnyTimeSql}
                                )
                             )
                       ))
                   OR ({NormalizedWaitForSql} = 'delivered'
                       AND (
                             EXISTS (
                                   SELECT 1
                                   FROM board_card_event e
                                   WHERE e.card_id = c.id
                                     AND e.team_id = c.team_id
                                     AND e.created_date <= w.wake_at
                                     AND {UnreworkedPendingReviewOrDoneEventInWindowSql}
                             )
                          OR (
                                (c.delivered_at IS NOT NULL OR c.status IN ('PendingReview', 'Done'))
                            AND COALESCE(c.delivered_at, c.completed_at, c.last_modified_date) <= w.wake_at
                            AND NOT EXISTS (
                                      SELECT 1
                                      FROM board_card_event e
                                      WHERE e.card_id = c.id
                                        AND e.team_id = c.team_id
                                        AND {UnreworkedPendingReviewOrDoneEventAnyTimeSql}
                                )
                             )
                       ))
                   OR ({NormalizedWaitForSql} = 'pendingreview'
                       AND (
                             EXISTS (
                                   SELECT 1
                                   FROM board_card_event e
                                   WHERE e.card_id = c.id
                                     AND e.team_id = c.team_id
                                     AND e.created_date <= w.wake_at
                                     AND {UnreworkedPendingReviewOrDoneEventInWindowSql}
                             )
                          OR (
                                c.status IN ('PendingReview', 'Done')
                            AND COALESCE(LEAST(c.delivered_at, c.completed_at), c.delivered_at, c.completed_at, c.last_modified_date) <= w.wake_at
                            AND NOT EXISTS (
                                      SELECT 1
                                      FROM board_card_event e
                                      WHERE e.card_id = c.id
                                        AND e.team_id = c.team_id
                                        AND {UnreworkedPendingReviewOrDoneEventAnyTimeSql}
                                )
                             )
                       ))
                )
            )
        )
        """;

    private static readonly string SelectSatisfiedBoardCardWaitsSql = $"""
        SELECT w.id, w.run_id, r.team_id, w.token, w.payload_jsonb::text AS payload_json, w.wake_at
        FROM workflow_run_wait w
        JOIN workflow_run r ON r.id = w.run_id AND r.status = 'Suspended'
        JOIN board_card c ON c.id::text = w.token AND c.team_id = r.team_id AND c.deleted_date IS NULL
        WHERE w.wait_kind = @waitKind
          AND w.status = @waitStatus
          AND NOT (
                r.source_type = @childSourceType
            AND EXISTS (
                  SELECT 1
                  FROM workflow_run p
                  WHERE p.id = r.parent_run_id
                    AND p.status = ANY(@terminalStatuses)
                )
          )
          AND {ValidWaitForSqlPredicate}
          AND {SatisfiedBeforeDeadlineSqlPredicate}
        ORDER BY w.created_at
        LIMIT @batchSize
        """;

    private static readonly string SelectUnresolvableBoardCardWaitsSql = $"""
        SELECT w.id, w.run_id, r.team_id, w.token, w.payload_jsonb::text AS payload_json, w.wake_at
        FROM workflow_run_wait w
        JOIN workflow_run r ON r.id = w.run_id AND r.status = 'Suspended'
        LEFT JOIN board_card c ON c.id::text = w.token AND c.team_id = r.team_id AND c.deleted_date IS NULL
        LEFT JOIN board b ON b.id = c.board_id AND b.deleted_date IS NULL
        LEFT JOIN board_group g ON g.id = b.group_id AND g.deleted_date IS NULL
        WHERE w.wait_kind = @waitKind
          AND w.status = @waitStatus
          AND NOT (
                r.source_type = @childSourceType
            AND EXISTS (
                  SELECT 1
                  FROM workflow_run p
                  WHERE p.id = r.parent_run_id
                    AND p.status = ANY(@terminalStatuses)
                )
          )
          AND (
                NOT {ValidWaitForSqlPredicate}
             OR c.id IS NULL
             OR (
                    (c.archived_at IS NOT NULL OR b.id IS NULL OR g.id IS NULL)
                AND NOT {SatisfiedBeforeDeadlineSqlPredicate}
                )
          )
        ORDER BY w.created_at
        LIMIT @batchSize
        """;

    private static object[] BuildBoardCardSweepSqlParameters() =>
    [
        new NpgsqlParameter("waitKind", WorkflowWaitKinds.BoardCard),
        new NpgsqlParameter("waitStatus", WorkflowWaitStatuses.Pending),
        new NpgsqlParameter("childSourceType", WorkflowRunSourceTypes.ChildWorkflow),
        new NpgsqlParameter("terminalStatuses", TerminalRunStatusNames),
        new NpgsqlParameter("batchSize", BatchSize),
    ];

    /// <summary>
    /// Selects only the BoardCard waits whose card ALREADY satisfies a valid <c>waitFor</c> on or before any
    /// <c>wake_at</c> deadline, oldest first. Filtering on the card's state and deadline in SQL ensures long-lived
    /// unsatisfied or post-deadline waits never starve actionable ones.
    /// Mirrors <see cref="RunsWithNoFinishedParent"/> so an orphaned child whose parent already terminated is
    /// skipped here and left for <c>CancelUnwaitedChildRunsAsync</c>.
    /// </summary>
    private async Task<IReadOnlyList<StrandedBoardCardWaitRow>> SelectSatisfiedBoardCardWaitsAsync(CancellationToken cancellationToken)
    {
        if (_db.Database.IsNpgsql())
        {
            return await _db.Database.SqlQueryRaw<StrandedBoardCardWaitRow>(
                    SelectSatisfiedBoardCardWaitsSql,
                    BuildBoardCardSweepSqlParameters())
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        // Non-Postgres providers (unit tests): same intent, evaluated via the shared BoardCardWaitEvaluator, oldest first.
        var pending = await (
                from w in _db.WorkflowRunWait.AsNoTracking()
                join r in RunsWithNoFinishedParent.AsNoTracking() on w.RunId equals r.Id
                where w.WaitKind == WorkflowWaitKinds.BoardCard
                    && w.Status == WorkflowWaitStatuses.Pending
                    && r.Status == WorkflowRunStatus.Suspended
                orderby w.CreatedAt
                select new StrandedBoardCardWaitRow(w.Id, w.RunId, r.TeamId, w.Token, w.PayloadJson, w.WakeAt))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var ids = pending.Select(w => Guid.TryParse(w.Token, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToList();
        var cardsById = await _db.BoardCard.AsNoTracking()
            .Where(c => ids.Contains(c.Id) && c.DeletedDate == null)
            .ToDictionaryAsync(c => c.Id, cancellationToken).ConfigureAwait(false);
        var eventsByCard = await BoardCardWaitEvaluator.LoadTransitionEventsByCardAsync(_db, cardsById.Keys, cancellationToken).ConfigureAwait(false);

        return pending
            .Where(w =>
            {
                if (!Guid.TryParse(w.Token, out var id)
                    || !cardsById.TryGetValue(id, out var card)
                    || card.TeamId != w.TeamId
                    || !BoardCardWaitNotifier.TryParseWaitCondition(w.PayloadJson, out var condition, out _))
                    return false;

                var cardEvents = eventsByCard.TryGetValue(id, out var evs) ? evs : null;
                var parkedAtSeq = BoardCardWaitPayload.ReadParkedAtEventSequence(w.PayloadJson);
                var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(
                    card.Status, card.DeliveredAt, card.CompletedAt, card.LastModifiedDate, cardEvents, condition, w.WakeAt, parkedAtSeq);
                return BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAt, w.WakeAt);
            })
            .Take(BatchSize)
            .ToList();
    }

    /// <summary>
    /// Selects BoardCard waits that can NEVER resolve normally:
    /// (a) persisted invalid/undefined <c>waitFor</c> condition,
    /// (b) missing/deleted/cross-team target card, or
    /// (c) archived card or soft-deleted parent board/group where the card has NOT already satisfied <c>waitFor</c>.
    /// </summary>
    private async Task<IReadOnlyList<StrandedBoardCardWaitRow>> SelectUnresolvableBoardCardWaitsAsync(CancellationToken cancellationToken)
    {
        if (_db.Database.IsNpgsql())
        {
            return await _db.Database.SqlQueryRaw<StrandedBoardCardWaitRow>(
                    SelectUnresolvableBoardCardWaitsSql,
                    BuildBoardCardSweepSqlParameters())
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        // Non-Postgres providers (unit tests): mirror the SQL above.
        var pending = await (
                from w in _db.WorkflowRunWait.AsNoTracking()
                join r in RunsWithNoFinishedParent.AsNoTracking() on w.RunId equals r.Id
                where w.WaitKind == WorkflowWaitKinds.BoardCard
                    && w.Status == WorkflowWaitStatuses.Pending
                    && r.Status == WorkflowRunStatus.Suspended
                orderby w.CreatedAt
                select new StrandedBoardCardWaitRow(w.Id, w.RunId, r.TeamId, w.Token, w.PayloadJson, w.WakeAt))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (pending.Count == 0) return Array.Empty<StrandedBoardCardWaitRow>();

        var ids = pending.Select(w => Guid.TryParse(w.Token, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToList();
        var cardsById = await _db.BoardCard.AsNoTracking()
            .Where(c => ids.Contains(c.Id) && c.DeletedDate == null)
            .ToDictionaryAsync(c => c.Id, cancellationToken).ConfigureAwait(false);
        var boardIds = cardsById.Values.Select(c => c.BoardId).Distinct().ToList();
        var liveBoards = await (
                from b in _db.Board.AsNoTracking()
                join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                where boardIds.Contains(b.Id) && b.DeletedDate == null && g.DeletedDate == null
                select b.Id)
            .ToHashSetAsync(cancellationToken).ConfigureAwait(false);
        var eventsByCard = await BoardCardWaitEvaluator.LoadTransitionEventsByCardAsync(_db, cardsById.Keys, cancellationToken).ConfigureAwait(false);

        return pending
            .Where(w =>
            {
                if (!BoardCardWaitNotifier.TryParseWaitCondition(w.PayloadJson, out var condition, out _))
                    return true;
                if (!Guid.TryParse(w.Token, out var id) || !cardsById.TryGetValue(id, out var card) || card.TeamId != w.TeamId)
                    return true;
                var unavailable = card.ArchivedAt.HasValue || !liveBoards.Contains(card.BoardId);
                if (!unavailable) return false;
                var cardEvents = eventsByCard.TryGetValue(id, out var evs) ? evs : null;
                var parkedAtSeq = BoardCardWaitPayload.ReadParkedAtEventSequence(w.PayloadJson);
                var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(
                    card.Status, card.DeliveredAt, card.CompletedAt, card.LastModifiedDate, cardEvents, condition, w.WakeAt, parkedAtSeq);
                return !BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAt, w.WakeAt);
            })
            .Take(BatchSize)
            .ToList();
    }

    /// <summary>
    /// Selects bounded BoardCard waits whose <c>wake_at</c> deadline passed more than
    /// <see cref="BoardCardDeadlineLostAfter"/> ago while still Pending on a Suspended run, oldest deadline first.
    /// Filtering directly on <c>wake_at &lt; threshold</c> guarantees non-expired waits never starve expired ones.
    /// </summary>
    private async Task<IReadOnlyList<StrandedBoardCardWaitRow>> SelectExpiredBoardCardWaitsAsync(CancellationToken cancellationToken)
    {
        var threshold = DateTimeOffset.UtcNow - BoardCardDeadlineLostAfter;

        return await (
                from w in _db.WorkflowRunWait.AsNoTracking()
                join r in RunsWithNoFinishedParent.AsNoTracking() on w.RunId equals r.Id
                where w.WaitKind == WorkflowWaitKinds.BoardCard
                    && w.Status == WorkflowWaitStatuses.Pending
                    && w.WakeAt != null
                    && w.WakeAt < threshold
                    && r.Status == WorkflowRunStatus.Suspended
                orderby w.WakeAt
                select new StrandedBoardCardWaitRow(w.Id, w.RunId, r.TeamId, w.Token, w.PayloadJson, w.WakeAt))
            .Take(BatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
