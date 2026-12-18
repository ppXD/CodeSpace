using System.Globalization;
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

    /// <summary>
    /// Returns true when the raw node definition explicitly bound <paramref name="key"/> to a template
    /// (<c>{{...}}</c>) or structured reference (<c>{"$ref":"..."}</c>), distinguishing an explicitly bound
    /// input that resolved to null/blank from an unconfigured optional field.
    /// </summary>
    internal static bool IsBoundInput(NodeRunContext context, string key) =>
        context.RawInputs.ValueKind == JsonValueKind.Object
        && context.RawInputs.TryGetProperty(key, out var rawEl)
        && VariableResolver.ExtractReferencedPaths(rawEl).Count > 0;

    /// <summary>
    /// Rejects any workflow secret reference (by raw path) or resolved secret value (via
    /// <see cref="NodeRunContext.PersistenceRedactor"/> and scope secrets) in team-visible board fields
    /// BEFORE truncation, normalization, or persistence. Error messages never echo input or secret values.
    /// </summary>
    internal static bool TryEnsureNoSecretsInFields(NodeRunContext context, ReadOnlySpan<string> fieldNames, out string? error)
    {
        var redactor = context.Scope.SecretPaths.Count > 0 || context.Scope.InheritedSecretValues.Count > 0
            ? PersistenceSecretRedactor.Union(context.PersistenceRedactor, PersistenceSecretRedactor.FromScope(context.Scope))
            : context.PersistenceRedactor;

        foreach (var field in fieldNames)
        {
            if (context.Scope.SecretPaths.Count > 0
                && context.RawInputs.ValueKind == JsonValueKind.Object
                && context.RawInputs.TryGetProperty(field, out var rawEl))
            {
                var referenced = VariableResolver.ExtractReferencedPaths(rawEl);
                foreach (var path in referenced)
                {
                    if (context.Scope.SecretPaths.Contains(path))
                    {
                        error = $"Input '{field}' cannot reference or contain workflow secret values because board card data and timeline events are visible to team members.";
                        return false;
                    }
                }
            }

            if (context.Inputs.TryGetValue(field, out var resolvedEl)
                && resolvedEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                && redactor.FoundIn(resolvedEl).Count > 0)
            {
                error = $"Input '{field}' cannot reference or contain workflow secret values because board card data and timeline events are visible to team members.";
                return false;
            }
        }

        error = null;
        return true;
    }

    internal static bool TryReadGuid(NodeRunContext context, string key, out Guid value)
    {
        value = Guid.Empty;
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.String) return false;
        return Guid.TryParse(el.GetString(), out value) && value != Guid.Empty;
    }

    internal static bool TryReadOptionalGuid(
        NodeRunContext context,
        string key,
        out Guid? value,
        out string? error,
        bool failOnBoundEmpty = false)
    {
        value = null;
        error = null;
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (failOnBoundEmpty && IsBoundInput(context, key))
            {
                error = $"Bound input '{key}' resolved to null; expected a valid UUID.";
                return false;
            }
            return true;
        }

        if (el.ValueKind != JsonValueKind.String)
        {
            error = $"Input '{key}' must be a UUID string.";
            return false;
        }

        var raw = el.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            if (failOnBoundEmpty && IsBoundInput(context, key))
            {
                error = $"Bound input '{key}' resolved to an empty value; expected a valid UUID.";
                return false;
            }
            return true;
        }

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

    /// <summary>
    /// Unified optional string reader distinguishing unconfigured/absent inputs from explicitly bound
    /// inputs that resolve to null/blank and rejecting invalid JSON types instead of silently dropping them.
    /// </summary>
    internal static bool TryReadOptionalString(
        NodeRunContext context,
        string key,
        out string? value,
        out string? error,
        bool failOnBoundEmpty = false,
        bool allowIntegralNumber = false,
        bool trim = true,
        bool preserveEmptyString = false)
    {
        value = null;
        error = null;

        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (failOnBoundEmpty && IsBoundInput(context, key))
            {
                error = $"Bound input '{key}' resolved to null; expected a non-empty {(allowIntegralNumber ? "string or integer" : "string")}.";
                return false;
            }
            return true;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString() ?? string.Empty;
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                if (failOnBoundEmpty && IsBoundInput(context, key))
                {
                    error = $"Bound input '{key}' resolved to an empty value; expected a non-empty {(allowIntegralNumber ? "string or integer" : "string")}.";
                    return false;
                }
                if (preserveEmptyString)
                    value = raw;
                return true;
            }

            value = trim ? trimmed : raw;
            return true;
        }

        if (allowIntegralNumber && el.ValueKind == JsonValueKind.Number)
        {
            if (TryFormatIntegralNumber(el, out var formatted))
            {
                value = formatted;
                return true;
            }
            error = $"Input '{key}' must be a string or an integer.";
            return false;
        }

        error = allowIntegralNumber
            ? $"Input '{key}' must be a string or an integer."
            : $"Input '{key}' must be a string.";
        return false;
    }

    internal static bool TryReadOptionalSourceId(NodeRunContext context, string key, out string? value, out string? error) =>
        TryReadOptionalString(
            context,
            key,
            out value,
            out error,
            failOnBoundEmpty: true,
            allowIntegralNumber: true,
            trim: true);

    internal static bool TryReadOptionalHttpUrl(
        NodeRunContext context,
        string key,
        out string? value,
        out string? error,
        bool failOnBoundEmpty = true,
        bool preserveEmptyString = false)
    {
        value = null;
        if (!TryReadOptionalString(
                context,
                key,
                out var raw,
                out error,
                failOnBoundEmpty: failOnBoundEmpty,
                allowIntegralNumber: false,
                trim: true,
                preserveEmptyString: preserveEmptyString))
        {
            return false;
        }

        if (raw == null || raw.Length == 0)
        {
            value = raw;
            return true;
        }

        try
        {
            value = BoardInputRules.OptionalHttpUrl(raw, key);
            return true;
        }
        catch (BoardException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Reads an optional string-or-number enum token from node inputs without silently dropping
    /// non-string values (such as JSON number <c>999</c> or boolean/object) back to defaults.
    /// Absent, unconfigured null, or unconfigured blank string yields <c>value = null</c> and returns <c>true</c>.
    /// </summary>
    internal static bool TryReadOptionalEnumToken(
        NodeRunContext context,
        string key,
        out string? value,
        out string? error,
        bool failOnBoundEmpty = false)
    {
        value = null;
        error = null;
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (failOnBoundEmpty && IsBoundInput(context, key))
            {
                error = $"Bound input '{key}' resolved to null; expected a valid option.";
                return false;
            }
            return true;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            var trimmed = (el.GetString() ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                if (failOnBoundEmpty && IsBoundInput(context, key))
                {
                    error = $"Bound input '{key}' resolved to an empty value; expected a valid option.";
                    return false;
                }
                return true;
            }

            value = trimmed;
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

    internal static bool TryReadOptionalBool(
        NodeRunContext context,
        string key,
        out bool value,
        out string? error,
        bool fallback = false,
        bool failOnBoundEmpty = false)
    {
        value = fallback;
        error = null;

        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (failOnBoundEmpty && IsBoundInput(context, key))
            {
                error = $"Bound input '{key}' resolved to null; expected a boolean.";
                return false;
            }
            return true;
        }

        if (el.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        if (el.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            var trimmed = (el.GetString() ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                if (failOnBoundEmpty && IsBoundInput(context, key))
                {
                    error = $"Bound input '{key}' resolved to an empty value; expected a boolean.";
                    return false;
                }
                return true;
            }

            if (bool.TryParse(trimmed, out value))
                return true;
        }

        error = $"Input '{key}' must be a boolean.";
        return false;
    }

    internal static bool TryReadOptionalPositiveInt(
        NodeRunContext context,
        string key,
        out int? value,
        out string? error,
        bool failOnBoundEmpty = false)
    {
        value = null;
        error = null;
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (failOnBoundEmpty && IsBoundInput(context, key))
            {
                error = $"Bound input '{key}' resolved to null; expected a positive integer.";
                return false;
            }
            return true;
        }

        int parsed;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out parsed))
        {
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                if (failOnBoundEmpty && IsBoundInput(context, key))
                {
                    error = $"Bound input '{key}' resolved to an empty value; expected a positive integer.";
                    return false;
                }
                return true;
            }
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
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

    /// <summary>
    /// Reads an optional array of capability labels (or comma-separated string). Preserves explicit empty
    /// array <c>[]</c> clear semantics while failing the node if any element is non-string or blank, or if
    /// the value is an invalid type or a bound reference that resolved to null/blank.
    /// </summary>
    internal static bool TryReadOptionalLabels(
        NodeRunContext context,
        string key,
        out IReadOnlyList<string>? value,
        out string? error,
        bool failOnBoundEmpty = false)
    {
        value = null;
        error = null;

        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (failOnBoundEmpty && IsBoundInput(context, key))
            {
                error = $"Bound input '{key}' resolved to null; expected an array of strings.";
                return false;
            }
            return true;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                if (failOnBoundEmpty && IsBoundInput(context, key))
                {
                    error = $"Bound input '{key}' resolved to an empty value; expected an array of strings.";
                    return false;
                }
                return true;
            }

            var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
            {
                error = $"Input '{key}' must contain non-empty string labels.";
                return false;
            }

            value = parts;
            return true;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            error = $"Input '{key}' must be an array of strings.";
            return false;
        }

        var count = el.GetArrayLength();
        if (count == 0)
        {
            value = Array.Empty<string>();
            return true;
        }

        var list = new List<string>(count);
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = $"Input '{key}' must contain only non-empty string labels.";
                return false;
            }

            var trimmed = (item.GetString() ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                error = $"Input '{key}' must contain only non-empty string labels.";
                return false;
            }

            list.Add(trimmed);
        }

        value = list;
        return true;
    }

    private static bool TryFormatIntegralNumber(JsonElement el, out string formatted)
    {
        if (el.TryGetInt64(out var signed))
        {
            formatted = signed.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        if (el.TryGetUInt64(out var unsigned))
        {
            formatted = unsigned.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        formatted = string.Empty;
        return false;
    }
}
