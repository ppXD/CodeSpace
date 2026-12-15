using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Agents.Instances;

public sealed class AgentInstanceAssignmentReader(CodeSpaceDbContext db) : IAgentInstanceAssignmentReader, IScopedDependency
{
    public async Task<AgentInstanceAssignment?> ReadAsync(Guid teamId, Guid executionRequestId, CancellationToken ct)
    {
        // 看板尚未提供可信任务投影；只接受服务端已持久化且尚未领取的试运行。
        var matches = await (from d in db.AgentRunDispatch.AsNoTracking()
            join r in db.AgentRun on d.AgentRunId equals r.Id
            join i in db.AgentInstance on r.AgentInstanceId equals (Guid?)i.Id
            where d.TeamId == teamId && i.TeamId == teamId && r.TeamId == teamId && d.ExecutionRequestId == executionRequestId
                && d.SourceKind == AgentDispatchSourceKinds.Trial && d.DispatchState == AgentDispatchStates.Queued
                && d.LeaseGeneration == 0 && d.CancelRequestedAt == null && r.Status == AgentRunStatus.Queued
                && d.AgentInstanceId == i.Id && i.OwnerUserId != null
            select new { i.Id, i.OwnerUserId, r.TaskJson, d.SourceId, d.AgentRunId, d.DispatchDeadlineAt }).Take(2).ToListAsync(ct);
        if (matches.Count != 1) return null;
        var row = matches[0];
        var task = JsonSerializer.Deserialize<AgentTask>(row.TaskJson, AgentJson.Options);
        if (task?.RepositoryId is not Guid repository) return null;
        return new(row.Id, row.OwnerUserId!.Value, repository, [],
            new(AgentDispatchSourceKinds.Trial, row.SourceId, null, null, task, row.DispatchDeadlineAt), row.AgentRunId);
    }
}
