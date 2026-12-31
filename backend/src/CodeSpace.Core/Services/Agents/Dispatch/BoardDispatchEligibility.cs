using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;

namespace CodeSpace.Core.Services.Agents.Dispatch;

/// <summary>看板分派在资格判定时所需的最小派发快照。</summary>
public sealed record BoardEligibilityAssignment(
    Guid ExecutionRequestId,
    Guid BoardId,
    Guid CardId,
    long AssignmentRevision,
    string DispatchMode,
    Guid? TargetAssigneeUserId,
    Guid? TargetAgentInstanceId,
    DateTimeOffset DispatchDeadlineAt,
    string? CommitSha,
    string? AcceptanceCriteria,
    Guid? TargetAgentPoolId = null,
    string? DispatchSelectorJson = null);

/// <summary>看板卡片上参与资格判定的内容。</summary>
public sealed record BoardEligibilityCard(
    Guid? RepositoryId,
    string LabelsJson,
    string Title,
    string DescriptionMd,
    bool RepositoryVisible);

/// <summary>列表、认领与推送共用的资格输入。查询按页面批量准备状态，认领在锁后重新读取。</summary>
public sealed record BoardEligibilityState(
    AgentInstance Instance,
    BoardEligibilityAssignment Assignment,
    BoardEligibilityCard Card,
    IReadOnlySet<string> InstanceLabels,
    IReadOnlySet<Guid> ActiveRepositoryGrants,
    bool InstanceBusy,
    bool WriterMember,
    bool MemberOfTargetPool = false,
    IReadOnlySet<Guid>? MappedRepositoryIds = null,
    IReadOnlySet<string>? InstanceCapabilities = null);

public sealed record LeastBusyCandidate(
    Guid InstanceId,
    string Harness,
    int ActiveCount,
    int MaxConcurrentRuns,
    DateTimeOffset LastSeenAt);

public sealed record BoardEligibilityVerdict(bool Eligible, string? Reason, DispatchAssignment? Dispatch = null);

/// <summary>
/// 看板任务共用资格规则。手动列表、自动推送与 atomic claim 都走同一入口，区别仅在是否要求自动接单开关。
/// </summary>
public static class BoardDispatchEligibility
{
    public const string Ineligible = "Ineligible";
    public const string Paused = "Paused";
    public const string NotInPool = "NotInPool";
    public const string PoolScopeDisabled = "PoolScopeDisabled";
    public const string LabelMismatch = "LabelMismatch";
    public const string CapabilityMismatch = "CapabilityMismatch";
    public const string RepositoryNotGranted = "RepositoryNotGranted";
    public const string RepositoryNotMapped = "RepositoryNotMapped";
    public const string InstanceBusy = "InstanceBusy";
    public const string Stale = "Stale";

    private const string SkillPrefix = "skill:";
    private const string McpPrefix = "mcp:";

    public static IReadOnlySet<string> ParseCapabilities(string? profileSummaryJson)
    {
        var summary = AgentInstanceProfileMetadata.ParseSummary(profileSummaryJson);
        if (summary is null) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var capabilities = new HashSet<string>(
            summary.SkillNames.Count + summary.McpServerNames.Count,
            StringComparer.OrdinalIgnoreCase);
        foreach (var skill in summary.SkillNames)
        {
            if (!string.IsNullOrWhiteSpace(skill))
                capabilities.Add(SkillPrefix + skill.Trim());
        }
        foreach (var mcp in summary.McpServerNames)
        {
            if (!string.IsNullOrWhiteSpace(mcp))
                capabilities.Add(McpPrefix + mcp.Trim());
        }
        return capabilities;
    }

    public static int CompareLeastBusy(LeastBusyCandidate left, LeastBusyCandidate right, string? preferredHarness)
    {
        var trimmedPreferred = string.IsNullOrWhiteSpace(preferredHarness) ? null : preferredHarness.Trim();
        if (trimmedPreferred is not null)
        {
            var leftPreferred = string.Equals(left.Harness?.Trim(), trimmedPreferred, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            var rightPreferred = string.Equals(right.Harness?.Trim(), trimmedPreferred, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            var preferredCmp = leftPreferred.CompareTo(rightPreferred);
            if (preferredCmp != 0) return preferredCmp;
        }

        // Cross-multiply with long to avoid floating-point rounding drift and int overflow.
        var leftMax = Math.Max(1, left.MaxConcurrentRuns);
        var rightMax = Math.Max(1, right.MaxConcurrentRuns);
        var ratioCmp = ((long)left.ActiveCount * rightMax).CompareTo((long)right.ActiveCount * leftMax);
        if (ratioCmp != 0) return ratioCmp;

        var activeCmp = left.ActiveCount.CompareTo(right.ActiveCount);
        if (activeCmp != 0) return activeCmp;

        var seenCmp = right.LastSeenAt.CompareTo(left.LastSeenAt);
        if (seenCmp != 0) return seenCmp;

        return left.InstanceId.CompareTo(right.InstanceId);
    }

    public static IReadOnlyList<string> ParseLabels(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json) ?? [])
                .Where(label => !string.IsNullOrWhiteSpace(label))
                .Select(label => label.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    public static bool TargetsInstance(BoardEligibilityAssignment assignment, AgentInstance instance) =>
        assignment.DispatchMode switch
        {
            AgentDispatchTargetModes.Instance => assignment.TargetAgentInstanceId == instance.Id
                && (assignment.TargetAssigneeUserId == null
                    || assignment.TargetAssigneeUserId == instance.OwnerUserId),
            AgentDispatchTargetModes.Member => assignment.TargetAgentInstanceId == null
                && assignment.TargetAssigneeUserId != null
                && assignment.TargetAssigneeUserId == instance.OwnerUserId,
            AgentDispatchTargetModes.Pool => assignment.TargetAgentPoolId != null
                && assignment.TargetAgentInstanceId == null
                && assignment.TargetAssigneeUserId == null,
            _ => false
        };

    public static bool TargetsInstance(BoardDispatchView view, AgentInstance instance) =>
        TargetsInstance(ToAssignment(view), instance);

    public static BoardEligibilityAssignment ToAssignment(BoardDispatchView view) => new(
        view.ExecutionRequestId,
        view.BoardId,
        view.CardId,
        view.AssignmentRevision,
        view.DispatchMode,
        view.TargetAssigneeUserId,
        view.TargetAgentInstanceId,
        view.DispatchDeadlineAt,
        view.CommitSha,
        view.AcceptanceCriteria,
        view.TargetAgentPoolId,
        view.DispatchSelectorJson);

    public static BoardEligibilityVerdict Evaluate(BoardEligibilityState state, string claimMode,
        DateTimeOffset now, bool forClaim)
    {
        if (claimMode is not (AgentClaimModes.Auto or AgentClaimModes.Manual))
            return Not(Ineligible);
        if (!state.WriterMember || !TargetsInstance(state.Assignment, state.Instance))
            return Not(Ineligible);
        if (state.Instance.LifecycleStatus != "Active")
            return Not(!forClaim && state.Instance.LifecycleStatus == "Paused" ? Paused : Ineligible);
        if (claimMode == AgentClaimModes.Auto && !state.Instance.AutoAcceptEnabled)
            return Not(Ineligible);
        if (state.Assignment.DispatchDeadlineAt <= now)
            return Not(Stale);

        var isPool = state.Assignment.DispatchMode == AgentDispatchTargetModes.Pool;
        if (isPool)
        {
            if (!state.MemberOfTargetPool)
                return Not(NotInPool);
            if (state.Instance.DispatchScope != AgentInstanceDispatchScopes.TeamPool)
                return Not(PoolScopeDisabled);
        }

        var selector = BoardDispatchSelector.Parse(state.Assignment.DispatchSelectorJson);
        var effectiveLabels = MergeLabels(ParseLabels(state.Card.LabelsJson), selector?.RequiredLabels);
        if (effectiveLabels.Count == 0)
        {
            if (state.Instance.RequireLabelMatch
                && state.Assignment.DispatchMode is AgentDispatchTargetModes.Member or AgentDispatchTargetModes.Pool)
                return Not(LabelMismatch);
        }
        else
        {
            var instanceLabels = state.InstanceLabels.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (effectiveLabels.Any(label => !instanceLabels.Contains(label)))
                return Not(LabelMismatch);
        }

        if (selector?.RequiredCapabilities is { Count: > 0 } requiredCapabilities)
        {
            var rawCapabilities = state.InstanceCapabilities ?? ParseCapabilities(state.Instance.ProfileSummaryJson);
            var capabilities = rawCapabilities is HashSet<string> set && Equals(set.Comparer, StringComparer.OrdinalIgnoreCase)
                ? set
                : rawCapabilities.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (requiredCapabilities.Any(req => !HasCapability(capabilities, req)))
                return Not(CapabilityMismatch);
        }

        if (state.Card.RepositoryId is { } repositoryId)
        {
            if (!state.Card.RepositoryVisible || !state.ActiveRepositoryGrants.Contains(repositoryId))
                return Not(RepositoryNotGranted);

            if (isPool)
            {
                if (state.MappedRepositoryIds is null || !state.MappedRepositoryIds.Contains(repositoryId))
                    return Not(RepositoryNotMapped);
            }
            else if (state.MappedRepositoryIds is not null && !state.MappedRepositoryIds.Contains(repositoryId))
            {
                return Not(RepositoryNotMapped);
            }
        }

        if (state.InstanceBusy)
            return Not(InstanceBusy);

        var goal = string.IsNullOrWhiteSpace(state.Card.DescriptionMd) ? state.Card.Title : state.Card.DescriptionMd;
        var task = new AgentTask
        {
            Goal = goal,
            DisplayTitle = state.Card.Title,
            RepositoryId = state.Card.RepositoryId,
            Harness = state.Instance.Harness,
            AgentHostType = state.Instance.AgentHostType,
            Model = state.Instance.Model,
            ExecutionRequestId = state.Assignment.ExecutionRequestId,
            BoardCardId = state.Assignment.CardId,
            BoardId = state.Assignment.BoardId,
            AssignmentRevision = state.Assignment.AssignmentRevision,
            CommitSha = state.Assignment.CommitSha,
            AcceptanceCriteria = state.Assignment.AcceptanceCriteria
        };
        return new(true, null, new DispatchAssignment(
            AgentDispatchSourceKinds.BoardCard,
            state.Assignment.CardId,
            state.Assignment.BoardId,
            state.Assignment.AssignmentRevision,
            task,
            state.Assignment.DispatchDeadlineAt));
    }

    private static List<string> MergeLabels(IReadOnlyList<string> cardLabels, IReadOnlyList<string>? selectorLabels)
    {
        var merged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var label in cardLabels)
            merged.Add(label);
        if (selectorLabels is not null)
        {
            foreach (var label in selectorLabels)
            {
                if (!string.IsNullOrWhiteSpace(label))
                    merged.Add(label.Trim().ToLowerInvariant());
            }
        }
        return merged.ToList();
    }

    private static bool HasCapability(HashSet<string> capabilities, string? rawRequired)
    {
        if (string.IsNullOrWhiteSpace(rawRequired)) return false;
        var required = rawRequired.Trim();
        if (required.StartsWith(SkillPrefix, StringComparison.OrdinalIgnoreCase))
            return required.Length > SkillPrefix.Length && capabilities.Contains(required);
        if (required.StartsWith(McpPrefix, StringComparison.OrdinalIgnoreCase))
            return required.Length > McpPrefix.Length && capabilities.Contains(required);

        return capabilities.Contains(required)
            || capabilities.Contains(SkillPrefix + required)
            || capabilities.Contains(McpPrefix + required);
    }

    private static BoardEligibilityVerdict Not(string reason) => new(false, reason);
}

/// <summary>
/// 个人看板待办的升序游标。游标显式绑定团队、账号、执行端和看板筛选，跨条件复用返回参数错误。
/// </summary>
internal static class BoardTaskCursor
{
    public static string Encode(Guid teamId, Guid userId, Guid instanceId, Guid? boardId,
        DateTimeOffset createdDate, Guid cardId)
    {
        var board = boardId?.ToString("N") ?? "-";
        var raw = FormattableString.Invariant(
            $"v1:{teamId:N}:{userId:N}:{instanceId:N}:{board}:{createdDate.UtcTicks}:{cardId:N}");
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(raw));
    }

    public static (DateTimeOffset CreatedDate, Guid CardId)? Decode(string? cursor,
        Guid teamId, Guid userId, Guid instanceId, Guid? boardId)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;

        string raw;
        try
        {
            raw = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor.Trim()));
        }
        catch (Exception error) when (error is FormatException or ArgumentException)
        {
            throw AgentInstanceException.Invalid();
        }

        var parts = raw.Split(':');
        if (parts.Length != 7 || parts[0] != "v1"
            || !Guid.TryParseExact(parts[1], "N", out var team) || team != teamId
            || !Guid.TryParseExact(parts[2], "N", out var user) || user != userId
            || !Guid.TryParseExact(parts[3], "N", out var instance) || instance != instanceId
            || !string.Equals(parts[4], boardId?.ToString("N") ?? "-", StringComparison.Ordinal)
            || !long.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks < 0 || ticks > DateTimeOffset.MaxValue.Ticks
            || !Guid.TryParseExact(parts[6], "N", out var cardId))
            throw AgentInstanceException.Invalid();

        try
        {
            return (new DateTimeOffset(ticks, TimeSpan.Zero), cardId);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw AgentInstanceException.Invalid();
        }
    }
}
