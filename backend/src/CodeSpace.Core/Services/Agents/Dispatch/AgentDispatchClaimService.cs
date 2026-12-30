using System.Security.Cryptography;
using System.Text.Json;
using Autofac;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch.Ports;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Core.Services.Agents.Authority.Exceptions;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using States = CodeSpace.Messages.Agents.AgentDispatchStates;
using Events = CodeSpace.Messages.Agents.AgentDispatchEventKinds;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed partial class AgentDispatchService(ILifetimeScope owner) : IScopedDependency, IAgentDispatchService
{
    public async Task<ClaimDispatchResult> ClaimAsync(AuthenticatedAgentInstance instance, ClaimDispatchCommand command, CancellationToken cancellationToken)
    {
        if (instance.AgentHostType is not (AgentHostTypes.Client or AgentHostTypes.Cloud)
            || command.Mode is not (AgentClaimModes.Auto or AgentClaimModes.Manual)
            || command.ClaimRequestId == Guid.Empty || command.ExecutionRequestId == Guid.Empty
            || !instance.CanMaintainLease)
            return new("Ineligible");

        await using var scope = owner.BeginLifetimeScope(builder =>
            builder.RegisterInstance(new InstanceOwner(instance.OwnerUserId)).As<ICurrentUser>());
        var db = scope.Resolve<CodeSpaceDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var replay = await ReplayAsync(db, instance, command, cancellationToken);
        if (replay != null) return replay;

        if (!instance.CanClaim || command.Mode == AgentClaimModes.Auto && !instance.AutoAcceptEnabled)
            return new("Ineligible");

        // 固定锁序第一把锁：先锁 agent_instance，再重验幂等与并发上限，避免多并发认领越过 max_concurrent_runs。
        var storedInstance = await AgentInstanceAccess.LockAsync(db, instance.TeamId, instance.AgentInstanceId, cancellationToken);
        replay = await ReplayAsync(db, instance, command, cancellationToken);
        if (replay != null) return replay;

        if (storedInstance == null
            || storedInstance.OwnerUserId != instance.OwnerUserId
            || storedInstance.LifecycleStatus != "Active"
            || (command.Mode == AgentClaimModes.Auto && !storedInstance.AutoAcceptEnabled))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new("Ineligible");
        }

        var activeCount = await scope.Resolve<BoardDispatchLifecycleService>()
            .CountActiveDispatchesAsync(storedInstance.TeamId, storedInstance.Id, cancellationToken);
        if (activeCount >= storedInstance.MaxConcurrentRuns)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new("InstanceBusy");
        }

        var eligibility = await scope.Resolve<IAgentInstanceEligibilityReader>().CheckAsync(
            new(instance, command.ExecutionRequestId, command.Mode), cancellationToken);
        if (eligibility.Error != null || eligibility.Assignment is not { } assignment)
            return await ReplayAsync(db, instance, command, cancellationToken) ?? new(eligibility.Error ?? "Ineligible");
        if (!IsValidAssignment(assignment, out var assignmentError))
            return new(assignmentError);

        var (boardError, boardAssignment) = await LoadBoardAssignmentAsync(scope, db, instance.TeamId,
            command.ExecutionRequestId, assignment, requireBuiltinBoard: false, cancellationToken);
        if (boardError != null) return new(boardError);
        var effectiveAssignment = ApplyBoardAssignment(assignment, boardAssignment);
        if (effectiveAssignment.DispatchDeadlineAt <= await NowAsync(db, cancellationToken)) return new("Stale");

        var task = await BuildTaskSnapshotAsync(db, instance.TeamId, effectiveAssignment, boardAssignment,
            command.ExecutionRequestId, instance.AgentHostType, instance.Harness, cancellationToken);
        var target = new AgentRunInstanceTarget(instance.AgentInstanceId, instance.OwnerUserId);
        var (run, rejection) = await CreateRunAsync(scope, task, instance.TeamId, cancellationToken, target);
        if (run == null) return new(rejection);

        var prepareError = await PrepareDispatchRequestIdentityAsync(scope, instance.TeamId,
            command.ExecutionRequestId, effectiveAssignment, cancellationToken);
        if (prepareError != null) return new(prepareError);

        var dispatch = CreateDispatch(run, command.ExecutionRequestId, effectiveAssignment, Fingerprint(command));
        db.AgentRunDispatch.Add(dispatch);
        var now = await NowAsync(db, cancellationToken);
        if (dispatch.DispatchDeadlineAt <= now) return new("Stale");
        dispatch.ClaimRequestId = command.ClaimRequestId;
        dispatch.LeaseId = Guid.NewGuid();
        dispatch.LeaseGeneration = 1;
        dispatch.LeaseExpiresAt = now + AgentRunLiveness.LeaseDuration;
        var lockedClaim = new LockedRun(scope, db, dispatch, run, now);
        await lockedClaim.AppendAsync(Events.Claimed, cancellationToken);
        try
        {
            if (boardAssignment != null)
            {
                var bindError = await BindBoardRunAsync(scope, instance.TeamId, command.ExecutionRequestId,
                    run.Id, effectiveAssignment, cancellationToken);
                if (bindError != null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return await ReplayAsync(db, instance, command, cancellationToken) ?? new(bindError);
                }
            }
            if (assignment.SourceKind == AgentDispatchSourceKinds.Trial)
                await db.AgentInstanceTrial.Where(row => row.TeamId == instance.TeamId && row.AgentInstanceId == instance.AgentInstanceId
                    && row.ExecutionRequestId == command.ExecutionRequestId).ExecuteDeleteAsync(cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (lockedClaim.HasBoardOutboxEvent)
                scope.Resolve<AgentDispatchOutboxTrigger>().TryTriggerAfterCommit(run.Id, !lockedClaim.HasNonProgressBoardEvent);
            return Claimed(dispatch, run);
        }
        catch (Exception error) when (IsUniqueViolation(error))
        {
            await transaction.RollbackAsync(cancellationToken);
            return await ReplayAsync(db, instance, command, cancellationToken)
                ?? new(ConflictError(error));
        }
    }

    private static bool IsValidAssignment(DispatchAssignment assignment, out string error)
    {
        if (assignment.SourceKind == AgentDispatchSourceKinds.BoardCard)
        {
            if (assignment.SourceId == Guid.Empty || assignment.BoardId is not { } boardId
                || boardId == Guid.Empty || assignment.AssignmentRevision is not > 0)
            {
                error = "Ineligible";
                return false;
            }
        }
        else if (assignment.SourceKind == AgentDispatchSourceKinds.Trial)
        {
            if (assignment.SourceId == Guid.Empty)
            {
                error = "Ineligible";
                return false;
            }
        }
        else
        {
            error = "Ineligible";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private static async Task<(string? Error, AgentDispatchBoardAssignment? Assignment)> LoadBoardAssignmentAsync(
        ILifetimeScope scope, CodeSpaceDbContext db, Guid teamId, Guid executionRequestId, DispatchAssignment assignment,
        bool requireBuiltinBoard, CancellationToken cancellationToken)
    {
        if (assignment.SourceKind != AgentDispatchSourceKinds.BoardCard) return (null, null);
        if (teamId == Guid.Empty || executionRequestId == Guid.Empty || assignment.SourceId == Guid.Empty
            || assignment.BoardId is not { } boardId || boardId == Guid.Empty
            || assignment.AssignmentRevision is not > 0)
            return ("Invalid", null);

        var boardAssignment = await db.AgentDispatchBoardAssignment.AsNoTracking()
            .SingleOrDefaultAsync(row => row.TeamId == teamId && row.ExecutionRequestId == executionRequestId,
                cancellationToken);
        if (boardAssignment == null)
        {
            // 纯 B 或尚未安装真实看板表时保留历史路径；真实看板环境中的新任务必须存在持久化分派。
            return await scope.Resolve<BoardDispatchLifecycleService>().IsAvailableAsync(cancellationToken)
                ? ("Stale", null)
                : (null, null);
        }
        if (boardAssignment.CardId != assignment.SourceId
            || boardAssignment.BoardId != assignment.BoardId
            || boardAssignment.AssignmentRevision != assignment.AssignmentRevision)
            return ("Stale", null);
        if (requireBuiltinBoard && boardAssignment.DispatchMode != AgentDispatchTargetModes.Builtin)
            return ("Conflict", null);
        if (!requireBuiltinBoard && boardAssignment.DispatchMode == AgentDispatchTargetModes.Builtin)
            return ("Ineligible", null);
        if (boardAssignment.ClosedAt != null) return ("Stale", null);
        if (boardAssignment.CurrentAgentRunId != null) return ("AlreadyClaimed", null);
        return (null, boardAssignment);
    }

    private static DispatchAssignment ApplyBoardAssignment(DispatchAssignment assignment,
        AgentDispatchBoardAssignment? boardAssignment) =>
        boardAssignment == null
            ? assignment
            : assignment with
            {
                BoardId = boardAssignment.BoardId,
                AssignmentRevision = boardAssignment.AssignmentRevision,
                DispatchDeadlineAt = boardAssignment.DispatchDeadlineAt
            };

    private static async Task<string?> PrepareDispatchRequestIdentityAsync(ILifetimeScope scope, Guid teamId,
        Guid executionRequestId, DispatchAssignment assignment, CancellationToken cancellationToken)
    {
        if (teamId == Guid.Empty || executionRequestId == Guid.Empty) return "Invalid";
        if (assignment.SourceKind != AgentDispatchSourceKinds.BoardCard
            && assignment.SourceKind != AgentDispatchSourceKinds.Trial)
            return "Invalid";

        var identities = scope.Resolve<AgentDispatchRequestIdentityStore>();
        var identity = await identities.GetAsync(executionRequestId, cancellationToken);
        if (identity != null)
        {
            if (identity.TeamId != teamId
                || identity.SourceKind != assignment.SourceKind
                || identity.SourceId != assignment.SourceId
                || identity.BoardId != assignment.BoardId)
                return "Conflict";
        }
        else
        {
            var reserved = await identities.ReserveAsync(teamId, executionRequestId, assignment.SourceKind,
                assignment.SourceId, assignment.BoardId, cancellationToken);
            if (reserved.Error != null) return reserved.Error;
        }
        return null;
    }

    private static async Task<AgentTask> BuildTaskSnapshotAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        DispatchAssignment assignment,
        AgentDispatchBoardAssignment? boardAssignment,
        Guid executionRequestId,
        string hostType,
        string? fallbackHarness,
        CancellationToken cancellationToken)
    {
        var task = BuildTaskSnapshot(assignment, boardAssignment, executionRequestId, hostType, fallbackHarness);
        if (assignment.SourceKind != AgentDispatchSourceKinds.BoardCard || boardAssignment == null)
            return task;

        var projectContext = await BuildBoardCardProjectContextAsync(
            db, teamId, assignment.SourceId, task.RepositoryId, cancellationToken);
        return task with { ProjectContext = projectContext };
    }

    private static async Task<AgentTaskProjectContext?> BuildBoardCardProjectContextAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        Guid cardId,
        Guid? repositoryId,
        CancellationToken cancellationToken)
    {
        var card = await db.BoardCard.AsNoTracking()
            .Where(c => c.TeamId == teamId && c.Id == cardId && c.DeletedDate == null)
            .Select(c => new { c.ProjectId, c.SourceType, c.SourceId, c.SourceUrl })
            .SingleOrDefaultAsync(cancellationToken);
        if (card == null) return null;

        var project = card.ProjectId is { } projectId && projectId != Guid.Empty
            ? await db.Project.AsNoTracking()
                .Where(p => p.TeamId == teamId && p.Id == projectId && p.DeletedDate == null)
                .Select(p => new { p.Id, p.Slug, p.Name, p.Description })
                .SingleOrDefaultAsync(cancellationToken)
            : null;

        var repository = repositoryId is { } repoId && repoId != Guid.Empty
            ? await db.Repository.AsNoTracking()
                .Where(r => r.TeamId == teamId && r.Id == repoId && r.DeletedDate == null)
                .Select(r => new { r.Name, r.FullPath, r.WebUrl, r.DefaultBranch })
                .SingleOrDefaultAsync(cancellationToken)
            : null;

        return AgentTaskProjectContext.Build(
            projectId: project?.Id,
            projectSlug: project?.Slug,
            projectName: project?.Name,
            projectDescription: project?.Description,
            repositoryId: repositoryId,
            repositoryName: repository?.Name,
            repositoryFullPath: repository?.FullPath,
            repositoryWebUrl: repository?.WebUrl,
            defaultBranch: repository?.DefaultBranch,
            sourceType: card.SourceType,
            sourceId: card.SourceId,
            sourceUrl: card.SourceUrl);
    }

    private static AgentTask BuildTaskSnapshot(DispatchAssignment assignment,
        AgentDispatchBoardAssignment? boardAssignment, Guid executionRequestId, string hostType,
        string? fallbackHarness)
    {
        var task = assignment.Task;
        var harness = string.IsNullOrWhiteSpace(task.Harness) ? fallbackHarness : task.Harness;
        task = task with { AgentHostType = hostType };
        if (!string.IsNullOrWhiteSpace(harness)) task = task with { Harness = harness };

        if (assignment.SourceKind == AgentDispatchSourceKinds.BoardCard)
        {
            var repositoryId = task.RepositoryId ?? task.Workspace?.Primary?.RepositoryId;
            var commitSha = boardAssignment != null
                ? NormalizeCommitSha(boardAssignment.CommitSha)
                : NormalizeCommitSha(task.CommitSha)
                    ?? NormalizeCommitSha(task.Workspace?.Primary?.PinnedSha);
            var acceptanceCriteria = boardAssignment != null
                ? boardAssignment.AcceptanceCriteria
                : task.AcceptanceCriteria;
            task = task with
            {
                ExecutionRequestId = executionRequestId,
                BoardCardId = assignment.SourceId,
                BoardId = boardAssignment?.BoardId ?? assignment.BoardId,
                AssignmentRevision = boardAssignment?.AssignmentRevision ?? assignment.AssignmentRevision,
                CommitSha = commitSha,
                AcceptanceCriteria = acceptanceCriteria
            };
            if (repositoryId is { } repoId)
            {
                if (task.RepositoryId == null) task = task with { RepositoryId = repoId };
                if (boardAssignment != null || commitSha != null)
                    task = task with { Workspace = PinWorkspace(task.Workspace, repoId, commitSha) };
            }
        }
        else if (assignment.SourceKind == AgentDispatchSourceKinds.Trial)
        {
            task = task with
            {
                ExecutionRequestId = null,
                BoardCardId = null,
                BoardId = null,
                AssignmentRevision = null,
                CommitSha = null,
                AcceptanceCriteria = null,
                ProjectContext = null
            };
        }
        return task;
    }

    private static string? NormalizeCommitSha(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    private static WorkspaceSpec? PinWorkspace(WorkspaceSpec? workspace, Guid repositoryId, string? commitSha)
    {
        if (workspace == null || workspace.Repositories.Count == 0)
            return commitSha == null ? null : WorkspaceSpec.FromRepository(repositoryId, pinnedSha: commitSha);

        var repositories = workspace.Repositories.ToList();
        var index = repositories.FindIndex(repository => repository.RepositoryId == repositoryId);
        if (index < 0)
            return commitSha == null ? workspace : WorkspaceSpec.FromRepository(repositoryId, pinnedSha: commitSha);
        repositories[index] = repositories[index] with { PinnedSha = commitSha };
        return workspace with { Repositories = repositories };
    }

    private static async Task<string?> BindBoardRunAsync(ILifetimeScope scope, Guid teamId,
        Guid executionRequestId, Guid agentRunId, DispatchAssignment assignment,
        CancellationToken cancellationToken)
    {
        var bound = await scope.Resolve<BoardDispatchLifecycleService>().BindRunAsync(
            new(teamId, executionRequestId, agentRunId, assignment.AssignmentRevision!.Value),
            cancellationToken);
        if (bound.Error != null) return bound.Error;
        if (bound.Dispatch is not { } view
            || view.TeamId != teamId
            || view.ExecutionRequestId != executionRequestId
            || view.CardId != assignment.SourceId
            || view.BoardId != assignment.BoardId
            || view.AssignmentRevision != assignment.AssignmentRevision
            || view.CurrentAgentRunId != agentRunId
            || view.ClosedAt != null)
            return "Stale";
        return null;
    }

    private static bool IsUniqueViolation(Exception error) => FindUniqueConstraint(error) != null;

    private static string ConflictError(Exception error) =>
        FindUniqueConstraint(error) switch
        {
            // 单实例并发上限已由 agent_instance FOR NO KEY UPDATE 行锁与 activeCount 门禁接管。
            "ux_agent_run_dispatch_active_board_card"
                or "ux_agent_run_dispatch_source_request"
                or "ux_agent_run_dispatch_claim_request"
                or "ux_agent_dispatch_board_active_card"
                or "ak_agent_dispatch_board_revision"
                or "agent_dispatch_board_assignment_pkey" => "AlreadyClaimed",
            _ => "Conflict"
        };

    private static string? FindUniqueConstraint(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } postgres)
                return postgres.ConstraintName;
        }
        return null;
    }

    private sealed class InstanceOwner(Guid ownerId) : ICurrentUser
    {
        public Guid? Id => ownerId;
        public string Name => ownerId.ToString();
        public IReadOnlyList<string> Roles => [];
        public IReadOnlyList<string> Permissions => [];
        public bool HasRole(string role) => false;
        public bool HasPermission(string permission) => false;
        public bool PasswordMustChange => false;
    }

    private static byte[] Fingerprint(object request) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, AgentJson.Options));

    private static AgentRunDispatch CreateDispatch(AgentRun run, Guid requestId, DispatchAssignment assignment, byte[] fingerprint) => new()
    {
        AgentRunId = run.Id, TeamId = run.TeamId, AgentHostType = run.AgentHostType, AgentInstanceId = run.AgentInstanceId,
        SourceKind = assignment.SourceKind, SourceId = assignment.SourceId, BoardId = assignment.BoardId,
        ExecutionRequestId = requestId, RetryOfAgentRunId = assignment.RetryOfAgentRunId,
        AssignmentRevision = assignment.AssignmentRevision, RequestFingerprint = fingerprint,
        DispatchDeadlineAt = assignment.DispatchDeadlineAt.ToUniversalTime(),
        DispatchState = run.AgentInstanceId == null ? States.Queued : States.Leased
    };

    private static async Task<ClaimDispatchResult?> ReplayAsync(CodeSpaceDbContext db, AuthenticatedAgentInstance instance,
        ClaimDispatchCommand command, CancellationToken cancellationToken)
    {
        var dispatch = await db.AgentRunDispatch.AsNoTracking().SingleOrDefaultAsync(row => row.TeamId == instance.TeamId
            && row.AgentInstanceId == instance.AgentInstanceId && row.ClaimRequestId == command.ClaimRequestId, cancellationToken);
        if (dispatch == null) return null;
        var instanceRow = await db.AgentInstance.AsNoTracking()
            .Where(row => row.TeamId == instance.TeamId && row.Id == instance.AgentInstanceId)
            .Select(row => new { row.OwnerUserId, row.LifecycleStatus })
            .SingleOrDefaultAsync(cancellationToken);
        if (instanceRow == null || instanceRow.OwnerUserId != instance.OwnerUserId
            || instanceRow.LifecycleStatus == "Revoked")
            return new("Ineligible");
        if (!dispatch.RequestFingerprint.SequenceEqual(Fingerprint(command))) return new("Conflict");
        if (dispatch.LeaseGeneration != 1 || dispatch.LeaseId == null || dispatch.LeaseExpiresAt == null
            || dispatch.DispatchState is States.Settled or States.Uncertain
            || dispatch.LeaseExpiresAt <= await NowAsync(db, cancellationToken)) return new("Stale");
        var run = await db.AgentRun.AsNoTracking().SingleAsync(row => row.Id == dispatch.AgentRunId, cancellationToken);
        return Claimed(dispatch, run);
    }

    private static async Task<(AgentRun? Run, string? Error)> CreateRunAsync(ILifetimeScope scope, AgentTask task,
        Guid teamId, CancellationToken cancellationToken, AgentRunInstanceTarget? target = null, Guid? workflowRunId = null)
    {
        try
        {
            if (workflowRunId is { } sourceId)
                return (await scope.Resolve<AgentRunService>().CreateWorkflowBoardRunAsync(task, teamId, sourceId, cancellationToken), null);
            var run = target == null
                ? await scope.Resolve<IAgentRunService>().CreateAsync(task, teamId, null, null, cancellationToken: cancellationToken)
                : await scope.Resolve<IExternalAgentRunService>().CreateExternalAsync(task, teamId, target, cancellationToken);
            return (run, null);
        }
        catch (Exception error) when (error is AgentAuthorityDeniedException or AgentInstanceUnavailableException)
        {
            return (null, "Ineligible");
        }
        catch (AgentRunAdmissionException)
        {
            return (null, "CapacityExceeded");
        }
    }

    private static DispatchLease Lease(AgentRunDispatch dispatch) =>
        new(dispatch.AgentRunId, dispatch.LeaseId!.Value, dispatch.LeaseGeneration, dispatch.LeaseExpiresAt!.Value);

    private static ClaimDispatchResult Claimed(AgentRunDispatch dispatch, AgentRun run) =>
        new(null, Lease(dispatch), JsonSerializer.Deserialize<AgentTask>(run.TaskJson, AgentJson.Options)! with { ExecutionAuthority = null });

    public Task<GrantStartResult> GrantStartAsync(AuthenticatedAgentInstance instance, GrantStartCommand command, CancellationToken cancellationToken) =>
        WithLockAsync(instance.TeamId, command.AgentRunId, new GrantStartResult("Stale"), async locked =>
        {
            var row = locked.Dispatch;
            if (!locked.Valid(instance, command)) return new("Stale");
            if (row.DispatchState == States.StartGranted) return new(null, row.StartGrantedAt);
            if (row.CancelRequestedAt != null) return new("Stale");
            if (row.DispatchState != States.Leased) return new("Conflict");
            row.DispatchState = States.StartGranted;
            row.StartGrantedAt = locked.Now;
            await locked.AppendAsync(Events.StartGranted, cancellationToken);
            return new(null, row.StartGrantedAt);
        }, cancellationToken);

    public Task<ReleaseBeforeStartResult> ReleaseBeforeStartAsync(AuthenticatedAgentInstance instance, ReleaseBeforeStartCommand command, CancellationToken cancellationToken) =>
        WithLockAsync(instance.TeamId, command.AgentRunId, new ReleaseBeforeStartResult("Stale"), async locked =>
        {
            if (!locked.Valid(instance, command)) return new("Stale");
            if (locked.Dispatch.DispatchState != States.Leased || locked.Dispatch.StartGrantedAt != null) return new("Conflict");
            await locked.CancelAsync(Events.ReleasedBeforeStart, command.Reason, cancellationToken);
            return new((string?)null);
        }, cancellationToken);

    private static Task<DateTimeOffset> NowAsync(CodeSpaceDbContext db, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken);

    private async Task<TResult> WithLockAsync<TResult>(Guid teamId, Guid runId, TResult missing,
        Func<LockedRun, Task<TResult>> action, CancellationToken cancellationToken)
    {
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var dispatch = await db.AgentRunDispatch.FromSql($"SELECT * FROM agent_run_dispatch WHERE team_id = {teamId} AND agent_run_id = {runId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (dispatch == null) return missing;
        var run = dispatch.AgentHostType == AgentHostTypes.BuiltIn
            ? await db.AgentRun.FromSql($"SELECT agent_run.*, xmin FROM agent_run WHERE team_id = {teamId} AND id = {runId} FOR UPDATE")
                .SingleAsync(cancellationToken)
            : await db.AgentRun.SingleAsync(row => row.Id == runId, cancellationToken);
        var locked = new LockedRun(scope, db, dispatch, run, await NowAsync(db, cancellationToken));
        var result = await action(locked);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (locked.HasBoardOutboxEvent)
            scope.Resolve<AgentDispatchOutboxTrigger>().TryTriggerAfterCommit(run.Id, !locked.HasNonProgressBoardEvent);
        return result;
    }

    internal sealed record EventSnapshot(string DispatchState, AgentRunStatus RunStatus, BoardProgress? Progress, JsonElement? Result);

    private sealed record LockedRun(ILifetimeScope Scope, CodeSpaceDbContext Db, AgentRunDispatch Dispatch, AgentRun Run, DateTimeOffset Now)
    {
        public bool HasBoardOutboxEvent { get; private set; }
        public bool HasNonProgressBoardEvent { get; private set; }

        public bool Matches(AuthenticatedAgentInstance instance, LeaseReference lease) =>
            instance.CanMaintainLease && Dispatch.AgentInstanceId == instance.AgentInstanceId
            && Dispatch.LeaseId == lease.LeaseId && Dispatch.LeaseGeneration == lease.LeaseGeneration;

        public bool Valid(AuthenticatedAgentInstance instance, LeaseReference lease) =>
            Matches(instance, lease) && Dispatch.LeaseExpiresAt > Now && Dispatch.DispatchState is not (States.Settled or States.Uncertain);

        public Task<long> CancelAsync(string kind, string reason, CancellationToken cancellationToken)
        {
            Dispatch.DispatchState = States.Settled;
            Run.Status = AgentRunStatus.Cancelled;
            Run.CompletedAt = Now;
            Run.ResultJson = JsonSerializer.Serialize(new AgentRunResult
            {
                Status = Run.Status, ExitReason = kind, Summary = reason
            }, AgentJson.Options);
            return AppendAsync(kind, cancellationToken, result: JsonSerializer.SerializeToElement(new { reason }));
        }

        public async Task<long> AppendAsync(string kind, CancellationToken cancellationToken, Guid? reportId = null,
            BoardProgress? progress = null, JsonElement? result = null)
        {
            var seq = (await Db.AgentRunDispatchEvent.Where(row => row.AgentRunId == Run.Id)
                .MaxAsync(row => (long?)row.EventSeq, cancellationToken) ?? 0) + 1;
            if (result == null && Dispatch.DispatchState == States.Settled && Run.ResultJson != null)
                result = JsonSerializer.Deserialize<JsonElement>(Run.ResultJson);
            var snapshot = new EventSnapshot(Dispatch.DispatchState, Run.Status, progress, result);
            var requiresDelivery = Dispatch.SourceKind == AgentDispatchSourceKinds.BoardCard;
            Db.AgentRunDispatchEvent.Add(new()
            {
                AgentRunId = Run.Id, EventSeq = seq, EventKind = kind, CreatedAt = Now, ReportId = reportId,
                RequiresDelivery = requiresDelivery,
                PayloadJson = JsonSerializer.Serialize(snapshot, AgentJson.Options)
            });
            if (requiresDelivery)
            {
                HasBoardOutboxEvent = true;
                if (kind != Events.ProgressReported)
                    HasNonProgressBoardEvent = true;
            }
            return seq;
        }
    }
}
