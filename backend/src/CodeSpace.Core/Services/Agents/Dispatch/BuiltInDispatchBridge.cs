using Autofac;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Jobs;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using States = CodeSpace.Messages.Agents.AgentDispatchStates;
using Events = CodeSpace.Messages.Agents.AgentDispatchEventKinds;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed partial class AgentDispatchService
{
    public async Task<SubmitBuiltInDispatchResult> SubmitBuiltInDispatchAsync(SubmitBuiltInDispatchCommand command, CancellationToken cancellationToken)
    {
        var assignment = command.Assignment;
        if (assignment.SourceKind != AgentDispatchSourceKinds.BoardCard || assignment.BoardId == null
            || assignment.AssignmentRevision is null or <= 0 || command.ExecutionRequestId == Guid.Empty) return new("Invalid");
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var fingerprint = Fingerprint(command);
        void Enqueue(Guid runId) => scope.Resolve<ICodeSpaceBackgroundJobClient>().Enqueue<IAgentRunExecutor>(executor =>
            executor.ExecuteAsync(runId, CancellationToken.None), HangfireConstants.AgentQueue);

        async Task<SubmitBuiltInDispatchResult?> ReplayAsync()
        {
            var existing = await (from row in db.AgentRunDispatch
                join run in db.AgentRun on row.AgentRunId equals run.Id
                where row.TeamId == command.TeamId && row.SourceKind == assignment.SourceKind && row.SourceId == assignment.SourceId
                    && row.ExecutionRequestId == command.ExecutionRequestId
                select new { row.AgentRunId, row.RequestFingerprint, row.AgentHostType, row.DispatchState, row.DispatchDeadlineAt, run.Status })
                .SingleOrDefaultAsync(cancellationToken);
            if (existing == null) return null;
            if (!existing.RequestFingerprint.SequenceEqual(fingerprint)) return new("Conflict");
            if (existing.AgentHostType == AgentHostTypes.BuiltIn && existing.DispatchState != States.Settled
                && existing.Status == AgentRunStatus.Queued)
            {
                if (existing.DispatchDeadlineAt <= await NowAsync(db, cancellationToken)) return new("Stale");
                Enqueue(existing.AgentRunId);
            }
            return new(null, existing.AgentRunId);
        }

        if (await ReplayAsync() is { } replay) return replay;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (assignment.DispatchDeadlineAt <= await NowAsync(db, cancellationToken)) return new("Stale");
        var task = assignment.Task with { AgentHostType = AgentHostTypes.BuiltIn };
        var (run, rejection) = await CreateRunAsync(scope, task, command.TeamId, cancellationToken);
        if (run == null) return new(rejection);
        db.AgentRunDispatch.Add(CreateDispatch(run, command.ExecutionRequestId, assignment, fingerprint));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
               { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_agent_run_dispatch_active_board_card" or "ux_agent_run_dispatch_source_request" })
        {
            await transaction.RollbackAsync(cancellationToken);
            return await ReplayAsync() ?? new("AlreadyClaimed");
        }
        await transaction.CommitAsync(cancellationToken);
        Enqueue(run.Id);
        return new(null, run.Id);
    }

    public async Task<int> SyncBuiltInDispatchesAsync(CancellationToken cancellationToken)
    {
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var logger = scope.Resolve<ILogger<AgentDispatchService>>();
        var candidates = await (from dispatch in db.AgentRunDispatch
            join run in db.AgentRun on dispatch.AgentRunId equals run.Id
            where dispatch.AgentHostType == AgentHostTypes.BuiltIn && dispatch.DispatchState != States.Settled
                && run.Status != AgentRunStatus.Queued && (run.Status != AgentRunStatus.Running || dispatch.DispatchState != States.Started)
            orderby dispatch.CreatedAt, dispatch.AgentRunId
            select new { dispatch.TeamId, run.Id }).Take(100).ToListAsync(cancellationToken);
        var updated = 0;
        foreach (var candidate in candidates)
        {
            try
            {
                updated += await SyncBuiltInDispatchAsync(candidate.TeamId, candidate.Id, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogError(error, "Built-in dispatch sync failed for run {AgentRunId}", candidate.Id);
            }
        }
        return updated;
    }

    private Task<int> SyncBuiltInDispatchAsync(Guid teamId, Guid runId, CancellationToken cancellationToken) =>
        WithLockAsync(teamId, runId, 0, async locked =>
        {
            var row = locked.Dispatch;
            if (row.DispatchState == States.Settled) return 0;
            if (AgentRunStateMachine.IsTerminal(locked.Run.Status))
            {
                await SettleBuiltInAsync(locked, cancellationToken);
            }
            else if (locked.Run.Status == AgentRunStatus.Running && row.DispatchState == States.Queued)
            {
                row.DispatchState = States.Started;
                await locked.AppendAsync(Events.RunStarted, cancellationToken);
            }
            else return 0;
            return 1;
        }, cancellationToken);

    private static Task<long> SettleBuiltInAsync(LockedRun locked, CancellationToken cancellationToken)
    {
        locked.Dispatch.DispatchState = States.Settled;
        return locked.AppendAsync(TerminalKind(locked.Run.Status), cancellationToken);
    }
}
