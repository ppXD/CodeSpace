using System.Text.Json;
using Autofac;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents.Dispatch.Ports;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;
using States = CodeSpace.Messages.Agents.AgentDispatchStates;
using Events = CodeSpace.Messages.Agents.AgentDispatchEventKinds;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed record DispatchSweepSummary(int Released, int Uncertain);

public sealed class AgentDispatchOutboxService(ILifetimeScope owner, AgentDispatchService dispatch) : IScopedDependency
{
    public async Task<DispatchSweepSummary> SweepExpiredLeasesAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var expired = await db.AgentRunDispatch.Where(row => row.LeaseExpiresAt <= DateTimeOffset.UtcNow &&
                (row.DispatchState == States.Leased || row.DispatchState == States.StartGranted || row.DispatchState == States.Started))
            .OrderBy(row => row.LeaseExpiresAt).Select(row => new { row.TeamId, row.AgentRunId }).ToListAsync(cancellationToken);
        var released = 0;
        var uncertain = 0;
        foreach (var row in expired)
        {
            var outcome = await dispatch.ExpireAsync(row.TeamId, row.AgentRunId, cancellationToken);
            if (outcome == Events.ReleasedBeforeStart) released++;
            if (outcome == Events.MarkedUncertain) uncertain++;
        }
        return new(released, uncertain);
    }

    public async Task<int> DeliverPendingBoardEventsAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var pending = await db.AgentRunDispatch.AsNoTracking().Where(row => row.SourceKind == AgentDispatchSourceKinds.BoardCard
                && db.AgentRunDispatchEvent.Any(item => item.AgentRunId == row.AgentRunId && item.DeliveredAt == null))
            .OrderBy(row => row.AgentRunId).ToListAsync(cancellationToken);
        var delivered = 0;
        foreach (var row in pending)
        {
            await using var deliveryScope = owner.BeginLifetimeScope();
            var store = deliveryScope.Resolve<CodeSpaceDbContext>();
            var sink = deliveryScope.Resolve<IBoardExecutionEventSink>();
            await using var transaction = await store.Database.BeginTransactionAsync(cancellationToken);
            var events = await store.AgentRunDispatchEvent.FromSql($"""
                SELECT * FROM agent_run_dispatch_event WHERE agent_run_id = {row.AgentRunId} AND delivered_at IS NULL
                ORDER BY event_seq FOR UPDATE
                """).ToListAsync(cancellationToken);
            foreach (var item in events)
            {
                var snapshot = JsonSerializer.Deserialize<AgentDispatchService.EventSnapshot>(item.PayloadJson, AgentJson.Options)!;
                var envelope = new BoardExecutionEventEnvelope(row.ExecutionRequestId, row.BoardId!.Value, row.SourceId,
                    row.AssignmentRevision!.Value, row.AgentRunId, row.AgentHostType, row.AgentInstanceId, item.EventSeq,
                    item.EventKind, item.CreatedAt, snapshot.DispatchState, snapshot.RunStatus, snapshot.Progress, snapshot.Result);
                if (!(await sink.DeliverAsync(envelope, cancellationToken)).Delivered) break;
                item.DeliveredAt = DateTimeOffset.UtcNow;
                delivered++;
            }
            await store.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return delivered;
    }
}

public sealed partial class AgentDispatchService
{
    internal Task<string?> ExpireAsync(Guid teamId, Guid runId, CancellationToken cancellationToken) =>
        WithLockAsync<string?>(teamId, runId, null, async locked =>
        {
            var row = locked.Dispatch;
            if (row.LeaseExpiresAt == null || row.LeaseExpiresAt > locked.Now) return null;
            if (row.DispatchState == States.Leased && row.StartGrantedAt == null)
            {
                await locked.CancelAsync(Events.ReleasedBeforeStart, "Lease expired", cancellationToken);
                return Events.ReleasedBeforeStart;
            }
            if (row.DispatchState is not (States.StartGranted or States.Started)) return null;
            row.DispatchState = States.Uncertain;
            await locked.AppendAsync(Events.MarkedUncertain, cancellationToken);
            return Events.MarkedUncertain;
        }, cancellationToken);
}
