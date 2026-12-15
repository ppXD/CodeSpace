using System.Security.Cryptography;
using System.Text.Json;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Authority.Exceptions;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CodeSpace.Core.Handlers.CommandHandlers.Agents;

public sealed class SubmitAgentInstanceTrialCommandHandler(CodeSpaceDbContext db, AgentInstanceAccess access,
    AgentInstancePresencePolicy presence, IExternalAgentRunService runs, IPostCommitActions afterCommit,
    IAgentInstanceConnectionRegistry connections, TimeProvider clock, IConfiguration config)
    : IRequestHandler<SubmitAgentInstanceTrialCommand, AgentInstanceTrialResult>
{
    public async Task<AgentInstanceTrialResult> Handle(SubmitAgentInstanceTrialCommand request, CancellationToken ct)
    {
        if (request.RepositoryId == Guid.Empty || request.RequestId == Guid.Empty) throw AgentInstanceException.Invalid();
        var item = await access.RequireOwnedAsync(request.Id, ct);
        var team = item.TeamId;
        // 同一请求键可能指向不同设备，仅锁设备不能防止这种并发重放。
        var key = $"trial:{team:N}:{request.RequestId:N}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
        var existing = await (from d in db.AgentRunDispatch.AsNoTracking() join r in db.AgentRun on d.AgentRunId equals r.Id
            where d.TeamId == team && d.SourceKind == AgentDispatchSourceKinds.Trial && d.SourceId == request.RequestId
            select new { d.AgentInstanceId, d.ExecutionRequestId, d.AgentRunId, d.DispatchState, r.TaskJson }).SingleOrDefaultAsync(ct);
        if (existing != null)
        {
            if (existing.AgentInstanceId != item.Id || JsonSerializer.Deserialize<AgentTask>(existing.TaskJson, AgentJson.Options)?.RepositoryId != request.RepositoryId)
                throw AgentInstanceException.IdempotencyConflict();
            return new(existing.ExecutionRequestId, existing.AgentRunId, existing.DispatchState, false);
        }
        var last = await db.AgentInstancePresence.Where(p => p.TeamId == team && p.AgentInstanceId == item.Id)
            .Select(p => (DateTimeOffset?)p.LastSeenAt).SingleOrDefaultAsync(ct);
        var now = clock.GetUtcNow();
        if (item.LifecycleStatus != "Active" || AgentInstancePresencePolicy.ConnectionStatus(last, now, presence.Threshold) != "Online")
            throw AgentInstanceException.Conflict("试运行需要在线且活动的执行端。");
        if (!await db.Repository.AnyAsync(r => r.Id == request.RepositoryId && r.DeletedDate == null && r.TeamId == team
            && r.Status == RepositoryStatus.Active, ct)) throw AgentInstanceException.Missing();
        if (!await db.AgentInstanceRepositoryGrant.AnyAsync(g => g.TeamId == team && g.AgentInstanceId == item.Id
            && g.RepositoryId == request.RepositoryId && g.RevokedAt == null, ct)) throw AgentInstanceException.Denied();
        var task = new AgentTask
        {
            Harness = item.Harness, AgentHostType = item.AgentHostType, Model = item.Model, RepositoryId = request.RepositoryId,
            Goal = "仅回复执行端已就绪，不读取或修改仓库，不调用工具。", Autonomy = AgentAutonomyLevel.Confined,
            Permissions = new() { WriteScope = AgentWriteScope.ReadOnly, Network = AgentNetworkAccess.Off },
            Tools = [], ExcludeRepositoryInstructions = true, EnableMcpEndpoint = false, PushProducedBranch = false, TimeoutSeconds = 60
        };
        AgentRun run;
        try { run = await runs.CreateExternalAsync(task, team, new(item.Id, access.UserId), ct); }
        catch (AgentRunAdmissionException) { throw AgentInstanceException.Conflict("当前运行并发已达上限。"); }
        catch (AgentAuthorityDeniedException) { throw AgentInstanceException.Denied(); }
        var deadline = now + config.GetValue("AgentInstances:TrialQueueTimeout", TimeSpan.FromMinutes(5));
        var execution = Guid.NewGuid();
        db.AgentRunDispatch.Add(new AgentRunDispatch
        {
            TeamId = team, AgentRunId = run.Id, AgentInstanceId = item.Id, AgentHostType = item.AgentHostType,
            SourceKind = AgentDispatchSourceKinds.Trial, SourceId = request.RequestId, ExecutionRequestId = execution,
            DispatchState = AgentDispatchStates.Queued, CreatedAt = now, DispatchDeadlineAt = deadline,
            RequestFingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, AgentJson.Options))
        });
        var result = new AgentInstanceTrialResult(execution, run.Id, AgentDispatchStates.Queued, false);
        if (item.AutoAcceptEnabled)
            await afterCommit.RunAfterCommitAsync(async token =>
            {
                var frame = WsEnvelope.Create("WorkAvailable", execution.ToString("N"), new WorkAvailableNotice(execution));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                for (var attempt = 0; attempt < 3 && clock.GetUtcNow() < deadline; attempt++)
                {
                    if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), timeout.Token);
                    if (clock.GetUtcNow() >= deadline) break;
                    if (!await connections.TryPushAsync(item.Id, frame, timeout.Token)) continue;
                    result.Notified = true;
                    break;
                }
            }, ct);
        return result;
    }
}
