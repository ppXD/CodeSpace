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
    long Sequence);

/// <summary>
/// Single source of truth for evaluating whether — and at what timestamp — a board card satisfied a
/// <see cref="BoardCardWaitCondition"/>, shared by <c>BoardWaitCardNode</c>, <see cref="BoardCardWaitNotifier"/>,
/// and <c>StuckRunReconcilerService</c>.
/// </summary>
public static class BoardCardWaitEvaluator
{
    private static readonly string[] TransitionEventTypes = ["Delivered", "StatusChanged", "Completed"];

    public static bool IsSatisfiedBeforeDeadline(DateTimeOffset? satisfiedAt, DateTimeOffset? deadlineAt) =>
        satisfiedAt.HasValue && (!deadlineAt.HasValue || satisfiedAt.Value <= deadlineAt.Value);

    public static DateTimeOffset? ResolveSatisfiedAt(
        BoardCardDto card,
        IReadOnlyList<BoardCardEventDto>? timeline,
        BoardCardWaitCondition condition,
        DateTimeOffset? deadlineAt = null,
        long? afterEventSequence = null)
    {
        var events = timeline is { Count: > 0 }
            ? timeline.Select(e => new BoardCardWaitTransitionEvent(e.EventType, e.PayloadJson, e.CreatedDate, e.Sequence)).ToList()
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
        long? afterEventSequence = null)
    {
        // Bounded waits reconstruct whether the card satisfied `condition` AT `deadlineAt` using ONLY
        // transition events on or before `deadlineAt` — so rework occurring AFTER `deadlineAt` never
        // rewrites an already-satisfied pre-deadline wait into a timeout.
        if (deadlineAt.HasValue)
        {
            if (events is { Count: > 0 })
            {
                var windowReplay = ReplayTransitionEvents(events, cutoff: deadlineAt.Value);
                var windowSatisfiedAt = SelectSatisfiedTimestamp(windowReplay, condition, afterEventSequence);
                if (windowSatisfiedAt.HasValue)
                    return windowSatisfiedAt;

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

            return condition switch
            {
                BoardCardWaitCondition.Done => completedAt ?? lastModifiedDate,
                BoardCardWaitCondition.Delivered => deliveredAt ?? completedAt ?? lastModifiedDate,
                BoardCardWaitCondition.PendingReview => MinNonNull(deliveredAt, completedAt) ?? lastModifiedDate,
                _ => null,
            };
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

            return condition switch
            {
                BoardCardWaitCondition.Done => completedAt ?? replay.ReachedDoneAt ?? lastModifiedDate,
                BoardCardWaitCondition.Delivered => deliveredAt ?? MinNonNull(replay.ReachedPendingReviewOrDoneAt, completedAt) ?? lastModifiedDate,
                BoardCardWaitCondition.PendingReview => MinNonNull(deliveredAt, replay.ReachedPendingReviewOrDoneAt, completedAt) ?? lastModifiedDate,
                _ => null,
            };
        }

        return condition switch
        {
            BoardCardWaitCondition.Done => completedAt ?? lastModifiedDate,
            BoardCardWaitCondition.Delivered => deliveredAt ?? completedAt ?? lastModifiedDate,
            BoardCardWaitCondition.PendingReview => MinNonNull(deliveredAt, completedAt) ?? lastModifiedDate,
            _ => null,
        };
    }

    private readonly record struct TransitionReplayState(
        DateTimeOffset? ReachedPendingReviewOrDoneAt,
        long LatestPendingReviewOrDoneSequence,
        DateTimeOffset? ReachedDoneAt,
        long LatestDoneSequence,
        bool AllSequenced);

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

        foreach (var ev in ordered)
        {
            if (string.Equals(ev.EventType, "StatusChanged", StringComparison.OrdinalIgnoreCase))
            {
                var target = TryReadStringProperty(ev.PayloadJson, "to");
                if (string.Equals(target, nameof(BoardCardStatus.PendingDispatch), StringComparison.OrdinalIgnoreCase))
                {
                    // Rework resets any prior PendingReview/Delivered/Done streak within the window.
                    reachedPendingReviewOrDoneAt = null;
                    latestPendingReviewOrDoneSeq = 0;
                    reachedDoneAt = null;
                    latestDoneSeq = 0;
                }
                else if (string.Equals(target, nameof(BoardCardStatus.PendingReview), StringComparison.OrdinalIgnoreCase))
                {
                    reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                    if (ev.Sequence > latestPendingReviewOrDoneSeq) latestPendingReviewOrDoneSeq = ev.Sequence;
                }
                else if (string.Equals(target, nameof(BoardCardStatus.Done), StringComparison.OrdinalIgnoreCase))
                {
                    reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                    reachedDoneAt ??= ev.CreatedDate;
                    if (ev.Sequence > latestPendingReviewOrDoneSeq) latestPendingReviewOrDoneSeq = ev.Sequence;
                    if (ev.Sequence > latestDoneSeq) latestDoneSeq = ev.Sequence;
                }
            }
            else if (string.Equals(ev.EventType, "Delivered", StringComparison.OrdinalIgnoreCase))
            {
                reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                if (ev.Sequence > latestPendingReviewOrDoneSeq) latestPendingReviewOrDoneSeq = ev.Sequence;
                var resulting = TryReadStringProperty(ev.PayloadJson, "resultingStatus");
                if (string.Equals(resulting, nameof(BoardCardStatus.Done), StringComparison.OrdinalIgnoreCase))
                {
                    reachedDoneAt ??= ev.CreatedDate;
                    if (ev.Sequence > latestDoneSeq) latestDoneSeq = ev.Sequence;
                }
            }
            else if (string.Equals(ev.EventType, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                reachedDoneAt ??= ev.CreatedDate;
                if (ev.Sequence > latestPendingReviewOrDoneSeq) latestPendingReviewOrDoneSeq = ev.Sequence;
                if (ev.Sequence > latestDoneSeq) latestDoneSeq = ev.Sequence;
            }
        }

        return new TransitionReplayState(
            reachedPendingReviewOrDoneAt,
            latestPendingReviewOrDoneSeq,
            reachedDoneAt,
            latestDoneSeq,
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
            .Select(e => new { e.CardId, e.EventType, e.PayloadJson, e.CreatedDate, e.Sequence })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.CardId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<BoardCardWaitTransitionEvent>)g
                    .Select(r => new BoardCardWaitTransitionEvent(r.EventType, r.PayloadJson, r.CreatedDate, r.Sequence))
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
