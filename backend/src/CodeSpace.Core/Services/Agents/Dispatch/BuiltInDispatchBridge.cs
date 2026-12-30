using Autofac;
using System.Text.Json;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Jobs;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using States = CodeSpace.Messages.Agents.AgentDispatchStates;
using Events = CodeSpace.Messages.Agents.AgentDispatchEventKinds;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed partial class AgentDispatchService
{
    public async Task<SubmitBuiltInDispatchResult> SubmitBuiltInDispatchAsync(SubmitBuiltInDispatchCommand command, CancellationToken cancellationToken)
    {
        var assignment = command.Assignment;
        if (command.TeamId == Guid.Empty || command.ExecutionRequestId == Guid.Empty
            || assignment.SourceKind != AgentDispatchSourceKinds.BoardCard
            || assignment.SourceId == Guid.Empty || assignment.BoardId is not { } boardId
            || boardId == Guid.Empty || assignment.AssignmentRevision is null or <= 0)
            return new("Invalid");
        var ambientDb = owner.Resolve<CodeSpaceDbContext>();
        var ambient = ambientDb.Database.CurrentTransaction;
        await using var childScope = ambient == null ? owner.BeginLifetimeScope() : null;
        var scope = childScope ?? owner;
        var db = scope.Resolve<CodeSpaceDbContext>();
        var fingerprint = Fingerprint(command);
        void Enqueue(Guid runId) => scope.Resolve<ICodeSpaceBackgroundJobClient>().Enqueue<IAgentRunExecutor>(executor =>
            executor.ExecuteAsync(runId, CancellationToken.None), HangfireConstants.AgentQueue);
        Task EnqueueAfterCommitAsync(Guid runId)
        {
            if (ambient == null)
            {
                Enqueue(runId);
                return Task.CompletedTask;
            }
            return scope.Resolve<IPostCommitActions>().RunAfterCommitAsync(_ =>
            {
                Enqueue(runId);
                return Task.CompletedTask;
            }, CancellationToken.None);
        }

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
                await EnqueueAfterCommitAsync(existing.AgentRunId);
            }
            return new(null, existing.AgentRunId);
        }

        if (await ReplayAsync() is { } replay) return replay;
        IDbContextTransaction? ownedTransaction = ambient == null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await using var transaction = ownedTransaction;
        var savepoint = ambient == null ? null : $"wp5_builtin_dispatch_{Guid.NewGuid():N}";
        if (savepoint != null)
            await ambient!.CreateSavepointAsync(savepoint, cancellationToken);

        AgentRunDispatch? createdDispatch = null;
        async Task AbortAsync()
        {
            if (createdDispatch != null)
            {
                var entry = db.Entry(createdDispatch);
                if (entry.State != EntityState.Detached) entry.State = EntityState.Detached;
            }
            if (ownedTransaction != null)
            {
                await ownedTransaction.RollbackAsync(CancellationToken.None);
                return;
            }
            if (savepoint != null)
            {
                var activeTransaction = db.Database.CurrentTransaction ?? ambient!;
                await activeTransaction.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                await activeTransaction.ReleaseSavepointAsync(savepoint, CancellationToken.None);
            }
        }

        var (boardError, boardAssignment) = await LoadBoardAssignmentAsync(scope, db, command.TeamId,
            command.ExecutionRequestId, assignment, requireBuiltinBoard: true, cancellationToken);
        if (boardError != null)
        {
            await AbortAsync();
            return new(boardError);
        }
        var effectiveAssignment = ApplyBoardAssignment(assignment, boardAssignment);
        if (effectiveAssignment.DispatchDeadlineAt <= await NowAsync(db, cancellationToken))
        {
            await AbortAsync();
            return new("Stale");
        }
        var task = await BuildTaskSnapshotAsync(db, command.TeamId, effectiveAssignment, boardAssignment,
            command.ExecutionRequestId, AgentHostTypes.BuiltIn, fallbackHarness: null, cancellationToken);
        if (command.WorkflowRunId is { } sourceId && (boardAssignment == null
            || await BoardWorkflowSource.FindAsync(db, command.TeamId, assignment.SourceId,
                command.ExecutionRequestId, null, cancellationToken) != sourceId))
        {
            await AbortAsync();
            return new("Ineligible");
        }
        if (task.AgentDefinitionId.HasValue)
        {
            try
            {
                task = await scope.Resolve<IAgentDefinitionResolver>().ResolveAsync(task, command.TeamId, cancellationToken);
            }
            catch (AgentDefinitionResolutionException)
            {
                await AbortAsync();
                return new("InvalidAgentDefinition");
            }
        }
        var (run, rejection) = await CreateRunAsync(scope, task, command.TeamId, cancellationToken, workflowRunId: command.WorkflowRunId);
        if (run == null)
        {
            await AbortAsync();
            return new(rejection);
        }

        var prepareError = await PrepareDispatchRequestIdentityAsync(scope, command.TeamId,
            command.ExecutionRequestId, effectiveAssignment, cancellationToken);
        if (prepareError != null)
        {
            await AbortAsync();
            return new(prepareError);
        }

        createdDispatch = CreateDispatch(run, command.ExecutionRequestId, effectiveAssignment, fingerprint);
        db.AgentRunDispatch.Add(createdDispatch);
        try
        {
            if (boardAssignment != null)
            {
                var bindError = await BindBoardRunAsync(scope, command.TeamId, command.ExecutionRequestId,
                    run.Id, effectiveAssignment, cancellationToken);
                if (bindError != null)
                {
                    await AbortAsync();
                    return await ReplayAsync() ?? new(bindError);
                }
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception error) when (IsUniqueViolation(error))
        {
            await AbortAsync();
            return await ReplayAsync() ?? new(ConflictError(error));
        }

        if (ownedTransaction != null)
        {
            await ownedTransaction.CommitAsync(cancellationToken);
            Enqueue(run.Id);
        }
        else
        {
            await EnqueueAfterCommitAsync(run.Id);
        }
        return new(null, run.Id);
    }

    public async Task<int> SyncBuiltInDispatchesAsync(CancellationToken cancellationToken)
    {
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var logger = scope.Resolve<ILogger<AgentDispatchService>>();
        var now = await NowAsync(db, cancellationToken);
        var candidates = await (from dispatch in db.AgentRunDispatch
            join run in db.AgentRun on dispatch.AgentRunId equals run.Id
            where dispatch.AgentHostType == AgentHostTypes.BuiltIn && dispatch.DispatchState != States.Settled
                && (run.Status != AgentRunStatus.Queued
                    || dispatch.DispatchDeadlineAt <= now)
                && (run.Status != AgentRunStatus.Running || dispatch.DispatchState != States.Started)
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

    public async Task<int> SyncBuiltInDispatchAsync(Guid agentRunId, CancellationToken cancellationToken = default)
    {
        if (agentRunId == Guid.Empty) return 0;
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var row = await db.AgentRunDispatch.AsNoTracking()
            .Where(dispatch => dispatch.AgentRunId == agentRunId
                && dispatch.AgentHostType == AgentHostTypes.BuiltIn
                && dispatch.DispatchState != States.Settled)
            .Select(dispatch => new { dispatch.TeamId, dispatch.AgentRunId })
            .SingleOrDefaultAsync(cancellationToken);
        if (row == null) return 0;
        return await SyncBuiltInDispatchAsync(row.TeamId, row.AgentRunId, cancellationToken);
    }

    private Task<int> SyncBuiltInDispatchAsync(Guid teamId, Guid runId, CancellationToken cancellationToken) =>
        WithLockAsync(teamId, runId, 0, async locked =>
        {
            var row = locked.Dispatch;
            if (row.DispatchState == States.Settled) return 0;
            if (locked.Run.Status == AgentRunStatus.Queued && row.DispatchDeadlineAt <= locked.Now)
            {
                const string reason = "Built-in dispatch deadline expired before execution started.";
                await locked.Scope.Resolve<IAgentRunService>().CancelQueuedAsync(runId, reason, cancellationToken);
                await locked.Db.Entry(locked.Run).ReloadAsync(cancellationToken);
            }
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
        JsonElement? fallbackResult = string.IsNullOrWhiteSpace(locked.Run.ResultJson)
            && !string.IsNullOrWhiteSpace(locked.Run.Error)
            ? JsonSerializer.SerializeToElement(new { summary = locked.Run.Error, error = locked.Run.Error }, AgentJson.Options)
            : null;
        return locked.AppendAsync(TerminalKind(locked.Run.Status), cancellationToken, result: fallbackResult);
    }
}
