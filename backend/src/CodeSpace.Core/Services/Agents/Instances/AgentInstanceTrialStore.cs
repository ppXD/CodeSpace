using System.Security.Cryptography;
using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Agents.Instances;

public sealed record TrialEnqueueResult(Guid ExecutionRequestId, DateTimeOffset ExpiresAt, bool AlreadyClaimed = false);

public enum TrialClaimResolutionKind
{
    Miss,
    Matched,
    Rejected
}

public sealed record TrialClaimResolution(TrialClaimResolutionKind Kind, AgentInstanceTrial? Trial = null,
    AgentInstance? Instance = null, string? Error = null)
{
    public static TrialClaimResolution Miss() => new(TrialClaimResolutionKind.Miss);

    public static TrialClaimResolution Matched(AgentInstanceTrial trial, AgentInstance instance) =>
        new(TrialClaimResolutionKind.Matched, trial, instance);

    public static TrialClaimResolution Rejected(string error) =>
        new(TrialClaimResolutionKind.Rejected, Error: error);
}

public sealed class AgentInstanceTrialStore(CodeSpaceDbContext db, TimeProvider clock,
    AgentDispatchRequestIdentityStore identities) : IScopedDependency
{
    private const int MaxPendingEntries = 500;
    private const string ParameterConflict = "重复的试运行请求参数不一致。";

    public async Task<TrialEnqueueResult> EnqueueAsync(AgentInstance instance, string prompt, Guid? requestId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("试运行入队需要事务。");
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('codespace.agent_instance_trial'))", ct);
        var now = clock.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        await db.AgentInstanceTrial.Where(row => row.ExpiresAt <= now || row.PushCount == 0).ExecuteDeleteAsync(ct);
        var executionId = requestId is { } id && id != Guid.Empty ? id : Guid.NewGuid();
        var pending = await db.AgentInstanceTrial.FromSql($"SELECT * FROM agent_instance_trial WHERE execution_request_id = {executionId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (pending != null)
        {
            var identity = await identities.GetAsync(executionId, ct);
            if (identity != null && (identity.TeamId != instance.TeamId
                || identity.SourceKind != AgentDispatchSourceKinds.Trial
                || identity.SourceId != executionId))
                throw AgentInstanceException.Conflict(ParameterConflict);
            if (identity == null)
            {
                var pendingReservation = await identities.ReserveAsync(instance.TeamId, executionId,
                    AgentDispatchSourceKinds.Trial, executionId, null, ct, pending.RequestFingerprint);
                if (pendingReservation.Error != null)
                    throw AgentInstanceException.Conflict(ParameterConflict);
            }
            if (pending.TeamId != instance.TeamId || pending.AgentInstanceId != instance.Id || pending.Prompt != prompt)
                throw AgentInstanceException.Conflict(ParameterConflict);
            pending.PushCount++;
            return new(executionId, pending.ExpiresAt);
        }

        var claimed = await (from dispatch in db.AgentRunDispatch.AsNoTracking()
            join run in db.AgentRun.AsNoTracking() on dispatch.AgentRunId equals run.Id
            where dispatch.SourceKind == AgentDispatchSourceKinds.Trial && dispatch.ExecutionRequestId == executionId
            select new
            {
                dispatch.DispatchDeadlineAt,
                TaskJson = dispatch.TeamId == instance.TeamId && dispatch.AgentInstanceId == instance.Id ? run.TaskJson : null
            }).FirstOrDefaultAsync(ct);
        if (claimed != null)
        {
            if (claimed.TaskJson == null || JsonSerializer.Deserialize<AgentTask>(claimed.TaskJson, AgentJson.Options)?.Goal != prompt)
                throw AgentInstanceException.Conflict(ParameterConflict);
            return new(executionId, claimed.DispatchDeadlineAt, AlreadyClaimed: true);
        }

        if (await db.AgentInstanceTrial.CountAsync(ct) >= MaxPendingEntries)
            throw AgentInstanceException.Conflict("当前试运行队列已满，请稍后再试。");

        var requestFingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            teamId = instance.TeamId,
            agentInstanceId = instance.Id,
            prompt
        }, AgentJson.Options));
        var reserved = await identities.ReserveAsync(instance.TeamId, executionId, AgentDispatchSourceKinds.Trial,
            executionId, null, ct, requestFingerprint);
        if (reserved.Error != null)
            throw AgentInstanceException.Conflict("执行请求号已被其他任务占用，请刷新后重试。");

        // 待领取行可能已清理或因推送失败被删除，只有请求登记时间不会随重试变化。
        var expiresAt = reserved.CreatedAt.AddMinutes(5);
        if (expiresAt <= now)
            throw AgentInstanceException.Conflict("试运行请求已过期，请使用新的请求号。");

        var trial = new AgentInstanceTrial
        {
            ExecutionRequestId = executionId,
            TeamId = instance.TeamId,
            AgentInstanceId = instance.Id,
            Prompt = prompt,
            RequestFingerprint = requestFingerprint,
            CreatedAt = reserved.CreatedAt,
            ExpiresAt = expiresAt
        };
        db.AgentInstanceTrial.Add(trial);
        return new(executionId, trial.ExpiresAt);
    }

    public async Task ReplayAsync(AuthenticatedAgentInstance instance, Func<WsEnvelope, CancellationToken, Task> send,
        CancellationToken ct)
    {
        if (!instance.CanClaim || !instance.AutoAcceptEnabled) return;
        var pending = db.AgentInstanceTrial.Where(row => row.TeamId == instance.TeamId
            && row.AgentInstanceId == instance.AgentInstanceId && row.PushCount > 0);
        var trials = await pending.Where(row => row.ExpiresAt > clock.GetUtcNow())
            .OrderBy(row => row.CreatedAt).ThenBy(row => row.ExecutionRequestId)
            .Select(row => new TrialEnqueueResult(row.ExecutionRequestId, row.ExpiresAt, false)).ToListAsync(ct);
        foreach (var trial in trials)
        {
            var reserved = await pending.Where(row => row.ExecutionRequestId == trial.ExecutionRequestId
                    && row.ExpiresAt == trial.ExpiresAt && row.ExpiresAt > clock.GetUtcNow())
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.PushCount, row => row.PushCount + 1), ct);
            if (reserved != 0) await PushAsync(trial, send, ct);
        }
    }

    public async Task PushAsync(TrialEnqueueResult trial, Func<WsEnvelope, CancellationToken, Task> send, CancellationToken ct)
    {
        try
        {
            var notice = WsEnvelope.Create("WorkAvailable", Guid.NewGuid().ToString(), new WorkAvailableNotice(trial.ExecutionRequestId));
            await send(notice, ct);
        }
        catch
        {
            await RemoveFailedPushAsync(trial);
            throw;
        }
    }

    private async Task RemoveFailedPushAsync(TrialEnqueueResult trial)
    {
        var pending = db.AgentInstanceTrial.Where(row => row.ExecutionRequestId == trial.ExecutionRequestId && row.ExpiresAt == trial.ExpiresAt);
        await pending.Where(row => row.PushCount > 0).ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.PushCount, row => row.PushCount - 1), CancellationToken.None);
        await pending.Where(row => row.PushCount == 0).ExecuteDeleteAsync(CancellationToken.None);
    }

    /// <summary>
    /// 认领前区分 Trial 命中、明确拒绝和真正未命中。拒绝与真正未命中分离，避免失效或越权的 Trial 回退到看板路径。
    /// </summary>
    public async Task<TrialClaimResolution> ResolveClaimAsync(AgentInstanceEligibilityQuery query, CancellationToken ct)
    {
        if (query.ExecutionRequestId == Guid.Empty || query.Instance.AgentInstanceId == Guid.Empty
            || query.Instance.TeamId == Guid.Empty)
            return TrialClaimResolution.Rejected("Ineligible");
        if (db.Database.CurrentTransaction == null)
            return TrialClaimResolution.Rejected("Ineligible");

        var instance = await AgentInstanceAccess.LockAsync(db, query.Instance.TeamId, query.Instance.AgentInstanceId, ct);
        if (instance == null || instance.OwnerUserId != query.Instance.OwnerUserId)
            return TrialClaimResolution.Rejected("Ineligible");

        var trial = await db.AgentInstanceTrial.FromSql($"""
            SELECT * FROM agent_instance_trial
            WHERE execution_request_id = {query.ExecutionRequestId}
            FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        var identity = await identities.GetAsync(query.ExecutionRequestId, ct);

        if (trial != null)
        {
            if (identity != null && (identity.TeamId != instance.TeamId
                || identity.SourceKind != AgentDispatchSourceKinds.Trial
                || identity.SourceId != query.ExecutionRequestId))
                return TrialClaimResolution.Rejected("Conflict");
            if (instance.LifecycleStatus != "Active"
                || instance.AgentHostType is not (AgentHostTypes.Client or AgentHostTypes.Cloud)
                || query.Mode is not (AgentClaimModes.Auto or AgentClaimModes.Manual)
                || query.Mode == AgentClaimModes.Auto && !instance.AutoAcceptEnabled
                || trial.TeamId != instance.TeamId
                || trial.AgentInstanceId != instance.Id
                || trial.PushCount <= 0
                || trial.ExpiresAt <= clock.GetUtcNow())
                return TrialClaimResolution.Rejected("Ineligible");
            return TrialClaimResolution.Matched(trial, instance);
        }

        if (identity == null)
        {
            var claimedTrial = await db.AgentRunDispatch.AsNoTracking().AnyAsync(row =>
                row.SourceKind == AgentDispatchSourceKinds.Trial
                && row.ExecutionRequestId == query.ExecutionRequestId, ct);
            return claimedTrial
                ? TrialClaimResolution.Rejected("AlreadyClaimed")
                : TrialClaimResolution.Miss();
        }
        if (identity.SourceKind == AgentDispatchSourceKinds.BoardCard)
            return TrialClaimResolution.Miss();
        if (identity.SourceKind != AgentDispatchSourceKinds.Trial
            || identity.TeamId != instance.TeamId
            || identity.SourceId != query.ExecutionRequestId)
            return TrialClaimResolution.Rejected("Ineligible");

        var alreadyClaimed = await db.AgentRunDispatch.AsNoTracking().AnyAsync(row =>
            row.TeamId == instance.TeamId
            && row.SourceKind == AgentDispatchSourceKinds.Trial
            && row.ExecutionRequestId == query.ExecutionRequestId, ct);
        return TrialClaimResolution.Rejected(alreadyClaimed ? "AlreadyClaimed" : "Ineligible");
    }

    public async Task<(AgentInstanceTrial Trial, string? Model)?> LockForClaimAsync(AgentInstanceEligibilityQuery query, CancellationToken ct)
    {
        var resolution = await ResolveClaimAsync(query, ct);
        return resolution.Kind == TrialClaimResolutionKind.Matched
            ? (resolution.Trial!, resolution.Instance!.Model)
            : null;
    }
}
