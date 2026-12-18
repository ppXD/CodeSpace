using System.Text;
using System.Text.Json;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Pure domain rules for AI Board cards: completion-policy outcome on agent delivery,
/// idempotent completion guard, capability label normalization &amp; subset check
/// (<c>card.labels ⊆ agent.labels</c>), and wait-condition satisfaction.
/// </summary>
public static class BoardCardStateMachine
{
    /// <summary>
    /// Computes the next status when an agent reports "Delivered".
    /// Agents can NEVER force Done on an <see cref="BoardCompletionPolicy.ExternalConfirm"/> card.
    /// </summary>
    public static BoardCardStatus ResolveStatusOnDelivery(BoardCompletionPolicy policy) =>
        policy == BoardCompletionPolicy.OnDelivery
            ? BoardCardStatus.Done
            : BoardCardStatus.PendingReview;

    /// <summary>
    /// Validates a status transition requested by <c>board.set_status</c> or a human operator.
    /// Returns <see cref="StatusTransitionDecision.AlreadyCompletedNoOp"/> when a card that is
    /// already Done receives another Done request (same card completes at most once).
    /// </summary>
    public static StatusTransitionDecision EvaluateManualOrWorkflowTransition(
        BoardCardStatus currentStatus,
        DateTimeOffset? completedAt,
        BoardCardStatus targetStatus)
    {
        if (targetStatus == BoardCardStatus.Done && (currentStatus == BoardCardStatus.Done || completedAt.HasValue))
            return StatusTransitionDecision.AlreadyCompletedNoOp;

        if (currentStatus == targetStatus)
            return StatusTransitionDecision.NoChange;

        if (currentStatus == BoardCardStatus.Done && targetStatus != BoardCardStatus.Done)
            return StatusTransitionDecision.Rejected("Completed cards cannot be reopened to an active status.");

        // InProgress is owned by the lease lifecycle: a card is InProgress iff an agent holds an active
        // lease. Setting it by hand would leave a lease-less InProgress card that neither the dispatcher
        // (claims PendingDispatch only) nor the reaper (scans leases only) can ever move again.
        if (targetStatus == BoardCardStatus.InProgress)
            return StatusTransitionDecision.Rejected("Cards move to In progress only when an agent claims them.");

        return StatusTransitionDecision.Apply;
    }

    /// <summary>
    /// Checks whether a card satisfies a <c>board.wait_card</c> condition.
    /// </summary>
    public static bool SatisfiesWaitCondition(
        BoardCardStatus status,
        DateTimeOffset? deliveredAt,
        BoardCardWaitCondition condition) => condition switch
    {
        BoardCardWaitCondition.Delivered => deliveredAt.HasValue || status is BoardCardStatus.PendingReview or BoardCardStatus.Done,
        BoardCardWaitCondition.PendingReview => status is BoardCardStatus.PendingReview or BoardCardStatus.Done,
        BoardCardWaitCondition.Done => status == BoardCardStatus.Done,
        _ => false,
    };

    /// <summary>
    /// Parses a single canonical enum member name (case-insensitive) and rejects undefined values,
    /// numeric strings (such as <c>"0"</c> or <c>"999"</c>), and comma-separated bitwise combinations
    /// (such as <c>"InProgress, PendingReview"</c>, which <see cref="Enum.TryParse{TEnum}(string?, bool, out TEnum)"/>
    /// otherwise bitwise-ORs to <see cref="BoardCardStatus.Done"/>).
    /// </summary>
    private static bool TryParseSingleEnumName<TEnum>(string? raw, out TEnum value) where TEnum : struct, Enum
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.Contains(',') || char.IsAsciiDigit(trimmed[0]) || trimmed[0] is '+' or '-')
            return false;

        if (!Enum.TryParse(trimmed, ignoreCase: true, out value) || !Enum.IsDefined(value))
        {
            value = default;
            return false;
        }

        if (!string.Equals(Enum.GetName(value), trimmed, StringComparison.OrdinalIgnoreCase))
        {
            value = default;
            return false;
        }

        return true;
    }

    public static bool TryParseWaitCondition(string? raw, out BoardCardWaitCondition condition) =>
        TryParseSingleEnumName(raw, out condition);

    public static bool TryParseCardStatus(string? raw, out BoardCardStatus status) =>
        TryParseSingleEnumName(raw, out status);

    public static bool TryParseCompletionPolicy(string? raw, out BoardCompletionPolicy policy) =>
        TryParseSingleEnumName(raw, out policy);

    /// <summary>
    /// Normalizes labels: trims, lowercases, truncates to 64 Unicode code points, deduplicates, drops empties,
    /// and sorts canonically in Unicode scalar value (UTF-8 <c>COLLATE "C"</c>) order so JSONB equality
    /// (<c>ux_board_card_source_labels</c>) and migration <c>0258_canonical_board_card_labels</c> agree
    /// for all Unicode strings, including supplementary-plane characters (&gt; U+FFFF) vs U+E000..U+FFFF.
    /// </summary>
    public static IReadOnlyList<string> NormalizeLabels(IEnumerable<string>? labels)
    {
        if (labels == null) return Array.Empty<string>();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var raw in labels)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var normalized = TruncateRunes(raw.Trim().ToLowerInvariant(), 64);
            if (seen.Add(normalized)) result.Add(normalized);
        }
        result.Sort(Utf8CodePointComparer.Instance);
        return result;
    }

    private static string TruncateRunes(string value, int maxRunes)
    {
        if (value.Length <= maxRunes) return value;

        var count = 0;
        var charIndex = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (count == maxRunes) return value[..charIndex];
            count++;
            charIndex += rune.Utf16SequenceLength;
        }
        return value;
    }

    /// <summary>
    /// Compares strings by Unicode scalar value (code point), which is strictly identical to unsigned UTF-8
    /// byte order (<c>COLLATE "C"</c> on a UTF-8 PostgreSQL database) for all valid Unicode strings.
    /// </summary>
    private sealed class Utf8CodePointComparer : IComparer<string>
    {
        public static readonly Utf8CodePointComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            var ex = x.EnumerateRunes();
            var ey = y.EnumerateRunes();
            while (true)
            {
                var hasX = ex.MoveNext();
                var hasY = ey.MoveNext();
                if (!hasX || !hasY) return hasX.CompareTo(hasY);

                var cmp = ex.Current.Value.CompareTo(ey.Current.Value);
                if (cmp != 0) return cmp;
            }
        }
    }

    public static string SerializeLabels(IEnumerable<string>? labels) =>
        JsonSerializer.Serialize(NormalizeLabels(labels));

    public static IReadOnlyList<string> ParseLabels(string? labelsJson)
    {
        if (string.IsNullOrWhiteSpace(labelsJson)) return Array.Empty<string>();
        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(labelsJson);
            return NormalizeLabels(parsed);
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Returns true iff every label on the card is contained in the agent's capability labels
    /// (<c>card.labels ⊆ agent.labels</c>). An unlabeled card is a subset of any agent's labels.
    /// </summary>
    public static bool LabelsMatchAgent(IReadOnlyCollection<string> cardLabels, IReadOnlyCollection<string> agentLabels)
    {
        if (cardLabels.Count == 0) return true;
        if (agentLabels.Count == 0) return false;

        var agentSet = new HashSet<string>(agentLabels, StringComparer.OrdinalIgnoreCase);
        foreach (var label in cardLabels)
        {
            if (!agentSet.Contains(label)) return false;
        }
        return true;
    }

    public static string Slugify(string name)
    {
        var sb = new StringBuilder();
        var lastHyphen = true;
        foreach (var ch in name.Trim())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_')
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastHyphen = false;
            }
            else if (!lastHyphen)
            {
                sb.Append('-');
                lastHyphen = true;
            }
        }

        var slug = sb.ToString().TrimEnd('-');
        if (slug.Length == 0)
        {
            // Names with no ASCII slug characters (e.g. CJK) get a random short slug; callers still
            // de-duplicate it against existing slugs.
            slug = "b-" + Guid.NewGuid().ToString("N")[..8];
        }
        return slug.Length <= 64 ? slug : slug[..64].TrimEnd('-');
    }
}

public readonly record struct StatusTransitionDecision(StatusTransitionKind Kind, string? ErrorMessage = null)
{
    public static StatusTransitionDecision Apply => new(StatusTransitionKind.Apply);
    public static StatusTransitionDecision NoChange => new(StatusTransitionKind.NoChange);
    public static StatusTransitionDecision AlreadyCompletedNoOp => new(StatusTransitionKind.AlreadyCompletedNoOp);
    public static StatusTransitionDecision Rejected(string reason) => new(StatusTransitionKind.Rejected, reason);
}

public enum StatusTransitionKind
{
    Apply,
    NoChange,
    AlreadyCompletedNoOp,
    Rejected,
}
