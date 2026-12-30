using System.Text.Json;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;

namespace CodeSpace.Core.Services.Agents.Instances;

public static class AgentInstanceProfileMetadata
{
    public const int MaxDisplayNameLength = 128;
    public const int MaxDescriptionLength = 500;
    public const int MaxHostDeviceKeyLength = 128;
    public const int MaxDeviceLabelLength = 128;
    public const int MaxCapabilityItems = 50;
    public const int MaxCapabilityInputItems = MaxCapabilityItems * 4;
    public const int MaxCapabilityNameLength = 128;
    public const int MaxMappedRepositoryIds = 500;
    public const int MinMaxConcurrentRuns = 1;
    public const int MaxMaxConcurrentRuns = 8;

    public static bool TryNormalizeDeviceLabel(string? value, out string? normalized)
    {
        if (value is null)
        {
            normalized = null;
            return true;
        }
        if (value.Contains('\0'))
        {
            normalized = null;
            return false;
        }
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            normalized = null;
            return true;
        }
        if (trimmed.Length > MaxDeviceLabelLength)
        {
            normalized = null;
            return false;
        }
        normalized = trimmed;
        return true;
    }

    public static string ResolveDisplayName(
        string? displayName,
        string agentHostType,
        string? ownerName,
        string? hostAppName) =>
        string.IsNullOrWhiteSpace(displayName)
            ? (agentHostType == AgentHostTypes.Client
                ? (ownerName ?? "成员") + "·" + hostAppName
                : "云端执行端")
            : displayName;

    public static string? NormalizeOptionalText(string? value, int maxLength)
    {
        if (value is null) return null;
        if (value.Contains('\0')) throw AgentInstanceException.Invalid();
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed.Length > maxLength) throw AgentInstanceException.Invalid();
        return trimmed;
    }

    public static string? NormalizeDisplayName(string? value) =>
        NormalizeOptionalText(value, MaxDisplayNameLength);

    public static string? NormalizeDescription(string? value) =>
        NormalizeOptionalText(value, MaxDescriptionLength);

    public static string? NormalizeHostDeviceKey(string? value) =>
        NormalizeOptionalText(value, MaxHostDeviceKeyLength);

    public static string SerializeSummary(AgentInstanceCapabilitiesSummary? summary)
    {
        if (summary is null) return "{}";
        var skillNames = NormalizeNameList(summary.SkillNames);
        var mcpServerNames = NormalizeNameList(summary.McpServerNames);
        if (skillNames.Count == 0 && mcpServerNames.Count == 0) return "{}";
        return JsonSerializer.Serialize(new AgentInstanceCapabilitiesSummary
        {
            SkillNames = skillNames,
            McpServerNames = mcpServerNames,
        }, AgentJson.Options);
    }

    public static bool SummaryEquals(string? leftJson, string? rightJson)
    {
        var left = ParseSummary(leftJson);
        var right = ParseSummary(rightJson);
        if (left is null && right is null) return true;
        if (left is null || right is null) return false;
        return SetEquals(left.SkillNames, right.SkillNames)
            && SetEquals(left.McpServerNames, right.McpServerNames);
    }

    private static bool SetEquals(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count) return false;
        if (left.Count == 0) return true;
        return new HashSet<string>(left, StringComparer.Ordinal).SetEquals(right);
    }

    public static AgentInstanceCapabilitiesSummary? ParseSummary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var trimmed = json.Trim();
        if (trimmed == "{}") return null;

        try
        {
            var parsed = JsonSerializer.Deserialize<AgentInstanceCapabilitiesSummary>(trimmed, AgentJson.Options);
            if (parsed is null) return null;
            var skills = FilterParsedNames(parsed.SkillNames);
            var mcps = FilterParsedNames(parsed.McpServerNames);
            if (skills.Count == 0 && mcps.Count == 0) return null;
            return new AgentInstanceCapabilitiesSummary
            {
                SkillNames = skills,
                McpServerNames = mcps,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool TryNormalizeMappedRepositoryIds(
        IReadOnlyList<Guid>? values,
        out IReadOnlyList<Guid>? normalized)
    {
        if (values is null)
        {
            normalized = null;
            return true;
        }
        if (values.Count == 0)
        {
            normalized = [];
            return true;
        }
        if (values.Count > MaxMappedRepositoryIds)
        {
            normalized = null;
            return false;
        }

        var unique = new HashSet<Guid>(values.Count);
        foreach (var id in values)
        {
            if (id == Guid.Empty)
            {
                normalized = null;
                return false;
            }
            unique.Add(id);
        }

        normalized = unique.Order().ToArray();
        return true;
    }

    public static string SerializeReportedCapabilities(IReadOnlyList<Guid> repoIds, DateTimeOffset reportedAt)
    {
        if (!TryNormalizeMappedRepositoryIds(repoIds, out var normalized) || normalized is null)
            throw AgentInstanceException.Invalid();
        return JsonSerializer.Serialize(new
        {
            MappedRepositoryIds = normalized,
            ReportedAt = reportedAt.ToUniversalTime(),
        }, AgentJson.Options);
    }

    public static IReadOnlySet<Guid>? ParseMappedRepositoryIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var trimmed = json.Trim();
        if (trimmed == "{}") return null;

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("mappedRepositoryIds", out var property)
                || property.ValueKind != JsonValueKind.Array)
                return null;

            var ids = new HashSet<Guid>();
            foreach (var item in property.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && Guid.TryParse(item.GetString(), out var id)
                    && id != Guid.Empty)
                {
                    ids.Add(id);
                    if (ids.Count >= MaxMappedRepositoryIds) break;
                }
            }
            return ids;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> NormalizeNameList(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0) return [];
        if (values.Count > MaxCapabilityInputItems)
            throw AgentInstanceException.Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(Math.Min(values.Count, MaxCapabilityItems));
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Contains('\0'))
                throw AgentInstanceException.Invalid();
            var trimmed = raw.Trim();
            if (trimmed.Length > MaxCapabilityNameLength)
                throw AgentInstanceException.Invalid();
            if (seen.Add(trimmed))
            {
                if (result.Count >= MaxCapabilityItems)
                    throw AgentInstanceException.Invalid();
                result.Add(trimmed);
            }
        }
        return result;
    }

    private static IReadOnlyList<string> FilterParsedNames(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(Math.Min(values.Count, MaxCapabilityItems));
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Contains('\0')) continue;
            var trimmed = raw.Trim();
            if (trimmed.Length <= MaxCapabilityNameLength && seen.Add(trimmed))
            {
                result.Add(trimmed);
                if (result.Count >= MaxCapabilityItems) break;
            }
        }
        return result;
    }
}
