using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

internal static class BoardNodeHelpers
{
    internal static readonly JsonSerializerOptions JsonOptions = BoardCardWaitPayload.JsonOptions;

    internal static JsonElement ToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, JsonOptions);

    internal static BoardActor WorkflowActor(NodeRunContext context)
    {
        var runId = NodeScopeReader.TryReadWorkflowRunId(context, out var id) ? id : (Guid?)null;
        return BoardActor.Workflow(runId, "Workflow");
    }

    internal static bool TryReadGuid(NodeRunContext context, string key, out Guid value)
    {
        value = Guid.Empty;
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.String) return false;
        return Guid.TryParse(el.GetString(), out value) && value != Guid.Empty;
    }

    internal static bool TryReadOptionalGuid(NodeRunContext context, string key, out Guid? value, out string? error)
    {
        value = null;
        error = null;
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return true;

        if (el.ValueKind != JsonValueKind.String)
        {
            error = $"Input '{key}' must be a UUID string.";
            return false;
        }

        var raw = el.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw)) return true;

        if (!Guid.TryParse(raw, out var parsed) || parsed == Guid.Empty)
        {
            error = $"Input '{key}' must be a valid non-empty UUID.";
            return false;
        }

        value = parsed;
        return true;
    }

    internal static bool TryReadNonEmpty(NodeRunContext context, string key, out string text)
    {
        text = string.Empty;
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.String) return false;
        text = (el.GetString() ?? string.Empty).Trim();
        return text.Length > 0;
    }

    internal static string? ReadOptionalString(NodeRunContext context, string key) =>
        TryReadNonEmpty(context, key, out var s) ? s : null;

    /// <summary>
    /// Reads an optional string-or-number enum token from node inputs without silently dropping
    /// non-string values (such as JSON number <c>999</c> or boolean/object) back to defaults.
    /// Absent, null, or blank string yields <c>value = null</c> and returns <c>true</c>.
    /// </summary>
    internal static bool TryReadOptionalEnumToken(NodeRunContext context, string key, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return true;

        if (el.ValueKind == JsonValueKind.String)
        {
            var trimmed = (el.GetString() ?? string.Empty).Trim();
            value = trimmed.Length > 0 ? trimmed : null;
            return true;
        }

        if (el.ValueKind == JsonValueKind.Number)
        {
            value = el.GetRawText();
            return true;
        }

        error = $"Input '{key}' must be a valid string.";
        return false;
    }

    internal static bool ReadOptionalBool(NodeRunContext context, string key, bool fallback = false)
    {
        if (!context.Inputs.TryGetValue(key, out var el)) return fallback;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(el.GetString(), out var b) => b,
            _ => fallback,
        };
    }

    internal static bool TryReadOptionalPositiveInt(NodeRunContext context, string key, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return true;

        int parsed;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out parsed))
        {
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw)) return true;
            if (!int.TryParse(raw, out parsed))
            {
                error = $"Input '{key}' must be a positive integer.";
                return false;
            }
        }
        else
        {
            error = $"Input '{key}' must be a positive integer.";
            return false;
        }

        if (parsed <= 0)
        {
            error = $"Input '{key}' must be greater than 0.";
            return false;
        }

        value = parsed;
        return true;
    }

    internal static IReadOnlyList<string>? ReadOptionalStringArray(NodeRunContext context, string key)
    {
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        if (el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString();
            if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        if (el.ValueKind != JsonValueKind.Array) return null;

        var list = new List<string>(el.GetArrayLength());
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var s = (item.GetString() ?? string.Empty).Trim();
            if (s.Length > 0) list.Add(s);
        }
        return list;
    }
}
