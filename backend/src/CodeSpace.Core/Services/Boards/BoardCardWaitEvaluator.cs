using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Minimal projection of a <c>BoardCardEvent</c> row needed to determine when a card entered its
/// current wait-satisfying state (after any rework back to <see cref="BoardCardStatus.PendingDispatch"/>).
/// </summary>
public readonly record struct BoardCardWaitTransitionEvent(
    string EventType,
    string? PayloadJson,
    DateTimeOffset CreatedDate,
    long Sequence,
    string? BodyMd = null);

/// <summary>
/// Evaluated wait satisfaction result, including the matched delivery/completion round's snapshot
/// fields so post-deadline rework or a subsequent delivery round never corrupts or overwrites
/// the pre-deadline round's <c>status</c>, <c>prUrl</c>, or <c>deliverySummary</c>.
/// </summary>
public readonly record struct BoardCardWaitMatch(
    DateTimeOffset SatisfiedAt,
    BoardCardStatus MatchedStatus,
    string? MatchedPrUrl,
    string? MatchedDeliverySummary,
    DateTimeOffset? MatchedDeliveredAt,
    DateTimeOffset? MatchedCompletedAt,
    bool UseMatchedRoundProjection,
    string? MatchedAgentName = null,
    bool UseMatchedPrUrl = false,
    bool UseMatchedDeliveryFields = false);

/// <summary>
/// Single source of truth for evaluating whether — and at what timestamp and round state — a board card
/// satisfied a <see cref="BoardCardWaitCondition"/>, shared by <c>BoardWaitCardNode</c>,
/// <see cref="BoardCardWaitNotifier"/>, and <c>StuckRunReconcilerService</c>.
/// </summary>
public static class BoardCardWaitEvaluator
{
    private static readonly string[] TransitionEventTypes = ["Delivered", "StatusChanged", "Completed", "ReviewReturned"];

    public static bool IsSatisfiedBeforeDeadline(DateTimeOffset? satisfiedAt, DateTimeOffset? deadlineAt) =>
        satisfiedAt.HasValue && (!deadlineAt.HasValue || satisfiedAt.Value <= deadlineAt.Value);

    public static BoardCardDto ApplyMatch(BoardCardDto card, BoardCardWaitMatch match) =>
        match.UseMatchedRoundProjection
            ? card with
            {
                Status = match.MatchedStatus,
                PrUrl = match.UseMatchedPrUrl ? match.MatchedPrUrl : card.PrUrl,
                DeliverySummary = match.UseMatchedDeliveryFields ? match.MatchedDeliverySummary : card.DeliverySummary,
                DeliveredAt = match.UseMatchedDeliveryFields ? match.MatchedDeliveredAt : card.DeliveredAt,
                CompletedAt = match.MatchedCompletedAt,
                ActiveLeaseId = null,
                ActiveLease = null,
                LastAgentName = match.MatchedAgentName ?? card.LastAgentName,
            }
            : card;

    public static bool TryResolveSatisfiedCard(
        BoardCardDto card,
        IReadOnlyList<BoardCardWaitTransitionEvent>? events,
        BoardCardWaitCondition condition,
        DateTimeOffset? deadlineAt,
        long? afterEventSequence,
        out BoardCardDto resolvedCard,
        out DateTimeOffset satisfiedAt)
    {
        var match = Evaluate(
            card.Status,
            card.DeliveredAt,
            card.CompletedAt,
            card.LastModifiedDate,
            events,
            condition,
            deadlineAt,
            afterEventSequence);

        if (match.HasValue && IsSatisfiedBeforeDeadline(match.Value.SatisfiedAt, deadlineAt))
        {
            resolvedCard = ApplyMatch(card, match.Value);
            satisfiedAt = match.Value.SatisfiedAt;
            return true;
        }

        resolvedCard = card;
        satisfiedAt = default;
        return false;
    }

    public static DateTimeOffset? ResolveSatisfiedAt(
        BoardCardDto card,
        IReadOnlyList<BoardCardEventDto>? timeline,
        BoardCardWaitCondition condition,
        DateTimeOffset? deadlineAt = null,
        long? afterEventSequence = null)
    {
        var events = timeline is { Count: > 0 }
            ? timeline.Select(e => new BoardCardWaitTransitionEvent(e.EventType, e.PayloadJson, e.CreatedDate, e.Sequence, e.BodyMd)).ToList()
            : (IReadOnlyList<BoardCardWaitTransitionEvent>)Array.Empty<BoardCardWaitTransitionEvent>();

        return ResolveSatisfiedAt(card.Status, card.DeliveredAt, card.CompletedAt, card.LastModifiedDate, events, condition, deadlineAt, afterEventSequence);
    }

    public static DateTimeOffset? ResolveSatisfiedAt(
        BoardCardStatus status,
        DateTimeOffset? deliveredAt,
        DateTimeOffset? completedAt,
        DateTimeOffset lastModifiedDate,
        IReadOnlyList<BoardCardWaitTransitionEvent>? events,
        BoardCardWaitCondition condition,
        DateTimeOffset? deadlineAt = null,
        long? afterEventSequence = null) =>
        Evaluate(status, deliveredAt, completedAt, lastModifiedDate, events, condition, deadlineAt, afterEventSequence)?.SatisfiedAt;

    public static BoardCardWaitMatch? Evaluate(
        BoardCardStatus status,
        DateTimeOffset? deliveredAt,
        DateTimeOffset? completedAt,
        DateTimeOffset lastModifiedDate,
        IReadOnlyList<BoardCardWaitTransitionEvent>? events,
        BoardCardWaitCondition condition,
        DateTimeOffset? deadlineAt = null,
        long? afterEventSequence = null)
    {
        // Bounded waits reconstruct whether the card satisfied `condition` AT `deadlineAt` using ONLY
        // transition events on or before `deadlineAt` — so rework (or a second delivery) occurring AFTER
        // `deadlineAt` never rewrites an already-satisfied pre-deadline wait or leaks post-deadline fields.
        if (deadlineAt.HasValue)
        {
            if (events is { Count: > 0 })
            {
                var windowReplay = ReplayTransitionEvents(events, cutoff: deadlineAt.Value);
                var windowSatisfiedAt = SelectSatisfiedTimestamp(windowReplay, condition, afterEventSequence);
                if (windowSatisfiedAt.HasValue)
                {
                    var liveStillSatisfies = BoardCardStateMachine.SatisfiesWaitCondition(status, deliveredAt, condition);
                    var postDeadlineRoundChanged = !liveStillSatisfies || HasPostDeadlineRoundChange(events, deadlineAt.Value);
                    var matchedStatus = windowReplay.RoundStatus
                        ?? (condition == BoardCardWaitCondition.Done ? BoardCardStatus.Done : BoardCardStatus.PendingReview);

                    // Always project reconstructable fields from the matched pre-deadline transition history
                    // rather than trusting live card columns — so post-deadline board.update_card(prUrl),
                    // status promotion, rework, or a subsequent delivery can never pollute the recovered round.
                    // Fields absent from legacy status-only events fall back to live card only when no
                    // post-deadline round change occurred.
                    return new BoardCardWaitMatch(
                        windowSatisfiedAt.Value,
                        matchedStatus,
                        windowReplay.RoundPrUrl,
                        windowReplay.RoundDeliverySummary,
                        windowReplay.RoundDeliveredAt,
                        windowReplay.RoundCompletedAt,
                        UseMatchedRoundProjection: true,
                        windowReplay.RoundAgentName,
                        UseMatchedPrUrl: windowReplay.HasRoundPrUrl || postDeadlineRoundChanged,
                        UseMatchedDeliveryFields: windowReplay.HasDeliveryEvent || postDeadlineRoundChanged);
                }

                // If no transition event satisfied `condition` within `<= deadlineAt`, check whether the
                // card currently satisfies `condition` WITHOUT any unreworked transition event for `condition`
                // (e.g. a legacy/backfilled Done card whose status column was updated without a Completed event).
                if (!BoardCardStateMachine.SatisfiesWaitCondition(status, deliveredAt, condition))
                    return null;

                var fullReplay = ReplayTransitionEvents(events, cutoff: null);
                var hasUnreworkedEventForCondition = condition == BoardCardWaitCondition.Done
                    ? fullReplay.ReachedDoneAt.HasValue
                    : fullReplay.ReachedPendingReviewOrDoneAt.HasValue;
                if (hasUnreworkedEventForCondition)
                    return null;
            }
            else if (!BoardCardStateMachine.SatisfiesWaitCondition(status, deliveredAt, condition))
            {
                return null;
            }

            var fallbackAt = condition switch
            {
                BoardCardWaitCondition.Done => completedAt ?? lastModifiedDate,
                BoardCardWaitCondition.Delivered => deliveredAt ?? completedAt ?? lastModifiedDate,
                BoardCardWaitCondition.PendingReview => MinNonNull(deliveredAt, completedAt) ?? lastModifiedDate,
                _ => (DateTimeOffset?)null,
            };
            return fallbackAt.HasValue
                ? new BoardCardWaitMatch(fallbackAt.Value, status, null, null, deliveredAt, completedAt, UseMatchedRoundProjection: false)
                : null;
        }

        if (!BoardCardStateMachine.SatisfiesWaitCondition(status, deliveredAt, condition))
            return null;

        if (events is { Count: > 0 })
        {
            var replay = ReplayTransitionEvents(events, cutoff: null);
            if (afterEventSequence.HasValue && replay.AllSequenced)
            {
                var hasQualifyingEvent = condition == BoardCardWaitCondition.Done
                    ? replay.ReachedDoneAt.HasValue
                    : replay.ReachedPendingReviewOrDoneAt.HasValue;
                var qualifyingSeq = condition == BoardCardWaitCondition.Done
                    ? replay.LatestDoneSequence
                    : replay.LatestPendingReviewOrDoneSequence;
                if (hasQualifyingEvent && qualifyingSeq <= afterEventSequence.Value)
                    return null;
            }

            var unboundedAt = condition switch
            {
                BoardCardWaitCondition.Done => completedAt ?? replay.ReachedDoneAt ?? lastModifiedDate,
                BoardCardWaitCondition.Delivered => deliveredAt ?? MinNonNull(replay.ReachedPendingReviewOrDoneAt, completedAt) ?? lastModifiedDate,
                BoardCardWaitCondition.PendingReview => MinNonNull(deliveredAt, replay.ReachedPendingReviewOrDoneAt, completedAt) ?? lastModifiedDate,
                _ => (DateTimeOffset?)null,
            };
            return unboundedAt.HasValue
                ? new BoardCardWaitMatch(unboundedAt.Value, status, null, null, deliveredAt, completedAt, UseMatchedRoundProjection: false)
                : null;
        }

        var legacyAt = condition switch
        {
            BoardCardWaitCondition.Done => completedAt ?? lastModifiedDate,
            BoardCardWaitCondition.Delivered => deliveredAt ?? completedAt ?? lastModifiedDate,
            BoardCardWaitCondition.PendingReview => MinNonNull(deliveredAt, completedAt) ?? lastModifiedDate,
            _ => (DateTimeOffset?)null,
        };
        return legacyAt.HasValue
            ? new BoardCardWaitMatch(legacyAt.Value, status, null, null, deliveredAt, completedAt, UseMatchedRoundProjection: false)
            : null;
    }

    private readonly record struct TransitionReplayState(
        DateTimeOffset? ReachedPendingReviewOrDoneAt,
        long LatestPendingReviewOrDoneSequence,
        DateTimeOffset? ReachedDoneAt,
        long LatestDoneSequence,
        BoardCardStatus? RoundStatus,
        string? RoundPrUrl,
        bool HasRoundPrUrl,
        string? RoundDeliverySummary,
        DateTimeOffset? RoundDeliveredAt,
        bool HasDeliveryEvent,
        DateTimeOffset? RoundCompletedAt,
        string? RoundAgentName,
        bool AllSequenced);

    private static bool HasPostDeadlineRoundChange(
        IReadOnlyList<BoardCardWaitTransitionEvent> events,
        DateTimeOffset deadlineAt)
    {
        foreach (var ev in events)
        {
            if (ev.CreatedDate <= deadlineAt) continue;
            if (IsHistoryOnlyEvent(ev.PayloadJson)) continue;

            if (string.Equals(ev.EventType, "Delivered", StringComparison.OrdinalIgnoreCase))
                return true;

            if (string.Equals(ev.EventType, "ReviewReturned", StringComparison.OrdinalIgnoreCase))
                return true;

            if (string.Equals(ev.EventType, "StatusChanged", StringComparison.OrdinalIgnoreCase))
            {
                var target = TryReadStringProperty(ev.PayloadJson, "to");
                if (string.Equals(target, nameof(BoardCardStatus.PendingDispatch), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static TransitionReplayState ReplayTransitionEvents(
        IReadOnlyList<BoardCardWaitTransitionEvent> events,
        DateTimeOffset? cutoff)
    {
        var allSequenced = events.All(e => e.Sequence > 0);
        IEnumerable<BoardCardWaitTransitionEvent> ordered = allSequenced
            ? events.OrderBy(e => e.Sequence).ThenBy(e => e.CreatedDate)
            : events.OrderBy(e => e.CreatedDate);

        if (cutoff.HasValue)
            ordered = ordered.Where(e => e.CreatedDate <= cutoff.Value);

        DateTimeOffset? reachedPendingReviewOrDoneAt = null;
        long latestPendingReviewOrDoneSeq = 0;
        DateTimeOffset? reachedDoneAt = null;
        long latestDoneSeq = 0;
        BoardCardStatus? roundStatus = null;
        string? roundPrUrl = null;
        var hasRoundPrUrl = false;
        string? roundDeliverySummary = null;
        DateTimeOffset? roundDeliveredAt = null;
        var hasDeliveryEvent = false;
        DateTimeOffset? roundCompletedAt = null;
        string? roundAgentName = null;

        foreach (var ev in ordered)
        {
            if (IsHistoryOnlyEvent(ev.PayloadJson)) continue;
            if (string.Equals(ev.EventType, "ReviewReturned", StringComparison.OrdinalIgnoreCase))
            {
                // Returning a delivery to PendingDispatch resets the same round state as rework.
                reachedPendingReviewOrDoneAt = null;
                latestPendingReviewOrDoneSeq = 0;
                reachedDoneAt = null;
                latestDoneSeq = 0;
                roundStatus = BoardCardStatus.PendingDispatch;
                roundPrUrl = null;
                hasRoundPrUrl = false;
                roundDeliverySummary = null;
                roundDeliveredAt = null;
                hasDeliveryEvent = false;
                roundCompletedAt = null;
                roundAgentName = null;
                continue;
            }
            if (string.Equals(ev.EventType, "StatusChanged", StringComparison.OrdinalIgnoreCase))
            {
                var target = TryReadStringProperty(ev.PayloadJson, "to");
                if (string.Equals(target, nameof(BoardCardStatus.PendingDispatch), StringComparison.OrdinalIgnoreCase))
                {
                    // Rework resets any prior PendingReview/Delivered/Done streak and delivery metadata within the window.
                    reachedPendingReviewOrDoneAt = null;
                    latestPendingReviewOrDoneSeq = 0;
                    reachedDoneAt = null;
                    latestDoneSeq = 0;
                    roundStatus = BoardCardStatus.PendingDispatch;
                    roundPrUrl = null;
                    hasRoundPrUrl = false;
                    roundDeliverySummary = null;
                    roundDeliveredAt = null;
                    hasDeliveryEvent = false;
                    roundCompletedAt = null;
                    roundAgentName = null;
                }
                else if (string.Equals(target, nameof(BoardCardStatus.PendingReview), StringComparison.OrdinalIgnoreCase))
                {
                    reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                    if (ev.Sequence > latestPendingReviewOrDoneSeq) latestPendingReviewOrDoneSeq = ev.Sequence;
                    if (roundStatus != BoardCardStatus.Done) roundStatus = BoardCardStatus.PendingReview;
                    ApplyTransitionPrUrl(ev.PayloadJson, ref roundPrUrl, ref hasRoundPrUrl);
                }
                else if (string.Equals(target, nameof(BoardCardStatus.Done), StringComparison.OrdinalIgnoreCase))
                {
                    reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                    reachedDoneAt ??= ev.CreatedDate;
                    if (ev.Sequence > latestPendingReviewOrDoneSeq) latestPendingReviewOrDoneSeq = ev.Sequence;
                    if (ev.Sequence > latestDoneSeq) latestDoneSeq = ev.Sequence;
                    roundStatus = BoardCardStatus.Done;
                    roundCompletedAt ??= ev.CreatedDate;
                    ApplyTransitionPrUrl(ev.PayloadJson, ref roundPrUrl, ref hasRoundPrUrl);
                }
            }
            else if (string.Equals(ev.EventType, "Delivered", StringComparison.OrdinalIgnoreCase))
            {
                reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                if (ev.Sequence > latestPendingReviewOrDoneSeq) latestPendingReviewOrDoneSeq = ev.Sequence;
                hasDeliveryEvent = true;
                roundDeliveredAt = ev.CreatedDate;
                roundDeliverySummary = ev.BodyMd;
                if (TryReadOptionalStringProperty(ev.PayloadJson, "prUrl", out var deliveredPrUrl))
                {
                    roundPrUrl = deliveredPrUrl;
                    hasRoundPrUrl = true;
                }
                roundAgentName = TryReadStringProperty(ev.PayloadJson, "agentName")
                    ?? TryReadStringProperty(ev.PayloadJson, "clientInstanceId")
                    ?? roundAgentName;

                var resulting = TryReadStringProperty(ev.PayloadJson, "resultingStatus");
                if (string.Equals(resulting, nameof(BoardCardStatus.Done), StringComparison.OrdinalIgnoreCase))
                {
                    reachedDoneAt ??= ev.CreatedDate;
                    if (ev.Sequence > latestDoneSeq) latestDoneSeq = ev.Sequence;
                    roundStatus = BoardCardStatus.Done;
                    roundCompletedAt ??= ev.CreatedDate;
                }
                else if (roundStatus != BoardCardStatus.Done)
                {
                    roundStatus = BoardCardStatus.PendingReview;
                }
            }
            else if (string.Equals(ev.EventType, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                reachedDoneAt ??= ev.CreatedDate;
                if (ev.Sequence > latestPendingReviewOrDoneSeq) latestPendingReviewOrDoneSeq = ev.Sequence;
                if (ev.Sequence > latestDoneSeq) latestDoneSeq = ev.Sequence;
                roundStatus = BoardCardStatus.Done;
                roundCompletedAt ??= ev.CreatedDate;
                ApplyTransitionPrUrl(ev.PayloadJson, ref roundPrUrl, ref hasRoundPrUrl);
            }
        }

        return new TransitionReplayState(
            reachedPendingReviewOrDoneAt,
            latestPendingReviewOrDoneSeq,
            reachedDoneAt,
            latestDoneSeq,
            roundStatus,
            roundPrUrl,
            hasRoundPrUrl,
            roundDeliverySummary,
            roundDeliveredAt,
            hasDeliveryEvent,
            roundCompletedAt,
            roundAgentName,
            allSequenced);
    }

    private static DateTimeOffset? SelectSatisfiedTimestamp(
        TransitionReplayState replay,
        BoardCardWaitCondition condition,
        long? afterEventSequence)
    {
        if (condition == BoardCardWaitCondition.Done)
        {
            if (!replay.ReachedDoneAt.HasValue) return null;
            if (afterEventSequence.HasValue && replay.AllSequenced && replay.LatestDoneSequence <= afterEventSequence.Value)
                return null;
            return replay.ReachedDoneAt;
        }

        if (condition is BoardCardWaitCondition.Delivered or BoardCardWaitCondition.PendingReview)
        {
            if (!replay.ReachedPendingReviewOrDoneAt.HasValue) return null;
            if (afterEventSequence.HasValue && replay.AllSequenced && replay.LatestPendingReviewOrDoneSequence <= afterEventSequence.Value)
                return null;
            return replay.ReachedPendingReviewOrDoneAt;
        }

        return null;
    }

    public static async Task<Dictionary<Guid, IReadOnlyList<BoardCardWaitTransitionEvent>>> LoadTransitionEventsByCardAsync(
        CodeSpaceDbContext db,
        IReadOnlyCollection<Guid> cardIds,
        CancellationToken cancellationToken)
    {
        if (cardIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<BoardCardWaitTransitionEvent>>();

        var rows = await db.BoardCardEvent.AsNoTracking()
            .Where(e => cardIds.Contains(e.CardId) && TransitionEventTypes.Contains(e.EventType))
            .OrderBy(e => e.Sequence)
            .ThenBy(e => e.CreatedDate)
            .Select(e => new { e.CardId, e.EventType, e.PayloadJson, e.CreatedDate, e.Sequence, e.BodyMd })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.CardId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<BoardCardWaitTransitionEvent>)g
                    .Select(r => new BoardCardWaitTransitionEvent(r.EventType, r.PayloadJson, r.CreatedDate, r.Sequence, r.BodyMd))
                    .ToList());
    }

    private static DateTimeOffset? MinNonNull(params DateTimeOffset?[] values)
    {
        DateTimeOffset? min = null;
        foreach (var v in values)
        {
            if (v.HasValue && (!min.HasValue || v.Value < min.Value))
                min = v.Value;
        }
        return min;
    }

    private static void ApplyTransitionPrUrl(string? payloadJson, ref string? roundPrUrl, ref bool hasRoundPrUrl)
    {
        if (TryReadOptionalStringProperty(payloadJson, "prUrl", out var prUrl))
        {
            roundPrUrl = prUrl;
            hasRoundPrUrl = true;
            return;
        }

        var expectedPrUrl = TryReadStringProperty(payloadJson, "expectedPrUrl");
        if (expectedPrUrl != null)
        {
            roundPrUrl = expectedPrUrl;
            hasRoundPrUrl = true;
        }
    }

    private static bool TryReadOptionalStringProperty(string? payloadJson, string propertyName, out string? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(payloadJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty(propertyName, out var prop)) return false;
            if (prop.ValueKind == JsonValueKind.Null)
            {
                value = null;
                return true;
            }
            if (prop.ValueKind == JsonValueKind.String)
            {
                value = prop.GetString();
                return true;
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsHistoryOnlyEvent(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("historyOnly", out var prop)
                && prop.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? TryReadStringProperty(string? payloadJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
                return null;
            return prop.GetString();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
