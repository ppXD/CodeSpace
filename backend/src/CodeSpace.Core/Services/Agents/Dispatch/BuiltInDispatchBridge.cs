using Autofac;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Jobs;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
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
        async Task<SubmitBuiltInDispatchResult?> ReplayAsync()
        {
            var existing = await db.AgentRunDispatch.AsNoTracking().SingleOrDefaultAsync(row => row.TeamId == command.TeamId
                && row.SourceKind == assignment.SourceKind && row.SourceId == assignment.SourceId
                && row.ExecutionRequestId == command.ExecutionRequestId, cancellationToken);
            if (existing == null) return null;
            return existing.RequestFingerprint.SequenceEqual(fingerprint) ? new(null, existing.AgentRunId) : new("Conflict");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await ReplayAsync() is { } replay) return replay;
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
        var runId = run.Id;
        scope.Resolve<ICodeSpaceBackgroundJobClient>().Enqueue<IAgentRunExecutor>(executor =>
            executor.ExecuteAsync(runId, CancellationToken.None), HangfireConstants.AgentQueue);
        return new(null, runId);
    }

    public async Task<int> SyncBuiltInDispatchesAsync(CancellationToken cancellationToken)
    {
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var candidates = await (from dispatch in db.AgentRunDispatch
            join run in db.AgentRun on dispatch.AgentRunId equals run.Id
            where dispatch.AgentHostType == AgentHostTypes.BuiltIn && dispatch.DispatchState != States.Settled
                && run.Status != AgentRunStatus.Queued && (run.Status != AgentRunStatus.Running || dispatch.DispatchState != States.Started)
            select new { dispatch.TeamId, run.Id }).ToListAsync(cancellationToken);
        var updated = 0;
        foreach (var candidate in candidates)
        {
            updated += await WithLockAsync(candidate.TeamId, candidate.Id, 0, async locked =>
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
        }
        return updated;
    }

    private static Task<long> SettleBuiltInAsync(LockedRun locked, CancellationToken cancellationToken)
    {
        locked.Dispatch.DispatchState = States.Settled;
        return locked.AppendAsync(TerminalKind(locked.Run.Status), cancellationToken);
    }
}
