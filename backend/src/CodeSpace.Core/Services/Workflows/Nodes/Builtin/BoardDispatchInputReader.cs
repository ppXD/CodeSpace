using System.Globalization;
using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Agents;

namespace CodeSpace.Core.Services.Workflows.Nodes.Builtin;

internal static class BoardDispatchInputReader
{
    private static bool TryReadOptionalDateTimeOffset(NodeRunContext context, string key, out DateTimeOffset? value, out string? error)
    {
        value = null;
        error = null;
        if (!context.Inputs.TryGetValue(key, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return true;
        if (el.ValueKind != JsonValueKind.String)
        {
            error = $"Input '{key}' must be an ISO-8601 timestamp string.";
            return false;
        }
        var raw = el.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw)) return true;
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            error = $"Input '{key}' must be a valid ISO-8601 timestamp.";
            return false;
        }
        value = parsed;
        return true;
    }

    internal static bool TryRead(
        NodeRunContext context,
        Guid? assigneeUserId,
        out DispatchBoardCardInput? dispatchInput,
        out string? error)
    {
        dispatchInput = null;
        if (!BoardNodeHelpers.TryEnsureNoSecretsInFields(context,
            ["dispatchMode", "targetAgentInstanceId", "executionRequestId", "dispatchDeadlineAt",
             "dispatchTimeoutSeconds", "commitSha", "acceptanceCriteria", "agentDefinitionId", "harness", "model"], out error))
            return false;

        if (!BoardNodeHelpers.TryReadOptionalEnumToken(context, "dispatchMode", out var rawMode, out error))
            return false;
        if (!BoardNodeHelpers.TryReadOptionalGuid(context, "agentDefinitionId", out var agentDefinitionId, out error, failOnBoundEmpty: true))
            return false;
        if (!BoardNodeHelpers.TryReadOptionalGuid(context, "targetAgentInstanceId", out var targetInstanceId, out error))
            return false;
        if (!BoardNodeHelpers.TryReadOptionalGuid(context, "executionRequestId", out var executionRequestId, out error))
            return false;
        if (!TryReadOptionalDateTimeOffset(context, "dispatchDeadlineAt", out var deadlineAt, out error))
            return false;
        if (!BoardNodeHelpers.TryReadOptionalPositiveInt(context, "dispatchTimeoutSeconds", out var timeoutSeconds, out error))
            return false;

        if (!BoardNodeHelpers.TryReadOptionalString(context, "commitSha", out var commitSha, out error))
            return false;
        if (!BoardNodeHelpers.TryReadOptionalString(context, "acceptanceCriteria", out var acceptanceCriteria, out error))
            return false;
        if (!BoardNodeHelpers.TryReadOptionalString(context, "harness", out var harness, out error))
            return false;
        if (!BoardNodeHelpers.TryReadOptionalString(context, "model", out var model, out error))
            return false;

        if (agentDefinitionId.HasValue)
        {
            if (!string.Equals(rawMode, AgentDispatchTargetModes.Builtin, StringComparison.OrdinalIgnoreCase))
            {
                error = "Input 'agentDefinitionId' requires 'dispatchMode' to be Builtin.";
                return false;
            }
            if (harness != null || model != null)
            {
                error = "Input 'agentDefinitionId' cannot be combined with 'harness' or 'model'.";
                return false;
            }
        }

        var hasWp5DispatchFields = rawMode != null
            || targetInstanceId.HasValue
            || executionRequestId.HasValue
            || deadlineAt.HasValue
            || timeoutSeconds.HasValue
            || commitSha != null
            || acceptanceCriteria != null
            || harness != null
            || model != null;

        if (!hasWp5DispatchFields)
            return true;

        string resolvedMode;
        if (rawMode != null)
        {
            resolvedMode = rawMode;
        }
        else if (targetInstanceId.HasValue)
        {
            resolvedMode = AgentDispatchTargetModes.Instance;
        }
        else if (assigneeUserId.HasValue)
        {
            resolvedMode = AgentDispatchTargetModes.Member;
        }
        else
        {
            error = "Input 'dispatchMode' (Member, Instance, or Builtin) is required when using WP5 dispatch parameters without assigneeUserId or targetAgentInstanceId.";
            return false;
        }

        var isMember = string.Equals(resolvedMode, AgentDispatchTargetModes.Member, StringComparison.OrdinalIgnoreCase);
        dispatchInput = new DispatchBoardCardInput
        {
            TargetMode = resolvedMode,
            TargetUserId = isMember ? assigneeUserId : null,
            TargetAgentInstanceId = targetInstanceId,
            AgentDefinitionId = agentDefinitionId,
            ExecutionRequestId = executionRequestId,
            DispatchDeadlineAt = deadlineAt,
            DispatchTimeoutSeconds = timeoutSeconds,
            CommitSha = commitSha,
            AcceptanceCriteria = acceptanceCriteria,
            Harness = harness,
            Model = model,
        };
        return true;
    }
}
