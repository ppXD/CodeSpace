using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Handlers.CommandHandlers.Agents;

public sealed class AgentInstanceManagementHandlers(CodeSpaceDbContext db, AgentInstanceAccess access,
    AgentInstanceCredentials credentials, AgentInstanceGrants grants, AgentInstanceProjection projection,
    AgentInstanceTrialStore trials, IAgentInstanceConnectionRegistry connections, TransactionCompletionCallbacks completion,
    IAgentDispatchService dispatches, BoardDispatchLifecycleService boardDispatches) :
    IRequestHandler<ReplaceAgentInstanceLabelsCommand, AgentInstanceDto>,
    IRequestHandler<ReplaceAgentInstanceGrantsCommand, AgentInstanceDto>,
    IRequestHandler<ChangeAgentInstanceStateCommand, AgentInstanceDto>,
    IRequestHandler<SubmitAgentInstanceTrialCommand, AgentInstanceTrialResult>,
    IRequestHandler<RequestAgentRunCancelCommand, AgentDispatchControlResult>,
    IRequestHandler<ForceReleaseAgentRunCommand, AgentDispatchControlResult>
{
    private const int MaxTrialPromptLength = 2000;
    private const string DefaultTrialPrompt =
        "这是一次 CodeSpace 执行端连通性试运行。请调用 codespace_report_run_progress 上报一次进度，然后用简短的一句话回复确认运行成功，不要修改任何文件。";
    private async Task<AgentInstanceDto> SaveAsync(AgentInstance item, CancellationToken ct)
    {
        item.Version++;
        await db.SaveChangesAsync(ct);
        return await projection.GetAsync(item.Id, ct);
    }

    public async Task<AgentInstanceDto> Handle(ReplaceAgentInstanceLabelsCommand r, CancellationToken ct)
    {
        var item = await access.RequireOwnedAsync(r.Id, ct);
        AgentInstanceAccess.EnsureMutable(item, r.Version);
        if (r.Labels == null || r.Labels.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 128)) throw AgentInstanceException.Invalid();
        var desired = r.Labels.Select(s => s.Trim()).ToHashSet(StringComparer.Ordinal);
        var old = await db.AgentInstanceLabel.Where(l => l.TeamId == item.TeamId && l.AgentInstanceId == item.Id).ToListAsync(ct);
        foreach (var row in old) if (!desired.Remove(row.LabelKey)) db.AgentInstanceLabel.Remove(row);
        foreach (var key in desired) db.AgentInstanceLabel.Add(new AgentInstanceLabel
            { TeamId = item.TeamId, AgentInstanceId = item.Id, LabelKey = key });
        return await SaveAsync(item, ct);
    }

    public async Task<AgentInstanceDto> Handle(ReplaceAgentInstanceGrantsCommand r, CancellationToken ct)
    {
        var item = await access.RequireOwnedAsync(r.Id, ct);
        AgentInstanceAccess.EnsureMutable(item, r.Version);
        await grants.ReplaceGrantsAsync(item, r.RepositoryIds, ct);
        return await SaveAsync(item, ct);
    }

    public async Task<AgentInstanceDto> Handle(ChangeAgentInstanceStateCommand r, CancellationToken ct)
    {
        var item = await access.RequireOwnedAsync(r.Id, ct);
        var reason = r.PauseReason ?? "Manual";
        if (r.Action == "pause" && reason is not ("Manual" or "Logout")) throw AgentInstanceException.Invalid();
        var hasAutoAccept = r.AutoAcceptEnabled.HasValue;
        var hasModel = r.Model is not null;
        var hasDisplayName = r.DisplayName is not null;
        var hasDescription = r.Description is not null;
        var hasHostDeviceKey = r.HostDeviceKey is not null;
        var hasRequireLabelMatch = r.RequireLabelMatch.HasValue;
        var hasCapabilitiesSummary = r.CapabilitiesSummary is not null;
        var hasMaxConcurrentRuns = r.MaxConcurrentRuns.HasValue;
        var hasDispatchScope = r.DispatchScope is not null;
        string? normalizedModel = null;
        string? normalizedDisplayName = null;
        string? normalizedDescription = null;
        string? normalizedHostDeviceKey = null;
        string? normalizedProfileSummaryJson = null;
        string? normalizedDispatchScope = null;
        if (r.Action == "settings")
        {
            if (!hasAutoAccept && !hasModel && !hasDisplayName && !hasDescription
                && !hasHostDeviceKey && !hasRequireLabelMatch && !hasCapabilitiesSummary
                && !hasMaxConcurrentRuns && !hasDispatchScope)
                throw AgentInstanceException.Invalid();
            if (hasModel)
            {
                var trimmed = r.Model!.Trim();
                if (trimmed.Length > 128) throw AgentInstanceException.Invalid();
                normalizedModel = trimmed.Length == 0 ? null : trimmed;
            }
            if (hasDisplayName)
                normalizedDisplayName = AgentInstanceProfileMetadata.NormalizeDisplayName(r.DisplayName);
            if (hasDescription)
                normalizedDescription = AgentInstanceProfileMetadata.NormalizeDescription(r.Description);
            if (hasHostDeviceKey)
                normalizedHostDeviceKey = AgentInstanceProfileMetadata.NormalizeHostDeviceKey(r.HostDeviceKey);
            if (hasCapabilitiesSummary)
                normalizedProfileSummaryJson = AgentInstanceProfileMetadata.SerializeSummary(r.CapabilitiesSummary);
            if (hasMaxConcurrentRuns && r.MaxConcurrentRuns!.Value is < AgentInstanceProfileMetadata.MinMaxConcurrentRuns
                or > AgentInstanceProfileMetadata.MaxMaxConcurrentRuns)
                throw AgentInstanceException.Invalid();
            if (hasDispatchScope)
            {
                var trimmed = r.DispatchScope!.Trim();
                if (!AgentInstanceDispatchScopes.IsDefined(trimmed)) throw AgentInstanceException.Invalid();
                normalizedDispatchScope = trimmed;
            }
        }
        var unchanged = r.Action switch
        {
            "pause" => item.LifecycleStatus == "Paused" && (reason == "Logout" || item.PauseReason == reason),
            "resume" => item.LifecycleStatus == "Active",
            "revoke" => item.LifecycleStatus == "Revoked",
            "settings" => item.LifecycleStatus != "Revoked"
                && (!hasAutoAccept || item.AutoAcceptEnabled == r.AutoAcceptEnabled!.Value)
                && (!hasModel || string.Equals(item.Model, normalizedModel, StringComparison.Ordinal))
                && (!hasDisplayName || string.Equals(item.DisplayName, normalizedDisplayName, StringComparison.Ordinal))
                && (!hasDescription || string.Equals(item.Description, normalizedDescription, StringComparison.Ordinal))
                && (!hasHostDeviceKey || string.Equals(item.HostDeviceKey, normalizedHostDeviceKey, StringComparison.Ordinal))
                && (!hasRequireLabelMatch || item.RequireLabelMatch == r.RequireLabelMatch!.Value)
                && (!hasCapabilitiesSummary || AgentInstanceProfileMetadata.SummaryEquals(item.ProfileSummaryJson, normalizedProfileSummaryJson))
                && (!hasMaxConcurrentRuns || item.MaxConcurrentRuns == r.MaxConcurrentRuns!.Value)
                && (!hasDispatchScope || string.Equals(item.DispatchScope, normalizedDispatchScope, StringComparison.Ordinal)),
            _ => false
        };
        if (unchanged && r.Version > 0 && r.Version <= item.Version) return await projection.GetAsync(item.Id, ct);
        AgentInstanceAccess.EnsureMutable(item, r.Version);
        switch (r.Action)
        {
            case "pause":
                item.LifecycleStatus = "Paused";
                item.PauseReason = reason;
                break;
            case "resume":
                item.LifecycleStatus = "Active";
                item.PauseReason = null;
                break;
            case "revoke":
                item.LifecycleStatus = "Revoked";
                item.PauseReason = null;
                await credentials.RevokeAsync(item, ct);
                break;
            case "settings":
                if (hasAutoAccept) item.AutoAcceptEnabled = r.AutoAcceptEnabled!.Value;
                if (hasModel) item.Model = normalizedModel;
                if (hasDisplayName) item.DisplayName = normalizedDisplayName;
                if (hasDescription) item.Description = normalizedDescription;
                if (hasHostDeviceKey) item.HostDeviceKey = normalizedHostDeviceKey;
                if (hasRequireLabelMatch) item.RequireLabelMatch = r.RequireLabelMatch!.Value;
                if (hasCapabilitiesSummary) item.ProfileSummaryJson = normalizedProfileSummaryJson!;
                if (hasMaxConcurrentRuns) item.MaxConcurrentRuns = r.MaxConcurrentRuns!.Value;
                if (hasDispatchScope) item.DispatchScope = normalizedDispatchScope!;
                break;
            default: throw AgentInstanceException.Invalid();
        }
        return await SaveAsync(item, ct);
    }

    public async Task<AgentInstanceTrialResult> Handle(SubmitAgentInstanceTrialCommand r, CancellationToken ct)
    {
        var item = await access.RequireOwnedAsync(r.Id, ct);
        var prompt = string.IsNullOrWhiteSpace(r.Prompt) ? DefaultTrialPrompt : r.Prompt.Trim();
        if (prompt.Length > MaxTrialPromptLength || prompt.Contains('\0')) throw AgentInstanceException.Invalid();

        var trial = await trials.EnqueueAsync(item, prompt, r.RequestId, ct);
        var result = new AgentInstanceTrialResult(trial.ExecutionRequestId, true, trial.ExpiresAt);
        if (trial.AlreadyClaimed) return result;

        if (item.LifecycleStatus != "Active")
            throw AgentInstanceException.Conflict("执行端未处于活跃状态，无法发起试运行。");
        if (!item.AutoAcceptEnabled)
            throw AgentInstanceException.Conflict("请先开启执行端的自动接单后再发起试运行。");

        var activeCount = await boardDispatches.CountActiveDispatchesAsync(item.TeamId, item.Id, ct);
        if (activeCount >= item.MaxConcurrentRuns)
            throw AgentInstanceException.Conflict("执行端并发槽位已满，请等待在途任务完成后再发起试运行。");

        completion.RegisterAfterCommit(_ => trials.PushAsync(trial, async (notice, token) =>
        {
            if (!await connections.TryPushAsync(item.Id, notice, token))
                throw AgentInstanceException.Conflict("执行端当前未建立实时连接，无法派发试运行。");
        }, ct));
        return result;
    }

    public async Task<AgentDispatchControlResult> Handle(RequestAgentRunCancelCommand r, CancellationToken ct)
    {
        var item = await access.RequireOwnedAsync(r.Id, ct);
        await RequireDispatchAsync(item, r.AgentRunId, ct);
        var result = await dispatches.RequestCancelAsync(item.TeamId, r.AgentRunId, ct);
        if (result.Error != null) throw ControlFailure(result.Error);
        return await ControlResultAsync(item.TeamId, r.AgentRunId, "cancel", ct);
    }

    public async Task<AgentDispatchControlResult> Handle(ForceReleaseAgentRunCommand r, CancellationToken ct)
    {
        await access.RequireWriterAsync(ct);
        var item = await AgentInstanceAccess.LockAsync(db, access.TeamId, r.Id, ct) ?? throw AgentInstanceException.Missing();
        await RequireDispatchAsync(item, r.AgentRunId, ct);
        var result = await dispatches.ForceReleaseAsync(item.TeamId, r.AgentRunId, r.Reason, ct);
        if (result.Error != null) throw ControlFailure(result.Error);
        return await ControlResultAsync(item.TeamId, r.AgentRunId, "force-release", ct);
    }

    private async Task RequireDispatchAsync(AgentInstance item, Guid agentRunId, CancellationToken ct)
    {
        var exists = await db.AgentRunDispatch.AsNoTracking().AnyAsync(row =>
            row.TeamId == item.TeamId && row.AgentRunId == agentRunId && row.AgentInstanceId == item.Id, ct);
        if (!exists) throw AgentInstanceException.Missing();
    }

    private async Task<AgentDispatchControlResult> ControlResultAsync(Guid teamId, Guid agentRunId, string action,
        CancellationToken ct)
    {
        var state = await db.AgentRunDispatch.AsNoTracking()
            .Where(row => row.TeamId == teamId && row.AgentRunId == agentRunId)
            .Select(row => row.DispatchState)
            .SingleAsync(ct);
        return new(agentRunId, action, state);
    }

    private static AgentInstanceException ControlFailure(string error) => error switch
    {
        "Forbidden" => AgentInstanceException.Denied(),
        "NotFound" => AgentInstanceException.Missing(),
        _ => AgentInstanceException.Conflict(error == "Conflict"
            ? "当前运行状态不允许该操作。"
            : "运行控制请求未能应用。"),
    };
}
