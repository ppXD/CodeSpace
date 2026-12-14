using System.Text.Json;
using Autofac;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch.Ports;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using States = CodeSpace.Messages.Agents.AgentDispatchStates;
using Events = CodeSpace.Messages.Agents.AgentDispatchEventKinds;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed record DispatchSweepSummary(int Released, int Uncertain);

public sealed class AgentDispatchOutboxService(ILifetimeScope owner, AgentDispatchService dispatch,
    ILogger<AgentDispatchOutboxService> logger) : IScopedDependency
{
    public async Task<DispatchSweepSummary> SweepExpiredLeasesAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var expired = await db.AgentRunDispatch.Where(row => row.LeaseExpiresAt <= DateTimeOffset.UtcNow &&
                (row.DispatchState == States.Leased || row.DispatchState == States.StartGranted || row.DispatchState == States.Started))
            .OrderBy(row => row.LeaseExpiresAt).ThenBy(row => row.AgentRunId).Take(100)
            .Select(row => new { row.TeamId, row.AgentRunId }).ToListAsync(cancellationToken);
        var released = 0;
        var uncertain = 0;
        foreach (var row in expired)
        {
            try
            {
                var outcome = await dispatch.ExpireAsync(row.TeamId, row.AgentRunId, cancellationToken);
                if (outcome == Events.ReleasedBeforeStart) released++;
                if (outcome == Events.MarkedUncertain) uncertain++;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogError(error, "Lease expiry failed for run {AgentRunId}", row.AgentRunId);
            }
        }
        return new(released, uncertain);
    }

    public async Task<int> DeliverPendingBoardEventsAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var heads = db.AgentRunDispatchEvent.Where(item => item.RequiresDelivery && item.DeliveredAt == null)
            .GroupBy(item => item.AgentRunId).Select(group => new
            {
                RunId = group.Key,
                FirstSeq = group.Min(item => item.EventSeq),
                OldestPendingAt = group.Min(item => item.CreatedAt)
            });
        var pending = await (from row in db.AgentRunDispatch.AsNoTracking()
            join head in heads on row.AgentRunId equals head.RunId
            where row.SourceKind == AgentDispatchSourceKinds.BoardCard
            orderby head.OldestPendingAt, row.AgentRunId
            select new { Dispatch = row, head.FirstSeq }).Take(100).ToListAsync(cancellationToken);
        var delivered = 0;
        foreach (var row in pending)
        {
            try
            {
                delivered += await DeliverRunAsync(row.Dispatch, row.FirstSeq, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(error, "Board outbox processing failed for run {AgentRunId}", row.Dispatch.AgentRunId);
            }
        }
        return delivered;
    }

    private async Task<int> DeliverRunAsync(AgentRunDispatch row, long firstSeq, CancellationToken cancellationToken)
    {
        await using var deliveryScope = owner.BeginLifetimeScope();
        var store = deliveryScope.Resolve<CodeSpaceDbContext>();
        await using var transaction = await store.Database.BeginTransactionAsync(cancellationToken);
        var events = await store.AgentRunDispatchEvent.FromSql($"""
            SELECT * FROM agent_run_dispatch_event WHERE agent_run_id = {row.AgentRunId} AND requires_delivery AND delivered_at IS NULL
            ORDER BY event_seq FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);
        var delivered = 0;
        foreach (var item in events)
        {
            if (item.EventSeq != firstSeq + delivered) break;
            try
            {
                var snapshot = JsonSerializer.Deserialize<AgentDispatchService.EventSnapshot>(item.PayloadJson, AgentJson.Options)!;
                var envelope = new BoardExecutionEventEnvelope(row.ExecutionRequestId, row.BoardId!.Value, row.SourceId,
                    row.AssignmentRevision!.Value, row.AgentRunId, row.AgentHostType, row.AgentInstanceId, item.EventSeq,
                    item.EventKind, item.CreatedAt, snapshot.DispatchState, snapshot.RunStatus, snapshot.Progress, snapshot.Result);
                await using var sinkScope = owner.BeginLifetimeScope();
                var sink = sinkScope.Resolve<IBoardExecutionEventSink>();
                if (!(await sink.DeliverAsync(envelope, cancellationToken)).Delivered) break;
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Board event delivery failed for run {AgentRunId} at sequence {EventSeq}", row.AgentRunId, item.EventSeq);
                break;
            }
            item.DeliveredAt = DateTimeOffset.UtcNow;
            delivered++;
        }
        await store.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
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
