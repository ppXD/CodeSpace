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
        BoardCardWaitCondition condition)
    {
        var events = timeline is { Count: > 0 }
            ? timeline.Select(e => new BoardCardWaitTransitionEvent(e.EventType, e.PayloadJson, e.CreatedDate, e.Sequence)).ToList()
            : (IReadOnlyList<BoardCardWaitTransitionEvent>)Array.Empty<BoardCardWaitTransitionEvent>();

        return ResolveSatisfiedAt(card.Status, card.DeliveredAt, card.CompletedAt, card.LastModifiedDate, events, condition);
    }

    public static DateTimeOffset? ResolveSatisfiedAt(
        BoardCardStatus status,
        DateTimeOffset? deliveredAt,
        DateTimeOffset? completedAt,
        DateTimeOffset lastModifiedDate,
        IReadOnlyList<BoardCardWaitTransitionEvent>? events,
        BoardCardWaitCondition condition)
    {
        if (!BoardCardStateMachine.SatisfiesWaitCondition(status, deliveredAt, condition))
            return null;

        DateTimeOffset? reachedPendingReviewOrDoneAt = null;
        DateTimeOffset? reachedDoneAt = null;

        if (events is { Count: > 0 })
        {
            var allSequenced = events.All(e => e.Sequence > 0);
            IEnumerable<BoardCardWaitTransitionEvent> ordered = allSequenced
                ? events.OrderBy(e => e.Sequence).ThenBy(e => e.CreatedDate)
                : events.OrderBy(e => e.CreatedDate);

            foreach (var ev in ordered)
            {
                if (string.Equals(ev.EventType, "StatusChanged", StringComparison.OrdinalIgnoreCase))
                {
                    var target = TryReadStringProperty(ev.PayloadJson, "to");
                    if (string.Equals(target, nameof(BoardCardStatus.PendingDispatch), StringComparison.OrdinalIgnoreCase))
                    {
                        // Rework resets any prior PendingReview/Delivered/Done streak.
                        reachedPendingReviewOrDoneAt = null;
                        reachedDoneAt = null;
                    }
                    else if (string.Equals(target, nameof(BoardCardStatus.PendingReview), StringComparison.OrdinalIgnoreCase))
                    {
                        reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                    }
                    else if (string.Equals(target, nameof(BoardCardStatus.Done), StringComparison.OrdinalIgnoreCase))
                    {
                        reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                        reachedDoneAt ??= ev.CreatedDate;
                    }
                }
                else if (string.Equals(ev.EventType, "Delivered", StringComparison.OrdinalIgnoreCase))
                {
                    reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                    var resulting = TryReadStringProperty(ev.PayloadJson, "resultingStatus");
                    if (string.Equals(resulting, nameof(BoardCardStatus.Done), StringComparison.OrdinalIgnoreCase))
                        reachedDoneAt ??= ev.CreatedDate;
                }
                else if (string.Equals(ev.EventType, "Completed", StringComparison.OrdinalIgnoreCase))
                {
                    reachedPendingReviewOrDoneAt ??= ev.CreatedDate;
                    reachedDoneAt ??= ev.CreatedDate;
                }
            }
        }

        return condition switch
        {
            BoardCardWaitCondition.Done => completedAt ?? reachedDoneAt ?? lastModifiedDate,
            BoardCardWaitCondition.Delivered => deliveredAt ?? MinNonNull(reachedPendingReviewOrDoneAt, completedAt) ?? lastModifiedDate,
            BoardCardWaitCondition.PendingReview => MinNonNull(deliveredAt, reachedPendingReviewOrDoneAt, completedAt) ?? lastModifiedDate,
            _ => null,
        };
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
