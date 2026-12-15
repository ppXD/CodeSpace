using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed partial class AgentDispatchService
{
    public async Task<int> ExpireTrialsAsync(CancellationToken ct)
    {
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var now = await NowAsync(db, ct);
        var due = await db.AgentRunDispatch.AsNoTracking().Where(d => d.SourceKind == AgentDispatchSourceKinds.Trial
            && d.AgentInstanceId != null && d.DispatchState == AgentDispatchStates.Queued && d.LeaseGeneration == 0
            && d.DispatchDeadlineAt <= now).OrderBy(d => d.DispatchDeadlineAt).ThenBy(d => d.AgentRunId)
            .Select(d => new { d.TeamId, d.AgentRunId }).Take(100).ToListAsync(ct);
        var expired = 0;
        foreach (var row in due)
        {
            if (await WithLockAsync(row.TeamId, row.AgentRunId, false, async locked =>
            {
                var d = locked.Dispatch;
                if (d.SourceKind != AgentDispatchSourceKinds.Trial || d.DispatchState != AgentDispatchStates.Queued
                    || d.LeaseGeneration != 0 || d.DispatchDeadlineAt > locked.Now || locked.Run.Status != AgentRunStatus.Queued) return false;
                await locked.CancelAsync(AgentDispatchEventKinds.Cancelled, "试运行等待领取超时。", ct);
                return true;
            }, ct)) expired++;
        }
        return expired;
    }
}
