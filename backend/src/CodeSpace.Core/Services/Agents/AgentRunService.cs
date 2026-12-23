using CodeSpace.Core.Services.Agents.Authority;
using CodeSpace.Core.Services.Agents.Exceptions;
using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Core.Services.Agents.Mcp;
using CodeSpace.Core.Services.Agents.Sandbox;
using CodeSpace.Core.Services.Workflows.Artifacts;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Artifacts;
using CodeSpace.Messages.Dtos.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeSpace.Core.Services.Agents;

/// <summary>
/// Owns the durable lifecycle of an agent run: create it (Queued), flip it Running, append normalized
/// live-log events, heartbeat for liveness, and land a terminal result. The one place that reads/writes
/// <see cref="AgentRun"/> + <see cref="AgentRunEvent"/>, so a node, a worker, a reconciler, and the API
/// all drive runs through the same guarded transitions — no status flip bypasses
/// <see cref="AgentRunStateMachine"/>, and the run's xmin token stops two workers double-flipping it.
/// </summary>
public interface IAgentRunService
{
    Task<AgentRunOwnerToken?> ClaimOwnershipAsync(Guid runId, CancellationToken cancellationToken);
    Task<AgentRunReattachReservation?> ReserveReattachAsync(Guid runId, CancellationToken cancellationToken);
    Task<AgentRunReattachReservation?> ReserveReattachAsync(AgentRunReconciliationCandidate candidate, CancellationToken cancellationToken);
    Task<AgentRunOwnerToken?> ActivateReattachAsync(AgentRunReattachReservation reservation, CancellationToken cancellationToken);
    Task AssertOwnershipAsync(AgentRunOwnerToken owner, CancellationToken cancellationToken);
    Task HeartbeatAsync(AgentRunOwnerToken owner, CancellationToken cancellationToken);
    Task SetRunnerHandleAsync(AgentRunOwnerToken owner, string handleJson, CancellationToken cancellationToken);
    Task SetSandboxConfinementAsync(AgentRunOwnerToken owner, string confinementJson, CancellationToken cancellationToken);

    /// <summary>
    /// 3c: record the run's most recent MID-RUN session-transcript checkpoint (and the session id that addresses it),
    /// fenced to <paramref name="owner"/> like the handle and confinement writes. Returns whether the row was won —
    /// false, never a throw, because this rides an observer tick whose real work must not be endangered by a
    /// best-effort recovery aid.
    /// </summary>
    Task<bool> StampSessionTranscriptCheckpointAsync(AgentRunOwnerToken owner, SessionTranscriptCheckpoint checkpoint, string? sessionId, CancellationToken cancellationToken);

    Task<AgentRunEvent> AppendEventAsync(AgentRunOwnerToken owner, AgentEvent @event, CancellationToken cancellationToken);

    /// <summary>
    /// Append an observer's batch under <paramref name="owner"/>. Every row takes the id its writer minted
    /// (<see cref="PendingAgentEvent.Id"/>), and a row that already exists is kept rather than inserted again — so a
    /// writer that re-offers the same batch after a fault the database may have committed before the client heard it
    /// lands each event exactly once, and the re-offer succeeds instead of reading as a lost fence.
    /// </summary>
    Task AppendEventsAsync(AgentRunOwnerToken owner, IReadOnlyList<PendingAgentEvent> events, CancellationToken cancellationToken);

    Task<AgentRunEvent> AppendSystemEventAsync(Guid runId, AgentEvent @event, CancellationToken cancellationToken);
    Task RejectQueuedAsync(Guid runId, AgentRunResult result, CancellationToken cancellationToken);
    /// <summary>Complete under an active matching owner and lease. A repeated terminal call fails closed; claim ACK recovery does not imply terminal notification recovery.</summary>
    Task CompleteAsync(AgentRunOwnerToken owner, AgentRunResult result, CancellationToken cancellationToken);

    /// <summary>Admit a read-only child from this worker's live parent token in an independent, clean scope. Caller task receipts grant nothing.</summary>
    Task<AgentRun> CreateReviewAsync(Review.AgentReviewCreation request, CancellationToken cancellationToken);

    /// <summary>Persist a new run in <see cref="AgentRunStatus.Queued"/> with <paramref name="task"/> as its envelope. workflowRunId/nodeId/iterationKey soft-link the owning workflow CELL — iterationKey is the spawning node's cell key (empty for a top-level node or a standalone run), so the N branches a map/loop fan-out spawns under one node stay distinguishable (D4 correlation spine).</summary>
    Task<AgentRun> CreateAsync(AgentTask task, Guid teamId, Guid? workflowRunId, string? nodeId, string iterationKey = "", CancellationToken cancellationToken = default);

    /// <summary>
    /// Queued → Running; stamps StartedAt + an initial heartbeat, BUMPS the fencing epoch, and returns the new
    /// epoch — the claimer must complete under it (see the epoch overload of <see cref="CompleteAsync(Guid,AgentRunResult,long,CancellationToken)"/>),
    /// so a later reclaim (which bumps the epoch again) fences this claimer out. Throws
    /// <see cref="AgentRunTransitionException"/> when the run isn't Queued.
    /// </summary>
    /// <remarks>Legacy rows only. New production workers must use ClaimOwnershipAsync.</remarks>
    Task<long> MarkRunningAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>Refresh the liveness heartbeat a stuck-run reconciler reads. Idempotent; does not change status.</summary>
    Task HeartbeatAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>
    /// Re-claim a still-<see cref="AgentRunStatus.Running"/> run for a fresh observer to re-attach to (its
    /// durable process is alive but its worker vanished): atomically BUMP the fencing epoch (so a revived
    /// original observer's epoch-fenced completion loses), INCREMENT the re-attach attempt counter (so the
    /// reconciler's ceiling can never lag the action — it's written in this same transaction), and stamp a FRESH
    /// lease + heartbeat (so the run drops out of the reconciler's stale-candidate set until the re-attaching
    /// worker renews it — no duplicate re-dispatch). Status-guarded CAS like <see cref="CompleteAsync(Guid,AgentRunResult,long,CancellationToken)"/>
    /// (a pure UPDATE, never a tracked save — so it can't strand a long run on optimistic concurrency). Returns
    /// whether it won the row (0 rows = no longer Running / another replica won → don't re-dispatch).
    /// </summary>
    /// <remarks>Legacy compatibility wrapper that reserves but discards its token. It never authorizes a run-id-only reattach job.</remarks>
    Task<bool> ReclaimForReattachAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>
    /// Record the run's durable runner handle (a <c>SandboxHandle</c> as JSON: pid + spool location +
    /// deadline) the instant it's launched, so a restarted backend can re-attach to or recover it from the
    /// spool rather than abandoning it. Idempotent set-based UPDATE (like <see cref="HeartbeatAsync"/>); does
    /// not change status.
    /// </summary>
    Task SetRunnerHandleAsync(Guid runId, string handleJson, CancellationToken cancellationToken);

    /// <summary>Record, once at launch, what confinement the run actually got (a serialized <c>SandboxConfinement</c>). A SIBLING of the handle write, not a widening of it (Rule 7): the handle is reaped, this record is permanent.</summary>
    Task SetSandboxConfinementAsync(Guid runId, string confinementJson, CancellationToken cancellationToken);

    /// <summary>Append one normalized event to the run's append-only log. Sequence + timestamp are DB-assigned.</summary>
    Task<AgentRunEvent> AppendEventAsync(Guid runId, AgentEvent @event, CancellationToken cancellationToken);

    /// <summary>Append a BATCH of events as ONE round-trip (AddRange + a single SaveChanges) — the hot-path write-cost fix for the agent tail loop, where one INSERT per line does not scale (and gets worse with faithful multi-block reasoning capture). The global BIGSERIAL <c>Sequence</c> is assigned by the DB in insertion order, so the batch preserves emission order. An empty batch is a no-op.</summary>
    Task AppendEventsAsync(Guid runId, IReadOnlyList<AgentEvent> events, CancellationToken cancellationToken);

    /// <summary>Land a terminal result (the target state is <paramref name="result"/>'s Status); stores the result + CompletedAt. Throws when the transition is illegal or the result's status isn't terminal.</summary>
    Task CompleteAsync(Guid runId, AgentRunResult result, CancellationToken cancellationToken);

    /// <summary>
    /// Cancel a run that is still <see cref="AgentRunStatus.Queued"/> (staged but never launched) — the
    /// no-orphan path for a branch agent run whose parent workflow run reached a terminal state before its
    /// dispatch ran. A status-guarded CAS pinned to <c>Queued</c> (a pure UPDATE, like <see cref="HeartbeatAsync"/>),
    /// so it never races a worker that just claimed the run (that CAS already moved it to Running and loses 0
    /// rows here). Idempotent + safe from multiple replicas; <paramref name="reason"/> is stamped as the run's
    /// Error. Returns whether it won the row (false = already launched / already terminal → leave it alone).
    /// </summary>
    Task<bool> CancelQueuedAsync(Guid runId, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// Cancel a run that is actively <see cref="AgentRunStatus.Running"/> — the operator-cancel kill path for a
    /// branch agent whose sandbox process is already launched (the running-agent half of a run cancel, alongside
    /// <see cref="CancelQueuedAsync"/> for the not-yet-launched half). A Running-guarded CAS → <c>Cancelled</c>
    /// (a deliberate cancel, NOT Failed), epoch-fenced exactly like the reconciler's abandon: the kill is issued
    /// ONLY on a won CAS, so a run that legitimately completed in the same instant (a lost CAS) is never killed
    /// out from under its worker. On a won CAS it best-effort <c>TerminateAsync</c>s the durable process tree (so
    /// the orphaned agent stops holding its workspace + burning the injected model credential) — the kill failing
    /// never undoes the cancel — and best-effort closes the run's own live native-record execution + any attempt
    /// still Running inside it (mirroring the reconciler's own abandon closes), stamped with <paramref name="cause"/>
    /// so a later reader can tell this deliberate cancel apart from a give-up or an ordinary terminal.
    /// <paramref name="reason"/> is stamped as the run's Error. Returns whether it won
    /// the row (false = no longer Running — already terminal / not yet launched → leave it alone).
    /// </summary>
    Task<bool> CancelRunningAsync(Guid runId, string reason, AgentRunAbandonCause cause, CancellationToken cancellationToken);

    /// <summary>
    /// As <see cref="CompleteAsync(Guid,AgentRunResult,CancellationToken)"/>, but ALSO fenced on
    /// <paramref name="expectedEpoch"/> — the epoch the caller claimed with (<see cref="MarkRunningAsync"/>).
    /// The status-guarded CAS additionally requires the run still carries that epoch, so a worker whose run was
    /// reclaimed (its epoch bumped) and then revived matches 0 rows and throws, rather than double-completing.
    /// Legacy compatibility only: both ownership fields must still be null. Production workers use the explicit token overload.
    /// </summary>
    Task CompleteAsync(Guid runId, AgentRunResult result, long expectedEpoch, CancellationToken cancellationToken);

    /// <summary>
    /// Read a run by id (untracked) — the SYSTEM/execution path (the executor loads any staged run to run
    /// it, regardless of team), so it is intentionally NOT team-scoped. Throws
    /// <see cref="KeyNotFoundException"/> when absent. An operator-facing read must use a team-scoped query.
    /// </summary>
    Task<AgentRun> GetAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>
    /// P3 (3.2c): the RESUMABLE session of the nearest ANCESTOR agent run at the same cell (<paramref name="nodeId"/>,
    /// <paramref name="iterationKey"/>) along this run's fork ancestry — walking <c>ParentRunId</c> up from
    /// <paramref name="parentRunId"/> (the run being forked from), NOT the flat root group, so a SIBLING rerun of the
    /// same original never resumes the other branch's conversation. Skips any ancestor that captured a session id but no
    /// transcript (not resumable), so a transcript-less nearer run never masks an older resumable one. Null when
    /// <paramref name="parentRunId"/> is null (a first run), no ancestor has a resumable session at the cell, or a
    /// prior's result is unreadable. Team-scoped on every hop. The CONTINUE producer stamps the result onto the new task.
    /// </summary>
    Task<ResumableSession?> FindResumableSessionAsync(Guid teamId, Guid? parentRunId, string nodeId, string iterationKey, CancellationToken cancellationToken);

    /// <summary>
    /// P3 (D1 retry-resume): the RESUMABLE session of the most-recent prior attempt of <paramref name="subtaskId"/> in
    /// <paramref name="supervisorRunId"/> (matched via the spawned agent's <see cref="AgentTask.SubtaskId"/>) — so a
    /// supervisor RETRY continues the failed attempt's conversation instead of restarting fresh. Null when there is no
    /// prior attempt of the subtask that captured a resumable session (both-or-neither) — the retry then cold-starts.
    /// </summary>
    Task<ResumableSession?> FindResumableSubtaskAttemptAsync(Guid teamId, Guid supervisorRunId, string subtaskId, CancellationToken cancellationToken);

    /// <summary>
    /// TEAM-SCOPED operator read of a run's live status (null when the run isn't <paramref name="teamId"/>'s,
    /// so a foreign id leaks nothing) — distinct from <see cref="GetAsync"/>, which is the un-scoped execution
    /// path. Backs the run-detail's live status header.
    /// </summary>
    Task<AgentRunSummary?> GetSummaryForTeamAsync(Guid runId, Guid teamId, CancellationToken cancellationToken);

    /// <summary>
    /// Read the run's events with <c>Sequence &gt; afterSequence</c> in order — the operator-facing
    /// live-stream / replay cursor (pass 0 for the whole log). TEAM-SCOPED: returns an empty list when the
    /// run doesn't belong to <paramref name="teamId"/>, so a foreign run id leaks neither events nor its
    /// existence.
    /// </summary>
    Task<IReadOnlyList<AgentRunEvent>> GetEventsAsync(Guid runId, Guid teamId, long afterSequence, CancellationToken cancellationToken);
}

public sealed partial class AgentRunService : IAgentRunService, IExternalAgentRunService, IRunningAgentCancellation, IScopedDependency
{
    public const string EventDataHolderKind = "agent_run_event";

    private readonly CodeSpaceDbContext _db;
    private readonly ExecutionAuthorityService _authority;
    private readonly IAdmissionController _admissionController;
    private readonly ISandboxRunnerRegistry _runners;
    private readonly IArtifactOffloader _offloader;
    private readonly IToolCallLedgerService _ledger;
    private readonly Completion.ICompletionContractStore _contracts;
    private readonly Capture.INativeRecordPlane _nativeRecords;
    private readonly Learning.IAgentLessonInjector _lessonInjector;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AgentRunService> _logger;
    private readonly Services.RunData.IRunDataCompletenessWriter? _completeness;
    // Withdraws a cancelled run's brokered model credential before its process is killed. Optional like _completeness
    // — a deployment (or a hand-built double) with no broker simply has nothing to withdraw.
    private readonly Credentials.IModelCredentialBroker? _credentialBroker;
    // Seals a task that embeds workflow secrets (AgentTaskSecrets) — task_jsonb masked, the exact copy encrypted. Optional
    // like the two above: a hand-built double that never stages such a task does not have to know about it, and one that
    // does without a sealer is refused rather than persisted in the clear.
    private readonly Workflows.Runtime.WorkflowSensitivePayloadSealer? _sealer;

    public AgentRunService(CodeSpaceDbContext db, AgentRunRuntimeServices runtime, ExecutionAuthorityService authority, ILogger<AgentRunService> logger, Services.RunData.IRunDataCompletenessWriter? completeness = null, Credentials.IModelCredentialBroker? credentialBroker = null, Workflows.Runtime.WorkflowSensitivePayloadSealer? sealer = null)
    {
        _db = db;
        _admissionController = runtime.Admission;
        _runners = runtime.Runners;
        _offloader = runtime.Offloader;
        _ledger = runtime.Ledger;
        _contracts = runtime.Contracts;
        _nativeRecords = runtime.NativeRecords;
        _lessonInjector = runtime.Lessons;
        _scopeFactory = runtime.Scopes;
        _authority = authority;
        _logger = logger;
        _completeness = completeness;
        _credentialBroker = credentialBroker;
        _sealer = sealer;
    }

    public Task<AgentRun> CreateAsync(AgentTask task, Guid teamId, Guid? workflowRunId, string? nodeId, string iterationKey = "", CancellationToken cancellationToken = default)
    {
        if (!AgentHostTypes.IsBuiltIn(AgentHostTypes.NormalizeOrDefault(task.AgentHostType)))
            throw new ArgumentException("外部运行必须指定执行端。", nameof(task));
        return CreateCoreAsync(task, teamId, workflowRunId, nodeId, iterationKey, null, null, cancellationToken);
    }

    public async Task<AgentRun> CreateExternalAsync(AgentTask task, Guid teamId, AgentRunInstanceTarget target,
        CancellationToken cancellationToken = default)
    {
        var host = AgentHostTypes.NormalizeOrDefault(task.AgentHostType);
        if (host is not (AgentHostTypes.Client or AgentHostTypes.Cloud))
            throw new ArgumentException("外部运行的宿主类型无效。", nameof(task));

        var row = await (from instance in _db.AgentInstance.AsNoTracking()
            join user in _db.User on instance.OwnerUserId equals (Guid?)user.Id into users
            from user in users.DefaultIfEmpty()
            join presence in _db.AgentInstancePresence on instance.Id equals presence.AgentInstanceId into observations
            from presence in observations.DefaultIfEmpty()
            where instance.TeamId == teamId && instance.Id == target.AgentInstanceId
                && instance.AgentHostType == host && instance.OwnerUserId == target.OwnerUserId
                && instance.LifecycleStatus == "Active" && instance.Harness == task.Harness
            select new
            {
                instance.AgentHostType,
                instance.Os,
                instance.Harness,
                instance.Model,
                instance.DriverKey,
                instance.DisplayName,
                instance.HostAppName,
                UserName = user == null ? null : user.Name,
                ClientVersion = presence == null ? null : presence.ClientVersion,
                ProtocolVersion = presence == null ? (int?)null : presence.ProtocolVersion,
                instance.Version
            }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row == null) throw new AgentInstanceUnavailableException();

        var snapshot = new
        {
            SchemaVersion = 1,
            row.AgentHostType,
            row.Os,
            row.Harness,
            row.Model,
            row.DriverKey,
            DisplayName = string.IsNullOrWhiteSpace(row.DisplayName)
                ? (row.AgentHostType == AgentHostTypes.Client
                    ? (row.UserName ?? "成员") + "·" + row.HostAppName
                    : "云端执行端")
                : row.DisplayName,
            row.ClientVersion,
            row.ProtocolVersion,
            row.Version
        };

        return await CreateCoreAsync(task, teamId, null, null, "", target.AgentInstanceId,
            JsonSerializer.Serialize(snapshot, AgentJson.Options), cancellationToken).ConfigureAwait(false);
    }

    internal Task<AgentRun> CreateWorkflowBoardRunAsync(AgentTask task, Guid teamId, Guid sourceId, CancellationToken cancellationToken) =>
        CreateCoreAsync(task, teamId, null, null, "", null, null, cancellationToken, boardWorkflowSourceId: sourceId);

    private async Task<AgentRun> CreateCoreAsync(AgentTask task, Guid teamId, Guid? workflowRunId, string? nodeId,
        string iterationKey, Guid? instanceId, string? snapshotJson, CancellationToken cancellationToken, Guid? boardWorkflowSourceId = null)
    {
        // Fail-closed admission gate (D4a): refuse the run BEFORE persisting if the team or the deployment is at
        // its in-flight cap. Throws AgentRunAdmissionException, which the engine wraps into a clean node failure
        // so an over-cap branch routes to its error edge / the map's continue-on-error rather than crashing.
        await _admissionController.EnsureAgentRunAdmittedAsync(teamId, cancellationToken).ConfigureAwait(false);

        var agentRunId = Guid.NewGuid();
        task = await _authority.AdmitAgentAsync(new AgentAuthorityAdmission(task, teamId, agentRunId, workflowRunId)
        {
            BoardWorkflowSourceId = boardWorkflowSourceId,
        }, cancellationToken).ConfigureAwait(false);
        task = await _lessonInjector.InjectAsync(new Learning.AgentLessonInjectionRequest(task, teamId, workflowRunId, nodeId, iterationKey), cancellationToken).ConfigureAwait(false);
        return await PersistCreatedAsync(new AgentRunCreation
        {
            Task = task, TeamId = teamId, RunId = agentRunId, WorkflowRunId = workflowRunId,
            NodeId = nodeId, IterationKey = iterationKey, AgentInstanceId = instanceId,
            AgentInstanceSnapshotJson = snapshotJson
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentRun> PersistCreatedAsync(AgentRunCreation creation, CancellationToken cancellationToken)
    {
        var hostType = AgentHostTypes.NormalizeOrDefault(creation.Task.AgentHostType);

        // A task staged while a workflow node executes (a supervisor's spawn, a plan reviewer) embeds that node scope's
        // secrets exactly like one the engine stages for agent.run — the node's ambient capture redactor IS its scope's
        // persistence redactor — so it is masked the same way whichever caller created it.
        var task = AgentTaskSecrets.Embed(creation.Task, Workflows.Llm.LlmCallContext.Current?.CaptureRedactor);
        var sealedTask = AgentTaskSecrets.Seal(task, _sealer);

        var run = new AgentRun
        {
            Id = creation.RunId,
            TeamId = creation.TeamId,
            AgentHostType = hostType,
            AgentInstanceId = creation.AgentInstanceId,
            AgentInstanceSnapshotJson = creation.AgentInstanceSnapshotJson,
            WorkflowRunId = creation.WorkflowRunId,
            NodeId = creation.NodeId,
            IterationKey = creation.IterationKey,
            ResumedFromAgentRunId = creation.Task.ResumedFromAgentRunId,   // promoted from task_jsonb to a column, like AgentDefinitionId
            Harness = creation.Task.Harness,
            AgentDefinitionId = creation.Task.AgentDefinitionId,   // promoted from task_jsonb to a column so the runs index can filter by agent
            Status = AgentRunStatus.Queued,

            // The task envelope is NOT all our own words: the P5-2 retry path folds the prior attempt's acceptance
            // check output — a raw subprocess tail — into task.Goal, so the incident's own retry can arrive here
            // carrying the very byte that killed the first attempt. Sanitized at THIS seam rather than at the splice
            // because this is where the bytes meet the column (AgentTaskSecrets.Seal). A task that embeds workflow
            // secrets lands MASKED here; the executor launches from the sealed exact copy beside it.
            TaskJson = sealedTask.PublicJson,
            SealedTaskCiphertext = sealedTask.Ciphertext,
        };

        _db.AgentRun.Add(run);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Agent run created. RunId={RunId} Harness={Harness} TeamId={TeamId}", run.Id, run.Harness, creation.TeamId);

        // Staked from the PERSISTED task: the completion composer re-derives the contract hash from task_jsonb, so a
        // goal masked there must be the goal hashed here or the two would never agree.
        var stakedTask = sealedTask.Ciphertext is null ? task : JsonSerializer.Deserialize<AgentTask>(sealedTask.PublicJson, AgentJson.Options)!;
        await StakeWorkflowAgentObligationsAsync(stakedTask, creation.TeamId, creation.WorkflowRunId, creation.NodeId, creation.IterationKey, cancellationToken).ConfigureAwait(false);

        return run;
    }

    private sealed record AgentRunCreation
    {
        public required AgentTask Task { get; init; }
        public required Guid TeamId { get; init; }
        public required Guid RunId { get; init; }
        public Guid? AgentInstanceId { get; init; }
        public string? AgentInstanceSnapshotJson { get; init; }
        public Guid? WorkflowRunId { get; init; }
        public string? NodeId { get; init; }
        public required string IterationKey { get; init; }
    }

    /// <summary>
    /// P4-U1/U2 (workflow agent lanes onto the completion spine): a contract-bearing task dispatched OUTSIDE the
    /// supervisor (no WorkUnitRef — the supervisor stakes its own units at its own chokepoint) stakes ITS unit's
    /// obligations at authorization, exactly like a supervisor unit: acceptance Required plus delivery/output
    /// Required-or-authorized-NA per the task's own change expectation. The unit is the run's (node, iteration)
    /// coordinate, so a map's items stake DISTINCT rows instead of overwriting one root. Best-effort — a ledger
    /// fault never strands the dispatch; the composer reads an incomplete obligation set as Unknown.
    /// </summary>
    private async Task StakeWorkflowAgentObligationsAsync(AgentTask task, Guid teamId, Guid? workflowRunId, string? nodeId, string iterationKey, CancellationToken cancellationToken)
    {
        if (workflowRunId is not { } runId || task.Acceptance is null || task.WorkUnit is not null) return;

        try
        {
            // The one builder the pre-rollback unseal re-stakes through too (SealedPayloadUnsealService), so the two
            // can never stake different shapes for the same unit.
            var requirements = AgentAcceptanceContract.WorkflowAgentRequirements(task, nodeId, iterationKey, runId);

            await _contracts.UpsertRequirementsAsync(runId, teamId, requirements, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Staking workflow-agent completion obligations failed for run {RunId}; dispatch proceeds", workflowRunId);
        }
    }

    public async Task<long> MarkRunningAsync(Guid runId, CancellationToken cancellationToken)
    {
        await EnsureLegacyWriterAsync(runId, cancellationToken).ConfigureAwait(false);
        var run = await LoadAsync(runId, cancellationToken).ConfigureAwait(false);

        EnsureTransition(run, AgentRunStatus.Running);
        await _authority.EnsureAgentActionAsync(runId, run.TeamId, cancellationToken).ConfigureAwait(false);

        run.Status = AgentRunStatus.Running;
        run.StartedAt = DateTimeOffset.UtcNow;
        run.HeartbeatAt = DateTimeOffset.UtcNow;
        run.LeaseExpiresAt = AgentRunLiveness.NextLeaseExpiry();   // start the lease; the heartbeat renews it
        run.FenceEpoch += 1;   // bump on claim; the claimer completes under this epoch, so a later reclaim fences it out

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return run.FenceEpoch;
    }

    public async Task HeartbeatAsync(Guid runId, CancellationToken cancellationToken)
    {
        // Lock before sampling database time; UPDATE target expressions alone can be evaluated before a lock wait.
        // A terminal row cannot acquire a fresh execution lease.
        await EnsureLegacyWriterAsync(runId, cancellationToken).ConfigureAwait(false);
        var duration = AgentRunLiveness.LeaseDuration;
        await _db.Database.ExecuteSqlInterpolatedAsync($"WITH locked AS MATERIALIZED (SELECT id FROM agent_run WHERE id = {runId} FOR UPDATE) UPDATE agent_run AS target SET heartbeat_at = clock_timestamp(), lease_expires_at = clock_timestamp() + {duration} FROM locked WHERE target.id = locked.id AND target.status = {nameof(AgentRunStatus.Running)} AND target.owner_id IS NULL AND target.reattach_reservation_id IS NULL", cancellationToken).ConfigureAwait(false);
        await EnsureLegacyWriterAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ReclaimForReattachAsync(Guid runId, CancellationToken cancellationToken) => await ReserveReattachCoreAsync(runId, true, null, cancellationToken).ConfigureAwait(false) is not null;

    public async Task SetRunnerHandleAsync(Guid runId, string handleJson, CancellationToken cancellationToken)
    {
        await EnsureLegacyWriterAsync(runId, cancellationToken).ConfigureAwait(false);
        // Tracking-free set-based UPDATE (like HeartbeatAsync): a pure UPDATE that never participates in
        // optimistic concurrency. Safe to bump the row independently of the executor's tracked instance because
        // CompleteAsync flips status via a status-guarded CAS (not the xmin token), so neither this write nor the
        // heartbeat's pings can block completion. A missing row is a harmless no-op.
        await _db.AgentRun
            .Where(r => r.Id == runId && r.OwnerId == null && r.ReattachReservationId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RunnerHandleJson, handleJson)
                .SetProperty(r => r.SpoolCleanupAttempts, 0)
                .SetProperty(r => r.SpoolCleanupLastAttemptAt, (DateTimeOffset?)null)
                .SetProperty(r => r.SpoolCleanupNextAttemptAt, (DateTimeOffset?)null)
                .SetProperty(r => r.SpoolCleanupLastErrorCode, (string?)null), cancellationToken)
            .ConfigureAwait(false);
        await EnsureLegacyWriterAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetSandboxConfinementAsync(Guid runId, string confinementJson, CancellationToken cancellationToken)
    {
        await EnsureLegacyWriterAsync(runId, cancellationToken).ConfigureAwait(false);
        // Same tracking-free set-based UPDATE as the handle write, and for the same reasons — it must never
        // participate in the executor's optimistic concurrency or block a completion CAS. A missing row is a no-op.
        await _db.AgentRun
            .Where(r => r.Id == runId && r.OwnerId == null && r.ReattachReservationId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.SandboxConfinementJson, confinementJson), cancellationToken)
            .ConfigureAwait(false);
        await EnsureLegacyWriterAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    public Task<AgentRunEvent> AppendEventAsync(Guid runId, AgentEvent @event, CancellationToken cancellationToken) => AppendOneEventAsync(new(runId, null, "legacy"), @event, cancellationToken);
    public Task<AgentRunEvent> AppendEventAsync(AgentRunOwnerToken owner, AgentEvent @event, CancellationToken cancellationToken) => AppendOneEventAsync(new(owner.RunId, owner, "worker"), @event, cancellationToken);
    public Task<AgentRunEvent> AppendSystemEventAsync(Guid runId, AgentEvent @event, CancellationToken cancellationToken) => AppendOneEventAsync(new(runId, null, "system"), @event, cancellationToken);
    public async Task AppendEventsAsync(Guid runId, IReadOnlyList<AgentEvent> events, CancellationToken cancellationToken) => await AppendEventsCoreAsync(new(runId, null, "legacy"), Minted(events), cancellationToken).ConfigureAwait(false);
    public async Task AppendEventsAsync(AgentRunOwnerToken owner, IReadOnlyList<PendingAgentEvent> events, CancellationToken cancellationToken) => await AppendEventsCoreAsync(new(owner.RunId, owner, "worker"), events, cancellationToken).ConfigureAwait(false);

    private async Task<AgentRunEvent> AppendOneEventAsync(AgentEventWriter writer, AgentEvent @event, CancellationToken cancellationToken)
    {
        var pending = new PendingAgentEvent(Guid.NewGuid(), @event);
        await AppendEventsCoreAsync(writer, [pending], cancellationToken).ConfigureAwait(false);
        return await _db.AgentRunEvent.AsNoTracking().SingleAsync(e => e.Id == pending.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Row ids for a batch whose writer never offers it twice, minted here exactly where they always were.</summary>
    private static IReadOnlyList<PendingAgentEvent> Minted(IReadOnlyList<AgentEvent> events) => events.Select(@event => new PendingAgentEvent(Guid.NewGuid(), @event)).ToList();

    private async Task AppendEventsCoreAsync(AgentEventWriter writer, IReadOnlyList<PendingAgentEvent> events, CancellationToken cancellationToken)
    {
        var runId = writer.RunId;
        if (writer.Owner is { } owner) await AssertOwnershipAsync(owner, cancellationToken).ConfigureAwait(false);
        else if (writer.Kind == "legacy") await EnsureLegacyWriterAsync(runId, cancellationToken).ConfigureAwait(false);
        if (events.Count == 0) return;

        // ONE round-trip, ONE statement, with the per-run BIGSERIAL `sequence` assigned in STRICT emission order.
        // EF's batched AddRange does NOT preserve insert order for same-type rows — it sorts the modification
        // commands (by primary key, among other keys), and our PK is a random Guid, so the change tracker would
        // scramble the order in which Postgres assigns the serial. The live log + replay cursor both read by
        // `sequence`, so a scrambled serial = a scrambled stream. We pin the order in SQL instead: unnest the
        // three parallel arrays WITH ORDINALITY and INSERT … SELECT … ORDER BY ord, so Postgres produces (and
        // thus serial-stamps) the rows in array order. This holds because Postgres never parallelizes the writing
        // side of a single INSERT … SELECT — the ModifyTable node consumes the sorted stream row-by-row and calls
        // nextval() in that order; the ordering tests (single batch, cross-batch monotonicity, 300-row) guard it.
        // The parameter count is fixed regardless of batch size (one array per column plus the owner receipt — never
        // string-concatenated), so a 256-event flush is one bind, not hundreds of placeholders. `id` is the writer's
        // (see PendingAgentEvent) and `occurred_at` is DB-stamped with NOW(); append-only INSERT — the immutability
        // trigger (UPDATE/DELETE-only) is unaffected. ON CONFLICT (id) DO NOTHING is what makes a re-offered batch land
        // once: its rows keep the sequence the first offer gave them, and the re-offer's nextval() calls only leave a
        // gap in a serial nothing reads as dense.
        var ids = new Guid[events.Count];
        var kinds = new string[events.Count];
        var texts = new string[events.Count];
        var data = new string?[events.Count];
        var dataArtifactIds = new Guid?[events.Count];

        for (var i = 0; i < events.Count; i++)
        {
            ids[i] = events[i].Id;
            kinds[i] = events[i].Event.Kind.ToString();   // matches the entity's HasConversion<string>() (enum member name)

            // A harness line can carry a stray U+0000 (a subprocess pipe, a model completion), and Postgres holds
            // it in NEITHER column type: `text` refuses the raw byte, `jsonb` refuses the escape a JSON writer
            // makes of it. Unsanitized, one such byte fails this INSERT with 22021, and because the flush carries
            // the whole batch it takes the run down over a character that renders as nothing. See PersistedText.
            texts[i] = PersistedText.Sanitize(events[i].Event.Text)!;
            data[i] = PersistedText.SanitizeJson(events[i].Event.Data?.GetRawText());
        }

        await OffloadLargeDataPayloadsAsync(runId, ids, data, dataArtifactIds, cancellationToken).ConfigureAwait(false);

        const string sql =
            "WITH locked AS MATERIALIZED (SELECT id, status, owner_id, reattach_reservation_id, fence_epoch, lease_expires_at FROM agent_run WHERE id = {0} FOR UPDATE) " +
            "INSERT INTO agent_run_event (id, agent_run_id, kind, text, data_json, data_artifact_id, writer_kind, writer_owner_id, writer_epoch) " +
            "SELECT e.id, {0}, e.kind, e.text, CAST(e.data AS jsonb), e.data_artifact_id, {6}, CASE WHEN {6} = 'worker' THEN {7}::uuid ELSE NULL END, CASE WHEN {6} = 'worker' THEN {8}::bigint ELSE NULL END " +
            "FROM unnest({1}::uuid[], {2}::text[], {3}::text[], {4}::text[], {5}::uuid[]) WITH ORDINALITY AS e(id, kind, text, data, data_artifact_id, ord) CROSS JOIN locked " +
            "WHERE {6} = 'system' OR ({6} = 'legacy' AND locked.owner_id IS NULL AND locked.reattach_reservation_id IS NULL) OR ({6} = 'worker' AND locked.owner_id = {7} AND locked.fence_epoch = {8} AND locked.status = 'Running' AND locked.lease_expires_at > clock_timestamp()) ORDER BY e.ord " +
            "ON CONFLICT (id) DO NOTHING";

        var inserted = await _db.Database.ExecuteSqlRawAsync(sql, new object[] { runId, ids, kinds, texts, data, dataArtifactIds, writer.Kind, writer.Owner?.OwnerId ?? Guid.Empty, writer.Owner?.Epoch ?? 0 }, cancellationToken).ConfigureAwait(false);
        if (inserted != events.Count && !await AlreadyAppendedAsync(runId, ids, cancellationToken).ConfigureAwait(false)) throw new AgentRunOwnershipLostException(runId);
    }

    /// <summary>
    /// Whether every row of a batch the INSERT did not take is already this run's — the one legitimate short count
    /// once rows carry their writer's ids: an earlier offer of the SAME batch committed before its acknowledgement was
    /// lost. Anything less than the whole batch is the refusal the count has always meant.
    /// </summary>
    private async Task<bool> AlreadyAppendedAsync(Guid runId, Guid[] ids, CancellationToken cancellationToken) =>
        await _db.AgentRunEvent.AsNoTracking().CountAsync(e => e.AgentRunId == runId && ids.Contains(e.Id), cancellationToken).ConfigureAwait(false) == ids.Length;

    /// <summary>
    /// D2 #1: offload any oversize structured payload (data_json) to the content-addressed artifact
    /// store via the shared <see cref="IArtifactOffloader"/>, nulling the inline value + recording the ref in the
    /// parallel <paramref name="dataArtifactIds"/> array. The common case — every payload small or absent — does
    /// ZERO I/O (no team lookup, no store call), so both append paths' common case is unchanged; the team id is
    /// resolved once, lazily, only when something actually needs offloading.
    /// </summary>
    private sealed record AgentEventWriter(Guid RunId, AgentRunOwnerToken? Owner, string Kind);

    private async Task OffloadLargeDataPayloadsAsync(Guid runId, Guid[] holderIds, string?[] data, Guid?[] dataArtifactIds, CancellationToken cancellationToken)
    {
        Guid? teamId = null;

        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] is not { } payload || System.Text.Encoding.UTF8.GetByteCount(payload) <= ArtifactStoreConfig.InlineThresholdBytes)
                continue;

            teamId ??= await _db.AgentRun.AsNoTracking().Where(r => r.Id == runId).Select(r => (Guid?)r.TeamId)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"AgentRun {runId} not found — cannot offload its event payload.");

            var request = new ArtifactRetentionOffloadRequest(teamId.Value, payload, "application/json", ArtifactRetentionClass.AgentRunEventData, EventDataHolderKind, holderIds[i]);
            var (_, artifactId) = _offloader is IArtifactRetentionOffloader retentionOffloader
                ? await retentionOffloader.OffloadDeclaredIfLargeAsync(request, cancellationToken).ConfigureAwait(false)
                : await _offloader.OffloadIfLargeAsync(teamId.Value, payload, "application/json", cancellationToken).ConfigureAwait(false);

            if (artifactId is { })
            {
                data[i] = null;
                dataArtifactIds[i] = artifactId;
            }
        }
    }

    public Task CompleteAsync(Guid runId, AgentRunResult result, CancellationToken cancellationToken) =>
        CompleteCoreAsync(new(runId, null, null), result, cancellationToken);

    public Task CompleteAsync(Guid runId, AgentRunResult result, long expectedEpoch, CancellationToken cancellationToken) =>
        CompleteCoreAsync(new(runId, expectedEpoch, null), result, cancellationToken);

    public Task CompleteAsync(AgentRunOwnerToken owner, AgentRunResult result, CancellationToken cancellationToken) => CompleteCoreAsync(new(owner.RunId, owner.Epoch, owner), result, cancellationToken);

    public Task RejectQueuedAsync(Guid runId, AgentRunResult result, CancellationToken cancellationToken) => CompleteCoreAsync(new(runId, null, null, QueuedOnly: true), result, cancellationToken);

    private sealed record CompletionWriter(Guid RunId, long? ExpectedEpoch, AgentRunOwnerToken? Owner, bool QueuedOnly = false);

    private async Task CompleteCoreAsync(CompletionWriter writer, AgentRunResult result, CancellationToken cancellationToken)
    {
        // A terminal write owns its transaction: it holds the run's decision locks from its contract check to its commit,
        // and nothing may learn the run landed before that commit is durable — joining a caller's transaction would stretch
        // both across the caller's whole command.
        if (_db.Database.CurrentTransaction is not null) throw new InvalidOperationException("A terminal write commits in a transaction of its own and cannot join an ambient one.");

        var runId = writer.RunId;
        var owner = writer.Owner;
        if (owner is not null) await AssertOwnershipAsync(owner, cancellationToken).ConfigureAwait(false);
        else await EnsureLegacyWriterAsync(runId, cancellationToken).ConfigureAwait(false);
        if (!AgentRunStateMachine.IsTerminal(result.Status))
            throw new AgentRunTransitionException($"AgentRunResult.Status must be terminal — got {result.Status}.");

        // Read the current status FRESH + untracked, then flip via a status-guarded CAS — NOT a tracked save on
        // the xmin token. The worker heartbeats its own run on a separate DbContext (HeartbeatAsync), bumping the
        // row's xmin every interval; a tracked Complete would then fail its optimistic-concurrency check on any
        // run that outlived one heartbeat (~window/3) and never land terminal — stranding it Running until the
        // reconciler abandoned it. Guarding on STATUS instead means the worker's own liveness pings can't block
        // its completion, while a genuine concurrent transition (the reconciler abandoning this run) still wins
        // the CAS and this side loses cleanly. Mirrors the reconciler's idempotent CAS.
        //
        // When expectedEpoch is supplied (the executor's claim epoch), the CAS ALSO requires the run still
        // carries that epoch — so a worker whose run was reclaimed (the reclaim bumps fence_epoch) and then
        // revived matches 0 rows and loses, instead of double-completing. A null epoch (an unfenced caller)
        // keeps the status-only guard.
        var snapshot = await _db.AgentRun.AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => new { r.Status, r.TeamId, r.WorkflowRunId })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"AgentRun {runId} not found.");

        var current = snapshot.Status;
        if (writer.QueuedOnly && current != AgentRunStatus.Queued) throw new AgentRunTransitionException($"AgentRun {runId} has already been claimed; a preclaim refusal cannot complete it.");

        // Checked on the result as handed in: the completion contract below only ever re-grades a would-be Succeeded to
        // NeedsReview, which is legal from exactly the same states.
        if (!AgentRunStateMachine.IsLegalTransition(current, result.Status))
            throw new AgentRunTransitionException($"Illegal AgentRun transition {current} → {result.Status} (run {runId}).");

        // D2/D3: large fields (the unified diff, the faithful raw transcript) are offloaded to the content-addressed
        // artifact store (team-scoped) and only the ref kept — so result_jsonb stays bounded instead of carrying an
        // unbounded blob. Small fields stay inline. Done BEFORE serialize so the persisted result carries the refs.
        result = await OffloadOrShedAsync(runId, result, snapshot.TeamId, cancellationToken).ConfigureAwait(false);

        result = await LandTerminalAsync(writer, current, result, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Agent run completed. RunId={RunId} Status={Status}", runId, result.Status);

        // P2 (ledger-version full coverage): the terminal result is in the completion composer's read set — a
        // completion landing between a compose read and its terminal stamp must move the version so the CAS refuses.
        if (snapshot.WorkflowRunId is { } boundRunId)
            await Services.Completion.CompletionLedgerVersionBump.BumpAsync(_db, boundRunId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Write the terminal (<see cref="WriteTerminalAsync"/>), and write it once more when the first attempt failed on a
    /// TRANSIENT database fault (<see cref="TransientDatabaseFault"/>) that left nothing behind — the run still stands
    /// exactly where this writer's CAS expects it. That is a deadlock victim, a lock wait past
    /// <see cref="StoppedRunDecisions.LockTimeout"/>, or a connection lost between the terminal UPDATE and its COMMIT, which
    /// rolls the whole write back where an autocommitted UPDATE used to have landed. A fault after a commit that DID land
    /// finds this worker's own terminal and returns it as it landed; for any other writer, and on a second fault, the
    /// fault surfaces as it is.
    /// </summary>
    private async Task<AgentRunResult> LandTerminalAsync(CompletionWriter writer, AgentRunStatus current, AgentRunResult result, CancellationToken cancellationToken)
    {
        try
        {
            return await WriteTerminalAsync(writer, current, result, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception fault) when (TransientDatabaseFault.Is(fault))
        {
            if (!await IsStillLiveForAsync(writer, current, cancellationToken).ConfigureAwait(false))
            {
                if (await ReadOwnTerminalAsync(writer, cancellationToken).ConfigureAwait(false) is { } landed) return landed;

                throw;
            }

            _logger.LogWarning(fault, "Agent run {RunId} terminal write hit a transient database fault before it committed; writing it once more", writer.RunId);

            return await WriteAgainAsync(writer, current, result, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The second attempt. The probe before it is a plain read, so a first attempt whose commit was still in doubt reads
    /// live: this write then waits on that attempt's locks and loses its CAS to the terminal this worker landed itself.
    /// Lost to its own terminal, it returns what landed — an ownership loss would make the executor skip the settling,
    /// notifying and harness steps owed to a run it did finish.
    /// </summary>
    private async Task<AgentRunResult> WriteAgainAsync(CompletionWriter writer, AgentRunStatus current, AgentRunResult result, CancellationToken cancellationToken)
    {
        try
        {
            return await WriteTerminalAsync(writer, current, result, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentRunOwnershipLostException)
        {
            if (await ReadOwnTerminalAsync(writer, cancellationToken).ConfigureAwait(false) is { } landed) return landed;

            throw;
        }
    }

    /// <summary>The terminal this worker landed itself, as stored: past Running under its own owner id and fence epoch, which every other terminal writer bumps (the executor reads the same predicate as "my terminal"). Null for a legacy writer, whose terminal carries nothing that tells it from another's.</summary>
    private async Task<AgentRunResult?> ReadOwnTerminalAsync(CompletionWriter writer, CancellationToken cancellationToken)
    {
        if (writer.Owner is not { } owner) return null;

        var resultJson = await _db.AgentRun.AsNoTracking()
            .Where(r => r.Id == owner.RunId && r.OwnerId == owner.OwnerId && r.FenceEpoch == owner.Epoch && r.Status != AgentRunStatus.Running && r.Status != AgentRunStatus.Queued)
            .Select(r => r.ResultJson)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        return resultJson is null ? null : JsonSerializer.Deserialize<AgentRunResult>(resultJson, AgentJson.Options);
    }

    /// <summary>
    /// The contract check, the terminal write and the close of the decisions the run leaves unanswered, as one transaction
    /// entered with the run's decisions locked: an answer racing the end either committed before the check (which then sees
    /// it answered) or waits for this commit and is refused, the decision closed. Checked and closed in two steps instead,
    /// an answer landing between them was told "answered" by a run that had just recorded its question as unanswered.
    /// Returns the result as it landed, re-graded by the contract; the offload before it stays outside, so no row lock is
    /// held across its I/O.
    /// </summary>
    private async Task<AgentRunResult> WriteTerminalAsync(CompletionWriter writer, AgentRunStatus current, AgentRunResult result, CancellationToken cancellationToken)
    {
        await using var terminal = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await StoppedRunDecisions.BoundLockWaitsAsync(_db, cancellationToken).ConfigureAwait(false);
        await StoppedRunDecisions.LockAsync(_db, writer.RunId, cancellationToken).ConfigureAwait(false);

        var landed = await ApplyCompletionContractAsync(writer.RunId, result, cancellationToken).ConfigureAwait(false);

        await FlipTerminalAsync(writer, current, landed, cancellationToken).ConfigureAwait(false);

        // The run is over, so nothing reads an answer now: its unanswered decisions close with it, out of the queue and
        // the Room. After the flip, so a completion that lost its CAS leaves them to whoever landed the run.
        await StoppedRunDecisions.ExpireAsync(_db, writer.RunId, StoppedRunDecisions.EndedError, cancellationToken).ConfigureAwait(false);
        await terminal.CommitAsync(cancellationToken).ConfigureAwait(false);

        return landed;
    }

    /// <summary>The terminal CAS: the owner-fenced flip for a worker holding the run, the status- and epoch-guarded one for a legacy writer. Throws when it lost the run.</summary>
    private async Task FlipTerminalAsync(CompletionWriter writer, AgentRunStatus current, AgentRunResult result, CancellationToken cancellationToken)
    {
        var runId = writer.RunId;
        var expectedEpoch = writer.ExpectedEpoch;
        var owner = writer.Owner;

        // Summary, ExitReason, Error and the inline transcript are all harness words — any of them can carry a NUL
        // that neither jsonb nor text will take. A run that DID its work must not fail at the last statement.
        var resultJson = PersistedText.SanitizeJson(JsonSerializer.Serialize(result, AgentJson.Options))!;
        var sessionId = PersistedText.Sanitize(result.SessionId);
        var error = PersistedText.Sanitize(result.Error);

        // 3c: the terminal write RELEASES the mid-run session checkpoint. It existed to let another host continue a
        // run whose own host died, and this run has now landed — so the reference is stale by definition, and holding
        // it would pin the artifact Referenced (terminal in the retention ledger) beside the end-of-run transcript the
        // result already carries. Clearing it here is what turns the survivor of a run's minute-by-minute checkpoints
        // into a reap candidate; the intermediates were already unreferenced the moment the next one replaced them.
        int flipped;
        if (owner is not null)
        {
            flipped = await _db.Database.ExecuteSqlInterpolatedAsync($"WITH locked AS MATERIALIZED (SELECT id FROM agent_run WHERE id = {runId} FOR UPDATE) UPDATE agent_run AS target SET status = {result.Status.ToString()}, result_jsonb = CAST({resultJson} AS jsonb), session_id = {sessionId}, error = {error}, completed_at = clock_timestamp(), session_transcript_checkpoint_artifact_id = NULL, session_transcript_checkpoint_at = NULL FROM locked WHERE target.id = locked.id AND target.status = {current.ToString()} AND target.owner_id = {owner.OwnerId} AND target.fence_epoch = {owner.Epoch} AND target.lease_expires_at > clock_timestamp()", cancellationToken).ConfigureAwait(false);
            if (flipped == 0) throw new AgentRunOwnershipLostException(runId);
        }
        else
        {
            flipped = await _db.AgentRun.Where(r => r.Id == runId && r.Status == current && r.OwnerId == null && r.ReattachReservationId == null && (expectedEpoch == null || r.FenceEpoch == expectedEpoch))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, result.Status).SetProperty(r => r.ResultJson, resultJson).SetProperty(r => r.SessionId, sessionId).SetProperty(r => r.Error, error).SetProperty(r => r.CompletedAt, (DateTimeOffset?)DateTimeOffset.UtcNow)
                    .SetProperty(r => r.SessionTranscriptCheckpointArtifactId, (Guid?)null).SetProperty(r => r.SessionTranscriptCheckpointAt, (DateTimeOffset?)null), cancellationToken).ConfigureAwait(false);
            if (flipped == 0)
            {
                await EnsureLegacyWriterAsync(runId, cancellationToken).ConfigureAwait(false);
                throw new AgentRunTransitionException($"AgentRun {runId} was no longer {current} at completion — a concurrent transition won the race.");
            }
        }
    }

    /// <summary>Whether the run still stands exactly where <paramref name="writer"/>'s CAS expects it — so a terminal write that faulted before its commit landed nothing, and writing it again cannot overwrite anyone's terminal.</summary>
    private async Task<bool> IsStillLiveForAsync(CompletionWriter writer, AgentRunStatus current, CancellationToken cancellationToken)
    {
        var run = _db.AgentRun.AsNoTracking().Where(r => r.Id == writer.RunId && r.Status == current);

        var live = writer.Owner is { } owner
            ? run.Where(r => r.OwnerId == owner.OwnerId && r.FenceEpoch == owner.Epoch)
            : run.Where(r => r.OwnerId == null && r.ReattachReservationId == null && (writer.ExpectedEpoch == null || r.FenceEpoch == writer.ExpectedEpoch));

        return await live.AnyAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Completion contract: a run can NEVER land Succeeded while a decision it raised is still unanswered — re-grade
    /// Succeeded → NeedsReview(NeedsDecision) so the unanswered ask isn't buried under "success". Enforced at the normal
    /// completion's choke point AND mirrored in the reconciler's spool recovery, so the invariant holds on every terminal
    /// write path. Only a would-be Succeeded needs the lookup; every other terminal passes through.
    /// </summary>
    private async Task<AgentRunResult> ApplyCompletionContractAsync(Guid runId, AgentRunResult result, CancellationToken cancellationToken)
    {
        if (result.Status != AgentRunStatus.Succeeded) return result;

        // A1 (HARD gate): a raised-but-unanswered decision can never be buried under a green Succeeded.
        var pendingDecisionId = await _ledger.FindBlockingDecisionIdAsync(runId, cancellationToken).ConfigureAwait(false);
        result = AgentCompletionContract.ApplyPendingDecision(result, pendingDecisionId);

        // A2 (BEST-EFFORT net, opt-in): if no decision fired but the agent's FINAL message reads as an unresolved
        // question handed back to the human, re-grade to NeedsReview(NeedsReview). A1 takes precedence — this runs
        // only while still Succeeded, so a concrete decision outranks the heuristic. Flag-gated default-OFF.
        return result.Status == AgentRunStatus.Succeeded && FinalOutputReview.Enabled ? FinalOutputReview.ReGrade(result) : result;
    }

    /// <summary>
    /// D2: if the unified diff is larger than the artifact inline threshold, offload it to the content-addressed
    /// artifact store (team-scoped) and return the result with <c>Patch</c> cleared + <c>PatchArtifactId</c> set —
    /// so <c>result_jsonb</c> stays bounded. An existing artifact id is the producer's authoritative full diff;
    /// completion clears its bounded inline carrier without re-offloading or replacing that identity. A small/empty
    /// diff without an existing artifact stays inline. Idempotent: the store dedups by sha, so a re-completion
    /// (reattach) reuses the same artifact id.
    /// </summary>
    /// <summary>
    /// Offloads the result's large payloads, and when the store cannot take them, SHEDS them rather than letting the
    /// completion throw.
    ///
    /// <para>The throw was the worse outcome by every measure: it escaped to the executor's catch-all, which replaced
    /// the ENTIRE finished result — status, produced branch, pushed commit, acceptance verdict, changed files, usage —
    /// with a synthetic <c>Failed/executor-error</c>. A run that did its work and pushed its branch read as failed,
    /// inviting a re-run that re-fires side effects, while the workspace was disposed and the spool reaped, so the
    /// blobs were lost anyway. Shedding keeps the truth: the outcome and every small fact survive, only the payloads
    /// the store refused are absent — and their readers already answer that absence with a typed unavailable, not a
    /// crash.</para>
    ///
    /// <para>Shedding cannot keep the bytes inline: unbounded <c>result_jsonb</c> is the exact thing offloading
    /// exists to prevent. Partial success is preserved — fields whose offload committed before the failure keep their
    /// refs, because the <c>with</c>-chain reassigns <paramref name="result"/> after each step.</para>
    /// </summary>

    /// <summary>The blessed capture-gap producer shape (mirrors <c>WorkflowEngine.NoticeOutputsNotOffloadedAsync</c>): bad news lands on its own transaction; its own failure is loud.</summary>
    private async Task NoticeDeliverableLossAsync(Guid runId, Guid teamId, string subjectId, string detail)
    {
        if (_completeness is null) return;   // optional capture plane (test construction) — production DI supplies it

        try
        {
            await _completeness.NoticeAsync(new WorkflowRunCaptureGap
            {
                Id = Guid.NewGuid(), TeamId = teamId, AgentRunId = runId,
                SubjectKind = CodeSpace.Messages.Contracts.WorkflowRunDataOwnerKinds.Deliverable, SubjectId = subjectId,
                RangeKind = CaptureGapRangeKind.Unbounded, Reason = CaptureGapReason.WriteRefused,
                ReasonDetail = detail, CaptureSource = "in-process",
                NoticedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Agent run {RunId}: a deliverable loss occurred AND its capture-gap record could not be written ({Subject})", runId, subjectId);
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private async Task<AgentRunResult> OffloadOrShedAsync(Guid runId, AgentRunResult result, Guid teamId, CancellationToken cancellationToken)
    {
        try
        {
            result = await OffloadLargePatchAsync(result, teamId, cancellationToken).ConfigureAwait(false);
            result = await OffloadLargeRepositoryPatchesAsync(result, teamId, cancellationToken).ConfigureAwait(false);
            result = await OffloadLargeTranscriptAsync(result, teamId, cancellationToken).ConfigureAwait(false);
            result = await OffloadLargeSessionTranscriptAsync(result, teamId, cancellationToken).ConfigureAwait(false);

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var shed = ShedUnoffloadedPayloads(result);
            _logger.LogError(exception,
                "Agent run completion could not offload large payloads and shed them to preserve the run's outcome: patch={PatchShed}, repositoryPatches={RepositoryPatchesShed}, transcript={TranscriptShed}, sessionTranscript={SessionTranscriptShed}. The run's status, branch, acceptance and changed files are intact; the shed bytes remain in the spool until the reaper's window closes.",
                shed.PatchShed, shed.RepositoryPatchesShed, shed.TranscriptShed, shed.SessionTranscriptShed);

            // Deliverable-loss honesty: a shed patch lost BOTH carriers (no artifact ref, inline dropped) — name the
            // loss on the surviving result (the preview renders it instead of a clickable 404) and as a capture gap.
            var reason = $"the patch's bytes were shed after the store refused the offload — {exception.GetType().Name}: {Truncate(exception.Message, 300)}";
            if (shed.PatchShed) await NoticeDeliverableLossAsync(runId, teamId, "patch:primary", reason).ConfigureAwait(false);

            return shed.PatchShed ? shed.Result with { PatchLossReason = reason } : shed.Result;
        }
    }

    /// <summary>Drops every large payload that did not get an artifact ref, keeping everything else byte-identical. Small payloads stay: they were never going to the store.</summary>
    private static ShedOutcome ShedUnoffloadedPayloads(AgentRunResult result)
    {
        static bool TooLarge(string? text) => text is not null && System.Text.Encoding.UTF8.GetByteCount(text) > ArtifactStoreConfig.InlineThresholdBytes;

        var patchShed = result.PatchArtifactId is null && TooLarge(result.Patch);
        var transcriptShed = result.TranscriptArtifactId is null && TooLarge(result.Transcript);
        var sessionShed = result.SessionTranscriptArtifactId is null && TooLarge(result.SessionTranscript);
        var repositories = result.RepositoryResults.Count == 0 ? result.RepositoryResults
            : result.RepositoryResults.Select(repo => repo.PatchArtifactId is null && TooLarge(repo.Patch) ? repo with { Patch = string.Empty } : repo).ToList();
        var repositoriesShed = result.RepositoryResults.Where(repo => repo.PatchArtifactId is null && TooLarge(repo.Patch)).Count();

        return new ShedOutcome(result with
        {
            Patch = patchShed ? string.Empty : result.Patch,
            Transcript = transcriptShed ? string.Empty : result.Transcript,
            SessionTranscript = sessionShed ? string.Empty : result.SessionTranscript,
            RepositoryResults = repositories,
        }, patchShed, repositoriesShed, transcriptShed, sessionShed);
    }

    private sealed record ShedOutcome(AgentRunResult Result, bool PatchShed, int RepositoryPatchesShed, bool TranscriptShed, bool SessionTranscriptShed);

    private async Task<AgentRunResult> OffloadLargePatchAsync(AgentRunResult result, Guid teamId, CancellationToken cancellationToken)
    {
        if (result.PatchArtifactId is not null)
            return result with { Patch = string.Empty };

        var (inline, artifactId) = await _offloader.OffloadIfLargeAsync(teamId, result.Patch, "text/x-diff", cancellationToken).ConfigureAwait(false);

        return artifactId is null ? result : result with { Patch = inline, PatchArtifactId = artifactId };
    }

    /// <summary>
    /// D2 (multi-repo): offload EACH writable repo's per-repo diff exactly like the top-level patch — a per-repo diff
    /// larger than the inline threshold moves to the team-scoped artifact store, clearing its inline <c>Patch</c> +
    /// setting <c>PatchArtifactId</c>, so <c>result_jsonb</c> stays bounded even for a many-repo change set. Existing
    /// artifact ids remain the producer's authoritative full diffs and only their bounded inline carriers are cleared.
    /// A single-repo run has no <see cref="AgentRunResult.RepositoryResults"/> → a no-op (byte-identical). Idempotent
    /// (the store dedups by sha), so a re-completion reuses the same artifact ids.
    /// </summary>
    private async Task<AgentRunResult> OffloadLargeRepositoryPatchesAsync(AgentRunResult result, Guid teamId, CancellationToken cancellationToken)
    {
        if (result.RepositoryResults.Count == 0) return result;

        var offloaded = new List<RepositoryRunResult>(result.RepositoryResults.Count);

        foreach (var repo in result.RepositoryResults)
        {
            if (repo.PatchArtifactId is not null)
            {
                offloaded.Add(repo with { Patch = string.Empty });
                continue;
            }

            var (inline, artifactId) = await _offloader.OffloadIfLargeAsync(teamId, repo.Patch, "text/x-diff", cancellationToken).ConfigureAwait(false);

            offloaded.Add(artifactId is null ? repo : repo with { Patch = inline, PatchArtifactId = artifactId });
        }

        return result with { RepositoryResults = offloaded };
    }

    /// <summary>
    /// D3: offload the faithful raw transcript (usually larger than the inline threshold for a real run) to the
    /// artifact store, keeping only <see cref="AgentRunResult.TranscriptArtifactId"/> — the durable "replay the
    /// exact session" record, fetched on demand rather than bloating result_jsonb. Small/empty transcripts stay
    /// inline. Idempotent (sha-dedup), so a re-completion reuses the same artifact id.
    /// </summary>
    private async Task<AgentRunResult> OffloadLargeTranscriptAsync(AgentRunResult result, Guid teamId, CancellationToken cancellationToken)
    {
        var (inline, artifactId) = await _offloader.OffloadIfLargeAsync(teamId, result.Transcript, "text/plain", cancellationToken).ConfigureAwait(false);

        return artifactId is null ? result : result with { Transcript = inline, TranscriptArtifactId = artifactId };
    }

    /// <summary>
    /// P3: offload the RESUMABLE session transcript (the harness-native session file captured for a later CONTINUE)
    /// exactly like the stream-json transcript — a larger one moves to the team-scoped artifact store, clearing inline
    /// <see cref="AgentRunResult.SessionTranscript"/> + setting <see cref="AgentRunResult.SessionTranscriptArtifactId"/>,
    /// so <c>result_jsonb</c> stays bounded. Empty (no resumable transcript / not captured) → a no-op. Idempotent (the
    /// store dedups by sha) so a re-completion reuses the same artifact id.
    /// </summary>
    private async Task<AgentRunResult> OffloadLargeSessionTranscriptAsync(AgentRunResult result, Guid teamId, CancellationToken cancellationToken)
    {
        var (inline, artifactId) = await _offloader.OffloadIfLargeAsync(teamId, result.SessionTranscript, "application/x-ndjson", cancellationToken).ConfigureAwait(false);

        return artifactId is null ? result : result with { SessionTranscript = inline, SessionTranscriptArtifactId = artifactId };
    }

    public async Task<bool> CancelQueuedAsync(Guid runId, string reason, CancellationToken cancellationToken)
    {
        // Tracking-free status-guarded CAS pinned to Queued (mirrors AbandonAsync's Running-guarded flip): a
        // pure UPDATE that never participates in optimistic concurrency. Queued → Cancelled is legal
        // (AgentRunStateMachine). If a worker already claimed the run (Queued → Running), this matches 0 rows
        // and loses cleanly — we never trample a run that's mid-flight. 0 rows = already launched / terminal.
        var cancelled = await _db.AgentRun
            .Where(r => r.Id == runId && r.Status == AgentRunStatus.Queued)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, AgentRunStatus.Cancelled)
                .SetProperty(r => r.Error, reason)
                .SetProperty(r => r.CompletedAt, (DateTimeOffset?)DateTimeOffset.UtcNow), cancellationToken)
            .ConfigureAwait(false);

        if (cancelled == 0) return false;

        _logger.LogInformation("Agent run cancelled while still queued. RunId={RunId} Reason={Reason}", runId, reason);
        return true;
    }

    public async Task<bool> CancelRunningAsync(Guid runId, string reason, AgentRunAbandonCause cause, CancellationToken cancellationToken)
    {
        // The run's row and then its decisions, each in an autocommitted statement of its own: that is what keeps a stop
        // from deadlocking the run's end, which locks them the other way round. Inside a caller's transaction the row lock
        // would be held while the decisions are awaited.
        if (_db.Database.CurrentTransaction is not null) throw new InvalidOperationException("A stop lands its terminal and closes the run's decisions in statements of their own and cannot join an ambient transaction.");

        if (await CancelRunningRowCoreAsync(runId, reason, cancellationToken).ConfigureAwait(false) is not { } cancelled) return false;

        await FinishCancelAsync(runId, cancelled, cause, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Agent run cancelled while running. RunId={RunId} Reason={Reason}", runId, reason);
        return true;
    }

    public async Task<bool> CancelRunningRowAsync(Guid runId, string reason, CancellationToken cancellationToken) =>
        await CancelRunningRowCoreAsync(runId, reason, cancellationToken).ConfigureAwait(false) is not null;

    public async Task FinishRunningCancelAsync(Guid runId, AgentRunAbandonCause cause, CancellationToken cancellationToken)
    {
        // The decisions close in statements of their own, after the row's flip committed — as in CancelRunningAsync.
        if (_db.Database.CurrentTransaction is not null) throw new InvalidOperationException("A cancel's side effects close the run's decisions in statements of their own and cannot join an ambient transaction.");

        var cancelled = await _db.AgentRun.AsNoTracking()
            .Where(r => r.Id == runId && r.Status == AgentRunStatus.Cancelled)
            .Select(r => new CancelledRun(r.TeamId, r.FenceEpoch, r.RunnerHandleJson, r.ResultJson))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (cancelled is null) return;

        await FinishCancelAsync(runId, cancelled, cause, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Agent run cancel finished after its row was flipped. RunId={RunId} Cause={Cause}", runId, cause);
    }

    /// <summary>
    /// The row half of <see cref="CancelRunningAsync"/>: read the run's epoch + handle FRESH + untracked, then flip via a
    /// status-guarded, epoch-fenced CAS pinned to Running (mirrors the reconciler's AbandonAsync, but → Cancelled, a
    /// deliberate cancel, not Failed). Fencing on the epoch just read means a worker whose run was reclaimed (the reclaim
    /// bumped the epoch) and then revived can't be killed by a cancel that observed the old epoch — and, crucially, a run
    /// that legitimately completed in the same instant loses the CAS, so a finished run is never killed. Null = no longer
    /// Running at this epoch → leave it alone. The epoch bump is itself the owning worker's cue to stop: it loses its fence.
    ///
    /// <para>3c: a deliberate cancel is a CLEAN landing, so it releases the mid-run session checkpoint exactly as
    /// completion does. Nobody owes this run a continuation, and a kept reference would pin the artifact Referenced
    /// (terminal in the retention ledger) for good — and make a later retry of the same subtask read the cancel as a host
    /// loss. Only an abandon-class ending keeps these columns: the reconciler's abandon, or its spool recovery.</para>
    /// </summary>
    private async Task<CancelledRun?> CancelRunningRowCoreAsync(Guid runId, string reason, CancellationToken cancellationToken)
    {
        var snapshot = await _db.AgentRun.AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => new { r.TeamId, r.Status, r.FenceEpoch, r.RunnerHandleJson, r.ResultJson })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (snapshot is null || snapshot.Status != AgentRunStatus.Running) return null;

        var cancelled = await _db.AgentRun
            .Where(r => r.Id == runId && r.Status == AgentRunStatus.Running && r.FenceEpoch == snapshot.FenceEpoch)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, AgentRunStatus.Cancelled)
                .SetProperty(r => r.FenceEpoch, r => r.FenceEpoch + 1)
                .SetProperty(r => r.Error, reason)
                .SetProperty(r => r.CompletedAt, (DateTimeOffset?)DateTimeOffset.UtcNow)
                .SetProperty(r => r.SessionTranscriptCheckpointArtifactId, (Guid?)null)
                .SetProperty(r => r.SessionTranscriptCheckpointAt, (DateTimeOffset?)null), cancellationToken).ConfigureAwait(false);

        return cancelled == 0 ? null : new CancelledRun(snapshot.TeamId, snapshot.FenceEpoch + 1, snapshot.RunnerHandleJson, snapshot.ResultJson);
    }

    /// <summary>
    /// The side-effect half of a won running cancel, every step best-effort — the run already reached Cancelled, and
    /// none of this may change that. <paramref name="cancelled"/> carries the run's FRESH fence (the CAS bumped it).
    /// </summary>
    private async Task FinishCancelAsync(Guid runId, CancelledRun cancelled, AgentRunAbandonCause cause, CancellationToken cancellationToken)
    {
        // The run's unanswered decisions close with it, so its question leaves the queue and the Room the moment it stops.
        await StoppedRunDecisions.ExpireQuietlyAsync(_db, runId, _logger, cancellationToken).ConfigureAwait(false);

        // AFTER the CAS, never before: a cancel that lost the race leaves the claim to whoever lands the run.
        await SettleSpendClaimsQuietlyAsync(runId, cancelled.TeamId, cancelled.ResultJson, cancellationToken).ConfigureAwait(false);

        // FIRST side effect of a won cancel: withdraw the run's brokered model credential. Before the kill, not
        // after — a kill is a signal that races the agent's next model call, and losing that race used to mean the
        // cancelled run got one more turn on the tenant's key. Revoking first makes the call itself impossible, so
        // the ordering here is the guarantee rather than tidiness. No-op for an unbrokered run, and for one whose
        // lease is held by a DIFFERENT worker (the lease is process-local) — there, the owning worker's heartbeat
        // stops renewing on this very epoch bump and the lease lapses within its TTL.
        await RevokeBrokeredCredentialQuietlyAsync(runId, "run-cancelled").ConfigureAwait(false);

        // The CAS bumped fence_epoch by exactly one, so this is the run's fresh fence — the closer's own fencing is what
        // makes a call here safe even if that read were ever stale.
        await TerminalizeCancelledHarnessExecutionQuietlyAsync(cancelled.TeamId, runId, cancelled.FenceEpoch, cause, cancellationToken).ConfigureAwait(false);

        // Kill the sandbox process tree so the orphaned agent stops holding its workspace + burning the injected model
        // credential. Best-effort (mirrors AbandonAsync's TerminateQuietlyAsync): the cancel stands even if the kill can't
        // be issued. Only a durable runner with a parseable handle can be killed; a non-durable / handle-less run is
        // already Cancelled and has no detached process to reap. Nor can a handle another HOST minted be reaped from here
        // (the runner withholds the signal rather than kill whatever local process wears that pid) — that agent stops at
        // its own wall-clock deadline instead.
        var durable = ResolveDurableRunner(cancelled.RunnerHandleJson, out var handle);
        if (durable is not null && handle is not null)
            await TerminateQuietlyAsync(durable, handle, runId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What a won running cancel's side effects need: the run's team, its fresh fence (bumped by the cancel), its durable handle and its recorded result.</summary>
    private sealed record CancelledRun(Guid TeamId, long FenceEpoch, string? RunnerHandleJson, string? ResultJson);

    /// <summary>
    /// Close the cancelled run's own live native-record execution + any attempt still Running inside it, stamped
    /// with <paramref name="cause"/> — the same closer the reconciler's own abandon paths use (#1864), reached here
    /// too so a deliberate cancel doesn't leave a phantom "live" process behind either. Best-effort and last: the
    /// run already reached Cancelled, and no failure here may change that. A no-op when the deployed plane does not
    /// implement the closing side at all.
    /// </summary>
    private async Task TerminalizeCancelledHarnessExecutionQuietlyAsync(Guid teamId, Guid runId, long expectedEpoch, AgentRunAbandonCause cause, CancellationToken cancellationToken)
    {
        if (_nativeRecords is not Capture.INativeRecordExecutionPlane executions) return;

        try { await executions.TerminalizeAbandonedAsync(teamId, runId, expectedEpoch, cause, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Agent run {RunId} harness execution could not be terminalized after cancel (cause {Cause}); the row stays live for a later sweep", runId, cause);
        }
    }

    /// <summary>
    /// Close the cancelled run's still-live spend claims. A cancel lands the run terminal WITHOUT the executor's
    /// fold, so nothing else ever closes them: each rides to its reservation deadline (up to a day), is expired to
    /// Indeterminate at its full RESERVE, and is counted against the team's rolling window the whole time — a
    /// cancelled run over-charging the team for the money it was stopped from spending.
    ///
    /// <para>The figure is whatever the run's own durable result recorded (normally nothing, for a run killed
    /// mid-flight) — never an estimate dressed up as a bill. Best-effort like the closers around it: the run already
    /// reached Cancelled, and the expiry sweep still reconciles anything this misses.</para>
    /// </summary>
    private async Task SettleSpendClaimsQuietlyAsync(Guid runId, Guid teamId, string? resultJson, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();

        try
        {
            await scope.ServiceProvider.GetRequiredService<Workflows.Budget.IBudgetLedger>()
                .CloseAgentRunClaimsByPrefixAsync(runId, teamId, Cost.AgentRunBudget.ObservedUsd(resultJson), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Agent run {RunId}: the cancelled run's live budget reservations could not be closed; the expiry sweep reconciles them pessimistically", runId);
        }
    }

    /// <summary>Withdraw a run's brokered model credential — best-effort and last-word-less: the cancel it belongs to already stands, and no failure here may change that. A no-op when no broker is registered. UNFENCED: a person stopping a run means it at every epoch, so a lease a later attempt holds is withdrawn too — which is the point, since the run itself is over.</summary>
    private async Task RevokeBrokeredCredentialQuietlyAsync(Guid runId, string reason)
    {
        if (_credentialBroker is null) return;

        try { await _credentialBroker.RevokeAsync(runId, reason, fencedToEpoch: null, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception exception) { _logger.LogWarning(exception, "Agent run {RunId}: the brokered model credential could not be revoked ({Reason}); it lapses on its own TTL instead", runId, reason); }
    }

    /// <summary>Resolve the durable runner for a persisted handle, or null when the handle is absent/unparseable or its runner isn't durable (then there is no detached process to terminate). Mirrors the reconciler's resolver.</summary>
    private ISandboxDurableRunner? ResolveDurableRunner(string? handleJson, out SandboxHandle? handle)
    {
        handle = null;

        if (string.IsNullOrWhiteSpace(handleJson)) return null;

        SandboxHandle? parsed;
        try { parsed = JsonSerializer.Deserialize<SandboxHandle>(handleJson, AgentJson.Options); }
        catch (JsonException) { return null; }

        if (parsed is null) return null;

        handle = parsed;
        return _runners.All.FirstOrDefault(r => r.Kind == parsed.Kind) as ISandboxDurableRunner;
    }

    /// <summary>Kill the cancelled run's process tree via its durable handle, swallowing any failure (the run still reached Cancelled; at worst the process lingers to its deadline) so a kill error never propagates out of the cancel. A kill the runner WITHHELD throws nothing at all, so it is logged on its own terms — an operator who pressed cancel is owed the difference between "stopped" and "declined to signal".</summary>
    private async Task TerminateQuietlyAsync(ISandboxDurableRunner durable, SandboxHandle handle, Guid runId, CancellationToken cancellationToken)
    {
        try
        {
            var result = await durable.TerminateAsync(handle, cancellationToken).ConfigureAwait(false);

            if (!result.IsSettled)
                _logger.LogWarning("The cancel of run {RunId} did NOT stop pid {Pid} on host {OwnerHost} — outcome {Outcome}: {Detail}; it may keep running until its wall-clock deadline", runId, handle.ProcessId, handle.LaunchHost, result.Outcome, result.Detail);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to terminate the process for cancelled run {RunId}; it may keep running until its wall-clock deadline", runId);
        }
    }

    public async Task<AgentRun> GetAsync(Guid runId, CancellationToken cancellationToken) =>
        await _db.AgentRun.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"AgentRun {runId} not found.");

    public async Task<ResumableSession?> FindResumableSessionAsync(Guid teamId, Guid? parentRunId, string nodeId, string iterationKey, CancellationToken cancellationToken)
    {
        if (parentRunId is null) return null;   // a first run has no ancestor to resume — cold-start, zero queries

        // Walk the ANCESTOR chain (parent → grandparent → … → root), team-scoped, nearest-first. NOT the flat root group:
        // a sibling rerun of the same original is off this chain, so it can never contaminate this run's resume. Shallow
        // (rerun depth); each hop is a PK lookup. The Contains guard is a defensive stop against a corrupt parent cycle.
        var chain = new List<Guid>();

        for (Guid? cursor = parentRunId; cursor is { } id && !chain.Contains(id); )
        {
            chain.Add(id);
            cursor = await _db.WorkflowRun.AsNoTracking().Where(r => r.Id == id && r.TeamId == teamId).Select(r => r.ParentRunId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }

        var chainIds = chain.Select(id => (Guid?)id).ToList();

        // Every agent run at this cell anywhere in the chain that captured a session id (team-scoped; served by idx_agent_run_workflow_run).
        // NEWEST first within a hop, exactly as FindResumableSubtaskAttemptAsync orders its own candidates. Without an
        // ORDER BY the row a hop yields is whatever the plan happened to emit, which is not a decision anybody made —
        // and a hop really can hold several session-bearing runs (a rerun of the cell, and since 3c an in-flight one
        // that stamps its id at its first checkpoint), so "which attempt does this resume" needs an answer.
        var candidates = await _db.AgentRun.AsNoTracking()
            .Where(a => a.TeamId == teamId && chainIds.Contains(a.WorkflowRunId) && a.NodeId == nodeId && a.IterationKey == iterationKey && a.SessionId != null)
            .OrderByDescending(a => a.CreatedDate).ThenByDescending(a => a.Id)
            .Select(a => new { a.Id, a.WorkflowRunId, a.SessionId, a.ResultJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // The NEAREST ancestor's RESUMABLE session — chain order (nearest first), skipping a captured-but-transcript-less
        // prior so it never masks an older resumable one, and treating a corrupt prior result as not-resumable (the
        // contract is cold-start, never a hard failure). Both-or-neither: a session id is resumable ONLY with a transcript.
        // Nearest ancestor first, and EVERY candidate at that hop — not just the first row the list happened to hold.
        // A hop can carry more than one session-bearing run (a rerun of the same cell, and since 3c an in-flight run
        // that stamps its session id at its first checkpoint rather than only at completion), and a single
        // FirstOrDefault let one of those mask an older attempt that IS resumable. Same shape as the subtask lookup
        // below, which already scans its candidates.
        foreach (var runId in chain)
            foreach (var candidate in candidates.Where(c => c.WorkflowRunId == runId))
                if (TryResumable(candidate.Id, candidate.SessionId, candidate.ResultJson) is { } resumable) return resumable;

        return null;
    }

    public async Task<ResumableSession?> FindResumableSubtaskAttemptAsync(Guid teamId, Guid supervisorRunId, string subtaskId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(subtaskId)) return null;

        // The prior attempts (session-bearing agent runs) in THIS supervisor run, newest first. The run's agent count is
        // bounded (maxTotalSpawns), so this per-run scan + task_jsonb subtask match is cheap (served by
        // idx_agent_run_workflow_run). The subtask id lives in task_jsonb; matched in memory after load.
        var candidates = await _db.AgentRun.AsNoTracking()
            .Where(a => a.TeamId == teamId && a.WorkflowRunId == supervisorRunId && a.SessionId != null)
            .OrderByDescending(a => a.CreatedDate).ThenByDescending(a => a.Id)
            .Select(a => new { a.Id, a.Status, a.SessionId, a.ResultJson, a.TaskJson, a.SessionTranscriptCheckpointArtifactId, a.SessionTranscriptCheckpointAt })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // The most-recent RESUMABLE prior attempt of THIS subtask — skip a captured-but-transcript-less attempt so it
        // never masks an older resumable one (the retried agent continues the subtask's conversation, else cold-starts).
        foreach (var candidate in candidates)
        {
            if (SubtaskIdOf(candidate.TaskJson) != subtaskId) continue;

            if (TryResumable(candidate.Id, candidate.SessionId, candidate.ResultJson) is { } resumable) return resumable;

            // 3c: a prior attempt whose HOST died has no result at all — the reconciler's abandon writes none — so
            // the captured-transcript read above finds nothing for exactly the population a warm retry helps most.
            // Its mid-run checkpoint is what survives, and a TERMINAL row still naming one is the signature of an
            // abandon-class ending: every clean landing — completion or cancel — releases these two columns in its own
            // terminal write; only the reconciler's abandon, or its spool recovery, keeps them.
            if (TryResumableFromCheckpoint(candidate.Id, candidate.Status, candidate.SessionId, candidate.SessionTranscriptCheckpointArtifactId, candidate.SessionTranscriptCheckpointAt) is { } continued) return continued;
        }

        return null;
    }

    /// <summary>
    /// A prior attempt's MID-RUN checkpoint as a resumable session — the host-loss counterpart of
    /// <see cref="TryResumable"/>. Both halves are required for the same reason that one demands both: a session id
    /// with no transcript resumes into "No conversation found", and a transcript nothing can address is not
    /// resumable at all.
    ///
    /// <para>And only from a TERMINAL row. The checkpoint columns are written while the attempt is Running, so a
    /// row still Running holds the checkpoint of a session that may be live — a kill-wave is best-effort, and a
    /// revived parent stops the orphan sweep from selecting it — and resuming it would fork a conversation that is
    /// still being written.</para>
    /// </summary>
    private static ResumableSession? TryResumableFromCheckpoint(Guid agentRunId, AgentRunStatus status, string? sessionId, Guid? checkpointArtifactId, DateTimeOffset? checkpointAt) =>
        AgentRunStateMachine.IsTerminal(status) && sessionId is { Length: > 0 } sid && checkpointArtifactId is { } artifactId && checkpointAt is { } at
            ? new ResumableSession(agentRunId, sid, null, artifactId, at)
            : null;

    /// <summary>
    /// A prior agent run's (id, session id, result json) → its RESUMABLE session, or null when not resumable: no
    /// session id, no transcript (both-or-neither — a resume without one fails "No conversation found"), or a
    /// corrupt/undeserializable result (cold-start, NEVER a throw). Normalizes an offloaded <c>""</c> transcript to a
    /// null inline so the ref case carries a clean null. Shared by the fork-cell lineage lookup and the supervisor
    /// subtask-attempt lookup.
    /// </summary>
    private static ResumableSession? TryResumable(Guid agentRunId, string? sessionId, string? resultJson)
    {
        if (sessionId is not { Length: > 0 } sid || resultJson is null) return null;

        AgentRunResult? result;
        try { result = JsonSerializer.Deserialize<AgentRunResult>(resultJson, AgentJson.Options); }
        catch (JsonException) { return null; }

        var inline = result?.SessionTranscript is { Length: > 0 } t ? t : null;
        var artifactId = result?.SessionTranscriptArtifactId;

        return inline is not null || artifactId is not null ? new ResumableSession(agentRunId, sid, inline, artifactId) : null;
    }

    /// <summary>The <see cref="AgentTask.SubtaskId"/> a spawned agent's persisted task carries, or null (non-supervisor task / corrupt json).</summary>
    private static string? SubtaskIdOf(string taskJson)
    {
        try { return JsonSerializer.Deserialize<AgentTask>(taskJson, AgentJson.Options)?.SubtaskId; }
        catch (JsonException) { return null; }
    }

    public async Task<AgentRunSummary?> GetSummaryForTeamAsync(Guid runId, Guid teamId, CancellationToken cancellationToken)
    {
        var run = await _db.AgentRun.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == runId && r.TeamId == teamId, cancellationToken).ConfigureAwait(false);

        return run is null ? null : new AgentRunSummary
        {
            Id = run.Id,
            Status = run.Status,
            Harness = run.Harness,
            Goal = ReadGoal(run.TaskJson),
            Error = run.Error,
            StartedAt = run.StartedAt,
            HeartbeatAt = run.HeartbeatAt,
            CompletedAt = run.CompletedAt,
            CreatedDate = run.CreatedDate,
            HarnessExecution = await ReadHarnessExecutionAsync(runId, teamId, cancellationToken).ConfigureAwait(false),
            CaptureGaps = await ReadCaptureGapsAsync(runId, teamId, cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// Read the gaps whose producer NAMED this exact Agent Run. Legacy workflow-only gaps are deliberately absent:
    /// assigning those here would recreate the path/native-row inference 0155 removed. A failed observation is typed
    /// unavailable and cannot hide or change the authoritative Agent Run summary.
    ///
    /// <para>Owner identity is the whole admission test, and the process coordinate is reported rather than required.
    /// 0155's quad made the two the same question; 0184 split them so a gap whose subject IS a refused attempt insert
    /// can name its run at all — and that gap can never carry the coordinate, because the columns hard-reference the
    /// row the refusal is the absence of. Demanding one here would have left exactly the gap class 0184 made
    /// recordable reachable by nobody, which is the same silence one layer further out. "We cannot say which attempt"
    /// is a fact this read states, by handing back the three coordinates as null.</para>
    /// </summary>
    private async Task<AgentRunCaptureGapObservation> ReadCaptureGapsAsync(Guid runId, Guid teamId, CancellationToken cancellationToken)
    {
        try
        {
            var rows = await _db.WorkflowRunCaptureGap.AsNoTracking()
                .Where(candidate => candidate.TeamId == teamId && candidate.AgentRunId == runId)
                .OrderByDescending(candidate => candidate.NoticedAt)
                .ThenByDescending(candidate => candidate.Id)
                .Take(MaxObservedCaptureGaps + 1)
                .Select(candidate => new
                {
                    candidate.Id,
                    candidate.AgentRunId,
                    candidate.HarnessExecutionId,
                    candidate.HarnessProcessAttemptId,
                    candidate.AttemptWorkerFenceEpoch,
                    candidate.SubjectKind,
                    candidate.SubjectId,
                    candidate.StreamId,
                    candidate.Channel,
                    candidate.RangeKind,
                    candidate.RangeStart,
                    candidate.RangeEnd,
                    candidate.RangeStartedAt,
                    candidate.RangeEndedAt,
                    candidate.Reason,
                    candidate.ReasonDetail,
                    candidate.CaptureSource,
                    candidate.NoticedAt,
                    candidate.Resolution,
                    candidate.RecoveredAt,
                    candidate.RecoveredByKind,
                    candidate.RecoveredById,
                })
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            return new AgentRunCaptureGapObservation
            {
                Availability = AgentRunCaptureGapReadAvailability.Available,
                Items = rows.Take(MaxObservedCaptureGaps).Select(row => new AgentRunCaptureGapSummary
                {
                    Id = row.Id,
                    AgentRunId = row.AgentRunId!.Value,
                    HarnessExecutionId = row.HarnessExecutionId,
                    HarnessProcessAttemptId = row.HarnessProcessAttemptId,
                    AttemptWorkerFenceEpoch = row.AttemptWorkerFenceEpoch,
                    SubjectKind = row.SubjectKind,
                    SubjectId = row.SubjectId,
                    StreamId = row.StreamId,
                    Channel = row.Channel?.ToString(),
                    RangeKind = row.RangeKind.ToString(),
                    RangeStart = row.RangeStart,
                    RangeEnd = row.RangeEnd,
                    RangeStartedAt = row.RangeStartedAt,
                    RangeEndedAt = row.RangeEndedAt,
                    Reason = row.Reason.ToString(),
                    ReasonDetail = row.ReasonDetail,
                    CaptureSource = row.CaptureSource,
                    NoticedAt = row.NoticedAt,
                    Resolution = row.Resolution.ToString(),
                    RecoveredAt = row.RecoveredAt,
                    RecoveredByKind = row.RecoveredByKind,
                    RecoveredById = row.RecoveredById,
                }).ToList(),
                Truncated = rows.Count > MaxObservedCaptureGaps,
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Capture-gap observation could not be read for agent run {RunId}; the authoritative Agent Run summary remains available", runId);

            return new AgentRunCaptureGapObservation
            {
                Availability = AgentRunCaptureGapReadAvailability.BackendUnavailable,
                Items = Array.Empty<AgentRunCaptureGapSummary>(),
                Truncated = false,
                ErrorCode = "capture-gap.read-failed",
            };
        }
    }

    private const int MaxObservedCaptureGaps = 50;

    /// <summary>
    /// Read the latest durable harness execution and a bounded attempt window for the operator drawer. This plane is
    /// observational: a missing table row or a read failure yields null and never hides the Agent Run's authoritative
    /// status/result. Runner locators are deliberately excluded because only the named runner may interpret them.
    /// </summary>
    private async Task<AgentRunHarnessExecutionSummary?> ReadHarnessExecutionAsync(Guid runId, Guid teamId, CancellationToken cancellationToken)
    {
        try
        {
            var execution = await _db.WorkflowRunHarnessExecution.AsNoTracking()
                .Where(candidate => candidate.TeamId == teamId && candidate.AgentRunId == runId)
                .OrderByDescending(candidate => candidate.Generation)
                .Select(candidate => new
                {
                    candidate.Id,
                    candidate.Generation,
                    candidate.HarnessTypeKey,
                    candidate.RunnerKind,
                    candidate.State,
                    candidate.AttemptCount,
                    candidate.ModelCallObservationCoverage,
                    candidate.TerminalAt,
                    HasCapturedNativeRecords = _db.WorkflowRunNativeRecord.Any(record => record.TeamId == teamId && record.ExecutionId == candidate.Id),
                })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            if (execution is null) return null;

            var rows = await _db.WorkflowRunHarnessProcessAttempt.AsNoTracking()
                .Where(candidate => candidate.TeamId == teamId && candidate.AgentRunId == runId && candidate.ExecutionId == execution.Id)
                .OrderBy(candidate => candidate.AttemptOrdinal)
                .Take(MaxObservedHarnessAttempts + 1)
                .Select(candidate => new
                {
                    candidate.Id,
                    candidate.AttemptOrdinal,
                    candidate.State,
                    candidate.StartedAt,
                    candidate.LastObservedAt,
                    candidate.ExitedAt,
                    candidate.ExitCode,
                    candidate.ErrorCode,
                })
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            return new AgentRunHarnessExecutionSummary
            {
                Id = execution.Id,
                Generation = execution.Generation,
                HarnessTypeKey = execution.HarnessTypeKey,
                RunnerKind = execution.RunnerKind,
                State = execution.State.ToString(),
                AttemptCount = execution.AttemptCount,
                ModelCallObservationCoverage = execution.ModelCallObservationCoverage,
                HasCapturedNativeRecords = execution.HasCapturedNativeRecords,
                TerminalAt = execution.TerminalAt,
                Attempts = rows.Take(MaxObservedHarnessAttempts).Select(row => new AgentRunHarnessProcessAttemptSummary
                {
                    Id = row.Id,
                    AttemptOrdinal = row.AttemptOrdinal,
                    State = row.State.ToString(),
                    StartedAt = row.StartedAt,
                    LastObservedAt = row.LastObservedAt,
                    ExitedAt = row.ExitedAt,
                    ExitCode = row.ExitCode,
                    ErrorCode = row.ErrorCode,
                }).ToList(),
                AttemptsTruncated = rows.Count > MaxObservedHarnessAttempts,
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Harness execution observation could not be read for agent run {RunId}; the authoritative Agent Run summary remains available", runId);
            return null;
        }
    }

    private const int MaxObservedHarnessAttempts = 100;

    /// <summary>The agent's GOAL (its instruction / prompt) off the durable task envelope — a NARROW projection of the one leaf, so the heavy task fields (workspace / permissions / repos) never materialize; null on an absent/malformed blob (best-effort, never throws).</summary>
    private static string? ReadGoal(string? taskJson)
    {
        if (string.IsNullOrEmpty(taskJson)) return null;

        try
        {
            var goal = JsonSerializer.Deserialize<GoalSlice>(taskJson, AgentJson.Options)?.Goal;
            return string.IsNullOrWhiteSpace(goal) ? null : goal;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record GoalSlice(string? Goal);

    public async Task<IReadOnlyList<AgentRunEvent>> GetEventsAsync(Guid runId, Guid teamId, long afterSequence, CancellationToken cancellationToken)
    {
        // Gate on ownership first so a foreign run id leaks neither events nor existence (return empty,
        // never throw "not found" only for owned runs — both cross-team and absent look identical).
        var owned = await _db.AgentRun.AsNoTracking()
            .AnyAsync(r => r.Id == runId && r.TeamId == teamId, cancellationToken).ConfigureAwait(false);

        if (!owned) return Array.Empty<AgentRunEvent>();

        return await _db.AgentRunEvent.AsNoTracking()
            .Where(e => e.AgentRunId == runId && e.Sequence > afterSequence)
            .OrderBy(e => e.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentRun> LoadAsync(Guid runId, CancellationToken cancellationToken) =>
        await _db.AgentRun.SingleOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"AgentRun {runId} not found.");

    private static void EnsureTransition(AgentRun run, AgentRunStatus to)
    {
        if (!AgentRunStateMachine.IsLegalTransition(run.Status, to))
            throw new AgentRunTransitionException($"Illegal AgentRun transition {run.Status} → {to} (run {run.Id}).");
    }
}

/// <summary>An agent run was asked to make a transition its lifecycle doesn't allow (completing a Queued run, re-running a terminal one, a non-terminal completion status, …). A node/handler surfaces this as a clean failure.</summary>
public sealed class AgentRunTransitionException : Exception
{
    public AgentRunTransitionException(string message) : base(message) { }
}
