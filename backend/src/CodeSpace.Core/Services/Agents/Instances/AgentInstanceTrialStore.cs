using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Agents.Instances;

public sealed record TrialEnqueueResult(Guid ExecutionRequestId, DateTimeOffset ExpiresAt, bool AlreadyClaimed = false);

public sealed class AgentInstanceTrialStore(CodeSpaceDbContext db, TimeProvider clock) : IScopedDependency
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

        var trial = new AgentInstanceTrial
        {
            ExecutionRequestId = executionId,
            TeamId = instance.TeamId,
            AgentInstanceId = instance.Id,
            Prompt = prompt,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(5)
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

    public async Task<(AgentInstanceTrial Trial, string? Model)?> LockForClaimAsync(AgentInstanceEligibilityQuery query, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null) return null;
        var instance = await AgentInstanceAccess.LockAsync(db, query.Instance.TeamId, query.Instance.AgentInstanceId, ct);
        if (instance is not { LifecycleStatus: "Active" } || instance.OwnerUserId != query.Instance.OwnerUserId
            || query.Mode == AgentClaimModes.Auto && !instance.AutoAcceptEnabled) return null;
        var trial = await db.AgentInstanceTrial.FromSql($"""
            SELECT * FROM agent_instance_trial
            WHERE team_id = {instance.TeamId} AND agent_instance_id = {instance.Id}
              AND execution_request_id = {query.ExecutionRequestId} AND push_count > 0 AND expires_at > {clock.GetUtcNow()}
            FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        return trial == null ? null : (trial, instance.Model);
    }
}
