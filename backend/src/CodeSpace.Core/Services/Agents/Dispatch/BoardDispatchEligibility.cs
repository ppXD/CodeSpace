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
    string? AcceptanceCriteria);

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
    bool WriterMember);

public sealed record BoardEligibilityVerdict(bool Eligible, string? Reason, DispatchAssignment? Dispatch = null);

/// <summary>
/// 看板任务共用资格规则。手动列表、自动推送与 atomic claim 都走同一入口，区别仅在是否要求自动接单开关。
/// </summary>
public static class BoardDispatchEligibility
{
    public const string Ineligible = "Ineligible";
    public const string Paused = "Paused";
    public const string LabelMismatch = "LabelMismatch";
    public const string RepositoryNotGranted = "RepositoryNotGranted";
    public const string InstanceBusy = "InstanceBusy";
    public const string Stale = "Stale";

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
        view.AcceptanceCriteria);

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

        var cardLabels = ParseLabels(state.Card.LabelsJson);
        if (cardLabels.Count == 0)
        {
            if (state.Assignment.DispatchMode == AgentDispatchTargetModes.Member
                && state.Instance.RequireLabelMatch)
                return Not(LabelMismatch);
        }
        else
        {
            var instanceLabels = state.InstanceLabels.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (cardLabels.Any(label => !instanceLabels.Contains(label)))
                return Not(LabelMismatch);
        }

        if (state.Card.RepositoryId is { } repositoryId
            && (!state.Card.RepositoryVisible || !state.ActiveRepositoryGrants.Contains(repositoryId)))
            return Not(RepositoryNotGranted);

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
