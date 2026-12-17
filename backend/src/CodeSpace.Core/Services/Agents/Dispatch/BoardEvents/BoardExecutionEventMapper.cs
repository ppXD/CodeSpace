using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeSpace.Core.Services.Agents.Dispatch.Ports;
using CodeSpace.Messages.Agents;
using static CodeSpace.Core.Services.Agents.Dispatch.AgentDispatchBoardResultRules;

namespace CodeSpace.Core.Services.Agents.Dispatch.BoardEvents;

public sealed record BoardExecutionEventProjection
{
    public required string EventType { get; init; }
    public string? BodyMd { get; init; }
    public string? Summary { get; init; }
    public string? ProgressMessage { get; init; }
    public string? Reason { get; init; }
    public string? PrUrl { get; init; }
    public string? BranchName { get; init; }
    public int? ChangedFilesCount { get; init; }
    public string? Verification { get; init; }
    public string? ReportedOutcome { get; init; }
    public string? ResultingStatus { get; init; }
    public string? SummarySource { get; init; }
    public bool ReturnToPending { get; init; }
    public bool IsTerminal { get; init; }
    public bool RequiresWaitNotification { get; init; }
    public IReadOnlyList<string> DegradedFields { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 将 WP3 的十类事件映射为看板时间线投影。只读取明确列出的展示字段，不复制原始 result，
/// 防止执行端本地工作区路径进入看板数据。
/// </summary>
public static class BoardExecutionEventMapper
{
    private const string InProgressStatus = "InProgress";
    private const string PendingDispatchStatus = "PendingDispatch";
    private const int MaxUrlLength = 2048;
    private const int MaxBranchNameLength = 512;
    private const int MaxVerificationLength = 4096;
    private const int MaxOutcomeLength = 64;

    public static bool TryMap(BoardExecutionEventEnvelope envelope, out BoardExecutionEventProjection projection)
    {
        projection = null!;
        if (envelope.AgentRunId == Guid.Empty
            || envelope.ExecutionRequestId == Guid.Empty
            || envelope.BoardId == Guid.Empty
            || envelope.CardId == Guid.Empty
            || envelope.AssignmentRevision <= 0
            || envelope.EventSeq <= 0
            || string.IsNullOrWhiteSpace(envelope.EventKind)
            || !IsKnownEventKind(envelope.EventKind))
        {
            return false;
        }

        var degraded = new List<string>();
        var optional = ReadOptionalResult(envelope.Result, degraded);

        var mapped = envelope.EventKind switch
        {
            AgentDispatchEventKinds.Claimed => new BoardExecutionEventProjection
            {
                EventType = envelope.EventKind,
                BodyMd = "任务已认领，等待启动许可。",
                ResultingStatus = InProgressStatus,
                SummarySource = "System",
                DegradedFields = degraded,
            },
            AgentDispatchEventKinds.StartGranted => new BoardExecutionEventProjection
            {
                EventType = envelope.EventKind,
                BodyMd = "已确认启动许可，等待执行端开始运行。",
                ResultingStatus = InProgressStatus,
                SummarySource = "System",
                DegradedFields = degraded,
            },
            AgentDispatchEventKinds.RunStarted => new BoardExecutionEventProjection
            {
                EventType = envelope.EventKind,
                BodyMd = "执行已开始。",
                ResultingStatus = InProgressStatus,
                SummarySource = "System",
                DegradedFields = degraded,
            },
            AgentDispatchEventKinds.ProgressReported => BuildProgress(envelope, degraded),
            AgentDispatchEventKinds.MarkedUncertain => new BoardExecutionEventProjection
            {
                EventType = envelope.EventKind,
                BodyMd = "系统摘要：执行结果待确认，占用保持不变。",
                SummarySource = "SystemFallback",
                DegradedFields = degraded,
            },
            AgentDispatchEventKinds.Delivered => BuildDelivered(envelope, optional, degraded),
            AgentDispatchEventKinds.Failed => BuildTerminal(
                envelope.EventKind,
                envelope.Result,
                "系统摘要：执行失败，执行端未提供原因。",
                optional,
                degraded),
            AgentDispatchEventKinds.Cancelled => BuildTerminal(
                envelope.EventKind,
                envelope.Result,
                "系统摘要：执行已取消，执行端未提供原因。",
                optional,
                degraded),
            AgentDispatchEventKinds.ReleasedBeforeStart => BuildReleased(
                envelope.EventKind,
                envelope.Result,
                "系统摘要：执行端在启动前释放了任务。",
                optional,
                degraded),
            AgentDispatchEventKinds.ForceReleased => BuildReleased(
                envelope.EventKind,
                envelope.Result,
                "系统摘要：管理员强制释放了任务。",
                optional,
                degraded),
            _ => null,
        };

        if (mapped == null) return false;
        projection = mapped;
        return true;
    }

    private static BoardExecutionEventProjection BuildProgress(
        BoardExecutionEventEnvelope envelope,
        List<string> degraded)
    {
        var message = envelope.Progress?.Message?.Trim();
        var fromAgent = !string.IsNullOrEmpty(message);
        return new BoardExecutionEventProjection
        {
            EventType = envelope.EventKind,
            BodyMd = fromAgent ? message! : "系统摘要：执行端报告了进度更新。",
            ProgressMessage = fromAgent ? message : null,
            SummarySource = fromAgent ? "Agent" : "SystemFallback",
            DegradedFields = degraded,
        };
    }

    private static BoardExecutionEventProjection BuildDelivered(
        BoardExecutionEventEnvelope envelope,
        OptionalResultFields optional,
        List<string> degraded)
    {
        var summary = ReadFirstText(envelope.Result, ["summary"], degraded, "summary");
        var fromAgent = !string.IsNullOrEmpty(summary);
        var resolved = fromAgent
            ? summary!
            : "系统摘要：执行端未提供交付摘要，已按成功完成处理。";

        return new BoardExecutionEventProjection
        {
            EventType = envelope.EventKind,
            BodyMd = resolved,
            Summary = resolved,
            SummarySource = fromAgent ? "Agent" : "SystemFallback",
            PrUrl = optional.PrUrl,
            BranchName = optional.BranchName,
            ChangedFilesCount = optional.ChangedFilesCount,
            Verification = optional.Verification,
            ReportedOutcome = optional.ReportedOutcome,
            IsTerminal = true,
            RequiresWaitNotification = true,
            DegradedFields = degraded,
        };
    }

    private static BoardExecutionEventProjection BuildTerminal(
        string eventKind,
        JsonElement? result,
        string fallback,
        OptionalResultFields optional,
        List<string> degraded)
    {
        var summary = ReadFirstText(result, ["summary", "reason", "error"], degraded, "summary");
        var fromAgent = !string.IsNullOrEmpty(summary);
        var resolved = fromAgent ? summary! : fallback;

        return new BoardExecutionEventProjection
        {
            EventType = eventKind,
            BodyMd = resolved,
            Summary = resolved,
            SummarySource = fromAgent ? "Agent" : "SystemFallback",
            PrUrl = optional.PrUrl,
            BranchName = optional.BranchName,
            ChangedFilesCount = optional.ChangedFilesCount,
            Verification = optional.Verification,
            ReportedOutcome = optional.ReportedOutcome,
            ResultingStatus = PendingDispatchStatus,
            ReturnToPending = true,
            IsTerminal = true,
            DegradedFields = degraded,
        };
    }

    private static BoardExecutionEventProjection BuildReleased(
        string eventKind,
        JsonElement? result,
        string fallback,
        OptionalResultFields optional,
        List<string> degraded)
    {
        var reason = ReadFirstText(result, ["reason", "summary", "error"], degraded, "reason");
        var fromAgent = !string.IsNullOrEmpty(reason);
        var resolved = fromAgent ? reason! : fallback;

        return new BoardExecutionEventProjection
        {
            EventType = eventKind,
            BodyMd = resolved,
            Reason = resolved,
            Summary = resolved,
            SummarySource = fromAgent ? "Agent" : "SystemFallback",
            PrUrl = optional.PrUrl,
            BranchName = optional.BranchName,
            ChangedFilesCount = optional.ChangedFilesCount,
            Verification = optional.Verification,
            ReportedOutcome = optional.ReportedOutcome,
            ResultingStatus = PendingDispatchStatus,
            ReturnToPending = true,
            IsTerminal = true,
            DegradedFields = degraded,
        };
    }

    private static bool IsKnownEventKind(string eventKind) => eventKind is
        AgentDispatchEventKinds.Claimed
        or AgentDispatchEventKinds.StartGranted
        or AgentDispatchEventKinds.RunStarted
        or AgentDispatchEventKinds.ProgressReported
        or AgentDispatchEventKinds.MarkedUncertain
        or AgentDispatchEventKinds.Delivered
        or AgentDispatchEventKinds.Failed
        or AgentDispatchEventKinds.Cancelled
        or AgentDispatchEventKinds.ReleasedBeforeStart
        or AgentDispatchEventKinds.ForceReleased;

    private static OptionalResultFields ReadOptionalResult(JsonElement? candidate, List<string> degraded)
    {
        if (candidate is not { } element || element.ValueKind != JsonValueKind.Object)
            return new OptionalResultFields(null, null, null, null, null);
        var result = element;

        var prUrl = ReadOptionalHttpUrl(result, degraded);
        var branchName = ReadOptionalBoundedString(result, ["branchName", "producedBranch"], MaxBranchNameLength,
            "branchName", degraded);
        var changedFilesCount = ReadChangedFilesCount(result, degraded);
        var verification = ReadOptionalBoundedString(result, ["verification"], MaxVerificationLength,
            "verification", degraded);
        var outcome = ReadOptionalBoundedString(result, ["outcome"], MaxOutcomeLength, "outcome", degraded);
        return new OptionalResultFields(prUrl, branchName, changedFilesCount, verification, outcome);
    }

    private static string? ReadOptionalHttpUrl(JsonElement result, List<string> degraded)
    {
        if (!TryGetPropertyIgnoreCase(result, "prUrl", out var property) || property.ValueKind == JsonValueKind.Null)
            return null;
        if (property.ValueKind != JsonValueKind.String)
        {
            degraded.Add("prUrl:invalid");
            return null;
        }

        var raw = property.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        if (raw.Length > MaxUrlLength
            || Encoding.UTF8.GetByteCount(raw) > MaxUrlLength
            || !Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            degraded.Add("prUrl:invalid");
            return null;
        }
        return raw;
    }

    private static string? ReadOptionalBoundedString(JsonElement result, string[] names, int maxLength,
        string field, List<string> degraded)
    {
        if (!TryGetFirstPropertyIgnoreCase(result, names, out var property) || property.ValueKind == JsonValueKind.Null)
            return null;
        if (property.ValueKind != JsonValueKind.String)
        {
            degraded.Add($"{field}:invalid");
            return null;
        }

        var value = property.GetString()?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > maxLength)
        {
            degraded.Add($"{field}:too_long");
            return null;
        }
        return value;
    }

    private static int? ReadChangedFilesCount(JsonElement result, List<string> degraded)
    {
        if (TryGetPropertyIgnoreCase(result, "changedFilesCount", out var property))
        {
            if (property.ValueKind == JsonValueKind.Null) return null;
            if (property.ValueKind == JsonValueKind.Number)
            {
                if (property.TryGetInt32(out var number) && number >= 0) return number;
                if (property.TryGetInt64(out var wide) && wide >= 0)
                {
                    degraded.Add("changedFilesCount:too_large");
                    return null;
                }
                degraded.Add("changedFilesCount:invalid");
                return null;
            }
            if (property.ValueKind == JsonValueKind.String
                && int.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                && parsed >= 0)
            {
                return parsed;
            }
            degraded.Add("changedFilesCount:invalid");
            return null;
        }

        if (TryGetPropertyIgnoreCase(result, "changedFiles", out var changedFiles)
            && changedFiles.ValueKind == JsonValueKind.Array)
        {
            return changedFiles.GetArrayLength();
        }
        return null;
    }

    private static string? ReadFirstText(JsonElement? candidate, string[] names, List<string> degraded,
        string field)
    {
        if (candidate is not { } element || element.ValueKind != JsonValueKind.Object) return null;
        var result = element;

        foreach (var name in names)
        {
            if (!TryGetPropertyIgnoreCase(result, name, out var property) || property.ValueKind == JsonValueKind.Null)
                continue;
            if (property.ValueKind != JsonValueKind.String)
            {
                degraded.Add($"{field}:invalid");
                continue;
            }
            var text = property.GetString()?.Trim();
            if (!string.IsNullOrEmpty(text)) return text;
        }
        return null;
    }

    private static bool TryGetFirstPropertyIgnoreCase(JsonElement element, string[] names, out JsonElement value)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(element, name, out value)) return true;
        }
        value = default;
        return false;
    }

    private sealed record OptionalResultFields(
        string? PrUrl,
        string? BranchName,
        int? ChangedFilesCount,
        string? Verification,
        string? ReportedOutcome);
}
