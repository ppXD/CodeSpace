using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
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
    AgentInstanceTrialStore trials, IAgentInstanceConnectionRegistry connections, TimeProvider clock) :
    IRequestHandler<ReplaceAgentInstanceLabelsCommand, AgentInstanceDto>,
    IRequestHandler<ReplaceAgentInstanceGrantsCommand, AgentInstanceDto>,
    IRequestHandler<ChangeAgentInstanceStateCommand, AgentInstanceDto>,
    IRequestHandler<SubmitAgentInstanceTrialCommand, AgentInstanceTrialResult>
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
        string? normalizedModel = null;
        if (r.Action == "settings")
        {
            if (!hasAutoAccept && !hasModel) throw AgentInstanceException.Invalid();
            if (hasModel)
            {
                var trimmed = r.Model!.Trim();
                if (trimmed.Length > 128) throw AgentInstanceException.Invalid();
                normalizedModel = trimmed.Length == 0 ? null : trimmed;
            }
        }
        var unchanged = r.Action switch
        {
            "pause" => item.LifecycleStatus == "Paused" && (reason == "Logout" || item.PauseReason == reason),
            "resume" => item.LifecycleStatus == "Active",
            "revoke" => item.LifecycleStatus == "Revoked",
            "settings" => item.LifecycleStatus != "Revoked"
                && (!hasAutoAccept || item.AutoAcceptEnabled == r.AutoAcceptEnabled!.Value)
                && (!hasModel || string.Equals(item.Model, normalizedModel, StringComparison.Ordinal)),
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

        var now = clock.GetUtcNow();
        if (r.RequestId is { } requestId && requestId != Guid.Empty)
        {
            var known = trials.TryFindAndValidate(item.TeamId, item.Id, prompt, requestId, now, out var alreadyClaimed);
            var existing = await (
                from d in db.AgentRunDispatch.AsNoTracking()
                join run in db.AgentRun.AsNoTracking() on d.AgentRunId equals run.Id
                where d.TeamId == item.TeamId
                    && d.SourceKind == AgentDispatchSourceKinds.Trial
                    && d.ExecutionRequestId == requestId
                select new { d.AgentInstanceId, d.DispatchDeadlineAt, run.TaskJson }
            ).FirstOrDefaultAsync(ct);

            if (existing != null)
            {
                var existingTask = JsonSerializer.Deserialize<AgentTask>(existing.TaskJson, AgentJson.Options);
                if (existing.AgentInstanceId != item.Id
                    || existingTask == null
                    || !string.Equals(existingTask.Goal, prompt, StringComparison.Ordinal))
                    throw AgentInstanceException.Conflict("重复的试运行请求参数不一致。");
                return new AgentInstanceTrialResult(requestId, true, existing.DispatchDeadlineAt);
            }
            if (alreadyClaimed && known != null)
                return new AgentInstanceTrialResult(requestId, true, known.ExpiresAt);
        }

        if (item.LifecycleStatus != "Active")
            throw AgentInstanceException.Conflict("执行端未处于活跃状态，无法发起试运行。");
        if (!item.AutoAcceptEnabled)
            throw AgentInstanceException.Conflict("请先开启执行端的自动接单后再发起试运行。");

        var busy = await db.AgentRunDispatch.AsNoTracking().AnyAsync(
            d => d.TeamId == item.TeamId
                && d.AgentInstanceId == item.Id
                && d.LeaseGeneration > 0
                && (d.DispatchState == AgentDispatchStates.Leased
                    || d.DispatchState == AgentDispatchStates.StartGranted
                    || d.DispatchState == AgentDispatchStates.Started
                    || d.DispatchState == AgentDispatchStates.Uncertain),
            ct);
        if (busy)
            throw AgentInstanceException.Conflict("执行端当前正在运行任务，请等待完成后再发起试运行。");

        var enqueued = trials.Enqueue(item.TeamId, item.Id, prompt, r.RequestId, now);
        if (enqueued.AlreadyClaimed)
            return new AgentInstanceTrialResult(enqueued.Trial.ExecutionRequestId, true, enqueued.Trial.ExpiresAt);

        var trial = enqueued.Trial;
        bool dispatched;
        try
        {
            dispatched = await connections.TryPushAsync(
                item.Id,
                WsEnvelope.Create("WorkAvailable", Guid.NewGuid().ToString(), new WorkAvailableNotice(trial.ExecutionRequestId)),
                ct);
        }
        catch
        {
            if (enqueued.Created) trials.TryRemove(trial.ExecutionRequestId);
            throw;
        }
        if (!dispatched)
        {
            if (enqueued.Created) trials.TryRemove(trial.ExecutionRequestId);
            throw AgentInstanceException.Conflict("执行端当前未建立实时连接，无法派发试运行。");
        }
        return new AgentInstanceTrialResult(trial.ExecutionRequestId, dispatched, trial.ExpiresAt);
    }
}
