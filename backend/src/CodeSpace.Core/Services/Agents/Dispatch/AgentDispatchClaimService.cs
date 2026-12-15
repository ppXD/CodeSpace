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
        if (!instance.CanClaim || instance.AgentHostType is not (AgentHostTypes.Client or AgentHostTypes.Cloud)
            || command.Mode is not (AgentClaimModes.Auto or AgentClaimModes.Manual)
            || command.Mode == AgentClaimModes.Auto && !instance.AutoAcceptEnabled
            || command.ClaimRequestId == Guid.Empty || command.ExecutionRequestId == Guid.Empty)
            return new("Ineligible");

        await using var scope = owner.BeginLifetimeScope(builder =>
            builder.RegisterInstance(new InstanceOwner(instance.OwnerUserId)).As<ICurrentUser>());
        var db = scope.Resolve<CodeSpaceDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var replay = await ReplayAsync(db, instance, command, cancellationToken);
        if (replay != null) return replay;

        var eligibility = await scope.Resolve<IAgentInstanceEligibilityReader>().CheckAsync(
            new(instance, command.ExecutionRequestId, command.Mode), cancellationToken);
        if (eligibility.Error != null || eligibility.Assignment is not { } assignment)
            return await ReplayAsync(db, instance, command, cancellationToken) ?? new(eligibility.Error ?? "Ineligible");
        if (assignment.DispatchDeadlineAt <= await NowAsync(db, cancellationToken)) return new("Stale");

        AgentRunDispatch dispatch;
        AgentRun run;
        if (eligibility.QueuedRunId is Guid queuedId)
        {
            var queued = await db.AgentRunDispatch.FromSql($"SELECT * FROM agent_run_dispatch WHERE team_id = {instance.TeamId} AND agent_run_id = {queuedId} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken);
            if (queued == null || queued.SourceKind != AgentDispatchSourceKinds.Trial || queued.SourceId != assignment.SourceId
                || queued.AgentInstanceId != instance.AgentInstanceId || queued.ExecutionRequestId != command.ExecutionRequestId
                || queued.DispatchState != States.Queued || queued.CancelRequestedAt != null || queued.LeaseGeneration != 0)
                return new("Stale");
            run = await db.AgentRun.SingleAsync(r => r.Id == queuedId && r.TeamId == instance.TeamId, cancellationToken);
            if (run.Status != AgentRunStatus.Queued) return new("Stale");
            dispatch = queued;
            dispatch.DispatchState = States.Leased;
            dispatch.RequestFingerprint = Fingerprint(command);
        }
        else
        {
            var task = assignment.Task with { Harness = instance.Harness, AgentHostType = instance.AgentHostType };
            var target = new AgentRunInstanceTarget(instance.AgentInstanceId, instance.OwnerUserId);
            var (created, rejection) = await CreateRunAsync(scope, task, instance.TeamId, cancellationToken, target);
            if (created == null) return new(rejection);
            run = created;
            dispatch = CreateDispatch(run, command.ExecutionRequestId, assignment, Fingerprint(command));
            db.AgentRunDispatch.Add(dispatch);
        }
        var now = await NowAsync(db, cancellationToken);
        if (dispatch.DispatchDeadlineAt <= now) return new("Stale");
        dispatch.ClaimRequestId = command.ClaimRequestId;
        dispatch.LeaseId = Guid.NewGuid();
        dispatch.LeaseGeneration = 1;
        dispatch.LeaseExpiresAt = now + AgentRunLiveness.LeaseDuration;
        await new LockedRun(scope, db, dispatch, run, now).AppendAsync(Events.Claimed, cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Claimed(dispatch, run);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
               { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_agent_run_dispatch_active_board_card"
                   or "ux_agent_run_dispatch_source_request" or "ux_agent_run_dispatch_active_instance_slot"
                   or "ux_agent_run_dispatch_claim_request" } conflict)
        {
            await transaction.RollbackAsync(cancellationToken);
            return await ReplayAsync(db, instance, command, cancellationToken)
                ?? new(conflict.ConstraintName == "ux_agent_run_dispatch_active_instance_slot" ? "InstanceBusy" : "AlreadyClaimed");
        }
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
        if (!dispatch.RequestFingerprint.SequenceEqual(Fingerprint(command))) return new("Conflict");
        if (dispatch.LeaseGeneration != 1 || dispatch.DispatchState is States.Settled or States.Uncertain
            || dispatch.LeaseExpiresAt <= await NowAsync(db, cancellationToken)) return new("Stale");
        var run = await db.AgentRun.AsNoTracking().SingleAsync(row => row.Id == dispatch.AgentRunId, cancellationToken);
        return Claimed(dispatch, run);
    }

    private static async Task<(AgentRun? Run, string? Error)> CreateRunAsync(ILifetimeScope scope, AgentTask task,
        Guid teamId, CancellationToken cancellationToken, AgentRunInstanceTarget? target = null)
    {
        try
        {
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
        var result = await action(new(scope, db, dispatch, run, await NowAsync(db, cancellationToken)));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal sealed record EventSnapshot(string DispatchState, AgentRunStatus RunStatus, BoardProgress? Progress, JsonElement? Result);

    private sealed record LockedRun(ILifetimeScope Scope, CodeSpaceDbContext Db, AgentRunDispatch Dispatch, AgentRun Run, DateTimeOffset Now)
    {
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
            Db.AgentRunDispatchEvent.Add(new()
            {
                AgentRunId = Run.Id, EventSeq = seq, EventKind = kind, CreatedAt = Now, ReportId = reportId,
                RequiresDelivery = Dispatch.SourceKind == AgentDispatchSourceKinds.BoardCard,
                PayloadJson = JsonSerializer.Serialize(snapshot, AgentJson.Options)
            });
            return seq;
        }
    }
}
