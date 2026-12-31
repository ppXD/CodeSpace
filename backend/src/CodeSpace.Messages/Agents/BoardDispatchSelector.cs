using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeSpace.Messages.Agents;

public sealed record BoardDispatchSelector
{
    public const int MaxRequiredLabels = 20;
    public const int MaxRequiredLabelLength = 128;
    public const int MaxPreferredHarnessLength = 64;
    public const int MaxRequiredCapabilities = 20;
    public const int MaxRequiredCapabilityLength = 128;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string? Strategy { get; init; }
    public IReadOnlyList<string>? RequiredLabels { get; init; }
    public string? PreferredHarness { get; init; }
    public IReadOnlyList<string>? RequiredCapabilities { get; init; }

    public static BoardDispatchSelector? NormalizeAndValidate(
        BoardDispatchSelector? poolDefault,
        BoardDispatchSelector? overrideSelector,
        out string? error)
    {
        var rawStrategy = overrideSelector?.Strategy ?? poolDefault?.Strategy;
        var strategy = NormalizeStrategy(rawStrategy, out error);
        if (error is not null) return null;

        var rawLabels = overrideSelector?.RequiredLabels ?? poolDefault?.RequiredLabels;
        var requiredLabels = NormalizeTokenList(
            rawLabels,
            MaxRequiredLabels,
            MaxRequiredLabelLength,
            "requiredLabels",
            out error);
        if (error is not null) return null;

        var rawHarness = overrideSelector?.PreferredHarness ?? poolDefault?.PreferredHarness;
        var preferredHarness = NormalizePreferredHarness(rawHarness, out error);
        if (error is not null) return null;

        var rawCapabilities = overrideSelector?.RequiredCapabilities ?? poolDefault?.RequiredCapabilities;
        var requiredCapabilities = NormalizeTokenList(
            rawCapabilities,
            MaxRequiredCapabilities,
            MaxRequiredCapabilityLength,
            "requiredCapabilities",
            out error);
        if (error is not null) return null;

        error = null;
        return new BoardDispatchSelector
        {
            Strategy = strategy,
            RequiredLabels = requiredLabels,
            PreferredHarness = preferredHarness,
            RequiredCapabilities = requiredCapabilities,
        };
    }

    public static string Serialize(BoardDispatchSelector? selector)
    {
        if (selector is null || IsEmpty(selector)) return "{}";
        return JsonSerializer.Serialize(selector, SerializerOptions);
    }

    public static BoardDispatchSelector? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var trimmed = json.Trim();
        if (trimmed == "{}") return null;

        try
        {
            var parsed = JsonSerializer.Deserialize<BoardDispatchSelector>(trimmed, SerializerOptions);
            return parsed is null || IsEmpty(parsed) ? null : parsed;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsEmpty(BoardDispatchSelector selector) =>
        string.IsNullOrWhiteSpace(selector.Strategy)
        && string.IsNullOrWhiteSpace(selector.PreferredHarness)
        && (selector.RequiredLabels is null || selector.RequiredLabels.Count == 0)
        && (selector.RequiredCapabilities is null || selector.RequiredCapabilities.Count == 0);

    private static string NormalizeStrategy(string? rawStrategy, out string? error)
    {
        if (rawStrategy is null)
        {
            error = null;
            return AgentPoolRoutingStrategies.LeastBusy;
        }

        if (rawStrategy.Contains('\0'))
        {
            error = "Dispatch selector strategy must not contain null characters.";
            return string.Empty;
        }

        var trimmed = rawStrategy.Trim();
        if (trimmed.Length == 0)
        {
            error = null;
            return AgentPoolRoutingStrategies.LeastBusy;
        }

        if (!AgentPoolRoutingStrategies.IsDefined(trimmed))
        {
            error = $"Unsupported dispatch selector strategy: '{trimmed}'.";
            return string.Empty;
        }

        error = null;
        return trimmed;
    }

    private static string? NormalizePreferredHarness(string? rawHarness, out string? error)
    {
        if (rawHarness is null)
        {
            error = null;
            return null;
        }

        if (rawHarness.Contains('\0'))
        {
            error = "Dispatch selector preferredHarness must not contain null characters.";
            return null;
        }

        var trimmed = rawHarness.Trim();
        if (trimmed.Length == 0)
        {
            error = null;
            return null;
        }

        if (trimmed.Length > MaxPreferredHarnessLength)
        {
            error = $"Dispatch selector preferredHarness exceeds {MaxPreferredHarnessLength} characters.";
            return null;
        }

        error = null;
        return trimmed;
    }

    private static IReadOnlyList<string>? NormalizeTokenList(
        IReadOnlyList<string>? values,
        int maxItems,
        int maxLength,
        string fieldName,
        out string? error)
    {
        if (values is null || values.Count == 0)
        {
            error = null;
            return null;
        }

        if (values.Count > maxItems * 4)
        {
            error = $"Dispatch selector {fieldName} exceeds maximum input count.";
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(Math.Min(values.Count, maxItems));
        foreach (var raw in values)
        {
            if (raw is null) continue;
            if (raw.Contains('\0'))
            {
                error = $"Dispatch selector {fieldName} must not contain null characters.";
                return null;
            }

            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;

            var normalized = trimmed.ToLowerInvariant();
            if (normalized.Length > maxLength)
            {
                error = $"Dispatch selector {fieldName} item exceeds {maxLength} characters.";
                return null;
            }

            if (seen.Add(normalized))
            {
                if (result.Count >= maxItems)
                {
                    error = $"Dispatch selector {fieldName} exceeds {maxItems} items.";
                    return null;
                }

                result.Add(normalized);
            }
        }

        if (result.Count == 0)
        {
            error = null;
            return null;
        }

        result.Sort(StringComparer.Ordinal);
        error = null;
        return result;
    }
}
