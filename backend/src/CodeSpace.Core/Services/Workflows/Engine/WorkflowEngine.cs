using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autofac;
using CodeSpace.Core.Constants;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Failures;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Fleet;
using CodeSpace.Core.Services.Jobs;
using CodeSpace.Core.Services.Variables;
using CodeSpace.Core.Services.Workflows;
using CodeSpace.Core.Services.Workflows.Artifacts;
using CodeSpace.Core.Services.Workflows.Failures;
using CodeSpace.Core.Services.Workflows.Lifecycle;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Budget;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Core.Services.RunData;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Workflows;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using CodeSpace.Messages.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CodeSpace.Core.Services.Workflows.Engine;

/// <summary>
/// The DAG walker. Frontier algorithm (not single-pass topo) so we can support branch routing,
/// fan-in joins, and iteration / resume without reshaping the loop. The high-level shape:
///
///   ready := { trigger node }
///   while ready not empty:
///     node := pop one
///     if node already fired in any state → skip
///     if node's incoming requirements not satisfied → wait for them
///     execute, persist, write outputs to scope, record routing hints
///     for each outgoing edge whose source-handle is allowed by the result's RoutingHints:
///         when target's other incoming edges all settled → push target onto ready
///     if successful Terminal → stop the run
///
/// Halts on Failure. Skip propagation is implicit — a node whose every incoming edge is
/// "dead" (source skipped, source failed, OR source's RoutingHints exclude this edge's
/// handle) becomes Skipped.
///
/// Concurrency: each run is independent. The DB context is scoped per-run so multiple engine
/// instances can process different runs in parallel without state collision.
/// </summary>
public sealed class WorkflowEngine : IWorkflowEngine, IScopedDependency
{
    private readonly CodeSpaceDbContext _db;
    private readonly INodeRegistry _nodeRegistry;
    private readonly IVariableService _variableService;
    private readonly IRunRecordLogger _recordLogger;
    private readonly IArtifactOffloader _offloader;
    private readonly IPayloadRedactor _redactor;
    private readonly IWorkflowSensitivePayloadStore _sensitivePayloadStore;
    private readonly IRunDataCompletenessWriter _completenessWriter;
    private readonly IArtifactStore _artifactStore;
    private readonly ILogger<WorkflowEngine> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ICodeSpaceBackgroundJobClient _backgroundJobClient;
    private readonly ISubworkflowService _subworkflowService;
    private readonly Completion.ICompletionTerminalAuthority _terminalAuthority;
    private readonly IWorkflowResumeService _resumeService;
    private readonly IAgentRunService _agentRunService;
    private readonly IAgentDefinitionResolver _agentDefinitionResolver;
    private readonly IRunCancellationRegistry _cancellationRegistry;
    private readonly ICellFailureReader _cellFailureReader;
    private readonly IWorkerFleetRegistry _fleetRegistry;
    private readonly IFleetCapabilities _fleetCapabilities;
    private readonly TimeProvider _clock;
    // The run's lifetime scope — BeginLifetimeScope() per parallel node gives each its own DbContext +
    // record logger so concurrent nodes never share an EF change-tracker (see RunNodeInChildScopeAsync).
    private readonly ILifetimeScope _lifetimeScope;
    private readonly int _maxParallelism;

    /// <summary>
    /// How long a worker lacking an <see cref="INodeRuntime"/> required by a run's definition yields the run back to
    /// the queue without claiming it, giving a current-version worker time to pick it up during a rolling deploy.
    /// Bounded strictly below <c>StuckRunReconcilerService.EnqueuedStuckAfter</c> (10 min) so a permanently missing
    /// node type (e.g. a full worker rollback with no capable worker left) terminates deterministically instead of
    /// spinning in Hangfire forever.
    /// </summary>
    public static readonly TimeSpan UnsupportedNodeDeferralWindow = TimeSpan.FromMinutes(5);

    /// <summary>Delay before re-queuing a run yielded by a worker that lacks one of its node runtimes.</summary>
    public static readonly TimeSpan UnsupportedNodeRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The run generation this walk claimed (<see cref="WorkflowRun.Generation"/>). Every wave check — top-level, loop
    /// and try bodies, map branches — the park of a suspending step, and every run-row write the walk makes outside its
    /// tracked saves (landing the run Cancelled, a bootstrap failure, the arbitrated terminal stamp) compare against it,
    /// so a walk a Continue overtook loses to the revived one. Child-scope engines inherit it
    /// (<see cref="ResolveChildEngine"/>). 0 on an engine that never claimed: the generation of a run no Continue has revived.
    /// </summary>
    private int _generation;

    /// <summary>
    /// Max nodes from one ready frontier run concurrently (each in its own DI scope). Env-overridable
    /// (Rule 8) so an operator can tune throughput, or pin to <c>1</c> to force fully-sequential
    /// execution; parsed once at construction, clamped to [1, <see cref="MaxParallelismCeiling"/>],
    /// default <see cref="DefaultMaxParallelism"/>.
    /// </summary>
    public const string MaxParallelismEnvVar = "CODESPACE_WORKFLOW_MAX_PARALLELISM";
    internal const int DefaultMaxParallelism = 8;
    internal const int MaxParallelismCeiling = 64;

    public WorkflowEngine(CodeSpaceDbContext db, INodeRegistry nodeRegistry, IVariableService variableService, IRunRecordLogger recordLogger, IPayloadRedactor redactor, IWorkflowSensitivePayloadStore sensitivePayloadStore, IRunDataCompletenessWriter completenessWriter, IArtifactStore artifactStore, IArtifactOffloader offloader, ILogger<WorkflowEngine> logger, ILoggerFactory loggerFactory, ICodeSpaceBackgroundJobClient backgroundJobClient, ISubworkflowService subworkflowService, IWorkflowResumeService resumeService, IAgentRunService agentRunService, IAgentDefinitionResolver agentDefinitionResolver, IRunCancellationRegistry cancellationRegistry, ICellFailureReader cellFailureReader, ILifetimeScope lifetimeScope, Completion.ICompletionTerminalAuthority terminalAuthority, IWorkerFleetRegistry fleetRegistry, IFleetCapabilities fleetCapabilities, TimeProvider clock)
    {
        _terminalAuthority = terminalAuthority;
        _db = db;
        _nodeRegistry = nodeRegistry;
        _variableService = variableService;
        _recordLogger = recordLogger;
        _redactor = redactor;
        _sensitivePayloadStore = sensitivePayloadStore;
        _completenessWriter = completenessWriter;
        _artifactStore = artifactStore;
        _offloader = offloader;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _backgroundJobClient = backgroundJobClient;
        _subworkflowService = subworkflowService;
        _resumeService = resumeService;
        _agentRunService = agentRunService;
        _agentDefinitionResolver = agentDefinitionResolver;
        _cancellationRegistry = cancellationRegistry;
        _cellFailureReader = cellFailureReader;
        _lifetimeScope = lifetimeScope;
        _fleetRegistry = fleetRegistry;
        _fleetCapabilities = fleetCapabilities;
        _clock = clock;
        _maxParallelism = ParseMaxParallelism(Environment.GetEnvironmentVariable(MaxParallelismEnvVar));
    }

    /// <summary>Parse + clamp the max-parallelism env value. Unset / unparseable ⇒ the default; out-of-range ⇒ clamped. Pure + internal so it's unit-pinned (Rule 8).</summary>
    internal static int ParseMaxParallelism(string? raw) =>
        int.TryParse(raw, out var value) ? Math.Clamp(value, 1, MaxParallelismCeiling) : DefaultMaxParallelism;

    /// <summary>Resolve a loop body's effective max-parallelism: a per-loop override (clamped to [1, ceiling]) wins; null inherits the engine-wide value. Pure + internal so it's unit-pinned.</summary>
    internal static int ResolveBodyParallelism(int? loopOverride, int engineDefault) =>
        loopOverride is { } v ? Math.Clamp(v, 1, MaxParallelismCeiling) : engineDefault;

    public async Task ExecuteRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        // Atomic claim: Enqueued → Running.
        //
        // The dispatcher already transitioned the row Pending → Enqueued; we now claim
        // ownership atomically by flipping Enqueued → Running. Two workers racing on the
        // same runId (Hangfire retry + reconciler re-enqueue, or simply two workers in a
        // multi-replica deploy) cannot both succeed: Postgres's UPDATE...WHERE returns
        // rows-affected = 1 for one of them and 0 for the other. The loser bails without
        // touching the engine — this is the single-writer guarantee that no side-effecting
        // node ever fires twice for the same run.
        //
        // Rows-affected = 0 can mean several things, all of which are safe to silently skip:
        //   • Another worker is currently Running this run (the loser of a concurrent race)
        //   • The run is already terminal (Success / Failure / Cancelled)
        //   • The run is still Pending (a reconciler reverted after a failed earlier dispatch
        //     but Hangfire still had the old job — the row will be re-Enqueued by reconciler
        //     and we'll claim it on a subsequent worker pickup)
        //
        // We don't distinguish these cases here; the caller (Hangfire worker) treats
        // "engine returned" as the contract regardless.
        //
        // The claim is also pinned to the generation read just before it, so this walk owns exactly that revival: a
        // Continue that re-dispatches the run in between bumps it, and the worker of THAT dispatch claims instead.
        // Pre-claim admission: inspect the candidate row + its frozen/versioned definition BEFORE flipping
        // Enqueued → Running. During a rolling deploy (or when a previous-version worker is still draining), a worker
        // that lacks an INodeRuntime used by the workflow MUST NOT claim the run and poison it into terminal Failure;
        // instead it leaves the row Enqueued and schedules a short retry so a current worker claims it.
        var candidate = await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => new
            {
                r.Status,
                r.Generation,
                r.EnqueuedAt,
                r.CreatedDate,
                r.WorkflowId,
                r.WorkflowVersion,
                r.DefinitionSnapshotJson,
            })
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (candidate is null || candidate.Status != WorkflowRunStatus.Enqueued)
        {
            _logger.LogInformation(
                "Run {RunId} not claimable for execution (current status: {Status}); short-circuiting — no-double-execution guarantee enforced",
                runId, candidate?.Status);
            return;
        }

        if (await TryDeferForMissingNodeRuntimesAsync(runId, candidate.EnqueuedAt ?? candidate.CreatedDate, candidate.WorkflowId, candidate.WorkflowVersion, candidate.DefinitionSnapshotJson, cancellationToken).ConfigureAwait(false))
            return;

        var startedAt = DateTimeOffset.UtcNow;
        var generation = candidate.Generation;
        var claimed = await _db.WorkflowRun
            .Where(r => r.Id == runId && r.Status == WorkflowRunStatus.Enqueued && r.Generation == generation)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, WorkflowRunStatus.Running)
                .SetProperty(r => r.StartedAt, startedAt), cancellationToken)
            .ConfigureAwait(false);

        if (claimed == 0)
        {
            var currentStatus = await _db.WorkflowRun.AsNoTracking()
                .Where(r => r.Id == runId)
                .Select(r => (WorkflowRunStatus?)r.Status)
                .SingleOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            _logger.LogInformation(
                "Run {RunId} not claimable for execution (current status: {Status}); short-circuiting — no-double-execution guarantee enforced",
                runId, currentStatus);
            return;
        }

        _generation = generation;

        // Post-claim work is wrapped in a try/catch so that ANY failure between claim and
        // walk (run load throwing, definition deserialisation throwing, hash mismatch,
        // snapshot persist throwing) lands the row in Failure rather than leaving it stuck
        // in Running forever — the reconciler's "abandoned Running" sweep would eventually
        // catch it, but operators see the failure immediately this way + the timeline gets
        // the run.failed ledger record with the specific exception message.
        // Register a per-run cancellation source for the lifetime of THIS walk and thread its token through —
        // so an operator cancel on this host (WorkflowService.CancelRunAsync → registry.Cancel) trips it and the
        // walk stops cooperatively instead of running every remaining node under CancellationToken.None. Linked
        // to the supplied token so a host/shutdown cancel still propagates. Disposed (unregistered) on exit.
        using var cancellation = _cancellationRegistry.Register(runId, cancellationToken);

        try
        {
            await RunAfterClaimAsync(runId, startedAt, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancel handling already happens INSIDE RunAfterClaimAsync (it lands the run Cancelled via a
            // Running-guarded CAS + ledger, or no-ops when the operator's flip already owns it). Re-throw so
            // Hangfire records the job as cancelled.
            throw;
        }
        catch (Exception ex)
        {
            // Bootstrap-phase failure — load / hash-verify / scope-build / snapshot
            // persist threw. The walk's own try/catch never got a chance. Mark Failure
            // here so the run row reaches a terminal state.
            await MarkBootstrapFailureAsync(runId, startedAt, ex).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Everything between the atomic Enqueued→Running CAS and the walker's try/catch.
    /// Extracted so the outer <see cref="ExecuteRunAsync"/> can wrap THIS in a
    /// bootstrap-failure guard without nesting the walker's own catch clauses.
    /// </summary>
    private async Task RunAfterClaimAsync(Guid runId, DateTimeOffset engineStartedAt, CancellationToken cancellationToken)
    {
        var run = await LoadRunAsync(runId, cancellationToken).ConfigureAwait(false);
        await _completenessWriter.InitializeAsync(new RunDataManifestInitialization(run.TeamId, run.Id), CancellationToken.None).ConfigureAwait(false);
        await _recordLogger.RunStartedAsync(run.Id, cancellationToken).ConfigureAwait(false);

        var (definition, releaseHash) = await LoadDefinitionAndHashAsync(run, cancellationToken).ConfigureAwait(false);
        EnsureAllNodeRuntimesRegistered(definition, _nodeRegistry);
        await _recordLogger.ReleaseLoadedAsync(run.Id, run.WorkflowVersion ?? 0, releaseHash, definition.Nodes.Count, definition.Edges.Count, cancellationToken).ConfigureAwait(false);

        // Fork on snapshot existence. First-run path builds scope from current variable state
        // + writes the snapshot. Replay path reads plain values from snapshot (frozen) and
        // re-resolves secrets from current (rotation safety).
        var isReplay = await _db.WorkflowRunVariable.AnyAsync(v => v.RunId == run.Id, cancellationToken).ConfigureAwait(false);
        NodeRunScope scope;
        if (isReplay)
        {
            scope = await BuildScopeForReplayAsync(run, definition, cancellationToken).ConfigureAwait(false);
            var snapshotCount = await _db.WorkflowRunVariable.CountAsync(v => v.RunId == run.Id, cancellationToken).ConfigureAwait(false);
            await _recordLogger.RunReplayedAsync(run.Id, run.ParentRunId, snapshotCount, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            scope = await BuildScopeFreshAndPersistSnapshotAsync(run, definition, releaseHash, cancellationToken).ConfigureAwait(false);
        }
        await _recordLogger.ScopeResolvedAsync(run.Id, scope.Wf.Count, scope.Team.Count, scope.Sys.Count, scope.SecretPaths.Count, cancellationToken).ConfigureAwait(false);

        await StartRunAsync(run, cancellationToken).ConfigureAwait(false);

        try
        {
            var walk = await WalkGraphAsync(run, definition, scope, cancellationToken).ConfigureAwait(false);
            var disposition = MapTerminalOutcome.Classify(walk.CompletedMaps);
            var request = new TerminalCompletionRequest(disposition.Status, disposition.Error, JsonSerializer.Serialize(walk.Outputs), DateTimeOffset.UtcNow - engineStartedAt, walk.Outputs.Count > 0) { Outcome = disposition.Outcome };
            await CompleteAndRecordAsync(run, request, cancellationToken).ConfigureAwait(false);
        }
        catch (NodeFailureException ex)
        {
            // A failed walk declares no new outputs: the run's own current value travels back in unchanged, so the
            // terminal write below is the SAME statement on every path and none of them leaves the column behind.
            await CompleteAndRecordAsync(run, new TerminalCompletionRequest(WorkflowRunStatus.Failure, RedactForPersistence(scope, ex.Message), run.OutputsJson, DateTimeOffset.UtcNow - engineStartedAt, false), cancellationToken).ConfigureAwait(false);
        }
        catch (RunSuspendedException)
        {
            // A node paused the run. The wait row + node.suspended record are already persisted
            // (SuspendNodeAsync) and the timer resume (if any) is scheduled. Flip the run to
            // Suspended and return WITHOUT completing — the resume signal will re-dispatch it and
            // the durable walker continues from the suspended node. NOT a terminal state.
            run.Status = WorkflowRunStatus.Suspended;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // Now that the parent is COMMITTED Suspended, dispatch any sub-workflow child it staged.
            // Deferring the dispatch to here (not at suspend time) closes the race where a fast
            // child could finish and try to resume the parent before the parent was parked.
            await DispatchPendingSubworkflowChildAsync(run.Id, cancellationToken).ConfigureAwait(false);
            await DispatchPendingAgentRunAsync(run.Id, cancellationToken).ConfigureAwait(false);
            await DispatchPendingSupervisorAdvanceAsync(run.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowSecretLeakException ex)
        {
            // Contract violation — Terminal output referenced a Secret variable. Surface the
            // exact message (it names the node + path) so the operator can fix the wiring.
            var persistedError = RedactForPersistence(scope, ex.Message);
            _logger.LogError("Run {RunId} failed: secret-leak guard tripped. {Message}", run.Id, persistedError);
            await CompleteAndRecordAsync(run, new TerminalCompletionRequest(WorkflowRunStatus.Failure, persistedError, run.OutputsJson, DateTimeOffset.UtcNow - engineStartedAt, false), cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowRedactedOutputsUnrecoverableException ex)
        {
            // A settled cell's originals are gone (its recovery sidecar never committed). No resume can produce
            // them and the node will never re-dispatch on THIS run, so the honest end is a terminal failure that
            // names the cell — never a run that proceeds on the redaction placeholder, never a park nobody can
            // resolve. The operator's remedy is a from-node rerun, which forks a run that re-executes that cell.
            var persistedError = RedactForPersistence(scope, ex.Message);
            _logger.LogError("Run {RunId} failed: a settled cell's redacted outputs are unrecoverable. {Message}", run.Id, persistedError);
            await CompleteAndRecordAsync(run, new TerminalCompletionRequest(WorkflowRunStatus.Failure, persistedError, run.OutputsJson, DateTimeOffset.UtcNow - engineStartedAt, false), cancellationToken).ConfigureAwait(false);
        }
        catch (RunSupersededException superseded)
        {
            // A Continue revived the run under a newer generation while this walk was mid-wave (a stop that never
            // reached this host, or reached it too late). The run — Running again under the revived walk's claim — is
            // no longer this walk's to advance or to end, so it stands down writing nothing.
            _logger.LogInformation("Run {RunId} was continued past this walk (claimed generation {Claimed}); standing down", run.Id, superseded.Claimed);
        }
        catch (OperationCanceledException)
        {
            // Operator-initiated cancel (the registry token tripped, or the wave-boundary re-read saw a
            // cross-host cancel). The row is typically ALREADY Cancelled by WorkflowService.CancelRunAsync's
            // status flip (which also bumped xmin) — so a tracked CompleteRunAsync would throw a concurrency
            // exception. Land the terminal via a Running-guarded CAS instead: it no-ops when the operator's
            // flip already owns the row (no duplicate status write, no duplicate ledger), and lands Cancelled +
            // the ledger once for any other-sourced cancel that left the row Running.
            await EnsureRunCancelledAsync(run.Id, engineStartedAt).ConfigureAwait(false);

            // A Continue that revived the run while this walk wound down owns it now: the run is not cancelled, and
            // waking a parent with this walk's cancel would tell it that a child it still waits on has ended.
            if (await IsSupersededAsync(run.Id, CancellationToken.None).ConfigureAwait(false))
                throw;

            // If this cancelled run is a sub-workflow CHILD, wake the parent parked on it — exactly as the normal
            // CompleteRunAsync path does. Resolves only this child's own wait, with status=Cancelled, so the parent's
            // subworkflow node fails / routes its error edge. No-op when the run has no parent wait; if this inline
            // resume is lost (a crash before it commits), the reconciler's stranded-Subworkflow-parent sweep re-fires it.
            await _subworkflowService.ResumeParentIfChildTerminalAsync(run, WorkflowRunStatus.Cancelled, error: null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RecordTerminalAsync(Guid runId, RunCompletion completion, TimeSpan duration, bool outputsPresent, CancellationToken cancellationToken)
    {
        if (completion.Status == WorkflowRunStatus.Success)
            await _recordLogger.RunCompletedAsync(runId, duration, outputsPresent, cancellationToken).ConfigureAwait(false);
        else if (completion.Status == WorkflowRunStatus.Failure)
            await _recordLogger.RunFailedAsync(runId, completion.Error ?? "Workflow run failed.", duration, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Commit the authoritative run row and its matching terminal ledger fact together, then run recoverable post-terminal ceremonies outside the transaction.</summary>
    private async Task CompleteAndRecordAsync(WorkflowRun run, TerminalCompletionRequest request, CancellationToken cancellationToken)
    {
        // Owns its transaction deliberately (not ScopedTransaction.OwnOrJoinAsync): the ceremonies below must run
        // AFTER this terminal is visible, which only an owned commit here guarantees. Joined, "outside the
        // transaction" would become "inside the caller's", and a caller's rollback would unpublish a terminal whose
        // ceremonies had already fired. The engine walks on its own scope, so nothing is ambient here.
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var completion = await CompleteRunAsync(run, request, cancellationToken).ConfigureAwait(false);
        await RecordTerminalAsync(run.Id, completion, request.Duration, request.OutputsPresent, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        await RunCompletionCeremoniesAsync(run, completion, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Land a cancelled walk's run terminal via a <c>WHERE Status = Running</c> CAS — the conflict-free completion
    /// for the cooperative-cancel path. 0 rows = the operator's own flip already owns the terminal (then it also
    /// emitted the run.cancelled ledger + tore down children), so this is a clean no-op. 1 row = a cancel from
    /// another source left the row Running; we land it Cancelled and emit the ledger once. Uses CancellationToken.None
    /// so the write lands even though the walk's token is tripped. Fenced on the generation this walk claimed: a walk
    /// a Continue overtook finds the revived run Running again under a newer claim, and must not cancel it.
    /// </summary>
    private async Task EnsureRunCancelledAsync(Guid runId, DateTimeOffset engineStartedAt)
    {
        // Owns its transaction deliberately (not ScopedTransaction.OwnOrJoinAsync): CancellationToken.None says this
        // write must land whatever happened to the walk's token, and a joined write only lands if its caller commits.
        await using var transaction = await _db.Database.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        var flipped = await _db.WorkflowRun
            .Where(r => r.Id == runId && r.Status == WorkflowRunStatus.Running && r.Generation == _generation)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, WorkflowRunStatus.Cancelled)
                .SetProperty(r => r.CompletedAt, (DateTimeOffset?)DateTimeOffset.UtcNow), CancellationToken.None)
            .ConfigureAwait(false);

        if (flipped > 0)
        {
            await _recordLogger.RunCancelledAsync(runId, DateTimeOffset.UtcNow - engineStartedAt, CancellationToken.None).ConfigureAwait(false);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The cross-host cancel backstop, checked at each TOP-LEVEL wave boundary: re-read the run's persisted status
    /// and throw <see cref="OperationCanceledException"/> if it is Cancelled. The in-process
    /// <see cref="IRunCancellationRegistry"/> trips a SAME-host walk's token instantly AT EVERY LEVEL (top-level,
    /// map-branch, and loop-body sub-walks all check that token), so a single-replica cancel is fully cooperative
    /// everywhere. This DB re-read additionally catches a cancel that landed on ANOTHER replica (whose token this
    /// host doesn't hold); a cancel of a long inner map/loop body on another replica is honoured when control
    /// returns to this top-level boundary, not mid-body. One indexed PK lookup per top-level wave — negligible.
    ///
    /// <para>The status alone cannot catch a stop that a Continue already followed: by this check the run may read
    /// Running again — the revived walk's claim. So the generation is read with it, and a walk whose claimed
    /// generation the row has moved past throws <see cref="RunSupersededException"/> and stands down; the steps it
    /// already started finish, but it starts no more.</para>
    /// </summary>
    private async Task ThrowIfRunCancelledAsync(Guid runId, CancellationToken cancellationToken)
    {
        var fence = await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => new { r.Status, r.Generation })
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (fence is not null && fence.Generation != _generation)
            throw new RunSupersededException(_generation);

        if (fence?.Status == WorkflowRunStatus.Cancelled)
            throw new OperationCanceledException($"Run {runId} was cancelled by an operator.");
    }

    /// <summary>
    /// Pre-claim node-runtime gate: when this worker lacks any <see cref="INodeRuntime"/> required by <paramref name="runId"/>'s
    /// definition AND the host observes a worker fleet within <see cref="UnsupportedNodeDeferralWindow"/>, schedule a short
    /// retry without touching <see cref="WorkflowRun.Status"/> so a current-version worker claims the run instead.
    /// </summary>
    private async Task<bool> TryDeferForMissingNodeRuntimesAsync(Guid runId, DateTimeOffset enqueuedSince, Guid? workflowId, int? workflowVersion, string? definitionSnapshotJson, CancellationToken cancellationToken)
    {
        var definition = await Dispatch.WorkflowDispatchQueue.TryLoadDefinitionAsync(_db, workflowId, workflowVersion, definitionSnapshotJson, cancellationToken).ConfigureAwait(false);
        if (definition is null) return false;

        var missing = FindMissingNodeTypeKeys(definition, _nodeRegistry);
        if (missing.Count == 0) return false;

        var age = _clock.GetUtcNow() - enqueuedSince;
        if (!_fleetRegistry.ObservesFleet || age >= UnsupportedNodeDeferralWindow)
            return false;

        var queue = Dispatch.WorkflowDispatchQueue.Select(definition, _fleetCapabilities);
        _backgroundJobClient.Schedule<IWorkflowEngine>(e => e.ExecuteRunAsync(runId, CancellationToken.None), UnsupportedNodeRetryDelay, queue);

        _logger.LogWarning(
            "Run {RunId} requires node runtime(s) [{MissingTypeKeys}] not registered on this worker (build {Build}); leaving Enqueued (age {AgeSeconds:F1}s < {WindowSeconds:F0}s) and rescheduling on '{Queue}' in {DelaySeconds:F0}s for a current worker",
            runId, string.Join(", ", missing), Settings.Logging.BuildIdentity.Value, Math.Max(0, age.TotalSeconds), UnsupportedNodeDeferralWindow.TotalSeconds, queue, UnsupportedNodeRetryDelay.TotalSeconds);

        return true;
    }

    /// <summary>Distinct, sorted non-empty <c>TypeKey</c>s in <paramref name="definition"/> absent from <paramref name="nodeRegistry"/>.</summary>
    internal static IReadOnlyList<string> FindMissingNodeTypeKeys(WorkflowDefinition definition, INodeRegistry nodeRegistry) =>
        definition.Nodes
            .Select(n => n.TypeKey)
            .Where(typeKey => !string.IsNullOrWhiteSpace(typeKey) && !nodeRegistry.Contains(typeKey))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(typeKey => typeKey, StringComparer.Ordinal)
            .ToArray();

    private static void EnsureAllNodeRuntimesRegistered(WorkflowDefinition definition, INodeRegistry nodeRegistry)
    {
        var missing = FindMissingNodeTypeKeys(definition, nodeRegistry);
        if (missing.Count == 0) return;

        var extra = missing.Count > 1 ? $" (and {missing.Count - 1} more: {string.Join(", ", missing.Skip(1))})" : string.Empty;
        throw new InvalidOperationException($"No INodeRuntime registered for TypeKey '{missing[0]}'{extra} on worker build '{Settings.Logging.BuildIdentity.Value}'.");
    }

    /// <summary>Whether a Continue has revived the run past the generation this walk claimed.</summary>
    private async Task<bool> IsSupersededAsync(Guid runId, CancellationToken cancellationToken) =>
        await _db.WorkflowRun.AsNoTracking().AnyAsync(r => r.Id == runId && r.Generation != _generation, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The one-row check behind every wave inside a container — a loop or try body, a map branch — and behind a step's
    /// park: throw <see cref="RunSupersededException"/> once a Continue has revived the run past this walk's generation.
    /// A stop that lands on another host (the API pod, in the api/worker split) never trips this walk's in-process token,
    /// so without it an overtaken walk ran its container to the end under the revived run while the revived walk re-ran
    /// the same container, and every body step ran twice. The exception propagates through the loop / try / map error
    /// policies (none of them catches it) up to <see cref="RunAfterClaimAsync"/>, which stands the walk down writing nothing.
    /// </summary>
    private async Task ThrowIfSupersededAsync(Guid runId, CancellationToken cancellationToken)
    {
        if (await IsSupersededAsync(runId, cancellationToken).ConfigureAwait(false))
            throw new RunSupersededException(_generation);
    }

    /// <summary>
    /// Bootstrap-failure path: invoked when post-claim code throws BEFORE the walker
    /// starts (most likely <see cref="ReleaseTamperedException"/>, a deserialisation
    /// failure, or a snapshot-persist conflict). We mark the run Failed via a CAS UPDATE
    /// (Running → Failure) AND emit a <c>run.failed</c> ledger record so the timeline
    /// surfaces the cause. CancellationToken.None is used everywhere — the original token
    /// may already be tripped, but we want this write to land regardless. Fenced on the generation this walk claimed,
    /// like <see cref="EnsureRunCancelledAsync"/>: an overtaken walk's failure — its tracked save losing to the
    /// revived run's newer row — must not fail the revived run.
    /// </summary>
    private async Task MarkBootstrapFailureAsync(Guid runId, DateTimeOffset engineStartedAt, Exception failure)
    {
        var message = $"Engine bootstrap failure ({failure.GetType().Name}): {failure.Message}";
        _logger.LogError(failure, "Run {RunId} failed during bootstrap before walker started", runId);

        var now = DateTimeOffset.UtcNow;
        // Owns its transaction deliberately (not ScopedTransaction.OwnOrJoinAsync), for the same reason
        // EnsureRunCancelledAsync does: a bootstrap terminal written under CancellationToken.None must land on its
        // own, not at the discretion of a caller that may itself be failing.
        await using var transaction = await _db.Database.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        var flipped = await _db.WorkflowRun
            .Where(r => r.Id == runId && r.Status == WorkflowRunStatus.Running && r.Generation == _generation)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, WorkflowRunStatus.Failure)
                .SetProperty(r => r.Error, message)
                .SetProperty(r => r.CompletedAt, (DateTimeOffset?)now), CancellationToken.None)
            .ConfigureAwait(false);

        if (flipped == 0)
            return;

        // The bootstrap terminal is the same invariant as every other terminal: the authoritative row and the
        // matching tape fact become visible together. If ledger persistence fails, rollback leaves Running for the
        // abandoned-run reconciler instead of publishing a terminal state whose timeline can never explain it.
        await _recordLogger.RunFailedAsync(runId, message, now - engineStartedAt, ProviderFailureCapture.From(failure, repositoryId: null), CancellationToken.None).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<WorkflowRun> LoadRunAsync(Guid runId, CancellationToken cancellationToken) =>
        await _db.WorkflowRun
            .Include(r => r.Workflow)
            .Include(r => r.RunRequest)          // normalised payload + source live on the request
            .SingleOrDefaultAsync(r => r.Id == runId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"WorkflowRun {runId} not found.");

    /// <summary>
    /// Loads the run's frozen <see cref="WorkflowDefinition"/> AND its
    /// <c>DefinitionHash</c> in a single query. The hash is captured into
    /// <c>workflow_run.release_hash_at_run</c> at first-run snapshot time and verified
    /// against the version row at replay time — divergence throws
    /// <see cref="ReleaseTamperedException"/>.
    ///
    /// <para>Tamper check (Phase 3.0 hardening): we recompute the hash from the CURRENT
    /// <c>definition_json</c> and compare against the stored <c>definition_hash</c>.
    /// workflow_version rows are immutable by contract, so the two MUST match. A mismatch
    /// means someone bypassed the publish path and mutated the JSON directly in the DB —
    /// we refuse to execute. This is independent of (and strictly stricter than) the
    /// replay-time check that compares <c>workflow_run.release_hash_at_run</c> against
    /// today's <c>definition_hash</c>: the new check catches the case where BOTH columns
    /// were mutated together (a malicious operator zeros their own audit trail).</para>
    /// </summary>
    private async Task<(WorkflowDefinition Definition, string DefinitionHash)> LoadDefinitionAndHashAsync(WorkflowRun run, CancellationToken cancellationToken)
    {
        // Fork on definition source. A SNAPSHOT run carries its own frozen definition inline (no
        // Workflow / WorkflowVersion row); an AUTHORED run loads its pinned version — byte-identical
        // to the pre-snapshot path. Both apply the SAME canonical-hash tamper check.
        if (run.DefinitionSnapshotJson != null)
            return LoadDefinitionFromSnapshot(run);

        return await LoadDefinitionFromVersionAsync(run, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Authored-run load: read the pinned <c>workflow_version</c> JSON + hash and tamper-check it. Byte-identical to the pre-snapshot behaviour.</summary>
    private async Task<(WorkflowDefinition Definition, string DefinitionHash)> LoadDefinitionFromVersionAsync(WorkflowRun run, CancellationToken cancellationToken)
    {
        var version = await _db.WorkflowVersion
            .SingleAsync(v => v.WorkflowId == run.WorkflowId && v.Version == run.WorkflowVersion, cancellationToken)
            .ConfigureAwait(false);

        var definition = JsonSerializer.Deserialize<WorkflowDefinition>(version.DefinitionJson, WorkflowJson.Options)
            ?? throw new InvalidOperationException($"WorkflowVersion ({run.WorkflowId},{run.WorkflowVersion}) has empty JSON.");

        var recomputed = DefinitionHash.Compute(definition);
        if (!string.Equals(recomputed, version.DefinitionHash, StringComparison.Ordinal))
            throw new ReleaseTamperedException(run.WorkflowId!.Value, run.WorkflowVersion!.Value, version.DefinitionHash, recomputed);

        return (definition, version.DefinitionHash);
    }

    /// <summary>
    /// Snapshot-run load: deserialise the run's inline frozen definition and tamper-check it against
    /// its stored snapshot hash with the SAME canonical hash + same exception semantics as an authored
    /// version. No DB read — the definition travels on the run row itself.
    /// </summary>
    private static (WorkflowDefinition Definition, string DefinitionHash) LoadDefinitionFromSnapshot(WorkflowRun run)
    {
        var definition = JsonSerializer.Deserialize<WorkflowDefinition>(run.DefinitionSnapshotJson!, WorkflowJson.Options)
            ?? throw new InvalidOperationException($"WorkflowRun {run.Id} has an empty definition snapshot.");

        var storedHash = run.DefinitionSnapshotHash ?? string.Empty;
        var recomputed = DefinitionHash.Compute(definition);
        if (!string.Equals(recomputed, storedHash, StringComparison.Ordinal))
            throw ReleaseTamperedException.ForSnapshot(run.Id, storedHash, recomputed);

        var contractErrors = Tasks.Contracts.TaskLaunchContractSnapshot.Validate(definition.LaunchContract);
        if (contractErrors.Count > 0) throw new WorkflowValidationException(contractErrors);

        return (definition, storedHash);
    }

    /// <summary>
    /// First-run scope build: pulls every variable from the LIVE table, then writes a
    /// normalised snapshot capturing the resolved state. Subsequent replays of this run
    /// read from the snapshot rather than the (potentially mutated) live state.
    /// <para>Project-scoped variables are intentionally NOT snapshotted — they're always
    /// re-resolved from live state at replay time (similar to how Secret rotation is
    /// reflected). The rationale: projects are meant to be living "config namespaces"
    /// shared across many workflows; freezing them per-run would let stale dataset_url /
    /// endpoint values bleed into newer replays. Operators who need per-run freeze should
    /// model the value as a workflow-level <c>wf.*</c> variable.</para>
    /// </summary>
    private async Task<NodeRunScope> BuildScopeFreshAndPersistSnapshotAsync(WorkflowRun run, WorkflowDefinition definition, string releaseHash, CancellationToken cancellationToken)
    {
        var payload = OpenRunPayload(run);
        var trigger = ParsePayloadObject(payload.Json);
        var input = BuildInputScope(definition, trigger);

        // Fail-fast: surface required inputs the caller didn't supply AND that have no Default
        // in the definition — the validator throws (lands the run in Failure) rather than
        // letting them resolve to null. Only runs on FRESH runs — replays use the snapshotted
        // scope from first-run, so this can't retro-actively fail a replay.
        EnsureRequiredInputsSatisfied(run, definition, input);

        var sys = BuildSysScope(run);

        // Fetch typed sets ONCE so we can both build scope AND persist snapshot rows
        // without a second round-trip per scope. A snapshot run has no parent workflow, so its
        // workflow-scope lookup runs against Guid.Empty (resolves to no rows) and team scope reads
        // the run's denormalised TeamId — same value an authored run's run.Workflow.TeamId carries.
        var wfResolved = await _variableService.GetAllForEngineAsync(VariableScope.Workflow, WorkflowScopeId(run), cancellationToken).ConfigureAwait(false);
        var teamResolved = await _variableService.GetAllForEngineAsync(VariableScope.Team, run.TeamId, cancellationToken).ConfigureAwait(false);

        var wf = BagFromResolved(wfResolved);
        var team = BagFromResolved(teamResolved);

        // Project scope — load only the projects this definition references (via slug),
        // not every project in the team. Falls back to an empty bag when the definition
        // contains no project.* refs (cheap).
        var (projects, projectSecretPaths) = await LoadReferencedProjectVariablesAsync(run.TeamId, WorkflowScopeId(run), definition, cancellationToken).ConfigureAwait(false);

        var secretPaths = CollectSecretPaths(wfResolved, teamResolved, projectSecretPaths);
        secretPaths.UnionWith(InheritedSecretTaint.Paths(trigger, input, payload.Secrets));

        await PersistFirstRunSnapshotAsync(run, releaseHash, wfResolved, teamResolved, cancellationToken).ConfigureAwait(false);

        return new NodeRunScope { Trigger = trigger, Input = input, Wf = wf, Sys = sys, Team = team, Projects = projects, SecretPaths = secretPaths, InheritedSecretValues = payload.Secrets };
    }

    /// <summary>
    /// The run's exact trigger payload and the secrets it inherited — opened from the request's sealed copy when the
    /// payload was sealed (a <c>flow.subworkflow</c> child whose inputs carried a parent secret), else read from the
    /// public column, which is then itself exact and inherits nothing. Every scope build reads it here, so the child
    /// executes with the real value on its first walk, on every resume and on a rerun (which copies the sealed copy).
    /// </summary>
    private OpenedPayload OpenRunPayload(WorkflowRun run)
    {
        var request = run.RunRequest;

        if (request?.SealedPayloadCiphertext is null) return new OpenedPayload(request?.NormalizedPayloadJson ?? "{}", []);

        return _lifetimeScope.Resolve<WorkflowSensitivePayloadSealer>().Open(request.NormalizedPayloadJson, request.SealedPayloadCiphertext);
    }

    /// <summary>
    /// Replay scope build: plain values come from the run's frozen snapshot rows; secret
    /// values are re-resolved fresh from the current <c>variable</c> table; sys is
    /// re-injected with the new run's identity (new run id, new started_at). Trigger
    /// payload is preserved verbatim from the run row.
    /// <para>Project-scope variables are re-resolved from the LIVE state at replay (not
    /// snapshotted). Match the documentation on <see cref="BuildScopeFreshAndPersistSnapshotAsync"/>:
    /// projects are shared config namespaces; freezing them would let stale endpoint /
    /// dataset values cross between original run and replay.</para>
    /// </summary>
    private async Task<NodeRunScope> BuildScopeForReplayAsync(WorkflowRun run, WorkflowDefinition definition, CancellationToken cancellationToken)
    {
        var payload = OpenRunPayload(run);
        var trigger = ParsePayloadObject(payload.Json);
        var input = BuildInputScope(definition, trigger);
        var sys = BuildSysScope(run);

        var snapshot = await _db.WorkflowRunVariable.AsNoTracking()
            .Where(v => v.RunId == run.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Plain values for both scopes come from the snapshot. Secret values are
        // intentionally NOT in the snapshot (name-only audit rows) — re-resolved from
        // the live table so rotation invalidates old leaked credentials at replay time.
        // Scope discriminator must match what BuildSnapshotRow writes ("Workflow", aligned
        // with VariableScope enum).
        var wf = BuildScopeFromSnapshot(snapshot, "Workflow");
        var team = BuildScopeFromSnapshot(snapshot, "Team");

        var wfSecretNames = await MergeCurrentSecretsAsync(wf, VariableScope.Workflow, WorkflowScopeId(run), cancellationToken).ConfigureAwait(false);
        var teamSecretNames = await MergeCurrentSecretsAsync(team, VariableScope.Team, run.TeamId, cancellationToken).ConfigureAwait(false);

        // Project scope — load fresh (no snapshot path for projects).
        var (projects, projectSecretPaths) = await LoadReferencedProjectVariablesAsync(run.TeamId, WorkflowScopeId(run), definition, cancellationToken).ConfigureAwait(false);

        // Secret-paths used by the engine's Terminal-output leak guard. Replay re-resolves
        // secrets from the live table (see MergeCurrentSecretsAsync), so we use the same
        // freshly-fetched set to drive the paths bag — the snapshot itself stores no plaintext.
        var secretPaths = new HashSet<string>(wfSecretNames.Select(n => $"wf.{n}").Concat(teamSecretNames.Select(n => $"team.{n}")));
        foreach (var p in projectSecretPaths) secretPaths.Add(p);
        secretPaths.UnionWith(InheritedSecretTaint.Paths(trigger, input, payload.Secrets));

        _logger.LogInformation(
            "Replay scope built. RunId={RunId} ParentRunId={ParentRunId} SnapshotCount={SnapshotCount}",
            run.Id, run.ParentRunId, snapshot.Count);

        return new NodeRunScope
        {
            Trigger = trigger,
            Input = input,
            Wf = wf,
            Sys = sys,
            Team = team,
            Projects = projects,
            SecretPaths = secretPaths,
            InheritedSecretValues = payload.Secrets,
        };
    }

    private static Dictionary<string, JsonElement> BuildScopeFromSnapshot(List<WorkflowRunVariable> snapshot, string scopeDiscriminator)
    {
        var bag = new Dictionary<string, JsonElement>();
        foreach (var row in snapshot)
        {
            if (row.Scope != scopeDiscriminator) continue;
            if (row.ValueType == "Secret") continue;   // secrets re-resolved later from live table

            // value_plain is JSON-encoded; parse back to JsonElement so the resolver can
            // walk it just like any other scope entry.
            var element = JsonDocument.Parse(row.ValuePlain ?? "null").RootElement.Clone();
            bag[row.Name] = element;
        }
        return bag;
    }

    /// <summary>
    /// Overlays the current Secret-typed variables for <paramref name="scope"/> onto
    /// the supplied bag. Rotation safety: replay sees the CURRENT secret value, not
    /// whatever the original run used. Non-secret rows from the live table are ignored
    /// here — those came from the snapshot.
    /// <para>Returns the names of secrets that were merged; caller uses them to populate
    /// <see cref="NodeRunScope.SecretPaths"/> for the leak guard.</para>
    /// </summary>
    private async Task<IReadOnlyList<string>> MergeCurrentSecretsAsync(Dictionary<string, JsonElement> bag, VariableScope scope, Guid scopeId, CancellationToken cancellationToken)
    {
        var current = await _variableService.GetAllForEngineAsync(scope, scopeId, cancellationToken).ConfigureAwait(false);
        var secretNames = new List<string>();
        foreach (var v in current)
        {
            if (v.ValueType != VariableValueType.Secret) continue;
            bag[v.Name] = v.Value;
            secretNames.Add(v.Name);
        }
        return secretNames;
    }

    /// <summary>
    /// Builds the fully-qualified secret-path set for the Terminal-output leak guard. Returns
    /// strings like <c>"wf.PASSWORD"</c> / <c>"team.API_KEY"</c> / <c>"project.MyProject.API_KEY"</c>
    /// — the same dotted form a {{ref}} template uses, so
    /// <see cref="VariableResolver.ExtractReferencedPaths"/> output can be intersected against
    /// this set directly.
    /// </summary>
    private static HashSet<string> CollectSecretPaths(IReadOnlyList<ResolvedVariable> wfResolved, IReadOnlyList<ResolvedVariable> teamResolved, IReadOnlyCollection<string>? projectSecretPaths = null)
    {
        var paths = new HashSet<string>();
        foreach (var v in wfResolved) if (v.ValueType == VariableValueType.Secret) paths.Add($"wf.{v.Name}");
        foreach (var v in teamResolved) if (v.ValueType == VariableValueType.Secret) paths.Add($"team.{v.Name}");
        if (projectSecretPaths != null) foreach (var p in projectSecretPaths) paths.Add(p);
        return paths;
    }

    /// <summary>
    /// Phase 3.0 — load every project's variables referenced by the workflow definition.
    /// Returns a slug-keyed bag of (varName → JsonElement) PLUS the fully-qualified secret
    /// paths (e.g. <c>"project.MyProject.API_KEY"</c>) for the leak guard.
    ///
    /// <para>References are extracted from the WHOLE definition (every node's <c>Inputs</c>
    /// + <c>Config</c>) — paths starting with <c>project.</c> contribute their second
    /// segment as a slug. Save-time validation enforces shape only
    /// (<c>project.&lt;slug&gt;.&lt;name&gt;</c>) and does NOT verify the slug exists —
    /// that would require a DB lookup at every save and would race with concurrent project
    /// deletes.</para>
    ///
    /// <para>Missing slugs at run time (project deleted after save, or never existed)
    /// flow through <see cref="MissingProjectRefValidator"/>, which throws
    /// <see cref="MissingProjectRefException"/> — the run lands in Failed with the missing
    /// slug(s) named in <c>WorkflowRun.Error</c> instead of silently resolving to null.</para>
    /// </summary>
    private async Task<(IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> Bag, IReadOnlyList<string> SecretPaths)> LoadReferencedProjectVariablesAsync(Guid teamId, Guid workflowId, WorkflowDefinition definition, CancellationToken cancellationToken)
    {
        var referencedSlugs = CollectReferencedProjectSlugs(definition);
        if (referencedSlugs.Count == 0)
            return (new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(), Array.Empty<string>());

        // Resolve slug → project.id in one query, filtered to the team for safety.
        var projects = await _db.Project.AsNoTracking()
            .Where(p => p.TeamId == teamId && p.DeletedDate == null && referencedSlugs.Contains(p.Slug))
            .Select(p => new { p.Id, p.Slug })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Fail-fast on the diff between referenced and found slugs: a stale ref throws here
        // (caught by the engine's main loop, which lands the run in Failed with the
        // exception's message in WorkflowRun.Error) instead of silently resolving to null.
        var foundSlugs = projects.Select(p => p.Slug).ToHashSet(StringComparer.Ordinal);
        var refCtx = new MissingProjectRefContext(referencedSlugs, foundSlugs, teamId, workflowId);
        MissingProjectRefValidator.EnsureKnown(refCtx);

        var bag = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>();
        var secretPaths = new List<string>();

        foreach (var p in projects)
        {
            var resolved = await _variableService.GetAllForEngineAsync(VariableScope.Project, p.Id, cancellationToken).ConfigureAwait(false);
            var projectBag = new Dictionary<string, JsonElement>(resolved.Count);
            foreach (var v in resolved)
            {
                projectBag[v.Name] = v.Value;
                if (v.ValueType == VariableValueType.Secret) secretPaths.Add($"project.{p.Slug}.{v.Name}");
            }
            bag[p.Slug] = projectBag;
        }

        return (bag, secretPaths);
    }

    /// <summary>
    /// Walks every node's Inputs + Config templates extracting the unique set of project
    /// slugs referenced via <c>project.{slug}.X</c>. Distinct slugs drive how many
    /// per-project variable queries the engine issues per run. Inputs declarations
    /// (workflow IO contract) are not scanned — they declare the workflow's surface,
    /// they don't reference variables themselves.
    /// </summary>
    private static HashSet<string> CollectReferencedProjectSlugs(WorkflowDefinition definition)
    {
        var slugs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in definition.Nodes)
        {
            foreach (var path in VariableResolver.ExtractReferencedPaths(node.Inputs))
                AddProjectSlug(slugs, path);
            foreach (var path in VariableResolver.ExtractReferencedPaths(node.Config))
                AddProjectSlug(slugs, path);
        }

        return slugs;
    }

    private static void AddProjectSlug(HashSet<string> slugs, string path)
    {
        var segments = path.Split('.');
        if (segments.Length < 3) return;
        if (segments[0] != "project") return;
        slugs.Add(segments[1]);
    }

    private static Dictionary<string, JsonElement> BagFromResolved(IReadOnlyList<ResolvedVariable> resolved)
    {
        var bag = new Dictionary<string, JsonElement>(resolved.Count);
        foreach (var r in resolved) bag[r.Name] = r.Value;
        return bag;
    }

    /// <summary>
    /// Throws <see cref="WorkflowSecretLeakException"/> when the Terminal's raw Inputs template
    /// references any path that resolved to a Secret-typed variable. The check is path-based
    /// (not value-based) so an author who tries to obfuscate by wrapping the secret in a
    /// template like <c>{ "key": "prefix-{{team.API_KEY}}-suffix" }</c> still fails — any path
    /// usage is rejected, not just the sole-template case.
    /// </summary>
    private static void EnsureNoSecretInTerminalOutputs(NodeDefinition terminal, IReadOnlyDictionary<string, JsonElement> resolvedInputs, NodeRunScope scope)
    {
        if (scope.SecretPaths.Count == 0) return;

        var referenced = VariableResolver.ExtractReferencedPaths(terminal.Inputs);
        foreach (var path in referenced)
        {
            if (!scope.SecretPaths.Contains(path)) continue;

            throw new WorkflowSecretLeakException(
                $"Terminal node '{terminal.Id}' output mapping references secret variable '{{{{{path}}}}}'. " +
                $"Secrets cannot be persisted to workflow_run.OutputsJson — they're designed for in-process " +
                $"node consumption (HTTP auth headers, LLM API keys). Remove the reference, or change the " +
                $"underlying variable's type from Secret to a non-secret type if intentional.");
        }

        if (PersistenceSecretRedactor.FromScope(scope).Redact(resolvedInputs).Changed)
            throw new WorkflowSecretLeakException(
                $"Terminal node '{terminal.Id}' resolved output contains a secret-derived value from an upstream node. " +
                "Secrets cannot cross the workflow terminal boundary; keep the value in internal node inputs or emit a non-sensitive derived result.");
    }

    /// <summary>
    /// First-run persist: stamps the release hash onto the run row + bulk-inserts
    /// <c>workflow_run_variable</c> rows for every resolved variable. Secret rows carry
    /// <c>value_plain = NULL</c> — the value is intentionally NOT persisted so the snapshot
    /// can never leak rotated credentials.
    /// </summary>
    private async Task PersistFirstRunSnapshotAsync(WorkflowRun run, string releaseHash, IReadOnlyList<ResolvedVariable> wfResolved, IReadOnlyList<ResolvedVariable> teamResolved, CancellationToken cancellationToken)
    {
        run.ReleaseHashAtRun = releaseHash;

        var rows = new List<WorkflowRunVariable>(wfResolved.Count + teamResolved.Count);
        // Snapshot scope discriminator matches the canonical VariableScope enum
        // (Workflow/Team). Diagnostic joins against the source `variable` table rely on this.
        foreach (var v in wfResolved) rows.Add(BuildSnapshotRow(run.Id, "Workflow", v));
        foreach (var v in teamResolved) rows.Add(BuildSnapshotRow(run.Id, "Team", v));

        if (rows.Count > 0) _db.WorkflowRunVariable.AddRange(rows);

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // The variables.snapshotted record marks the moment the snapshot is committed. Emitted
        // even when there are zero variables — the row count is part of the payload so an
        // operator reading the ledger can tell "snapshot ran, found nothing" apart from
        // "snapshot phase was skipped entirely".
        await _recordLogger.VariablesSnapshottedAsync(run.Id, wfResolved.Count, teamResolved.Count, releaseHash, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Snapshot persisted. RunId={RunId} ReleaseHash={Hash} WfCount={WfCount} TeamCount={TeamCount}",
            run.Id, releaseHash, wfResolved.Count, teamResolved.Count);
    }

    private static WorkflowRunVariable BuildSnapshotRow(Guid runId, string scope, ResolvedVariable v) => new()
    {
        Id = Guid.NewGuid(),
        RunId = runId,
        Scope = scope,
        Name = v.Name,
        ValueType = v.ValueType.ToString(),
        // Secret type → NULL (name-only audit row). Everything else → JSON-encoded value
        // straight from the engine's resolved JsonElement. GetRawText preserves the
        // canonical type representation (numbers stay numeric, strings keep their quotes).
        ValuePlain = v.ValueType == VariableValueType.Secret ? null : v.Value.GetRawText(),
        CapturedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// Build the {{sys.*}} bag — engine-injected per-run context. Keys are pinned by
    /// <see cref="SystemScopeKeys"/>; populating a NEW key here also requires updating that
    /// list + the editor's system-variables tab so the autocomplete picker shows it.
    /// <para>UserId is null for runs not initiated by a person (webhook / cron); we emit a
    /// JSON null so the resolver returns null when referenced, matching how
    /// <c>{{input.missing}}</c> behaves.</para>
    /// </summary>
    private static IReadOnlyDictionary<string, JsonElement> BuildSysScope(WorkflowRun run)
    {
        var startedAt = (run.StartedAt ?? DateTimeOffset.UtcNow).ToString("o");
        var sourceType = run.RunRequest?.SourceType ?? string.Empty;
        var userIdValue = run.CreatedBy == Guid.Empty ? (Guid?)null : run.CreatedBy;

        // WorkflowId / WorkflowVersion are nullable — a snapshot run has neither, so {{sys.workflow_id}}
        // / {{sys.workflow_version}} resolve to JSON null (same shape as {{sys.user_id}} for an
        // anonymous run). TeamId reads the denormalised run column (always present, snapshot or not).
        return new Dictionary<string, JsonElement>
        {
            [SystemScopeKeys.WorkflowId]      = ToJson(run.WorkflowId),
            [SystemScopeKeys.WorkflowRunId]   = ToJson(run.Id),
            [SystemScopeKeys.WorkflowVersion] = ToJson(run.WorkflowVersion),
            [SystemScopeKeys.SourceType]      = ToJson(sourceType),
            [SystemScopeKeys.StartedAt]       = ToJson(startedAt),
            [SystemScopeKeys.TeamId]          = ToJson(run.TeamId),
            [SystemScopeKeys.UserId]          = userIdValue.HasValue ? ToJson(userIdValue.Value) : ToJsonNull(),
        };
    }

    private static JsonElement ToJson<T>(T value) => JsonSerializer.SerializeToElement(value);
    private static JsonElement ToJsonNull() => JsonDocument.Parse("null").RootElement.Clone();

    /// <summary>
    /// Build the {{input.*}} bag from declared inputs:
    ///   - take the value from trigger payload when present
    ///   - else use the definition's default
    ///   - else omit (resolver returns null when referenced)
    ///
    /// <para>Required-input enforcement is performed by <see cref="MissingRequiredInputValidator"/>
    /// at first-run scope build (caller's responsibility), NOT here — this method stays
    /// pure data assembly so it stays trivially safe to call from the replay path.</para>
    ///
    /// <para>Per-value type-validation against <c>Schema</c> is deferred to a later pass — for
    /// now we trust the frontend SchemaForm + the Inputs declaration. A future pass could
    /// reject inputs that don't match Schema; today the engine doesn't validate JSON-Schema
    /// conformance at runtime (the NodeRunContext doc-comment is explicit about this).</para>
    /// </summary>
    /// <summary>
    /// Fail-fast on required inputs that <see cref="BuildInputScope"/> failed to populate:
    /// <see cref="MissingRequiredInputValidator"/> throws <see cref="MissingRequiredInputException"/>
    /// so the run lands in Failed instead of silently resolving the missing input to null.
    /// </summary>
    private void EnsureRequiredInputsSatisfied(WorkflowRun run, WorkflowDefinition definition, IReadOnlyDictionary<string, JsonElement> resolvedInputs)
    {
        if (definition.Inputs.Count == 0) return;

        var requiredNames = new List<string>();
        foreach (var declared in definition.Inputs)
            if (declared.Required) requiredNames.Add(declared.Name);

        if (requiredNames.Count == 0) return;

        var ctx = new MissingRequiredInputContext(requiredNames, resolvedInputs.Keys.ToList(), run.TeamId, WorkflowScopeId(run));
        MissingRequiredInputValidator.EnsureSatisfied(ctx);
    }

    /// <summary>
    /// The workflow id to use for workflow-scoped variable lookups + diagnostic context. A snapshot
    /// run has no parent workflow, so it resolves to <see cref="Guid.Empty"/> — a workflow-scope
    /// variable query against Guid.Empty matches no rows (snapshot runs carry no <c>wf.*</c>
    /// variables), and the value only ever appears in fail-fast exception text otherwise.
    /// </summary>
    private static Guid WorkflowScopeId(WorkflowRun run) => run.WorkflowId ?? Guid.Empty;

    private static IReadOnlyDictionary<string, JsonElement> BuildInputScope(WorkflowDefinition definition, IReadOnlyDictionary<string, JsonElement> triggerPayload)
    {
        if (definition.Inputs.Count == 0) return new Dictionary<string, JsonElement>();

        var input = new Dictionary<string, JsonElement>();

        foreach (var declared in definition.Inputs)
        {
            if (triggerPayload.TryGetValue(declared.Name, out var supplied))
            {
                input[declared.Name] = supplied;
            }
            else if (declared.Default.HasValue)
            {
                input[declared.Name] = declared.Default.Value;
            }
            // else: omitted. {{input.name}} resolves to null; downstream node's schema
            // validation (if any) catches missing-but-required.
        }

        return input;
    }

    private static Dictionary<string, JsonElement> ParsePayloadObject(string? json)
    {
        var dict = new Dictionary<string, JsonElement>();

        if (string.IsNullOrWhiteSpace(json)) return dict;

        var root = JsonDocument.Parse(json).RootElement;
        if (root.ValueKind != JsonValueKind.Object) return dict;

        foreach (var prop in root.EnumerateObject()) dict[prop.Name] = prop.Value.Clone();
        return dict;
    }

    /// <summary>
    /// Parse a persisted node's <c>outputs_jsonb</c> from the ledger AND re-inflate any offloaded-value refs
    /// (<see cref="NodeOutputArtifacts"/>) back to their full content. The single resolving reader every
    /// scope-from-ledger rebuild (crash-resume, map / loop replay) routes through, so a node's large output that
    /// was offloaded on write resolves to its real value when a downstream node reads <c>{{nodes.X.outputs.*}}</c>
    /// after a replay — never the bare ref.
    ///
    /// <para>Recovery of a REDACTED row goes through <see cref="RecoverPersistedOutputsAsync"/> first, so what
    /// comes back here is either the node's real values or an exception — never the redaction placeholder.</para>
    /// </summary>
    private async Task<Dictionary<string, JsonElement>> LoadNodeOutputsAsync(WorkflowRunNode node, Guid teamId, CancellationToken cancellationToken)
    {
        var cell = new PersistedOutputRecovery(node.RecordId, node.RunId, teamId, node.NodeId, ParsePayloadObject(node.OutputsJson));
        var persisted = await RecoverPersistedOutputsAsync(cell, cancellationToken).ConfigureAwait(false);
        return await NodeOutputArtifacts.ResolveRequiredAsync(_artifactStore, teamId, persisted, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One settled cell whose ORIGINAL outputs a rehydrate needs: the exact backing ledger row, its team, a label for the failure text, and the public (possibly redacted) outputs that row projects.</summary>
    private sealed record PersistedOutputRecovery(Guid RecordId, Guid RunId, Guid TeamId, string Cell, IReadOnlyDictionary<string, JsonElement> LedgerOutputs);

    /// <summary>
    /// The ONE place a settled cell's persisted outputs turn back into VALUES. The encrypted same-record sidecar
    /// wins when it is there; otherwise the ledger row is the value — but ONLY if that row never claimed to be a
    /// redaction stand-in. A row that made the claim and has no readable sidecar has no original left anywhere,
    /// so it fails closed here rather than passing <c>"[REDACTED]"</c> downstream as though it were the secret.
    ///
    /// <para>The claim is asked for only on the sidecar-absent path, and its ABSENCE is what the fast path
    /// (nothing to redact) and every row written before the claim existed both produce — so the untouched
    /// majority of cells resolve exactly as they did, with no extra read.</para>
    /// </summary>
    private async Task<IReadOnlyDictionary<string, JsonElement>> RecoverPersistedOutputsAsync(PersistedOutputRecovery recovery, CancellationToken cancellationToken)
    {
        var sensitive = await _sensitivePayloadStore.ReadNodeOutputsAsync(recovery.RecordId, recovery.RunId, recovery.TeamId, cancellationToken).ConfigureAwait(false);
        if (sensitive is not null) return sensitive;

        if (await RecordClaimsRedactedOutputsAsync(recovery.RecordId, recovery.RunId, cancellationToken).ConfigureAwait(false))
            throw new WorkflowRedactedOutputsUnrecoverableException(recovery.Cell);

        return recovery.LedgerOutputs;
    }

    /// <summary>Does this exact <c>node.completed</c> row admit its outputs are a redaction stand-in? A row that predates the claim, or had nothing to redact, answers false — the conservative reading that keeps every existing row resolvable.</summary>
    private async Task<bool> RecordClaimsRedactedOutputsAsync(Guid recordId, Guid runId, CancellationToken cancellationToken) =>
        await _db.Database.SqlQuery<bool>($"""
            SELECT COALESCE((payload_json->>{WorkflowRunRecordPayloadKeys.OutputsRedacted})::boolean, false) AS "Value"
            FROM workflow_run_record WHERE id = {recordId} AND run_id = {runId}
            """).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    private async Task StartRunAsync(WorkflowRun run, CancellationToken cancellationToken)
    {
        // The atomic Enqueued→Running CAS at the entry of ExecuteRunAsync already flipped
        // Status + StartedAt. This method is kept as a no-op for symmetry with
        // CompleteRunAsync (and as a hook for future "start ceremony" extensions).
        await Task.CompletedTask;
    }

    /// <summary>
    /// The run's honest terminal word. A terminal supervisor decision owns the outcome when present; otherwise the
    /// engine's durable-fact fold supplies the fallback, such as a partially successful map. Best-effort by
    /// construction: a supervisor-tape read fault must never discard a known fallback or strand the terminal write.
    /// </summary>
    private async Task<string?> HonestOutcomeAsync(WorkflowRun run, string? fallback, CancellationToken cancellationToken)
    {
        try
        {
            var stop = await _db.SupervisorDecisionRecord.AsNoTracking()
                .Where(d => d.SupervisorRunId == run.Id && d.TeamId == run.TeamId && d.DecisionKind == SupervisorDecisionKinds.Stop)
                .OrderByDescending(d => d.Sequence)
                .Select(d => new { d.Status, d.PayloadJson, d.OutcomeJson })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            return stop is not null && Supervisor.SupervisorDecisionStateMachine.IsTerminal(stop.Status)
                ? Supervisor.SupervisorOutcome.HonestOutcome(stop.PayloadJson, stop.OutcomeJson)
                : fallback;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Deriving the supervisor outcome for run {RunId} failed; terminalizing with the engine-derived fallback", run.Id);
            return fallback;
        }
    }

    /// <summary>
    /// P2 (v4.3): the terminal COMPARE-AND-SWAP — one conditional UPDATE that stamps an arbitrated terminal only
    /// while the run is still Running AND the completion-ledger head still reads the version the arbitration
    /// composed over (<paramref name="ledgerVersionRead"/>; 0 ⇔ no head row, matching the watermark's own read).
    /// Both predicates are compared INSIDE the statement that writes — never read-then-write — so a fact landing
    /// after the app-level verify can fail the stamp but can never be terminalized over. Returns false on zero
    /// rows (the caller parks). Internal for direct pinning: the verify→stamp window has no seam a test could
    /// inject into, so the CAS is proven at its own boundary instead. The statement is also fenced on the generation
    /// this walk claimed, so a walk a Continue overtook cannot stamp the revived run terminal.
    ///
    /// <para>The statement writes the terminal row COMPLETE — the whole <paramref name="terminal"/> included. An
    /// <c>ExecuteUpdate</c> never flushes tracked state, so outputs left on the tracked entity reached the row
    /// only when something else in the scope happened to save first; carrying them here makes status, outcome
    /// and outputs ONE row transition, and a losing racer still writes nothing at all.</para>
    /// </summary>
    internal async Task<bool> TryStampArbitratedTerminalAsync(Guid runId, ArbitratedTerminal terminal, long ledgerVersionRead, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;

        var updated = await _db.WorkflowRun
            .Where(r => r.Id == runId && r.Status == WorkflowRunStatus.Running && r.Generation == _generation
                && _db.CompletionLedgerHead.Where(h => h.WorkflowRunId == runId).Select(h => h.Version).FirstOrDefault() == ledgerVersionRead)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, terminal.Status)
                .SetProperty(r => r.Error, terminal.Error)
                .SetProperty(r => r.Outcome, terminal.Outcome)
                .SetProperty(r => r.OutputsJson, terminal.OutputsJson)
                .SetProperty(r => r.CompletionParkedAt, (DateTimeOffset?)null)
                .SetProperty(r => r.CompletedAt, now), cancellationToken).ConfigureAwait(false);

        return updated == 1;
    }

    private async Task<RunCompletion> CompleteRunAsync(WorkflowRun run, TerminalCompletionRequest request, CancellationToken cancellationToken)
    {
        var (status, error, outputsJson) = (request.Status, request.Error, request.OutputsJson);
        // The run's declared outputs are part of the terminal row, so they arrive WITH it — ONE value feeding
        // every writer below, and the tracked copy the post-terminal readers (the sub-workflow parent resume) see.
        // Assigned by the caller instead, they persisted on the tracked-save branches only: the arbitrated stamp
        // is an ExecuteUpdate (no tracked flush) and the detach after it dropped the pending modification.
        run.OutputsJson = outputsJson;

        // P2b-1 (Lock Clause 1): the terminal SUCCESS claim has ONE production owner — the completion authority.
        // Legacy/Shadow runs (and every non-Success claim) pass through verbatim; an Enforced run's Success is
        // arbitrated against its own contract ledger, and a non-clean decision parks or honestly fails it here.
        var arbitration = await _terminalAuthority.ArbitrateAsync(run.Id, run.TeamId, run.CompletionEnforcementMode, status, cancellationToken).ConfigureAwait(false);

        // P2b-4 (Lock Clause 2): before the terminal write, re-verify the ledgers still match the watermarks the
        // arbitration's assessment read. A moved ledger (a late receipt, a fresh manifest) forces ONE recompose on
        // the current facts; still moving ⇒ park — a terminal is never stamped on a stale claim, and an unstable
        // ledger is a human's to look at, not a race to win.
        if (arbitration.Watermarks is { } captured && !await _terminalAuthority.VerifyWatermarksAsync(run.Id, run.TeamId, captured, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogWarning("Terminal ledgers moved after arbitration for run {RunId}; recomposing once", run.Id);
            arbitration = await _terminalAuthority.ArbitrateAsync(run.Id, run.TeamId, run.CompletionEnforcementMode, status, cancellationToken).ConfigureAwait(false);

            if (arbitration.Watermarks is { } recaptured && !await _terminalAuthority.VerifyWatermarksAsync(run.Id, run.TeamId, recaptured, cancellationToken).ConfigureAwait(false))
                arbitration = new Completion.TerminalArbitration(WorkflowRunStatus.Suspended, "completion-authority: ledgers moved during terminalization — parked for review", arbitration.Decision, arbitration.Watermarks);
        }

        if (arbitration.Status != status)
            _logger.LogWarning("Terminal authority arbitrated run {RunId}: engine {EngineStatus} -> {Status} ({Reason})", run.Id, status, arbitration.Status, arbitration.Reason);

        if (arbitration.Status == WorkflowRunStatus.Suspended)
        {
            // Parked, not completed: no CompletedAt, no completion ceremonies, no parent resume. The stamp makes
            // the park DURABLE (P4): the stranded-run reconciler skips stamped rows, so the one way back is the
            // operator's Continue — fix the contract world, continue, and the replayed walk re-arbitrates against
            // the then-current facts.
            run.Status = WorkflowRunStatus.Suspended;
            run.Error = arbitration.Reason;
            run.CompletionParkedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new RunCompletion(WorkflowRunStatus.Suspended, arbitration.Reason);
        }

        (status, error) = (arbitration.Status, arbitration.Reason ?? error);

        var outcome = await HonestOutcomeAsync(run, request.Outcome, cancellationToken).ConfigureAwait(false);

        // P2 (v4.3, terminal CAS): an ARBITRATED terminal (watermarks present ⇔ the Enforced authority composed
        // over the ledger at version R) is stamped through ONE conditional UPDATE — status still Running AND the
        // ledger head still at R, compared inside the statement that writes (the P0-C1 fence discipline). The
        // app-level verify above narrows the race; this closes it: a fact landing between the verify and the
        // stamp now fails the stamp instead of terminalizing a stale claim. Zero rows ⇒ park for a human.
        // Legacy/Shadow terminals (no watermarks) keep the tracked save byte-identically.
        if (arbitration.Watermarks is { } watermarks)
        {
            var terminal = new ArbitratedTerminal { Status = status, Error = error, Outcome = outcome, OutputsJson = outputsJson };

            if (!await TryStampArbitratedTerminalAsync(run.Id, terminal, watermarks.LedgerVersion, cancellationToken).ConfigureAwait(false))
            {
                // Refused because a Continue revived the run past this walk, not because the ledger moved: stand down
                // rather than park a run that is no longer this walk's to end.
                await ThrowIfSupersededAsync(run.Id, cancellationToken).ConfigureAwait(false);

                _logger.LogWarning("Terminal CAS refused for run {RunId} — the ledger moved at the stamp itself; parking", run.Id);

                run.Status = WorkflowRunStatus.Suspended;
                run.Error = "completion-authority: the ledger moved at the terminal stamp itself — parked for review";
                run.CompletionParkedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return new RunCompletion(WorkflowRunStatus.Suspended, run.Error);
            }

            // The row is terminal in the DATABASE; sync the tracked instance for the readers below, then detach it —
            // a later SaveChanges in this scope re-writing these same properties would trip the row's xmin token
            // (our own ExecuteUpdate advanced it).
            run.Status = status;
            run.Error = error;
            run.Outcome = outcome;
            run.CompletionParkedAt = null;
            run.CompletedAt = DateTimeOffset.UtcNow;
            _db.Entry(run).State = Microsoft.EntityFrameworkCore.EntityState.Detached;
        }
        else
        {
            run.Status = status;
            run.Error = error;
            run.Outcome = outcome;
            run.CompletionParkedAt = null;
            run.CompletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return new RunCompletion(status, error);
    }

    private async Task RunCompletionCeremoniesAsync(WorkflowRun run, RunCompletion completion, CancellationToken cancellationToken)
    {
        if (completion.Status is not (WorkflowRunStatus.Success or WorkflowRunStatus.Failure or WorkflowRunStatus.Cancelled)) return;

        // All ceremonies are recoverable by reconcilers and intentionally occur only after row+ledger commit.
        if (completion.Status is WorkflowRunStatus.Failure or WorkflowRunStatus.Cancelled)
            await CancelPendingWaitsAndChildrenAsync(run, cancellationToken).ConfigureAwait(false);
        if (run.SourceType == WorkflowRunSourceTypes.Rerun)
            await ReleaseRerunLeasesAsync(run.Id, cancellationToken).ConfigureAwait(false);
        await _subworkflowService.ResumeParentIfChildTerminalAsync(run, completion.Status, completion.Error, cancellationToken).ConfigureAwait(false);
    }

    private sealed record RunCompletion(WorkflowRunStatus Status, string? Error);
    private sealed record WorkflowWalkResult(IReadOnlyDictionary<string, JsonElement> Outputs, IReadOnlyList<MapCompletionFacts> CompletedMaps);
    private sealed record TerminalCompletionRequest(WorkflowRunStatus Status, string? Error, string OutputsJson, TimeSpan Duration, bool OutputsPresent)
    {
        public string? Outcome { get; init; }
    }

    /// <summary>Best-effort: free the active-rerun leases this fork holds (status-guarded CAS by fork id). NEVER
    /// throws out of completion — the reconciler's terminal-join sweep re-releases anything this misses.</summary>
    private async Task ReleaseRerunLeasesAsync(Guid forkRunId, CancellationToken cancellationToken)
    {
        try
        {
            await _db.WorkflowRerunLease
                .Where(l => l.ForkRunId == forkRunId && l.Status == RerunLeaseStatuses.InProgress)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(l => l.Status, RerunLeaseStatuses.Released)
                    .SetProperty(l => l.ReleasedAt, DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Best-effort rerun-lease release failed for fork {ForkRunId}; the reconciler will free it", forkRunId);
        }
    }

    /// <summary>
    /// Best-effort source-side orphan cleanup when a run lands Failure/Cancelled: close its still-Pending
    /// waits as <c>Discarded</c> (so none dangle, and none is later replayed as an answer — its payload still holds the
    /// node's request) and mark the staged children they parked on Cancelled — Queued <c>AgentRun</c>
    /// children via the agent service's Queued-guarded CAS (a worker that already claimed one loses, untouched),
    /// and non-terminal <c>Subworkflow</c> children via a direct status-guarded CAS. NEVER throws out of
    /// completion (a cleanup failure must not turn a clean terminal into a stuck run); the reconciler's
    /// parent-run-terminal guard re-cleans anything missed.
    /// </summary>
    private async Task CancelPendingWaitsAndChildrenAsync(WorkflowRun run, CancellationToken cancellationToken)
    {
        try
        {
            var pending = await _db.WorkflowRunWait.AsNoTracking()
                .Where(w => w.RunId == run.Id && w.Status == WorkflowWaitStatuses.Pending)
                .Select(w => new { w.WaitKind, w.Token })
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            if (pending.Count == 0) return;

            foreach (var wait in pending)
                await CancelStagedChildAsync(wait.WaitKind, wait.Token, "Parent workflow run reached a terminal state before this branch launched.", cancellationToken).ConfigureAwait(false);

            await _db.WorkflowRunWait
                .Where(w => w.RunId == run.Id && w.Status == WorkflowWaitStatuses.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(w => w.Status, WorkflowWaitStatuses.Discarded)
                    .SetProperty(w => w.ResolvedAt, (DateTimeOffset?)DateTimeOffset.UtcNow), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run {RunId} reached a terminal state but cleaning up its staged children failed; the reconciler will catch any orphan", run.Id);
        }
    }

    /// <summary>Cancel the staged child a pending wait parked on: a Queued AgentRun (its Token is the agent-run id) or a non-terminal Subworkflow child run (its Token is the child run id). Other wait kinds (timer / approval / callback / action / supervisor-decision) have no staged child to cancel — a SupervisorDecision wait's self-advance is gated on the wait still being Pending, so the caller's resolve of the wait (in <see cref="CancelPendingWaitsAndChildrenAsync"/>) already neutralises any in-flight or reconciler-re-fired advance once the run is terminal.</summary>
    private async Task CancelStagedChildAsync(string waitKind, string token, string agentReason, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(token, out var childId)) return;

        if (waitKind == WorkflowWaitKinds.AgentRun)
            await _agentRunService.CancelQueuedAsync(childId, agentReason, cancellationToken).ConfigureAwait(false);
        else if (waitKind == WorkflowWaitKinds.Subworkflow)
            await _db.WorkflowRun
                .Where(r => r.Id == childId && (r.Status == WorkflowRunStatus.Pending || r.Status == WorkflowRunStatus.Enqueued))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, WorkflowRunStatus.Cancelled)
                    .SetProperty(r => r.CompletedAt, (DateTimeOffset?)DateTimeOffset.UtcNow), cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Dispatch the not-yet-dispatched sub-workflow child a just-suspended run staged. Looks up the
    /// run's pending <c>Subworkflow</c> wait (its Token is the child run id) and dispatches it. No-op
    /// for non-subworkflow suspends (timer / approval / callback) — those have no Subworkflow wait.
    /// </summary>
    private async Task DispatchPendingSubworkflowChildAsync(Guid parentRunId, CancellationToken cancellationToken)
    {
        // Dispatch EVERY child this suspend cycle staged — a parallel fan-out of sub-workflow nodes parks on
        // K Subworkflow waits, each with its own child run id; a single FirstOrDefault left K-1 children
        // never dispatched (stranded until the reconciler). Each child run is independent.
        var tokens = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => w.RunId == parentRunId && w.WaitKind == WorkflowWaitKinds.Subworkflow && w.Status == WorkflowWaitStatuses.Pending)
            .Select(w => w.Token)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var token in tokens)
            if (Guid.TryParse(token, out var childRunId))
                await _subworkflowService.DispatchChildRunAsync(childRunId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Dispatch the agent run a just-suspended <c>agent.run</c> node staged. Looks up the run's pending
    /// <c>AgentRun</c> wait (its Token is the agent-run id) and enqueues the executor on the background
    /// queue — so the harness streams in its sandbox out-of-band while this run stays Suspended. No-op
    /// for non-agent suspends. Enqueued (not awaited): a worker crash mid-run is re-claimed by the
    /// reconciler, and the executor's claim guard makes a double-dispatch a no-op (no wasted tokens).
    /// </summary>
    private async Task DispatchPendingAgentRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        // Enqueue EVERY agent run this suspend cycle staged — a parallel wave parks K agent.run nodes on K
        // AgentRun waits, and each needs its executor launched now. A single FirstOrDefault left K-1 stranded
        // until the reconciler's stale-window re-dispatch. The executor's claim CAS makes a re-dispatch a no-op.
        var tokens = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => w.RunId == runId && w.WaitKind == WorkflowWaitKinds.AgentRun && w.Status == WorkflowWaitStatuses.Pending)
            .Select(w => w.Token)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var ids = new List<Guid>(tokens.Count);
        foreach (var token in tokens)
            if (Guid.TryParse(token, out var id)) ids.Add(id);

        if (ids.Count == 0) return;

        var builtInIds = await _db.AgentRun.AsNoTracking()
            .Where(run => ids.Contains(run.Id) && run.AgentHostType == AgentHostTypes.BuiltIn)
            .Select(run => run.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var agentRunId in builtInIds)
            _backgroundJobClient.Enqueue<IAgentRunExecutor>(e => e.ExecuteAsync(agentRunId, CancellationToken.None), HangfireConstants.AgentQueue);
    }

    /// <summary>
    /// Advance the supervisor turn a just-suspended <c>agent.supervisor</c> node parked on. A
    /// <c>SupervisorDecision</c> wait has NO external work item — it is a SELF-ADVANCE: now that the run is
    /// COMMITTED Suspended, enqueue a resume of its own pending wait, which resolves the wait + flips
    /// Suspended → Pending + re-dispatches, so the supervisor node re-enters for the next turn (reading the
    /// next decision from its durable ledger, NOT from the resume payload — a bare marker suffices). Reuses
    /// the SAME post-commit <c>Enqueue&lt;IWorkflowResumeService&gt;.ResumeWaitAsync</c> machinery the timer
    /// wait self-wakes through — no parallel scheduler. Deferring to AFTER the Suspended commit (like the
    /// agent-run dispatch) means the resume can't run before the wait it resolves is visible. The resume's
    /// own wait-status CAS makes a double-enqueue (a Hangfire retry, the reconciler re-fire) idempotent.
    /// Enqueues EVERY pending supervisor wait so a future multi-turn fan-out is covered; E2 parks one per turn.
    /// </summary>
    private async Task DispatchPendingSupervisorAdvanceAsync(Guid runId, CancellationToken cancellationToken)
    {
        var waitIds = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => w.RunId == runId && w.WaitKind == WorkflowWaitKinds.SupervisorDecision && w.Status == WorkflowWaitStatuses.Pending)
            .Select(w => w.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var waitId in waitIds)
            _backgroundJobClient.Enqueue<IWorkflowResumeService>(s => s.ResumeWaitAsync(runId, waitId, null, CancellationToken.None));
    }

    // The sub-workflow child → parent resume moved to ISubworkflowService.ResumeParentIfChildTerminalAsync — the ONE
    // path shared by this engine's on-completion call (above) and the reconciler's stranded-parent backstop.

    // Returns the workflow's outputs (filled by the last successful Terminal). Empty when
    // no Terminal ran or the Terminal had no Inputs declared.
    private async Task<WorkflowWalkResult> WalkGraphAsync(WorkflowRun run, WorkflowDefinition definition, NodeRunScope scope, CancellationToken cancellationToken)
    {
        // The top-level walk sees only top-level nodes (ParentId == null); a flow.loop's body
        // (ParentId == loopId) is owned by its container and walked per-iteration inside
        // ExecuteLoopAsync, never by this frontier. The FULL definition is still threaded to the
        // loop dispatcher so it can carve out its body subgraph.
        var topLevel = SubgraphView(definition, n => n.ParentId == null);
        var state = new WalkerState(topLevel);

        // Durable re-entry (Engine v2 Phase 0): rebuild walker state from the persisted ledger
        // so a run resumed after a crash / re-dispatch continues from where it stopped instead
        // of re-running completed nodes. For a fresh run (no node records yet) this is a no-op
        // and the ready frontier collapses to the graph roots — behaviour-identical to the
        // original single-pass walk.
        await RehydrateFromLedgerAsync(run, topLevel, scope, state, cancellationToken).ConfigureAwait(false);

        EnqueueReadyFrontier(state, topLevel);

        // Walk by WAVES: drain the whole ready frontier, then execute it. The frontier invariant
        // guarantees the drained nodes are mutually independent (a node enters Ready only once ALL its
        // incoming edges' sources have settled, so an edge A→B can't put A and B in Ready together),
        // so they're safe to run concurrently. Each wave: settle skips (cheap), run the regular nodes
        // as a bounded parallel batch (each in its own DI scope), then run loop containers sequentially
        // (engine-driven). Effects merge single-threaded in drain order — deterministic regardless of
        // task completion order. Re-draining picks up the downstream nodes this wave just enqueued.
        while (state.Ready.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ThrowIfRunCancelledAsync(run.Id, cancellationToken).ConfigureAwait(false);

            var wave = DrainReadyWave(state);

            var regular = new List<NodeDefinition>(wave.Count);
            var containers = new List<NodeDefinition>();
            foreach (var node in wave)
            {
                if (ShouldSkip(node, state))
                {
                    await MarkSkippedAsync(run, node, state, cancellationToken).ConfigureAwait(false);
                    EnqueueDownstreamWhenReady(node, state);
                }
                else if (IsContainerNode(node)) containers.Add(node);
                else regular.Add(node);
            }

            // Regular nodes run concurrently and RETURN their effects; merge + advance in drain order
            // (single-threaded), so a failure / suspend still aborts the walk deterministically.
            var outcomes = await RunReadyNodesAsync(run, regular, scope, state, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < regular.Count; i++)
            {
                MergeNodeOutcome(regular[i], outcomes[i], scope, state);
                AdvanceAfterNodeSettled(regular[i], outcomes[i].Status, state);
            }

            // An engine-driven container (loop / try) is dispatched on Kind (like Trigger/Terminal): it
            // runs its body sub-walk + writes its own scope/state sequentially, so it stays off the
            // parallel batch.
            foreach (var container in containers)
            {
                var status = await ExecuteContainerAsync(run, definition, container, scope, state, cancellationToken).ConfigureAwait(false);
                state.Statuses[container.Id] = status;
                AdvanceAfterNodeSettled(container, status, state);
            }

            // Reaching a Terminal doesn't short-circuit the walker — we keep draining so any remaining
            // ready/skip-pending nodes get persisted as Skipped (the run-detail UI needs those rows to
            // show "this branch didn't run because of routing"). The outer try/catch sets the run to
            // Success when the frontier empties.
        }

        return new WorkflowWalkResult(state.WorkflowOutputs, CompletedMapFacts(state, scope));
    }

    /// <summary>Reads only successfully settled map containers from the engine-owned scope. The reducer always writes both counters; missing or malformed values remain explicit so terminal classification fails closed.</summary>
    private IReadOnlyList<MapCompletionFacts> CompletedMapFacts(WalkerState state, NodeRunScope scope)
    {
        var facts = new List<MapCompletionFacts>();

        foreach (var node in state.NodeById.Values)
        {
            if (!state.Statuses.TryGetValue(node.Id, out var status) || status != NodeStatus.Success || !_nodeRegistry.Contains(node.TypeKey) || _nodeRegistry.Resolve(node.TypeKey).Manifest.Kind != NodeKind.Map) continue;

            scope.Nodes.TryGetValue(node.Id, out var outputs);
            facts.Add(new MapCompletionFacts(node.Id, ReadMapCounter(outputs, WorkflowOutputKeys.MapCount), ReadMapCounter(outputs, WorkflowOutputKeys.MapFailed)));
        }

        return facts;
    }

    private static int? ReadMapCounter(IReadOnlyDictionary<string, JsonElement>? outputs, string key) =>
        outputs is not null && outputs.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) ? count : null;

    /// <summary>Drain the entire ready frontier into one wave (mutually-independent nodes), skipping any already fired in a prior wave and de-duping within the drain.</summary>
    private static List<NodeDefinition> DrainReadyWave(WalkerState state)
    {
        var wave = new List<NodeDefinition>();
        var seen = new HashSet<string>();
        while (state.Ready.Count > 0)
        {
            var id = state.Ready.Dequeue();
            if (state.Statuses.ContainsKey(id)) continue;   // already settled in an earlier wave
            if (!seen.Add(id)) continue;                    // same node enqueued twice this drain
            wave.Add(state.NodeById[id]);
        }
        return wave;
    }

    /// <summary>An engine-driven container that owns a body subgraph (a loop, a try, or a map) — dispatched specially + run sequentially, off the parallel batch.</summary>
    private bool IsContainerNode(NodeDefinition node) => _nodeRegistry.Resolve(node.TypeKey).Manifest.Kind is NodeKind.Loop or NodeKind.Try or NodeKind.Map;

    /// <summary>Dispatch a container node on its Kind: a try runs its body once with a catch boundary; a map fans its body once per element; a loop re-runs per iteration. Each writes its own scope/state + returns the node's status.</summary>
    private Task<NodeStatus> ExecuteContainerAsync(WorkflowRun run, WorkflowDefinition definition, NodeDefinition node, NodeRunScope scope, WalkerState state, CancellationToken cancellationToken, string nodeIterationKey = NoIteration) =>
        _nodeRegistry.Resolve(node.TypeKey).Manifest.Kind switch
        {
            NodeKind.Try => ExecuteTryAsync(run, definition, node, scope, state, cancellationToken, nodeIterationKey),
            NodeKind.Map => ExecuteMapAsync(run, definition, node, scope, state, cancellationToken, nodeIterationKey),
            _ => ExecuteLoopAsync(run, definition, node, scope, state, cancellationToken, nodeIterationKey),
        };

    /// <summary>
    /// The shared post-settle tail for any node (regular or loop): a failure halts the run UNLESS the
    /// node has an <c>error</c> edge (then IsEdgeLive routes the run down the handler branch — the
    /// merged outcome already exposed the failure as the node's <c>error</c> output); a suspend aborts
    /// the walk so the run lands Suspended (the wait + node.suspended are already persisted); otherwise
    /// release the downstream nodes that are now ready.
    /// </summary>
    private void AdvanceAfterNodeSettled(NodeDefinition node, NodeStatus status, WalkerState state)
    {
        if (status == NodeStatus.Failure && !HasErrorEdge(node, state))
            throw new NodeFailureException($"Node '{node.Id}' failed.");

        if (status == NodeStatus.Suspended)
            throw new RunSuspendedException(node.Id);

        EnqueueDownstreamWhenReady(node, state);
    }

    /// <summary>
    /// The loop-body variant of <see cref="AdvanceAfterNodeSettled"/>: a suspend always parks the run,
    /// but an UNHANDLED failure honours the loop's error policy — <see cref="LoopErrorHandling.Terminate"/>
    /// throws (fails the loop), <see cref="LoopErrorHandling.Continue"/> returns <c>true</c> to tell the
    /// pass to abandon the rest of this iteration (the loop counts it as a failed pass + moves on). A
    /// node with its own <c>error</c> edge is "handled" regardless of policy. Returns <c>true</c> ONLY
    /// for the continue-abandon case; otherwise releases the ready downstream and returns <c>false</c>.
    /// </summary>
    private bool AdvanceBodyNodeOrAbandon(NodeDefinition node, NodeStatus status, WalkerState bodyState, LoopErrorHandling errorHandling, string iterationKey)
    {
        if (status == NodeStatus.Failure && !HasErrorEdge(node, bodyState))
        {
            if (errorHandling == LoopErrorHandling.Terminate)
                throw new NodeFailureException($"Node '{node.Id}' failed.", new FailedCell(node.Id, iterationKey));

            return true;   // continue: abandon the rest of this pass
        }

        if (status == NodeStatus.Suspended)
            throw new RunSuspendedException(node.Id);

        EnqueueDownstreamWhenReady(node, bodyState);
        return false;
    }

    /// <summary>
    /// Execute one wave's regular nodes, returning their effects in the SAME order (the caller merges
    /// single-threaded). A single ready node runs on THIS scope — the fast, behaviour-identical path
    /// for a linear workflow (no child scope, no semaphore). A genuine fan-out (≥2 ready nodes) runs
    /// each node in its OWN DI scope, bounded by <paramref name="maxParallelism"/> (null ⇒ the
    /// engine-wide <see cref="_maxParallelism"/>; a loop passes its own per-loop cap): the nodes only
    /// READ the shared scope/state during the wave (writes happen in the caller's single-threaded
    /// merge), so concurrent execution can't race on the shared collections, and each node's own
    /// DbContext / record logger keeps EF change-trackers thread-isolated.
    /// </summary>
    private async Task<NodeRunOutcome[]> RunReadyNodesAsync(WorkflowRun run, IReadOnlyList<NodeDefinition> nodes, NodeRunScope scope, WalkerState state, CancellationToken cancellationToken, string iterationKey = NoIteration, int? maxParallelism = null)
    {
        if (nodes.Count == 0) return [];

        if (nodes.Count == 1)
            return [await ExecuteNodeAsync(run, nodes[0], scope, state, cancellationToken, iterationKey).ConfigureAwait(false)];

        using var gate = new SemaphoreSlim(maxParallelism ?? _maxParallelism);
        var tasks = new Task<NodeRunOutcome>[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
            tasks[i] = RunNodeInChildScopeAsync(run, nodes[i], scope, state, gate, cancellationToken, iterationKey);

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Run a single node in its OWN lifetime scope (its own CodeSpaceDbContext + IRunRecordLogger +
    /// ISubworkflowService), bounded by the wave's semaphore. The fresh engine reuses the SAME node-
    /// execution path (ExecuteNodeAsync) but with scoped DB writers, so two nodes running at once never
    /// touch one EF change-tracker. It reads the shared (read-only-during-the-wave) scope/state and
    /// returns its effects for the caller to merge.
    /// </summary>
    private async Task<NodeRunOutcome> RunNodeInChildScopeAsync(WorkflowRun run, NodeDefinition node, NodeRunScope scope, WalkerState state, SemaphoreSlim gate, CancellationToken cancellationToken, string iterationKey = NoIteration)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var childScope = _lifetimeScope.BeginLifetimeScope();
            var nodeEngine = ResolveChildEngine(childScope);
            return await nodeEngine.ExecuteNodeAsync(run, node, scope, state, cancellationToken, iterationKey).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The engine a parallel node or a map branch runs on, in its own child scope — carrying this walk's claimed generation, so the checks and the park it makes compare against the walk's claim rather than a fresh engine's 0.</summary>
    private WorkflowEngine ResolveChildEngine(ILifetimeScope childScope)
    {
        var child = childScope.Resolve<WorkflowEngine>();
        child._generation = _generation;
        return child;
    }

    /// <summary>
    /// Carve a subgraph out of the definition: the nodes matching <paramref name="belongs"/> plus the
    /// edges wholly within them. Splits the graph into the top-level view (ParentId == null) and each
    /// loop's body view (ParentId == loopId). Edges never cross a container boundary (validator-
    /// enforced), so an edge belongs iff both endpoints do.
    /// </summary>
    private static WorkflowDefinition SubgraphView(WorkflowDefinition definition, Func<NodeDefinition, bool> belongs)
    {
        var nodes = definition.Nodes.Where(belongs).ToList();
        var ids = nodes.Select(n => n.Id).ToHashSet();
        var edges = definition.Edges.Where(e => ids.Contains(e.From) && ids.Contains(e.To)).ToList();
        return definition with { Nodes = nodes, Edges = edges };
    }

    /// <summary>
    /// Run a <c>flow.loop</c> container. Seeds the <c>loop.*</c> scope from its variables, then re-runs
    /// the body subgraph once per iteration until a termination condition is met OR a runaway budget
    /// (max-iterations / wall-clock / total body-node executions) is hit. Each pass persists its body
    /// nodes under iteration key <c>"&lt;loopId&gt;#&lt;i&gt;"</c>; loop variables thread across passes
    /// via their optional update ref. On exit the loop emits <c>{loop vars…, iterations,
    /// failedIterations, terminationReason}</c>. An unhandled body failure (no error edge) is governed
    /// by the config's <c>errorHandling</c>: <c>terminate</c> (default) fails the loop (whose OWN error
    /// edge can then catch it); <c>continue</c> skips just that pass and carries on. A body suspend or
    /// nested loop is refused with a clear message (follow-ups).
    /// </summary>
    private async Task<NodeStatus> ExecuteLoopAsync(WorkflowRun run, WorkflowDefinition definition, NodeDefinition loopNode, NodeRunScope scope, WalkerState state, CancellationToken cancellationToken, string nodeIterationKey = NoIteration)
    {
        var startedAt = DateTimeOffset.UtcNow;

        // Nesting guard: refuse pathologically deep loop-in-loop nesting (recursion + runaway safety),
        // mirroring the sub-workflow depth cap. Depth = the number of enclosing loop iterations.
        if (LoopNestingDepth(nodeIterationKey) >= LoopPlan.MaxNestingDepth)
            throw new NodeFailureException($"Loop '{loopNode.Id}' is nested deeper than the {LoopPlan.MaxNestingDepth}-level limit.");

        // The loop NODE's own ledger record is keyed by the context it runs in: NoIteration at top level,
        // or the enclosing loop's body-iteration key when this is a nested loop (so a loop re-run once per
        // outer iteration gets a distinct record per outer pass).
        await _recordLogger.NodeStartedAsync(run.Id, loopNode.Id, nodeIterationKey, EmptyJsonBag, EmptyJsonBag, cancellationToken).ConfigureAwait(false);

        try
        {
            var config = ParseLoopConfig(loopNode.Config);
            var plan = LoopPlan.From(config);
            var body = SubgraphView(definition, n => n.ParentId == loopNode.Id);
            var deadline = startedAt + plan.WallClock;
            // A per-loop maxParallelism throttles THIS body's wave (e.g. a rate-limited API); null inherits the engine-wide cap.
            var bodyParallelism = ResolveBodyParallelism(plan.MaxParallelism, _maxParallelism);

            // Resume-aware: a body node may have suspended on an earlier engine invocation. Rebuild how
            // far the loop got (completed iterations + threaded loop vars + failure count) from the
            // per-iteration ledger so we re-enter at the suspended pass instead of restarting at 0. A
            // fresh run finds no body rows → ResumeFrom 0 with freshly-initialised loop vars.
            var resume = await RehydrateLoopStateAsync(run, loopNode, body, config, scope, nodeIterationKey, cancellationToken).ConfigureAwait(false);
            var loopVars = resume.LoopVars;
            var nodeBudget = plan.NodeBudget;
            var iterations = resume.Iterations;
            var failures = resume.Failures;
            var reason = "maxIterations";

            for (var i = resume.ResumeFrom; i < plan.MaxIterations; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (DateTimeOffset.UtcNow > deadline)
                    throw new NodeFailureException($"Loop '{loopNode.Id}' exceeded its {plan.WallClock.TotalMinutes:0}-minute wall-clock budget after {iterations} iteration(s).");

                var iterScope = BuildLoopScope(scope, scope.Nodes, loopVars, i);
                // Body iteration key extends THIS loop's node key: "<loopId>#<i>" at top level, or
                // "<outerKey>/<loopId>#<i>" when nested — so nested iterations never collide across passes.
                var outcome = await RunLoopBodyOnceAsync(run, definition, body, iterScope, CombineIterationKey(nodeIterationKey, $"{loopNode.Id}#{i}"), plan.ErrorHandling, bodyParallelism, cancellationToken).ConfigureAwait(false);
                nodeBudget -= outcome.Executed;

                if (nodeBudget < 0)
                    throw new NodeFailureException($"Loop '{loopNode.Id}' exceeded its {plan.NodeBudget}-node execution budget.");

                iterations++;

                // continue-on-error: a failed pass is error-tainted, so we neither thread its loop-var
                // updates forward nor let it satisfy the termination condition — just count it and move on.
                // (Terminate mode never reaches here on failure: RunLoopBodyOnceAsync throws instead.)
                if (outcome.Failed)
                {
                    failures++;
                    continue;
                }

                loopVars = ApplyLoopVarUpdates(config.LoopVariables, loopVars, iterScope);

                if (IsTerminationMet(config.Termination, BuildLoopScope(scope, iterScope.Nodes, loopVars, i)))
                {
                    reason = "condition";
                    break;
                }
            }

            var outputs = BuildLoopOutputs(loopVars, iterations, failures, reason);
            scope.Nodes[loopNode.Id] = outputs;
            await CompleteNodeWithOffloadAsync(new NodeCompletionPersistence(run.Id, run.TeamId, loopNode.Id, nodeIterationKey, outputs, null, DateTimeOffset.UtcNow - startedAt, PersistenceSecretRedactor.FromScope(scope)), cancellationToken).ConfigureAwait(false);
            return NodeStatus.Success;
        }
        catch (NodeFailureException ex)
        {
            // A body failure (no error edge) or a tripped budget — expose it as the loop's `error`
            // output so the loop's own error edge can catch it, then write node.failed.
            scope.Nodes[loopNode.Id] = BuildErrorOutput(ex.Message, loopNode.Id);

            var failure = await ReadEndingCellFailureAsync(run, ex, cancellationToken).ConfigureAwait(false);

            await _recordLogger.NodeFailedAsync(run.Id, loopNode.Id, nodeIterationKey, RedactForPersistence(scope, ex.Message), DateTimeOffset.UtcNow - startedAt, failure, cancellationToken).ConfigureAwait(false);
            return NodeStatus.Failure;
        }
    }

    /// <summary>
    /// The provider failure behind a container's failure, for the container's own <c>node.failed</c> record to carry beside its sentence: what
    /// the cell whose unhandled failure ended it recorded (its own failure, else its agent run's), read as <see cref="ICellFailureReader"/>
    /// reads any cell — so the run's remedy is the one a top-level node of the same failure gets. Null when the container failed on its own
    /// (a tripped budget, a binding that is not an array) or the cell recorded no failure a person can repair. It reads only the cell that ended
    /// the container, never a failure its body handled or a sibling branch met: the run's failure is the one the node that ENDED it recorded.
    /// </summary>
    private async Task<PersistedFailure?> ReadEndingCellFailureAsync(WorkflowRun run, NodeFailureException ended, CancellationToken cancellationToken) =>
        ended.FailedCell is { } cell ? await _cellFailureReader.ReadAsync(run.Id, run.TeamId, cell.NodeId, cell.IterationKey, cancellationToken).ConfigureAwait(false) : null;

    /// <summary>
    /// Run a <c>flow.try</c> scope container: execute its body subgraph ONCE; if any body node fails
    /// unhandled, CATCH it — route the run down the container's <c>catch</c> handle (exposing the
    /// failure as the container's <c>error</c> output) instead of failing the run; otherwise route down
    /// the default success output. The container always settles Success (it handled the body failure,
    /// or there was none). A body SUSPEND propagates as <see cref="RunSuspendedException"/>, parking the
    /// run durably — resume re-enters this try and RehydrateLoopBodyAsync re-runs only the suspended
    /// body node. Reuses <see cref="RunLoopBodyOnceAsync"/> with continue-on-error semantics (an
    /// unhandled failure is REPORTED, not thrown — exactly the "caught" outcome), so durable suspend,
    /// nested loops/tries, and the parallel wave all work inside a try for free. The body runs under
    /// iteration key <c>CombineIterationKey(nodeIterationKey, tryId)</c> so its ledger rows never
    /// collide with the surrounding scope's.
    /// </summary>
    private async Task<NodeStatus> ExecuteTryAsync(WorkflowRun run, WorkflowDefinition definition, NodeDefinition tryNode, NodeRunScope scope, WalkerState state, CancellationToken cancellationToken, string nodeIterationKey = NoIteration)
    {
        var startedAt = DateTimeOffset.UtcNow;
        await _recordLogger.NodeStartedAsync(run.Id, tryNode.Id, nodeIterationKey, EmptyJsonBag, EmptyJsonBag, cancellationToken).ConfigureAwait(false);

        var body = SubgraphView(definition, n => n.ParentId == tryNode.Id);
        var bodyKey = CombineIterationKey(nodeIterationKey, tryNode.Id);

        // Run the body once with continue-on-error: an unhandled body failure is REPORTED (Failed) here
        // rather than thrown — that IS the caught outcome. A body suspend throws RunSuspendedException
        // out of here (parks the run; resume rehydrates the body + re-runs only the suspended node).
        var outcome = await RunLoopBodyOnceAsync(run, definition, body, scope, bodyKey, LoopErrorHandling.Continue, _maxParallelism, cancellationToken).ConfigureAwait(false);

        // Body OK → the default success output; body failed → the `catch` handle (failure handled).
        var hint = outcome.Failed ? WorkflowHandles.Catch : EdgeLiveness.DefaultHandle;
        state.RoutingHints[tryNode.Id] = new HashSet<string> { hint };

        var outputs = outcome.Failed
            ? BuildErrorOutput("A node in the try body failed.", tryNode.Id)
            : EmptyJsonBag;
        scope.Nodes[tryNode.Id] = outputs;

        await CompleteNodeWithOffloadAsync(new NodeCompletionPersistence(run.Id, run.TeamId, tryNode.Id, nodeIterationKey, outputs, new[] { hint }, DateTimeOffset.UtcNow - startedAt, PersistenceSecretRedactor.FromScope(scope)), cancellationToken).ConfigureAwait(false);

        // The try always succeeds (it caught the body failure, or there was none); the routing hint
        // sends the run down `catch` or the default success path.
        return NodeStatus.Success;
    }

    /// <summary>
    /// Run a <c>flow.map</c> fan-out container. Resolves the <c>items</c> input to a JSON array, then
    /// runs the body subgraph ONCE PER ELEMENT as a BOUNDED-PARALLEL batch (each branch a full body
    /// sub-walk in its own DI lifetime scope, keyed <c>"&lt;mapId&gt;#&lt;i&gt;"</c>, seeing its element as
    /// <c>{{item}}</c> / <c>{{index}}</c>). Each branch's terminal body-node output becomes that element's
    /// result; the per-element results reduce — in element order — into <c>scope.Nodes[mapId] =
    /// { &lt;resultKey&gt;: [...], count, failed }</c>. An empty array is a clean no-op (empty results,
    /// Success). A non-array <c>items</c> is a clean NodeFailure. An unhandled branch failure is governed
    /// by the config's <c>errorHandling</c>: <c>terminate</c> (default) fails the map (whose own error edge
    /// can catch it); <c>continue</c> records that element's result as a failure marker + increments
    /// <c>failed</c>, and the map proceeds.
    ///
    /// <para>PR2 durable parallel-branch resume: a body node that SUSPENDS parks the run under the branch's
    /// own iteration key <c>"&lt;mapId&gt;#&lt;i&gt;"</c> — K parking branches = K independent
    /// <c>WorkflowRunWait</c> rows. When one-or-more branches parked, the map itself SUSPENDS (it does NOT
    /// complete): the standard <see cref="RunSuspendedException"/> propagates up through the container
    /// dispatch and lands the run Suspended (exactly how a suspend inside a loop body parks the run). The
    /// run stays Suspended until EVERY branch wait resolves (the wait-for-all barrier in
    /// <see cref="WorkflowResumeService.ResumeOnWaitCompletionAsync"/>). On a re-walk this method re-enters
    /// fresh: <see cref="RehydrateMapResultsAsync"/> replays already-finished branches from the ledger
    /// (their terminal output reconstructed into <c>results[index]</c> WITHOUT re-running their side effects
    /// — the exactly-once-per-branch guarantee) and re-runs ONLY still-suspended branches from their
    /// suspended node with the resolved-wait payload. The map completes (reduce + emit) only when all
    /// branches are terminal; otherwise it re-suspends.</para>
    /// </summary>
    private async Task<NodeStatus> ExecuteMapAsync(WorkflowRun run, WorkflowDefinition definition, NodeDefinition mapNode, NodeRunScope scope, WalkerState state, CancellationToken cancellationToken, string nodeIterationKey = NoIteration)
    {
        var startedAt = DateTimeOffset.UtcNow;

        // Nesting guard: refuse pathologically deep map-in-map (recursion + runaway safety), reusing the
        // loop nesting cap. Depth = the number of enclosing container iterations on the key.
        if (LoopNestingDepth(nodeIterationKey) >= MapPlan.MaxNestingDepth)
            throw new NodeFailureException($"Map '{mapNode.Id}' is nested deeper than the {MapPlan.MaxNestingDepth}-level limit.");

        await _recordLogger.NodeStartedAsync(run.Id, mapNode.Id, nodeIterationKey, EmptyJsonBag, EmptyJsonBag, cancellationToken).ConfigureAwait(false);

        try
        {
            var plan = MapPlan.From(ParseMapConfig(mapNode.Config));
            var elements = await ResolveMapElementsWithSnapshotAsync(run, mapNode, scope, nodeIterationKey, cancellationToken).ConfigureAwait(false);

            if (elements.Count > MapPlan.MaxBranchesCeiling)
                throw new NodeFailureException($"Map '{mapNode.Id}' fans out over {elements.Count} elements, exceeding the {MapPlan.MaxBranchesCeiling}-branch ceiling.");

            var body = SubgraphView(definition, n => n.ParentId == mapNode.Id);
            var terminal = FindMapBodyTerminal(body, mapNode.Id);
            var branchParallelism = ResolveBodyParallelism(plan.MaxParallelism, _maxParallelism);

            // Resume-aware: read the ledger for branches that already reached a TERMINAL state on an earlier
            // engine invocation — a Success/Skipped terminal, OR (continue mode) an abandoning failure — and
            // reconstruct their results WITHOUT re-running them. A fresh run finds no branch rows → every
            // branch runs fresh.
            var replay = await RehydrateMapResultsAsync(run, mapNode, body, terminal, elements.Count, plan.ErrorHandling, nodeIterationKey, cancellationToken).ConfigureAwait(false);

            var (results, failed, suspended) = await FanOutBranchesAsync(run, definition, mapNode, body, terminal, scope, elements, plan, branchParallelism, nodeIterationKey, replay, cancellationToken).ConfigureAwait(false);

            // Any branch parked? The map itself suspends — its wait rows are persisted; the run stays
            // Suspended until every branch resolves. Propagated like a loop-body suspend (no node.completed).
            // This wins over a terminate-mode sibling failure (FanOutBranchesAsync defers it while suspended>0):
            // failing here would orphan the parked branches' durable waits + leak their dispatched work. The
            // terminate failure re-surfaces on the re-walk once no branch is parked.
            if (suspended > 0)
                throw new RunSuspendedException(mapNode.Id);

            var outputs = BuildMapOutputs(plan.ResultKey, results, failed, plan.PromptBudgetChars);
            scope.Nodes[mapNode.Id] = outputs;
            await CompleteNodeWithOffloadAsync(new NodeCompletionPersistence(run.Id, run.TeamId, mapNode.Id, nodeIterationKey, outputs, null, DateTimeOffset.UtcNow - startedAt, PersistenceSecretRedactor.FromScope(scope)), cancellationToken).ConfigureAwait(false);
            return NodeStatus.Success;
        }
        catch (NodeFailureException ex)
        {
            // A non-array binding, a tripped ceiling, or (terminate mode) a branch failure — expose it as
            // the map's `error` output so the map's own error edge can catch it, then write node.failed.
            scope.Nodes[mapNode.Id] = BuildErrorOutput(ex.Message, mapNode.Id);

            var failure = await ReadEndingCellFailureAsync(run, ex, cancellationToken).ConfigureAwait(false);

            await _recordLogger.NodeFailedAsync(run.Id, mapNode.Id, nodeIterationKey, RedactForPersistence(scope, ex.Message), DateTimeOffset.UtcNow - startedAt, failure, cancellationToken).ConfigureAwait(false);
            return NodeStatus.Failure;
        }
    }

    /// <summary>
    /// Dispatch every element-branch as a bounded-parallel batch (Task.WhenAll over a SemaphoreSlim) and
    /// collect the per-element terminal outputs into <c>results[index]</c>, IN ELEMENT ORDER (a fixed
    /// array indexed by element position, so task-completion order never reshuffles the reduce). An
    /// already-SETTLED branch (its terminal persisted on a prior engine invocation — see
    /// <paramref name="replay"/>) is NOT re-dispatched: its replayed result is slotted in directly, so a
    /// completed branch's side effect never re-fires on a sibling-triggered re-walk (the exactly-once-per-
    /// branch guarantee). A branch failure is honoured per the map's error policy: <c>terminate</c> rethrows
    /// the first branch's failure to fail the map — "first" is by ELEMENT ORDER, never by which branch finished
    /// first, and the map's sentence and the cell its <c>node.failed</c> record reads its failure from
    /// (<see cref="FailedCell"/>) are both that branch's; <c>continue</c> stores a failure marker at that index +
    /// counts it. A branch SUSPEND parks that branch's wait (PR2) and is counted in the returned suspended
    /// total — the caller suspends the whole map when it is &gt; 0. Returns the ordered results, the
    /// failed-branch count, and the suspended-branch count.
    /// </summary>
    private async Task<(IReadOnlyList<JsonElement> Results, int Failed, int Suspended)> FanOutBranchesAsync(WorkflowRun run, WorkflowDefinition definition, NodeDefinition mapNode, WorkflowDefinition body, NodeDefinition terminal, NodeRunScope scope, IReadOnlyList<JsonElement> elements, MapPlan plan, int branchParallelism, string nodeIterationKey, MapReplayState replay, CancellationToken cancellationToken)
    {
        if (elements.Count == 0) return (Array.Empty<JsonElement>(), 0, 0);

        using var gate = new SemaphoreSlim(branchParallelism);
        var tasks = new Task<MapBranchOutcome>[elements.Count];
        for (var i = 0; i < elements.Count; i++)
            tasks[i] = replay.Settled.TryGetValue(i, out var settled)
                ? Task.FromResult(settled)
                : await AdmitBranchAsync(run, mapNode, plan, elements.Count, i, nodeIterationKey, cancellationToken).ConfigureAwait(false) is { Admitted: false } refused
                    ? Task.FromResult(RefusedBranchOutcome(i, mapNode, plan, refused))
                    : RunMapBranchInChildScopeAsync(run, definition, mapNode, body, terminal, scope, elements[i], i, plan, nodeIterationKey, gate, cancellationToken);

        // BARRIER on every branch before deciding the map's fate — a terminate-mode failure is RETURNED (not
        // thrown), so awaiting the whole batch never tears down before the suspended siblings' outcomes are
        // observable. A genuine exception (cancel / secret-leak) still faults a task; WhenAllSettledAsync
        // surfaces it only after all branches finished, so it can't orphan a sibling's already-committed wait
        // either.
        var outcomes = await WhenAllBranchesSettleAsync(tasks).ConfigureAwait(false);

        var results = new JsonElement[elements.Count];
        var failed = 0;
        var suspended = 0;
        string? terminateFailure = null;
        FailedCell? terminatedAt = null;
        foreach (var outcome in outcomes)
        {
            results[outcome.Index] = outcome.Result;
            if (outcome.Failed) failed++;
            if (outcome.Suspended) suspended++;

            // The branch that fails the map is the FIRST one by element order that terminated it — never whichever finished first — so the sentence, and
            // the failure the map's record carries, always name the same branch and a re-walk answers the same.
            if (terminateFailure is null && outcome.TerminateFailure is not null) (terminateFailure, terminatedAt) = (outcome.TerminateFailure, outcome.TerminatedAt);
        }

        // A terminate-mode failure yields to a suspended sibling: re-suspend the map (its durable waits live,
        // to be resumed) rather than failing it out from under the parked branch — failing here would orphan
        // that branch's Pending wait + leak its dispatched child/agent run. The terminate failure re-surfaces
        // on a later re-walk once no branch is parked. With no suspended branch it fails the map now.
        if (suspended == 0 && terminateFailure != null)
            throw new NodeFailureException(terminateFailure, terminatedAt);

        return (results, failed, suspended);
    }

    /// <summary>
    /// Await EVERY branch task to completion — successful, faulted, or cancelled — then return the successful
    /// outcomes, rethrowing the FIRST genuine exception only after all branches settled. Unlike a bare
    /// <c>Task.WhenAll</c> (which throws on the first fault while siblings are mid-flight) this guarantees a
    /// branch that already committed a durable wait isn't abandoned by an early throw: the map can re-suspend
    /// on the observed suspended siblings instead.
    /// </summary>
    private static async Task<MapBranchOutcome[]> WhenAllBranchesSettleAsync(Task<MapBranchOutcome>[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Swallow here; the faulted task is re-observed below so the FIRST exception rethrows in order.
        }

        var faulted = tasks.FirstOrDefault(t => t.IsFaulted);
        if (faulted != null) await faulted.ConfigureAwait(false);   // rethrows that task's exception (never returns)

        return tasks.Select(t => t.Result).ToArray();
    }

    /// <summary>
    /// Run one element-branch in its OWN lifetime scope (its own DbContext + record logger), bounded by
    /// the fan-out semaphore — so two branches running at once never share an EF change-tracker (the same
    /// isolation <see cref="RunNodeInChildScopeAsync"/> gives parallel wave nodes). The branch body
    /// sub-walk happens on the child-scope engine instance. On a <c>terminate</c>-mode unhandled failure
    /// the branch throws <see cref="NodeFailureException"/>, which surfaces through Task.WhenAll to fail
    /// the whole map; <c>continue</c> mode returns the failure marker as that element's result.
    /// </summary>
    private async Task<MapBranchOutcome> RunMapBranchInChildScopeAsync(WorkflowRun run, WorkflowDefinition definition, NodeDefinition mapNode, WorkflowDefinition body, NodeDefinition terminal, NodeRunScope scope, JsonElement element, int index, MapPlan plan, string nodeIterationKey, SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var childScope = _lifetimeScope.BeginLifetimeScope();
            var branchEngine = ResolveChildEngine(childScope);
            return await branchEngine.RunMapBranchOnceAsync(run, definition, mapNode, body, terminal, scope, element, index, plan, nodeIterationKey, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The collected result of one map element-branch: its element index (for the ordered reduce), the
    /// branch terminal's output (or a failure marker), whether it failed (continue-mode marker), whether it
    /// SUSPENDED (parked its own wait under <c>"&lt;mapId&gt;#&lt;index&gt;"</c> — PR2), and — only in
    /// terminate mode — the message of an unhandled branch failure that should fail the whole map
    /// (<c>TerminateFailure</c>). A terminate failure is RETURNED rather than thrown so the fan-out can first
    /// barrier on EVERY branch: if any sibling suspended, the map re-suspends (its durable waits live, to be
    /// resumed) and the terminate failure is deferred to a later re-walk — never leaking a sibling's wait by
    /// failing the map out from under it. A suspended branch carries an empty result placeholder; the map
    /// re-suspends rather than reducing, so the placeholder is never emitted. <c>TerminatedAt</c> is the cell
    /// whose failure ended the branch (set with <c>TerminateFailure</c>): where the map reads the failure its own
    /// <c>node.failed</c> record carries.
    /// </summary>
    private readonly record struct MapBranchOutcome(int Index, JsonElement Result, bool Failed, bool Suspended = false, string? TerminateFailure = null, Guid? SourceRecordId = null, Guid? SourceRunId = null, FailedCell? TerminatedAt = null);

    /// <summary>
    /// Run a map body subgraph for ONE element as a parallel WAVE — the same model as the loop body
    /// (<see cref="RunLoopBodyOnceAsync"/>), under iteration key <c>"&lt;mapId&gt;#&lt;index&gt;"</c> and a
    /// per-element Iteration scope (<c>{{item}}</c> / <c>{{index}}</c>). Returns the branch's terminal-node
    /// output as that element's result. An unhandled body failure (a node that fails with no <c>error</c>
    /// edge of its own) is governed by the map's <paramref name="plan"/>: <c>terminate</c> throws
    /// <see cref="NodeFailureException"/> (fails the map); <c>continue</c> abandons the rest of the branch
    /// and returns a failure marker.
    ///
    /// <para>PR2: a body node that SUSPENDS parks the run durably — <see cref="SuspendNodeAsync"/> wrote
    /// this branch's <c>WorkflowRunWait</c> under <c>branchKey</c>, and <see cref="AdvanceMapBranchNodeOrAbandon"/>
    /// re-threw <see cref="RunSuspendedException"/> which we catch here, returning a Suspended outcome so the
    /// fan-out can re-suspend the whole map after EVERY branch settles. On a re-walk
    /// <see cref="RehydrateMapBranchAsync"/> settles this branch's finished body nodes + loads its resolved
    /// wait payload, so only the suspended node re-runs (with its decision) — the finished ones don't.</para>
    /// </summary>
    private async Task<MapBranchOutcome> RunMapBranchOnceAsync(WorkflowRun run, WorkflowDefinition definition, NodeDefinition mapNode, WorkflowDefinition body, NodeDefinition terminal, NodeRunScope scope, JsonElement element, int index, MapPlan plan, string nodeIterationKey, CancellationToken cancellationToken)
    {
        var branchScope = BuildMapBranchScope(scope, element, index);
        var branchKey = CombineIterationKey(nodeIterationKey, $"{mapNode.Id}#{index}");
        var branchParallelism = ResolveBodyParallelism(plan.MaxParallelism, _maxParallelism);

        var bodyState = new WalkerState(body);

        // Durable re-entry for this branch: if it already ran partway (a body node suspended on an earlier
        // engine invocation), settle the finished body nodes + inject the resolved wait payload, so the
        // suspended node re-runs with its decision and the completed ones aren't redone. A fresh branch
        // finds no rows under this key and this is a no-op.
        var stillSuspended = await RehydrateMapBranchAsync(run, body, bodyState, branchScope, branchKey, cancellationToken).ConfigureAwait(false);

        // Exactly-once on a partial re-walk: this branch still holds a Pending wait of its own (the immediate
        // single-wait resume path re-walks the map without a wait-for-all barrier, so a still-parked sibling
        // re-enters here). Re-running its suspended node would re-fire that node's side effect — re-mint an
        // approval token / re-stage an AgentRun. Short-circuit straight back to Suspended: the branch's wait
        // is intact and untouched, so it resumes correctly when ITS OWN signal arrives.
        if (stillSuspended)
            return new MapBranchOutcome(index, EmptyJsonObject(), Failed: false, Suspended: true);

        EnqueueReadyFrontier(bodyState, body);

        try
        {
            while (bodyState.Ready.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ThrowIfSupersededAsync(run.Id, cancellationToken).ConfigureAwait(false);

                var wave = DrainReadyWave(bodyState);

                var regular = new List<NodeDefinition>(wave.Count);
                var containers = new List<NodeDefinition>();
                foreach (var node in wave)
                {
                    if (ShouldSkip(node, bodyState))
                    {
                        await MarkSkippedAsync(run, node, bodyState, cancellationToken, branchKey).ConfigureAwait(false);
                        EnqueueDownstreamWhenReady(node, bodyState);
                    }
                    else if (IsContainerNode(node)) containers.Add(node);
                    else regular.Add(node);
                }

                var outcomes = await RunReadyNodesAsync(run, regular, branchScope, bodyState, cancellationToken, branchKey, branchParallelism).ConfigureAwait(false);
                for (var i = 0; i < regular.Count; i++)
                {
                    MergeNodeOutcome(regular[i], outcomes[i], branchScope, bodyState);

                    var step = AdvanceMapBranchNodeOrAbandon(mapNode, regular[i], outcomes[i].Status, bodyState, plan.ErrorHandling, out var marker);
                    if (step == MapBranchStep.Abandon) return new MapBranchOutcome(index, marker, Failed: true);
                    if (step == MapBranchStep.Terminate) return TerminateOutcome(index, mapNode, regular[i], branchKey);
                }

                // A nested container (loop / try / map) recurses under THIS branch's key; it writes its own
                // scope/state sequentially, so it stays off the parallel batch — exactly like a loop body.
                foreach (var container in containers)
                {
                    var status = await ExecuteContainerAsync(run, definition, container, branchScope, bodyState, cancellationToken, branchKey).ConfigureAwait(false);
                    bodyState.Statuses[container.Id] = status;

                    var step = AdvanceMapBranchNodeOrAbandon(mapNode, container, status, bodyState, plan.ErrorHandling, out var marker);
                    if (step == MapBranchStep.Abandon) return new MapBranchOutcome(index, marker, Failed: true);
                    if (step == MapBranchStep.Terminate) return TerminateOutcome(index, mapNode, container, branchKey);
                }
            }
        }
        catch (RunSuspendedException)
        {
            // A body node parked this branch's wait (already persisted by SuspendNodeAsync under branchKey).
            // Report Suspended so the fan-out re-suspends the whole map once all branches settle — never a
            // failure, never a completed reduce. The placeholder result is discarded on the re-suspend.
            return new MapBranchOutcome(index, EmptyJsonObject(), Failed: false, Suspended: true);
        }

        // The element's result is the terminal body node's output (validator enforces exactly one).
        var result = branchScope.Nodes.TryGetValue(terminal.Id, out var terminalOutputs)
            ? JsonSerializer.SerializeToElement(terminalOutputs)
            : EmptyJsonObject();

        return new MapBranchOutcome(index, result, Failed: false);
    }

    /// <summary>A terminate-mode unhandled branch failure, carried back as an outcome (not thrown) so the
    /// fan-out can barrier on every branch first — if any sibling SUSPENDED, the map re-suspends and this
    /// failure is deferred, never orphaning the sibling's durable wait.</summary>
    private static MapBranchOutcome TerminateOutcome(int index, NodeDefinition mapNode, NodeDefinition node, string branchKey) =>
        new(index, EmptyJsonObject(), Failed: true, TerminateFailure: $"Node '{node.Id}' in map '{mapNode.Id}' failed.", TerminatedAt: new FailedCell(node.Id, branchKey));

    /// <summary>The disposition of one map body node after it ran: keep walking the branch, ABANDON it with a
    /// continue-mode failure marker, or TERMINATE the whole map with an unhandled failure.</summary>
    private enum MapBranchStep { Continue, Abandon, Terminate }

    /// <summary>
    /// The map-branch variant of <see cref="AdvanceBodyNodeOrAbandon"/>: a SUSPEND throws
    /// <see cref="RunSuspendedException"/> (PR2 — the branch's wait is already persisted; the catch in
    /// <see cref="RunMapBranchOnceAsync"/> turns it into a Suspended outcome so the map re-suspends). An
    /// unhandled FAILURE honours the map's error policy — <see cref="MapErrorHandling.Terminate"/> returns
    /// <see cref="MapBranchStep.Terminate"/> (the caller surfaces it as a <c>TerminateFailure</c> outcome so
    /// the fan-out can barrier first — a terminate must not orphan a SUSPENDED sibling's durable wait),
    /// <see cref="MapErrorHandling.Continue"/> returns <see cref="MapBranchStep.Abandon"/> with a failure
    /// marker so the branch is abandoned + counted. A node with its own <c>error</c> edge is handled
    /// regardless. Otherwise releases the ready downstream and returns <see cref="MapBranchStep.Continue"/>
    /// (marker is unused then).
    /// </summary>
    private MapBranchStep AdvanceMapBranchNodeOrAbandon(NodeDefinition mapNode, NodeDefinition node, NodeStatus status, WalkerState bodyState, MapErrorHandling errorHandling, out JsonElement marker)
    {
        marker = default;

        if (status == NodeStatus.Suspended)
            throw new RunSuspendedException(node.Id);

        if (status == NodeStatus.Failure && !HasErrorEdge(node, bodyState))
        {
            if (errorHandling == MapErrorHandling.Terminate)
                return MapBranchStep.Terminate;

            marker = BuildMapFailureMarker($"Node '{node.Id}' failed.", node.Id);
            return MapBranchStep.Abandon;
        }

        EnqueueDownstreamWhenReady(node, bodyState);
        return MapBranchStep.Continue;
    }

    /// <summary>Resolve the map's <c>items</c> input against the outer scope to a JSON array; a non-array binding is a clean NodeFailure (the map's error edge can catch it). A missing/null binding is treated as empty (a no-op).</summary>
    private static IReadOnlyList<JsonElement> ResolveMapElements(NodeDefinition mapNode, NodeRunScope scope)
    {
        var resolved = VariableResolver.ResolveBag(mapNode.Inputs, scope);

        if (!resolved.TryGetValue("items", out var items) || items.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return Array.Empty<JsonElement>();

        if (items.ValueKind != JsonValueKind.Array)
            throw new NodeFailureException($"Map '{mapNode.Id}' input 'items' resolved to {items.ValueKind}, but a flow.map collection must be an array.");

        return items.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static class MapInputSensitivity
    {
        public const string Plain = "Plain";
        public const string SecretDerived = "SecretDerived";
    }

    /// <summary>
    /// Resolve the map's element array THROUGH the durable per-map input snapshot
    /// (<see cref="Core.Persistence.Entities.WorkflowRunMapInput"/>): on the FIRST fan-out resolve <c>items</c>
    /// live, classify sensitivity, and persist the frozen array (committed on the parent DbContext BEFORE any
    /// branch child-scope opens — record writes commit per row, so the row is durable before
    /// <see cref="FanOutBranchesAsync"/> dispatches); on every later re-entry (same-run resume) load the SNAPSHOT
    /// instead of re-resolving, so a changed upstream binding can never shift the branch space out from under the
    /// index-keyed replay + reduce. A SecretDerived collection stores no frozen array and re-resolves live,
    /// mirroring <see cref="WorkflowRunVariable"/>'s secret rule (no plaintext at rest, no resume-behaviour change).
    /// Created at first fan-out, NEVER at fork time.
    /// </summary>
    private async Task<IReadOnlyList<JsonElement>> ResolveMapElementsWithSnapshotAsync(WorkflowRun run, NodeDefinition mapNode, NodeRunScope scope, string nodeIterationKey, CancellationToken cancellationToken)
    {
        var existing = await _db.WorkflowRunMapInput.AsNoTracking()
            .SingleOrDefaultAsync(s => s.RunId == run.Id && s.MapNodeId == mapNode.Id && s.IterationKey == nodeIterationKey, cancellationToken).ConfigureAwait(false);

        if (existing != null)
            return await LoadSnapshotElementsAsync(existing, mapNode, scope, run.TeamId, cancellationToken).ConfigureAwait(false);

        var elements = ResolveMapElements(mapNode, scope);

        if (await TryInsertMapInputSnapshotAsync(run, mapNode, nodeIterationKey, elements, scope, cancellationToken).ConfigureAwait(false))
            return elements;

        // Lost the get-or-create race (a concurrent re-walk / crash-replay won the INSERT) — the winner's row is canonical.
        var winner = await _db.WorkflowRunMapInput.AsNoTracking()
            .SingleAsync(s => s.RunId == run.Id && s.MapNodeId == mapNode.Id && s.IterationKey == nodeIterationKey, cancellationToken).ConfigureAwait(false);

        return await LoadSnapshotElementsAsync(winner, mapNode, scope, run.TeamId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Read a persisted map-input snapshot back to the element array: a SecretDerived snapshot re-resolves live (no frozen array was stored); a Plain snapshot deserializes its frozen array, re-inflating any offloaded artifact ref. The frozen <c>ElementCount</c> guards the branch space on BOTH paths, while a Plain snapshot's <c>ContentHash</c> proves the logical array survived storage and re-inflation unchanged.</summary>
    private async Task<IReadOnlyList<JsonElement>> LoadSnapshotElementsAsync(Core.Persistence.Entities.WorkflowRunMapInput snapshot, NodeDefinition mapNode, NodeRunScope scope, Guid teamId, CancellationToken cancellationToken)
    {
        // SecretDerived stored no frozen array (no plaintext at rest) — re-resolve live. The frozen ElementCount still
        // guards the branch space: if the live re-resolve changed size (e.g. the secret-bound upstream vanished to null
        // on resume), fail closed rather than silently zeroing an already-fanned-out map + discarding settled branches.
        if (snapshot.Sensitivity == MapInputSensitivity.SecretDerived)
        {
            var live = ResolveMapElements(mapNode, scope);

            if (live.Count != snapshot.ElementCount)
                throw new NodeFailureException($"Map '{mapNode.Id}' secret-derived collection resolved to {live.Count} elements on re-entry but its snapshot froze {snapshot.ElementCount}; the branch space changed, so the map cannot safely resume.");

            return live;
        }

        // A Plain map always stores "[]" for an empty collection (SecretDerived returned above), so NULL is corrupt,
        // never a normal empty map. Returning [] here would erase an already-fanned-out branch space on re-entry.
        if (snapshot.ElementsJson == null)
            throw new NodeFailureException($"Map '{mapNode.Id}' plain input snapshot has no frozen element array; the map cannot safely resume.");

        JsonElement stored;
        try
        {
            using var doc = JsonDocument.Parse(snapshot.ElementsJson);
            stored = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new NodeFailureException($"Map '{mapNode.Id}' plain input snapshot is not valid JSON; the map cannot safely resume.", ex);
        }

        var resolved = await NodeOutputArtifacts.ResolveRequiredAsync(_artifactStore, teamId, new Dictionary<string, JsonElement> { ["elements"] = stored }, cancellationToken).ConfigureAwait(false);
        if (!resolved.TryGetValue("elements", out var array))
            throw new NodeFailureException($"Map '{mapNode.Id}' plain input snapshot has no element value; the map cannot safely resume.");

        return ValidatePlainMapSnapshot(mapNode.Id, snapshot.ElementCount, snapshot.ContentHash, array);
    }

    /// <summary>Validate the logical, re-inflated Plain map array before it drives any branch. Internal for hermetic invariant tests.</summary>
    internal static IReadOnlyList<JsonElement> ValidatePlainMapSnapshot(string mapNodeId, int expectedCount, string expectedContentHash, JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
            throw new NodeFailureException($"Map '{mapNodeId}' plain input snapshot resolved to {array.ValueKind}, not an array; the map cannot safely resume.");

        var elements = array.EnumerateArray().Select(element => element.Clone()).ToList();
        if (elements.Count != expectedCount)
            throw new NodeFailureException($"Map '{mapNodeId}' plain input snapshot froze {expectedCount} elements but its stored array contained {elements.Count}; the branch space changed, so the map cannot safely resume.");

        var observedHash = ComputeMapElementsHash(elements);
        if (!string.Equals(observedHash, expectedContentHash, StringComparison.Ordinal))
            throw new NodeFailureException($"Map '{mapNodeId}' plain input snapshot content hash did not match its re-inflated array; refusing to replay a changed branch space.");

        return elements;
    }

    /// <summary>Classify + persist the map's frozen input array, committed before any branch dispatches so a child scope never runs against an un-snapshotted map. Returns false (without throwing) when a concurrent writer already created the row (23505) — the caller re-reads the winner.</summary>
    private async Task<bool> TryInsertMapInputSnapshotAsync(WorkflowRun run, NodeDefinition mapNode, string nodeIterationKey, IReadOnlyList<JsonElement> elements, NodeRunScope scope, CancellationToken cancellationToken)
    {
        var sensitivity = ClassifyMapItemsSensitivity(mapNode, scope);

        string? elementsJson = null;
        if (sensitivity == MapInputSensitivity.Plain)
        {
            var array = JsonSerializer.SerializeToElement(elements);
            var offloaded = await NodeOutputArtifacts.OffloadLargeAsync(_artifactStore, run.TeamId, new Dictionary<string, JsonElement> { ["elements"] = array }, ArtifactStoreConfig.InlineThresholdBytes, cancellationToken).ConfigureAwait(false);
            elementsJson = JsonSerializer.Serialize(offloaded["elements"]);
        }

        var row = new Core.Persistence.Entities.WorkflowRunMapInput
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            MapNodeId = mapNode.Id,
            IterationKey = nodeIterationKey,
            DefinitionHash = run.ReleaseHashAtRun,
            ElementCount = elements.Count,
            ElementsJson = elementsJson,
            ContentHash = ComputeMapElementsHash(elements),
            Sensitivity = sensitivity,
            CapturedAt = DateTimeOffset.UtcNow,
        };

        _db.WorkflowRunMapInput.Add(row);
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.Entry(row).State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>A map is SecretDerived when its <c>items</c> binding references any secret path (the same path set the terminal-output leak guard intersects against); otherwise Plain. Over-classifying is safe — a SecretDerived map merely re-resolves live (never freezes a plaintext secret).</summary>
    private static string ClassifyMapItemsSensitivity(NodeDefinition mapNode, NodeRunScope scope)
    {
        if (scope.SecretPaths.Count == 0) return MapInputSensitivity.Plain;

        foreach (var path in VariableResolver.ExtractReferencedPaths(mapNode.Inputs))
            if (scope.SecretPaths.Contains(path)) return MapInputSensitivity.SecretDerived;

        return MapInputSensitivity.Plain;
    }

    /// <summary>SHA-256 over the LOGICAL (pre-offload) resolved array, so the hash is offload-invariant. Every Plain
    /// snapshot re-entry compares it against the RE-INFLATED array from <see cref="LoadSnapshotElementsAsync"/>;
    /// fork/rerun sibling reuse must preserve the same rule and never hash the raw ref envelope.</summary>
    private static string ComputeMapElementsHash(IReadOnlyList<JsonElement> elements) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(elements))));

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException { SqlState: "23505" };

    /// <summary>
    /// The single body node that is the per-element result source: the lone TERMINAL of the body subgraph
    /// (a node with no in-body outgoing edge). Save-time validation enforces exactly one, so this is a
    /// safe single-pick at run time; a defensive throw guards a body that slipped through (e.g. a hand-
    /// written definition). The <c>flow.map_start</c> marker is never the terminal (it always has an
    /// outgoing edge to the body).
    /// </summary>
    private static NodeDefinition FindMapBodyTerminal(WorkflowDefinition body, string mapId)
    {
        var withOutgoing = body.Edges.Select(e => e.From).ToHashSet();
        var terminals = body.Nodes.Where(n => !withOutgoing.Contains(n.Id)).ToList();

        if (terminals.Count != 1)
            throw new NodeFailureException($"Map '{mapId}' body must end in exactly one terminal node (the per-element result); found {terminals.Count}.");

        return terminals[0];
    }

    /// <summary>The settled-branch replay set for a resuming map: element index → the branch's already-reconstructed outcome (its terminal output, replayed from the ledger). Branches NOT in this map re-run (fresh or from their suspended node).</summary>
    private readonly record struct MapReplayState(IReadOnlyDictionary<int, MapBranchOutcome> Settled);

    /// <summary>
    /// Array-reconstructing durable re-entry for a <c>flow.map</c> on a re-walk — the map analogue of
    /// <see cref="RehydrateLoopStateAsync"/> (which threads a scalar across COMPLETED loop passes; this
    /// collects per-index branch RESULTS). Reads every branch row under this map's key prefix
    /// (<c>"&lt;mapId&gt;#"</c>, scoped to the enclosing iteration key when nested), and for each branch
    /// index that reached a TERMINAL STATE on an earlier invocation reconstructs <c>results[index]</c> from
    /// the ledger — WITHOUT re-running the branch. A branch is terminal when:
    /// <list type="bullet">
    /// <item>its terminal body node settled <b>Success</b> — replay the terminal's persisted outputs;</item>
    /// <item>its terminal body node settled <b>Skipped</b> (the body routed around it, e.g. down an error
    ///   edge) — replay an empty result, mirroring the in-walk path where the terminal isn't in scope; or</item>
    /// <item>(continue mode only) it was <b>abandoned</b> — a body node FAILED with no in-body <c>error</c>
    ///   edge, which <see cref="AdvanceMapBranchNodeOrAbandon"/> counts as a failure marker. Replay the SAME
    ///   marker as a <c>Failed</c> outcome so the failing node never re-runs (re-firing its side effect) and
    ///   the reduce / failed-count stays identical across re-walks — the exactly-once-per-branch guarantee
    ///   on the continue-mode error path.</item>
    /// </list>
    /// That is the exactly-once-per-branch guarantee: a branch that already reached terminal (e.g. an
    /// <c>agent.run</c> that consumed its AgentRun, or a node that failed before being abandoned) is NEVER
    /// re-dispatched when a SIBLING branch's wait resolves and triggers a re-walk. A branch still PARKED (a
    /// node.suspended is its latest row; no terminal, no abandon-failure) is left out of the replay set so it
    /// re-runs from its suspended node (via <see cref="RehydrateMapBranchAsync"/>). A terminate-mode failure
    /// is deliberately NOT settled — the map must fail on it, so it re-runs and re-fails on the next walk
    /// where no branch is parked. A fresh run finds no rows and replays nothing. Results are keyed by ELEMENT
    /// INDEX, never by completion / resume order, so the ordered reduce survives every re-walk.
    /// </summary>
    private async Task<MapReplayState> RehydrateMapResultsAsync(WorkflowRun run, NodeDefinition mapNode, WorkflowDefinition body, NodeDefinition terminal, int elementCount, MapErrorHandling errorHandling, string nodeIterationKey, CancellationToken cancellationToken)
    {
        if (elementCount == 0) return new MapReplayState(new Dictionary<int, MapBranchOutcome>());

        // This map's direct branches are keyed CombineIterationKey(nodeIterationKey, "<mapId>#<i>"); a
        // nested descendant extends that with "/<inner>#<j>". We attribute a row to branch index i by the
        // integer right after the prefix, up to the next '/', so a nested branch's rows count under the
        // correct OUTER branch (mirrors LoopIterationIndex).
        var branchKeyPrefix = CombineIterationKey(nodeIterationKey, $"{mapNode.Id}#");
        var rows = await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => n.RunId == run.Id && n.IterationKey.StartsWith(branchKeyPrefix))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (rows.Count == 0) return new MapReplayState(new Dictionary<int, MapBranchOutcome>());

        // Group the prefix-scoped rows by their EXACT iteration key ONCE so each branch settle is an O(1)
        // lookup of its own-key rows, not an O(rows) re-scan — the whole rehydrate is O(K), not O(K^2) for K
        // branches. GroupBy preserves source order within each group, so the per-branch row order (and thus
        // FirstOrDefault selection) is identical to the previous rows.Where(...) scan: behaviour-preserving.
        var rowsByKey = rows.GroupBy(r => r.IterationKey).ToDictionary(g => g.Key, g => (IReadOnlyList<Core.Persistence.Entities.WorkflowRunNode>)g.ToList());

        var settled = new Dictionary<int, MapBranchOutcome>();

        for (var i = 0; i < elementCount; i++)
        {
            var branchKey = CombineIterationKey(nodeIterationKey, $"{mapNode.Id}#{i}");

            if (TrySettleBranch(rowsByKey, branchKey, body, terminal, mapNode.Id, errorHandling, i, out var outcome))
                settled[i] = await ResolveBranchOutcomeAsync(outcome, run.TeamId, cancellationToken).ConfigureAwait(false);
        }

        return new MapReplayState(settled);
    }

    /// <summary>Recover a settled branch's replayed terminal outputs — its redacted originals, then its required offloaded-value refs. A missing or unreadable value must fail closed before the branch can feed the map's aggregate; a failed / non-object outcome carries nothing to resolve.</summary>
    private async Task<MapBranchOutcome> ResolveBranchOutcomeAsync(MapBranchOutcome outcome, Guid teamId, CancellationToken cancellationToken)
    {
        if (outcome.Failed || outcome.Result.ValueKind != JsonValueKind.Object) return outcome;

        IReadOnlyDictionary<string, JsonElement> persisted = ParsePayloadObject(outcome.Result.GetRawText());
        if (outcome.SourceRecordId is { } recordId && outcome.SourceRunId is { } runId)
            persisted = await RecoverPersistedOutputsAsync(new PersistedOutputRecovery(recordId, runId, teamId, $"map branch {outcome.Index}", persisted), cancellationToken).ConfigureAwait(false);

        var resolved = await NodeOutputArtifacts.ResolveRequiredAsync(_artifactStore, teamId, persisted, cancellationToken).ConfigureAwait(false);

        return outcome with { Result = JsonSerializer.SerializeToElement(resolved) };
    }

    /// <summary>
    /// Classify ONE map branch from its ledger rows: replay it (and how) if it already reached a terminal
    /// state, else leave it to re-run. Returns <c>false</c> for a branch that is still parked, partially run,
    /// not started, or failed under TERMINATE mode (which must re-fail, not settle). Reads only this branch's
    /// OWN-key rows (a nested descendant has a longer key), exactly as the live walk reduces a branch from
    /// its own-key terminal.
    /// </summary>
    private static bool TrySettleBranch(IReadOnlyDictionary<string, IReadOnlyList<Core.Persistence.Entities.WorkflowRunNode>> rowsByKey, string branchKey, WorkflowDefinition body, NodeDefinition terminal, string mapNodeId, MapErrorHandling errorHandling, int index, out MapBranchOutcome outcome)
    {
        outcome = default;

        var ownRows = rowsByKey.GetValueOrDefault(branchKey) ?? Array.Empty<Core.Persistence.Entities.WorkflowRunNode>();

        var terminalRow = ownRows.FirstOrDefault(r => r.NodeId == terminal.Id);

        // Completed normally: terminal settled Success → replay its outputs; Skipped → replay an empty
        // result (the in-walk path yields EmptyJsonObject when the terminal isn't in scope).
        if (terminalRow is { Status: NodeStatus.Success })
        {
            outcome = new MapBranchOutcome(index, JsonSerializer.SerializeToElement(ParsePayloadObject(terminalRow.OutputsJson)), Failed: false, SourceRecordId: terminalRow.RecordId, SourceRunId: terminalRow.RunId);
            return true;
        }

        if (terminalRow is { Status: NodeStatus.Skipped })
        {
            outcome = new MapBranchOutcome(index, EmptyJsonObject(), Failed: false);
            return true;
        }

        // Abandoned under continue mode: a body node FAILED with no in-body error edge (the abandon point).
        // Replay the SAME failure marker AdvanceMapBranchNodeOrAbandon produced, so the node never re-runs.
        if (errorHandling == MapErrorHandling.Continue)
        {
            var abandonRow = ownRows.FirstOrDefault(r => r.Status == NodeStatus.Failure && !HasErrorEdgeInDefinition(body, r.NodeId));
            if (abandonRow != null)
            {
                outcome = new MapBranchOutcome(index, BuildMapFailureMarker($"Node '{abandonRow.NodeId}' failed.", abandonRow.NodeId), Failed: true);
                return true;
            }
        }

        // Terminate mode: a body node FAILED with no in-body error edge IS the terminate point. Replay it as a
        // TERMINATE failure WITHOUT re-running — so a seeded failed sibling NOT chosen for rerun keeps blocking the
        // map (the operator re-runs only the chosen branches; the rest still terminate it). TerminateFailure MUST be
        // set, mirroring TerminateOutcome: FanOutBranchesAsync sources the terminate signal ONLY from
        // outcome.TerminateFailure, so a Failed-only replay would silently degrade terminate → continue.
        if (errorHandling == MapErrorHandling.Terminate)
        {
            var terminateRow = ownRows.FirstOrDefault(r => r.Status == NodeStatus.Failure && !HasErrorEdgeInDefinition(body, r.NodeId));
            if (terminateRow != null)
            {
                outcome = new MapBranchOutcome(index, EmptyJsonObject(), Failed: true, TerminateFailure: $"Node '{terminateRow.NodeId}' in map '{mapNodeId}' failed.", TerminatedAt: new FailedCell(terminateRow.NodeId, branchKey));
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Durable re-entry for ONE map element-branch — the branch analogue of <see cref="RehydrateLoopBodyAsync"/>.
    /// Settles the branch's body nodes that already finished (Success / Skipped) into the branch walker +
    /// scope, recomputes their edge-liveness, and loads the resolved wait payload for THIS branch key so the
    /// suspended body node re-runs with its decision. Scoped to the branch key so branch i's resolved wait
    /// never bleeds into branch j. No-op for a fresh branch (no rows under this key).
    ///
    /// <para>Returns <c>true</c> when this branch is STILL SUSPENDED — it has a Pending wait of its own (it
    /// parked on an earlier invocation and the wait has NOT resolved). On a sibling-triggered re-walk via the
    /// immediate single-wait path (<see cref="WorkflowResumeService.ResumeWaitAsync"/>, used by
    /// approval/action/callback/timer — no wait-for-all barrier), branch i may re-enter while its OWN wait is
    /// still Pending; re-running its suspended node then re-fires that node's side effect (mints a fresh
    /// token / re-stages a run) — an exactly-once violation. The caller short-circuits a still-suspended
    /// branch back to a Suspended outcome instead of re-walking it.</para>
    /// </summary>
    private async Task<bool> RehydrateMapBranchAsync(WorkflowRun run, WorkflowDefinition body, WalkerState bodyState, NodeRunScope branchScope, string branchKey, CancellationToken cancellationToken)
    {
        var rows = await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => n.RunId == run.Id && n.IterationKey == branchKey)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (rows.Count == 0) return false;

        foreach (var row in rows)
        {
            // Only Success / Skipped settle (and so won't re-run). The suspended node is left unsettled so
            // EnqueueReadyFrontier re-runs it — with the resolved payload loaded below.
            if (row.Status is not (NodeStatus.Success or NodeStatus.Skipped)) continue;

            bodyState.Statuses[row.NodeId] = row.Status;

            if (row.Status != NodeStatus.Success) continue;

            var outputs = await LoadNodeOutputsAsync(row, run.TeamId, cancellationToken).ConfigureAwait(false);
            if (outputs.Count > 0) branchScope.Nodes[row.NodeId] = outputs;

            var hints = ParseRoutingHints(row.RoutingHintsJson);
            if (hints != null) bodyState.RoutingHints[row.NodeId] = new HashSet<string>(hints);
        }

        foreach (var edge in body.Edges)
        {
            if (!bodyState.Statuses.TryGetValue(edge.From, out var sourceStatus)) continue;
            bodyState.EdgeLive[edge] = IsEdgeLive(edge, sourceStatus, bodyState.RoutingHints.GetValueOrDefault(edge.From));
        }

        var waits = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => w.RunId == run.Id && w.IterationKey == branchKey)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        InjectWaitAnswers(waits, bodyState.ResumePayloads);

        // This branch is still parked iff it has a Pending wait of its own. The single-wait immediate-resume
        // path re-walks the map with no wait-for-all barrier, so a still-pending sibling re-enters here.
        return waits.Any(w => w.Status == WorkflowWaitStatuses.Pending);
    }

    /// <summary>
    /// Build a per-element branch scope: the outer read-side buckets (incl. Projects + SecretPaths) plus
    /// the Iteration slot set to a FRESH <c>{{item}}</c> (the element) + <c>{{index}}</c> — mirroring
    /// <c>FlowIterateNode.BuildIterationScope</c> so the body reads bare <c>{{item}}</c> / <c>{{index}}</c>.
    /// A fresh Nodes bag is seeded from the outer scope so the body can read pre-map node outputs.
    ///
    /// <para><b>Nested-map shadowing is INTENTIONAL, not a bug.</b> Unlike <see cref="BuildLoopScope"/>
    /// (which sets <c>Iteration = outer.Iteration</c> to PASS THROUGH an enclosing iterate's element),
    /// a map REPLACES the Iteration slot with its own <c>{item, index}</c> and does NOT inherit the
    /// outer's. This is deliberate: a map uses the FIXED names <c>{{item}}</c> / <c>{{index}}</c>, so an
    /// inner map that inherited the outer would COLLIDE on those exact keys — the inner element would
    /// shadow the outer one anyway, making "inheritance" a no-op at best and a confusing partial overlay
    /// at worst. So the contract is: an inner map branch sees ITS OWN element as <c>{{item}}</c> /
    /// <c>{{index}}</c>; the OUTER element is not in scope by default. (A node that needs the outer
    /// element passes it down explicitly — e.g. by binding it into the inner map's <c>items</c> shape, or
    /// reading a pre-map node output via <c>{{nodes.&lt;id&gt;.outputs.X}}</c>, which the seeded Nodes bag
    /// preserves.) This contrasts with the loop's NAMED <c>{{loop.&lt;var&gt;}}</c> scope, which lives in a
    /// separate slot and so can coexist with an enclosing iterate's <c>{{item}}</c> without collision —
    /// which is exactly why the loop inherits and the map shadows. Mirrored in the <c>FlowMapNode</c> doc.</para>
    /// <para>internal (not private) so the shadowing contract is unit-pinned directly via InternalsVisibleTo —
    /// see <c>MapBranchScopeTests</c> — alongside <see cref="BuildLoopScope"/>'s inheriting contract.</para>
    /// </summary>
    internal static NodeRunScope BuildMapBranchScope(NodeRunScope outer, JsonElement element, int index)
    {
        var iteration = new Dictionary<string, JsonElement>
        {
            ["item"] = element.Clone(),
            ["index"] = JsonSerializer.SerializeToElement(index),
        };

        var scope = new NodeRunScope
        {
            Trigger = outer.Trigger, Team = outer.Team, Wf = outer.Wf, Input = outer.Input,
            Sys = outer.Sys, Projects = outer.Projects, SecretPaths = outer.SecretPaths, InheritedSecretValues = outer.InheritedSecretValues,
            Iteration = iteration,
        };

        foreach (var (k, v) in outer.Nodes) scope.Nodes[k] = v;
        return scope;
    }

    /// <summary>
    /// The reduced map output: the ordered per-element results under the configured key, the element count, and the
    /// failed-branch count (always 0 under terminate, since a failure throws instead). internal (not private) so the
    /// reserved-set drift pin (<c>ReducerEmittedKeysPinTests</c>) asserts over the keys this actually emits, catching
    /// a new key the author forgets to add to <c>WorkflowOutputKeys.Map</c>.
    ///
    /// <para>A map that declares a <paramref name="promptBudgetChars"/> ALSO gets TWO keys from
    /// <see cref="MapResultsPrompt"/>: <c>WorkflowOutputKeys.MapResultsPrompt</c>, the same results rendered as a
    /// string that fits the budget, which a downstream reduce prompt binds instead of the raw array so it cannot
    /// outgrow the model's context window — and <c>WorkflowOutputKeys.MapResultsCoverage</c>, how much of the
    /// results that string carries. The coverage is written HERE, by the reducer that did the bounding, so
    /// partiality is a persisted fact rather than only a sentence addressed to the model inside the prompt: a run
    /// whose reduce saw 3 of 20 branches is distinguishable from one that saw 20 of 20 by reading the map's own
    /// output bag. Null (every map that declares no budget) emits the same three-key bag as before, byte-for-byte.</para>
    /// </summary>
    internal static IReadOnlyDictionary<string, JsonElement> BuildMapOutputs(string resultKey, IReadOnlyList<JsonElement> results, int failed, int? promptBudgetChars = null)
    {
        var array = JsonSerializer.SerializeToElement(results);

        var outputs = new Dictionary<string, JsonElement>
        {
            [resultKey] = array,
            [WorkflowOutputKeys.MapCount] = JsonSerializer.SerializeToElement(results.Count),
            [WorkflowOutputKeys.MapFailed] = JsonSerializer.SerializeToElement(failed),
        };

        if (promptBudgetChars is { } budget)
        {
            var projection = MapResultsPrompt.Project(array, budget);

            outputs[WorkflowOutputKeys.MapResultsPrompt] = JsonSerializer.SerializeToElement(projection.Text);
            outputs[WorkflowOutputKeys.MapResultsCoverage] = JsonSerializer.SerializeToElement(projection.Coverage);
        }

        return outputs;
    }

    /// <summary>A continue-on-error element's placeholder result — <c>{ "error": { "message": ..., "node": ... } }</c> — mirroring the node error-output shape so a synthesizer can spot a failed element in <c>results[i].error</c>.</summary>
    /// <summary>
    /// Admit one branch against the run's shared budget ledger, or null when this map declares no ceiling (every
    /// map before <see cref="MapConfig.MaxCostUsd"/> existed, and every map whose route sets no cap — that path
    /// dispatches exactly as it always did, with no ledger row written).
    ///
    /// <para>The estimate mirrors the supervisor lane's own, deliberately: cap ÷ the number of units that could
    /// run. There the divisor is the spawn ceiling, here it is the branch count, and both settle to actuals
    /// afterwards. A map whose branches each estimate cap÷N therefore fits exactly when nothing else has spent —
    /// so a refusal here means real prior spend on this run (a planner call, an earlier map) has already eaten the
    /// headroom, which is precisely when an operator wants the fan-out to stop rather than to bill through.</para>
    ///
    /// <para>The ledger is resolved from the lifetime scope rather than injected: this is the one path that needs
    /// it, and an eighteenth constructor parameter would touch every engine construction site in the test suite
    /// for a dependency none of them exercise.</para>
    /// </summary>
    private async Task<BudgetAdmission?> AdmitBranchAsync(WorkflowRun run, NodeDefinition mapNode, MapPlan plan, int branchCount, int index, string nodeIterationKey, CancellationToken cancellationToken)
    {
        if (plan.MaxCostUsd is not { } capUsd) return null;

        var estimate = capUsd / Math.Max(branchCount, 1);
        // The SAME key the branch itself runs under, so a reservation is per branch per run and a resumed map
        // re-reserves idempotently on its own cell rather than double-charging a sibling's.
        var scopeKey = CombineIterationKey(nodeIterationKey, $"{mapNode.Id}#{index}");

        return await _lifetimeScope.Resolve<IBudgetLedger>()
            .ReserveAsync(run.Id, run.TeamId, MapBranchReservationKind, scopeKey, estimate, capUsd, priceVersion: "realized-v1", parentReservationId: null, expiresAt: null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// A branch the budget refused, shaped exactly like a branch that ran and failed — so <c>continue</c> records
    /// the marker and fans on, and <c>terminate</c> fails the map naming the ceiling. Nothing new is invented for
    /// this case; a refusal IS a branch failure, and the map's own error handling already knows what to do with one.
    /// </summary>
    private static MapBranchOutcome RefusedBranchOutcome(int index, NodeDefinition mapNode, MapPlan plan, BudgetAdmission refused)
    {
        var message = $"Branch {index} of map '{mapNode.Id}' was refused by the run's ${plan.MaxCostUsd:0.##} budget ({refused.Reason ?? "no headroom"}; ${refused.CommittedUsd:0.##} of ${refused.CapUsd:0.##} already committed).";

        return plan.ErrorHandling == MapErrorHandling.Terminate
            ? new MapBranchOutcome(index, EmptyJsonObject(), Failed: true, TerminateFailure: message)
            : new MapBranchOutcome(index, BuildMapFailureMarker(message, mapNode.Id), Failed: true);
    }

    /// <summary>The reservation kind for a map branch — distinct from the supervisor's <c>agent-attempt</c> so the deep lane's accounting and settlement stay byte-untouched.</summary>
    internal const string MapBranchReservationKind = "map-branch";

    private static JsonElement BuildMapFailureMarker(string message, string nodeId) =>
        JsonSerializer.SerializeToElement(BuildErrorOutput(message, nodeId));

    private static readonly JsonSerializerOptions MapConfigJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static MapConfig ParseMapConfig(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<MapConfig>(config.GetRawText(), MapConfigJsonOptions) ?? new MapConfig()
            : new MapConfig();

    /// <summary>The result of one loop-body pass: how many body nodes ran (for the node budget) and whether the pass failed under continue-on-error.</summary>
    private readonly record struct LoopBodyOutcome(int Executed, bool Failed);

    /// <summary>
    /// Run the loop body subgraph for ONE iteration as a parallel WAVE — the same model as the
    /// top-level walk, with the iteration key set so each pass lands under its own ledger rows.
    /// Independent body nodes run concurrently (each in its own DI scope); a single-node body keeps the
    /// sequential in-scope fast path. Returns the body nodes executed + whether the pass failed. An unhandled body
    /// failure (a node that fails with no <c>error</c> edge of its own) is governed by
    /// <paramref name="errorHandling"/>: <see cref="LoopErrorHandling.Terminate"/> throws (the loop
    /// fails); <see cref="LoopErrorHandling.Continue"/> abandons the rest of this pass and reports
    /// <c>Failed</c> so the loop skips to the next iteration. A body node that SUSPENDS (approval /
    /// sleep / callback / sub-workflow) parks the run durably: the pass rehydrates from the ledger on
    /// resume so the suspended node re-runs with its payload and the already-finished body nodes
    /// don't. A nested loop recurses into <see cref="ExecuteLoopAsync"/> under this pass's key.
    /// </summary>
    private async Task<LoopBodyOutcome> RunLoopBodyOnceAsync(WorkflowRun run, WorkflowDefinition definition, WorkflowDefinition body, NodeRunScope iterScope, string iterationKey, LoopErrorHandling errorHandling, int maxParallelism, CancellationToken cancellationToken)
    {
        var bodyState = new WalkerState(body);

        // Durable re-entry for this pass: if it already ran partway (a body node suspended on an earlier
        // engine invocation), settle the nodes that finished + inject the resolved wait payload, so the
        // suspended node re-runs with its decision and the completed ones aren't redone. A fresh pass
        // finds no rows under this iteration key and this is a no-op.
        await RehydrateLoopBodyAsync(run, body, bodyState, iterScope, iterationKey, cancellationToken).ConfigureAwait(false);

        EnqueueReadyFrontier(bodyState, body);
        var executed = 0;

        // Walk the body by WAVES — the same model as the top-level walk (WalkGraphAsync): drain the
        // ready frontier, settle skips, run the independent regular body nodes as a bounded parallel
        // batch (each in its own DI scope, under THIS pass's iteration key), then nested loops
        // sequentially. A single ready body node keeps the in-scope fast path, so a linear body is
        // behaviour-identical. The body's twists vs the top level: count executions for the loop's
        // node budget, and honour the loop's error policy on an unhandled failure (terminate ⇒ throw;
        // continue ⇒ abandon the rest of this pass + report Failed so the loop skips to the next pass).
        // A nested-loop / body suspend throws RunSuspendedException, parking the whole run durably; on
        // resume RehydrateLoopBodyAsync settles the finished body nodes (incl. parallel siblings) and
        // re-runs only the suspended one.
        while (bodyState.Ready.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ThrowIfSupersededAsync(run.Id, cancellationToken).ConfigureAwait(false);

            var wave = DrainReadyWave(bodyState);

            var regular = new List<NodeDefinition>(wave.Count);
            var containers = new List<NodeDefinition>();
            foreach (var node in wave)
            {
                if (ShouldSkip(node, bodyState))
                {
                    await MarkSkippedAsync(run, node, bodyState, cancellationToken, iterationKey).ConfigureAwait(false);
                    EnqueueDownstreamWhenReady(node, bodyState);
                }
                else if (IsContainerNode(node)) containers.Add(node);
                else regular.Add(node);
            }

            // Regular body nodes run concurrently under this pass's iteration key; all of them ran, so
            // they all count against the budget. Merge + advance in drain order (single-threaded).
            var outcomes = await RunReadyNodesAsync(run, regular, iterScope, bodyState, cancellationToken, iterationKey, maxParallelism).ConfigureAwait(false);
            executed += regular.Count;
            for (var i = 0; i < regular.Count; i++)
            {
                MergeNodeOutcome(regular[i], outcomes[i], iterScope, bodyState);
                if (AdvanceBodyNodeOrAbandon(regular[i], outcomes[i].Status, bodyState, errorHandling, iterationKey))
                    return new LoopBodyOutcome(executed, Failed: true);
            }

            // A nested container (loop / try) recurses under THIS pass's key (its body keys become
            // "<thisKey>/<inner>#<j>", collision-free across outer passes); it writes its own scope/state
            // sequentially, so it stays off the parallel batch — exactly like a top-level container.
            foreach (var container in containers)
            {
                executed++;
                var status = await ExecuteContainerAsync(run, definition, container, iterScope, bodyState, cancellationToken, iterationKey).ConfigureAwait(false);
                bodyState.Statuses[container.Id] = status;
                if (AdvanceBodyNodeOrAbandon(container, status, bodyState, errorHandling, iterationKey))
                    return new LoopBodyOutcome(executed, Failed: true);
            }
        }

        return new LoopBodyOutcome(executed, Failed: false);
    }

    /// <summary>Where a resuming loop picks back up: the in-progress iteration index (also the completed-pass count), the failed-pass count, and the threaded loop vars as they stood at the START of that iteration.</summary>
    private readonly record struct LoopResumeState(int ResumeFrom, int Iterations, int Failures, Dictionary<string, JsonElement> LoopVars);

    /// <summary>
    /// Rebuild a loop's progress from the per-iteration ledger so a run resumed after a body suspend
    /// re-enters at the right pass with the right state — never restarting at iteration 0. Replays the
    /// COMPLETED passes (every iteration before the highest index present) to re-thread loop variables
    /// and re-count failed passes exactly as the live loop did; the highest index is the in-progress
    /// (suspended) pass, which <see cref="RunLoopBodyOnceAsync"/> rehydrates and finishes. A fresh run
    /// (no body rows) returns ResumeFrom 0 with freshly-initialised vars — behaviour-identical to before.
    /// </summary>
    private async Task<LoopResumeState> RehydrateLoopStateAsync(WorkflowRun run, NodeDefinition loopNode, WorkflowDefinition body, LoopConfig config, NodeRunScope outerScope, string nodeIterationKey, CancellationToken cancellationToken)
    {
        var loopVars = InitLoopVars(config.LoopVariables, outerScope);

        // This loop's direct body iterations are keyed CombineIterationKey(nodeIterationKey, "<loopId>#<i>");
        // nested descendants extend that with "/<inner>#<j>". We read the index UP TO the first '/' so a
        // nested loop's rows attribute to the correct OUTER iteration, not the inner index.
        var bodyKeyPrefix = CombineIterationKey(nodeIterationKey, $"{loopNode.Id}#");
        var rows = await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => n.RunId == run.Id && n.IterationKey.StartsWith(bodyKeyPrefix))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (rows.Count == 0) return new LoopResumeState(0, 0, 0, loopVars);

        var resumeFrom = rows.Max(r => LoopIterationIndex(r.IterationKey, bodyKeyPrefix));
        var failures = 0;

        for (var j = 0; j < resumeFrom; j++)
        {
            // Only THIS loop's direct body rows of pass j (key == the pass key exactly). Nested
            // descendants have longer keys and don't carry this loop's own body-node outputs.
            var passKey = CombineIterationKey(nodeIterationKey, $"{loopNode.Id}#{j}");
            var passRows = rows.Where(r => r.IterationKey == passKey).ToList();

            // A pass "failed" iff a body node failed with no error edge of its own (continue-mode skipped
            // it). Mirror the live loop exactly: a failed pass threads NO loop-var updates forward.
            if (passRows.Any(r => r.Status == NodeStatus.Failure && !HasErrorEdgeInDefinition(body, r.NodeId)))
            {
                failures++;
                continue;
            }

            // Rebuild this pass's body scope (outer nodes + this pass's body outputs) so an update ref
            // like {{loop.acc}}:{{loop.index}} or {{nodes.<body>.outputs.*}} resolves to the same value
            // the live pass produced, then re-apply the var updates.
            var passNodes = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>();
            foreach (var (k, v) in outerScope.Nodes) passNodes[k] = v;
            foreach (var r in passRows.Where(r => r.Status == NodeStatus.Success))
                passNodes[r.NodeId] = await LoadNodeOutputsAsync(r, run.TeamId, cancellationToken).ConfigureAwait(false);

            loopVars = ApplyLoopVarUpdates(config.LoopVariables, loopVars, BuildLoopScope(outerScope, passNodes, loopVars, j));
        }

        return new LoopResumeState(resumeFrom, resumeFrom, failures, loopVars);
    }

    /// <summary>
    /// Durable re-entry for ONE loop iteration: settle the body nodes that already finished (Success /
    /// Skipped) into the pass's walker + scope, recompute their edge-liveness, and load the resolved
    /// wait payload for THIS iteration so the suspended body node re-runs with its decision. Scoped to
    /// the iteration key so iteration N's resolved wait never bleeds into iteration N+1. No-op for a
    /// fresh pass (no rows under this key).
    /// </summary>
    private async Task RehydrateLoopBodyAsync(WorkflowRun run, WorkflowDefinition body, WalkerState bodyState, NodeRunScope iterScope, string iterationKey, CancellationToken cancellationToken)
    {
        var rows = await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => n.RunId == run.Id && n.IterationKey == iterationKey)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (rows.Count == 0) return;

        foreach (var row in rows)
        {
            // Only Success / Skipped settle (and so won't re-run). The suspended node is left unsettled
            // so EnqueueReadyFrontier re-runs it — with the resolved payload loaded below.
            if (row.Status is not (NodeStatus.Success or NodeStatus.Skipped)) continue;

            bodyState.Statuses[row.NodeId] = row.Status;

            if (row.Status != NodeStatus.Success) continue;

            var outputs = await LoadNodeOutputsAsync(row, run.TeamId, cancellationToken).ConfigureAwait(false);
            if (outputs.Count > 0) iterScope.Nodes[row.NodeId] = outputs;

            var hints = ParseRoutingHints(row.RoutingHintsJson);
            if (hints != null) bodyState.RoutingHints[row.NodeId] = new HashSet<string>(hints);
        }

        foreach (var edge in body.Edges)
        {
            if (!bodyState.Statuses.TryGetValue(edge.From, out var sourceStatus)) continue;
            bodyState.EdgeLive[edge] = IsEdgeLive(edge, sourceStatus, bodyState.RoutingHints.GetValueOrDefault(edge.From));
        }

        var waits = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => w.RunId == run.Id && w.IterationKey == iterationKey)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        InjectWaitAnswers(waits, bodyState.ResumePayloads);
        RecordPendingBoardCardWaits(waits, iterationKey, bodyState.ResumePayloads, bodyState.PendingWaitIds);
    }

    // The three iteration-key helpers below are the nested-loop key backbone (durable resume parses
    // them to re-enter the right pass). internal (not private) so they're unit-pinned directly via
    // InternalsVisibleTo — see WorkflowEngineIterationKeyTests — not only through integration coverage.

    /// <summary>Append a loop-iteration segment to an iteration-key path: top level ("") → just the segment; nested → "&lt;prefix&gt;/&lt;segment&gt;", so keys never collide across the enclosing loop's passes.</summary>
    internal static string CombineIterationKey(string prefix, string segment) =>
        prefix.Length == 0 ? segment : $"{prefix}/{segment}";

    /// <summary>The iteration index a key belongs to for the loop whose body keys start with <paramref name="bodyKeyPrefix"/> — the integer right after the prefix, up to the next '/' (so a nested descendant attributes to its OUTER pass). -1 when the key isn't in this loop's subtree.</summary>
    internal static int LoopIterationIndex(string key, string bodyKeyPrefix)
    {
        if (!key.StartsWith(bodyKeyPrefix, StringComparison.Ordinal)) return -1;
        var rest = key.AsSpan(bodyKeyPrefix.Length);
        var slash = rest.IndexOf('/');
        return int.TryParse(slash >= 0 ? rest[..slash] : rest, out var i) ? i : -1;
    }

    /// <summary>How many loops enclose a node running at this iteration key (the number of "&lt;loop&gt;#&lt;i&gt;" path segments). 0 = top-level.</summary>
    internal static int LoopNestingDepth(string nodeIterationKey) =>
        nodeIterationKey.Length == 0 ? 0 : nodeIterationKey.Count(c => c == '/') + 1;

    /// <summary>True when the body definition has an outgoing <c>error</c>-handle edge from the node — i.e. its failure is handled in-body (distinct from <see cref="HasErrorEdge"/>, which reads a live WalkerState).</summary>
    private static bool HasErrorEdgeInDefinition(WorkflowDefinition body, string nodeId) =>
        body.Edges.Any(e => e.From == nodeId && e.SourceHandle == WorkflowHandles.Error);

    private static readonly IReadOnlyDictionary<string, JsonElement> EmptyJsonBag = new Dictionary<string, JsonElement>();
    private static readonly JsonSerializerOptions LoopConfigJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static LoopConfig ParseLoopConfig(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<LoopConfig>(config.GetRawText(), LoopConfigJsonOptions) ?? new LoopConfig()
            : new LoopConfig();

    /// <summary>Build a per-iteration scope: outer read-slots + <c>loop.*</c> (vars + injected <c>index</c>) + a fresh Nodes bag seeded from <paramref name="nodesSource"/> (so the body reads pre-loop outputs, and termination reads this pass's body outputs). internal (not private) so the reserved-set drift pin (<c>ReducerEmittedKeysPinTests</c>) asserts the injected <c>loop.*</c> keys (the <c>index</c>) are in <c>WorkflowOutputKeys.Loop</c>.</summary>
    internal static NodeRunScope BuildLoopScope(NodeRunScope outer, IEnumerable<KeyValuePair<string, IReadOnlyDictionary<string, JsonElement>>> nodesSource, IReadOnlyDictionary<string, JsonElement> loopVars, int index)
    {
        var loop = new Dictionary<string, JsonElement>(loopVars) { [WorkflowOutputKeys.LoopIndex] = JsonSerializer.SerializeToElement(index) };

        var scope = new NodeRunScope
        {
            Trigger = outer.Trigger, Team = outer.Team, Wf = outer.Wf, Input = outer.Input,
            Sys = outer.Sys, Projects = outer.Projects, SecretPaths = outer.SecretPaths, InheritedSecretValues = outer.InheritedSecretValues,
            Iteration = outer.Iteration, Loop = loop,
        };

        foreach (var (k, v) in nodesSource) scope.Nodes[k] = v;
        return scope;
    }

    private static Dictionary<string, JsonElement> InitLoopVars(IReadOnlyList<LoopVariable> vars, NodeRunScope outer)
    {
        var result = new Dictionary<string, JsonElement>();
        foreach (var v in vars)
            result[v.Name] = v.Ref != null ? VariableResolver.Resolve(JsonSerializer.SerializeToElement(v.Ref), outer) : v.Value ?? ToJsonNull();
        return result;
    }

    private static Dictionary<string, JsonElement> ApplyLoopVarUpdates(IReadOnlyList<LoopVariable> vars, Dictionary<string, JsonElement> current, NodeRunScope iterScope)
    {
        var result = new Dictionary<string, JsonElement>(current);
        foreach (var v in vars)
            if (v.Update != null) result[v.Name] = VariableResolver.Resolve(JsonSerializer.SerializeToElement(v.Update), iterScope);
        return result;
    }

    /// <summary>Evaluate the termination set against the loop scope; an empty/absent set never terminates (rely on the cap).</summary>
    private static bool IsTerminationMet(LoopTermination? termination, NodeRunScope scope)
    {
        if (termination == null || termination.Conditions.Count == 0) return false;

        bool Met(LoopCondition c) => ConditionEvaluator.CompareValues(c.Op, VariableResolver.Resolve(JsonSerializer.SerializeToElement(c.Ref), scope), c.Value);

        return termination.Logic.Equals("or", StringComparison.OrdinalIgnoreCase) ? termination.Conditions.Any(Met) : termination.Conditions.All(Met);
    }

    /// <summary>The reduced loop output: the threaded loop vars spread first, then iterations / failedIterations / terminationReason written after (so a same-named var is clobbered). internal (not private) so the reserved-set drift pin (<c>ReducerEmittedKeysPinTests</c>) asserts over the keys this actually emits beyond the vars, catching a new key the author forgets to add to <c>WorkflowOutputKeys.Loop</c>.</summary>
    internal static IReadOnlyDictionary<string, JsonElement> BuildLoopOutputs(Dictionary<string, JsonElement> loopVars, int iterations, int failedIterations, string reason)
    {
        var outputs = new Dictionary<string, JsonElement>(loopVars)
        {
            [WorkflowOutputKeys.LoopIterations] = JsonSerializer.SerializeToElement(iterations),
            [WorkflowOutputKeys.LoopFailedIterations] = JsonSerializer.SerializeToElement(failedIterations),
            [WorkflowOutputKeys.LoopTerminationReason] = JsonSerializer.SerializeToElement(reason),
        };
        return outputs;
    }

    /// <summary>
    /// Engine v2 Phase 0 — reconstruct the walker's settled state from the durable ledger (the
    /// <c>workflow_run_node</c> view) so a resumed run continues instead of restarting. Loads
    /// each settled node's status, its output bag (into <c>scope.Nodes</c>) and branch routing
    /// hints, then recomputes edge-liveness for every settled source. A node still mid-flight
    /// (only node.started → Running) is NOT settled and will re-run. A node that already FAILED
    /// short-circuits the run to Failure, mirroring the in-walk halt. For a fresh run (zero
    /// persisted nodes) this returns immediately and the walk proceeds exactly as before.
    /// </summary>
    private async Task RehydrateFromLedgerAsync(WorkflowRun run, WorkflowDefinition definition, NodeRunScope scope, WalkerState state, CancellationToken cancellationToken)
    {
        // Only top-level rows (iteration_key == "") rebuild the top-level walk. Loop-body rows are
        // keyed "<loopId>#<i>" and belong to a loop's internal per-iteration sub-walk, not here — a
        // loop container re-runs its whole body atomically (PR-L2b), so they never settle top-level state.
        var persisted = await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => n.RunId == run.Id && n.IterationKey == NoIteration)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (persisted.Count == 0) return;

        foreach (var node in persisted)
        {
            // A persisted failure: re-fail the run UNLESS the node has an `error` edge — then the
            // original walk handled it by routing to the error branch, so settle it as a (failed)
            // source and rebuild its `error` output for the handler. Mirrors the in-walk path so a
            // re-dispatched run continues identically instead of re-failing.
            if (node.Status == NodeStatus.Failure)
            {
                if (!definition.Edges.Any(e => e.From == node.NodeId && e.SourceHandle == WorkflowHandles.Error))
                    throw new NodeFailureException($"Node '{node.NodeId}' failed.");

                state.Statuses[node.NodeId] = NodeStatus.Failure;
                scope.Nodes[node.NodeId] = BuildErrorOutput(node.Error, node.NodeId);
                continue;
            }

            // Only Success / Skipped are "settled". Running (node.started with no terminal record)
            // re-runs — the engine crashed mid-node, so we re-execute it.
            if (node.Status is not (NodeStatus.Success or NodeStatus.Skipped)) continue;

            state.Statuses[node.NodeId] = node.Status;

            if (node.Status != NodeStatus.Success) continue;

            var outputs = await LoadNodeOutputsAsync(node, run.TeamId, cancellationToken).ConfigureAwait(false);
            if (outputs.Count > 0) scope.Nodes[node.NodeId] = outputs;

            var hints = ParseRoutingHints(node.RoutingHintsJson);
            if (hints != null) state.RoutingHints[node.NodeId] = new HashSet<string>(hints);
        }

        // Recompute edge-liveness for every edge whose source has settled, so the resumed
        // frontier + ShouldSkip see the same EdgeLive a single-pass walk would have produced.
        foreach (var edge in definition.Edges)
        {
            if (!state.Statuses.TryGetValue(edge.From, out var sourceStatus)) continue;
            state.EdgeLive[edge] = IsEdgeLive(edge, sourceStatus, state.RoutingHints.GetValueOrDefault(edge.From));
        }

        RehydrateTerminalOutputs(definition, scope, state, persisted);

        // Load any resolved waits so a resumed node sees its ResumePayload on re-run.
        await LoadResolvedWaitsAsync(run.Id, state, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Rebuild the run's declared outputs from an already-completed Terminal (the narrow crash
    /// window where the Terminal ran but the run row never flipped to Success). Re-resolves the
    /// Terminal's Inputs against the rebuilt scope — deterministic, no node re-execution. Last
    /// completed Terminal wins, matching the in-walk <see cref="CaptureTerminalOutputs"/> rule.
    /// </summary>
    private void RehydrateTerminalOutputs(WorkflowDefinition definition, NodeRunScope scope, WalkerState state, IReadOnlyList<WorkflowRunNode> persisted)
    {
        var completedAt = persisted
            .Where(n => n.Status == NodeStatus.Success)
            .ToDictionary(n => n.NodeId, n => n.CompletedAt ?? DateTimeOffset.MinValue);

        NodeDefinition? lastTerminal = null;
        var lastCompleted = DateTimeOffset.MinValue;

        foreach (var node in definition.Nodes)
        {
            if (!completedAt.TryGetValue(node.Id, out var when)) continue;
            if (!_nodeRegistry.Contains(node.TypeKey) || _nodeRegistry.Resolve(node.TypeKey).Manifest.Kind != NodeKind.Terminal) continue;

            if (lastTerminal == null || when >= lastCompleted) { lastTerminal = node; lastCompleted = when; }
        }

        if (lastTerminal != null)
        {
            var resolved = VariableResolver.ResolveBag(lastTerminal.Inputs, scope);
            EnsureNoSecretInTerminalOutputs(lastTerminal, resolved, scope);
            state.WorkflowOutputs = resolved;
        }
    }

    /// <summary>
    /// Enqueue every not-yet-settled node whose incoming edges have all settled. For a fresh run
    /// (no settled nodes) this is exactly the set of roots (nodes with no incoming edge — the
    /// Trigger), iterated in definition order, so the walk starts identically to the original
    /// EnqueueRoots. For a resumed run it is the boundary between done and not-yet-done work.
    /// </summary>
    private static void EnqueueReadyFrontier(WalkerState state, WorkflowDefinition definition)
    {
        foreach (var node in definition.Nodes)
        {
            if (state.Statuses.ContainsKey(node.Id)) continue;

            var incoming = state.IncomingByNodeId.GetValueOrDefault(node.Id, Array.Empty<EdgeDefinition>());
            if (incoming.All(e => state.Statuses.ContainsKey(e.From)) && !state.Ready.Contains(node.Id))
                state.Ready.Enqueue(node.Id);
        }
    }

    private void EnqueueDownstreamWhenReady(NodeDefinition source, WalkerState state)
    {
        var routingHints = state.RoutingHints.GetValueOrDefault(source.Id);
        var sourceStatus = state.Statuses[source.Id];

        foreach (var edge in state.OutgoingByNodeId.GetValueOrDefault(source.Id, Array.Empty<EdgeDefinition>()))
        {
            state.EdgeLive[edge] = IsEdgeLive(edge, sourceStatus, routingHints);

            // A target becomes "ready to consider" once EVERY incoming edge's source has fired
            // (succeeded, skipped, or failed). The ShouldSkip check decides whether it actually
            // executes or just gets marked Skipped.
            var allIncomingSettled = state.IncomingByNodeId.GetValueOrDefault(edge.To, Array.Empty<EdgeDefinition>())
                .All(e => state.Statuses.ContainsKey(e.From));

            if (allIncomingSettled && !state.Statuses.ContainsKey(edge.To) && !state.Ready.Contains(edge.To))
                state.Ready.Enqueue(edge.To);
        }
    }

    /// <summary>
    /// Thin wrapper over <see cref="EdgeLiveness.IsLive"/> (the exhaustively-tested rule): a
    /// successful source fires its normal/branch handles per the routing hints but NEVER the
    /// <c>error</c> handle; a failed source fires ONLY its <c>error</c> handle; a skipped source
    /// kills everything. Shared by the in-walk progression and the durable rehydrate.
    /// </summary>
    private static bool IsEdgeLive(EdgeDefinition edge, NodeStatus sourceStatus, HashSet<string>? routingHints) =>
        EdgeLiveness.IsLive(sourceStatus, edge.SourceHandle, routingHints);

    /// <summary>True when the node has at least one outgoing <c>error</c>-handle edge — i.e. its failure is handled.</summary>
    private bool HasErrorEdge(NodeDefinition node, WalkerState state) =>
        state.OutgoingByNodeId.GetValueOrDefault(node.Id, Array.Empty<EdgeDefinition>())
            .Any(e => e.SourceHandle == WorkflowHandles.Error);

    /// <summary>Parse a persisted routing-hints JSON array (e.g. <c>["true"]</c>) back to a string list; null when absent.</summary>
    private static IReadOnlyList<string>? ParseRoutingHints(string? routingHintsJson)
    {
        if (string.IsNullOrWhiteSpace(routingHintsJson)) return null;

        var root = JsonDocument.Parse(routingHintsJson).RootElement;
        if (root.ValueKind != JsonValueKind.Array) return null;

        return root.EnumerateArray()
            .Select(e => e.GetString())
            .Where(s => s != null)
            .Cast<string>()
            .ToList();
    }

    /// <summary>
    /// Persist a node's suspension: emit the immutable node.suspended record, (re)write the
    /// workflow_run_wait row, and — for a Timer wait — schedule the resume at wake_at. The walk
    /// then throws <see cref="RunSuspendedException"/> so the run lands in Suspended.
    /// </summary>
    private async Task SuspendNodeAsync(NodeExecution exec, NodeResult result, CancellationToken cancellationToken)
    {
        var (run, node, iterationKey) = (exec.Run, exec.Node, exec.IterationKey);
        var token = result.SuspendUntil
            ?? throw new NodeFailureException($"Node '{node.Id}' returned Suspended without a SuspensionToken.");

        var waitKind = ValidateWaitKind(node.Id, token.Kind);

        // A walk a Continue overtook while this step ran must not park it: the revived walk re-runs the step and parks
        // the cell itself, so staging here would put a second agent / child under the revived run. Checked before the
        // staging below, under CancellationToken.None like the staging (a cancel is honoured at the next wave boundary).
        await ThrowIfSupersededAsync(run.Id, CancellationToken.None).ConfigureAwait(false);

        // SupervisorAgentWaits is a SUSPEND MARKER, not a wait the engine stages: a spawn/retry turn's executor
        // ALREADY staged the K real AgentRun waits (keyed <nodeId>#turn{N}#{k}). We record node.suspended (the
        // run-detail surface) but stage NO extra wait + schedule NO self-advance — the agents' completion +
        // the wait-for-all barrier drive the supervisor's next turn. The K AgentRun rows are dispatched by the
        // post-Suspended-commit DispatchPendingAgentRunAsync (the SAME path agent.run uses).
        if (waitKind == WorkflowWaitKinds.SupervisorAgentWaits)
        {
            await _recordLogger.NodeSuspendedAsync(run.Id, node.Id, token.IterationKey ?? iterationKey, waitKind, wakeAt: null, cancellationToken).ConfigureAwait(false);
            return;
        }

        // A self-re-entrant node (agent.supervisor) supplies a per-suspension key (<nodeId>#turn{N}) so the
        // SAME node id parks a DISTINCT (run, node, iteration) row each turn — no unique-index collision, no
        // NodeId-keyed resume-payload clobber. Otherwise use the walk-context key (NoIteration at top level,
        // <mapId>#<i> in a map branch). The key is stamped on BOTH the wait row and the node.suspended record.
        iterationKey = string.IsNullOrEmpty(token.IterationKey) ? iterationKey : token.IterationKey;
        // A Timer wait's wake_at IS its delay; any OTHER wait may carry a DeadlineAt (a bounded wait) —
        // reuse the wake_at column so the row + run-detail surface "auto-wakes at X" uniformly.
        var wakeAt = waitKind == WorkflowWaitKinds.Timer ? ReadWakeAt(token) : token.DeadlineAt;

        // The staging chain below (stage child run → node.suspended → wait row) must be ATOMIC against an
        // operator cancel: with the P3 cooperative-cancel token now threaded through the walk, a cancel tripping
        // BETWEEN the child-run commit and the wait commit would leave a Queued child with no wait (the same
        // split the P1 reconciler sweep collects, but better never created). Run it under CancellationToken.None
        // so a cancel is honoured at the next wave boundary, never mid-suspend.
        var stagingCt = CancellationToken.None;

        // Sub-workflow: stage the child run NOW (parent_run_id = this run); its id is the wait's
        // correlation token. The child is dispatched only AFTER the parent commits Suspended (see
        // RunAfterClaimAsync) so a fast child can't finish before the parent is parked. A staging
        // failure throws SubworkflowStartException, which ExecuteNodeAsync turns into a node failure.
        var correlationToken = waitKind switch
        {
            WorkflowWaitKinds.Subworkflow => (await StageSubworkflowChildAsync(exec, token, stagingCt).ConfigureAwait(false)).ToString(),
            WorkflowWaitKinds.AgentRun => (await StageAgentRunAsync(exec, token, iterationKey, stagingCt).ConfigureAwait(false)).ToString(),
            _ => token.CorrelationToken ?? Guid.NewGuid().ToString("N"),
        };
        var bearerToken = MintBearerToken(waitKind);

        var waitId = Guid.NewGuid();
        var wait = new WorkflowRunWait
        {
            Id = waitId,
            RunId = run.Id,
            NodeId = node.Id,
            IterationKey = iterationKey,
            WaitKind = waitKind,
            Token = bearerToken?.Token ?? correlationToken,
            TokenDigest = bearerToken?.Digest,
            TokenCiphertext = bearerToken?.Ciphertext,
            WakeAt = wakeAt,
            Status = WorkflowWaitStatuses.Pending,
            // Stash the node's suspend payload (e.g. an approval prompt) so the run-detail UI can
            // render the right affordance while parked. Overwritten with the resume payload on
            // resolve — the engine only reads Resolved waits, so there's no conflict.
            PayloadJson = PersistedSuspendPayload(token, exec.Scope),
            CreatedAt = DateTimeOffset.UtcNow,
        };

        // The check above can be overtaken while the child is staged. The park itself is refused once a Continue has
        // moved the run's generation — the revived walk may already own this cell's wait — so undo the staging and
        // stand down rather than replace the revived walk's wait with this step's.
        if (!await TryParkAsync(wait, stagingCt).ConfigureAwait(false))
        {
            await CancelStagedChildAsync(waitKind, correlationToken, OvertakenParkAgentReason, CancellationToken.None).ConfigureAwait(false);
            throw new RunSupersededException(_generation);
        }

        // Timer waits self-wake: schedule the resume at wake_at. Approval / Callback waits are
        // woken by an external signal, so nothing is scheduled there. A BOUNDED wait (DeadlineAt +
        // TimeoutPayload, e.g. an approval card with a deadline) self-wakes via ResumeByDeadlineAsync,
        // which resolves ONLY this wait with the default-on-timeout payload if it's still pending —
        // idempotent against a human resolving first.
        if (waitKind == WorkflowWaitKinds.Timer && wakeAt.HasValue)
            _backgroundJobClient.Schedule<IWorkflowResumeService>(s => s.ResumeWaitAsync(run.Id, waitId, null, CancellationToken.None), wakeAt.Value);
        else if (token.DeadlineAt.HasValue && token.TimeoutPayload is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } timeoutPayload)
            _backgroundJobClient.Schedule<IWorkflowResumeService>(s => s.ResumeByDeadlineAsync(waitId, timeoutPayload.GetRawText(), CancellationToken.None), token.DeadlineAt.Value);
    }

    /// <summary>
    /// A wait whose token alone resolves it (a Callback, resumed by an anonymous POST) also keeps the token's digest, which
    /// a resume looks it up by, and its ciphertext under the environment-held key, which only the RunsControl-gated reveal
    /// opens. The token itself still goes in the token column, where a previous-version pod looks it up, until a later
    /// release blanks that column (see migration 0248). Null for every other kind, whose token is stored as minted.
    /// </summary>
    private SealedCallbackToken? MintBearerToken(string waitKind) =>
        WorkflowWaitKinds.HasBearerToken(waitKind) ? _lifetimeScope.Resolve<Callbacks.WorkflowCallbackTokenSealer>().Mint() : null;

    /// <summary>
    /// The wait row is a persistence boundary like every ledger row: a Viewer reads it back as the run's pending wait,
    /// and the payload a node suspends with is built from RESOLVED inputs and config — an agent's task, a child's
    /// inputs — so it is masked with the node scope's secrets here, whatever the wait kind. Nothing executes from the
    /// pending row: the staging above takes the in-memory token (and seals what it hands on), and a resolve overwrites
    /// the row with its answer.
    /// </summary>
    private static string? PersistedSuspendPayload(SuspensionToken token, NodeRunScope scope) =>
        token.Payload.ValueKind == JsonValueKind.Undefined ? null : PersistenceSecretRedactor.FromScope(scope).Redact(token.Payload).Value.GetRawText();

    /// <summary>The error a staged agent is cancelled with when its step's park was refused because a Continue overtook the step.</summary>
    private const string OvertakenParkAgentReason = "The workflow run was continued while this step was parking; the continued run stages its own agent.";

    /// <summary>
    /// Park a suspending step — its node.suspended record and its cell's wait row, replacing any earlier wait for the
    /// cell — in one transaction that first share-locks the run row AT the generation this walk claimed. A Continue's
    /// bump then either waits for the park to commit (and the revived walk parks the cell over it) or has already
    /// landed (the lock finds no row, nothing is written, and this returns false). Without the fence an overtaken step
    /// that parked after the revived walk replaced the revived wait with its own.
    /// </summary>
    private async Task<bool> TryParkAsync(WorkflowRunWait wait, CancellationToken cancellationToken)
    {
        // Owns its transaction deliberately (not ScopedTransaction.OwnOrJoinAsync): the share lock below is what a
        // Continue's bump waits on, so it must end at this park's own commit — joined, a Continue would wait out a
        // caller's whole unit of work. The engine walks on its own scope, so nothing is ambient here.
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        if (!await RunGenerationFence.TryLockAsync(_db, wait.RunId, _generation, cancellationToken).ConfigureAwait(false)) return false;

        await _recordLogger.NodeSuspendedAsync(wait.RunId, wait.NodeId, wait.IterationKey, wait.WaitKind, wait.WakeAt, cancellationToken).ConfigureAwait(false);
        await ReplaceCellWaitAsync(wait, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>One outstanding wait per (run, node, iteration): drop any prior (resolved) wait for the cell so a re-suspend can't trip the unique index, then add this one.</summary>
    private async Task ReplaceCellWaitAsync(WorkflowRunWait wait, CancellationToken cancellationToken)
    {
        var existing = await _db.WorkflowRunWait.Where(w => w.RunId == wait.RunId && w.NodeId == wait.NodeId && w.IterationKey == wait.IterationKey).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (existing.Count > 0) _db.WorkflowRunWait.RemoveRange(existing);

        _db.WorkflowRunWait.Add(wait);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string ValidateWaitKind(string nodeId, string kind)
    {
        if (kind is WorkflowWaitKinds.Timer or WorkflowWaitKinds.Approval or WorkflowWaitKinds.Callback or WorkflowWaitKinds.Subworkflow or WorkflowWaitKinds.Action or WorkflowWaitKinds.AgentRun or WorkflowWaitKinds.SupervisorDecision or WorkflowWaitKinds.SupervisorAgentWaits or WorkflowWaitKinds.SupervisorInfraPark or WorkflowWaitKinds.Decision or WorkflowWaitKinds.BoardCard) return kind;

        throw new NodeFailureException($"Node '{nodeId}' suspended with unknown wait kind '{kind}'. Expected Timer, Approval, Callback, Subworkflow, Action, AgentRun, SupervisorDecision, SupervisorAgentWaits, SupervisorInfraPark, Decision, or BoardCard.");
    }

    /// <summary>
    /// Stage the agent run for an <c>agent.run</c> suspension: deserialize the <see cref="AgentTask"/>
    /// from the suspend payload and create the durable run (Queued, linked to this run + node) via
    /// <see cref="IAgentRunService"/>. NOT dispatched yet — <see cref="DispatchPendingAgentRunAsync"/>
    /// enqueues the executor only after the run commits Suspended, so the work can never start before
    /// the wait it resumes through exists. Returns the agent-run id, which becomes the wait's
    /// correlation token. A malformed envelope is a clean node failure.
    /// </summary>
    private async Task<Guid> StageAgentRunAsync(NodeExecution exec, SuspensionToken token, string iterationKey, CancellationToken cancellationToken)
    {
        var (run, node) = (exec.Run, exec.Node);
        AgentTask task;

        try
        {
            task = JsonSerializer.Deserialize<AgentTask>(token.Payload.GetRawText(), AgentJson.Options)
                   ?? throw new NodeFailureException($"Node '{node.Id}' suspended with an empty agent-task envelope.");
        }
        catch (JsonException ex)
        {
            throw new NodeFailureException($"Node '{node.Id}' suspended with an invalid agent-task envelope: {ex.Message}");
        }

        // Resolve the persona (if any) into the task BEFORE persisting, so the run's TaskJson is the final
        // merged task — self-describing + deterministic on re-claim. A missing/foreign persona is a clean
        // node failure, like a bad envelope above.
        try
        {
            task = await _agentDefinitionResolver.ResolveAsync(task, run.TeamId, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentDefinitionResolutionException ex)
        {
            throw new NodeFailureException($"Node '{node.Id}': {ex.Message}");
        }

        // P3 (3.2c CONTINUE): when this run descends from a prior run that already drove this EXACT cell (a from-node
        // rerun / map-branch fork), resume that agent's conversation instead of cold-starting — stamp the resume hint
        // (session id + transcript ref) onto the task before it is persisted. A first run / no prior session ⇒ no hint,
        // byte-identical to a fresh run.
        task = await ApplyResumeHintAsync(task, run, node.Id, iterationKey, cancellationToken).ConfigureAwait(false);

        // The task was built from the node's RESOLVED config: name the scope secrets it embeds, so the store persists it
        // masked (the exact copy sealed beside it) and the executor masks them in everything the agent echoes.
        task = AgentTaskSecrets.Embed(task, PersistenceSecretRedactor.FromScope(exec.Scope));

        // iterationKey is the engine's authoritative effective cell key for this suspension (computed in
        // SuspendNodeAsync from the branch key ?? the token's own key) — identical to the value stamped on the
        // wait row + workflow_run_node cell, so the agent run joins back to its EXACT cell (D4).
        var agentRun = await _agentRunService.CreateAsync(task, run.TeamId, run.Id, node.Id, iterationKey, cancellationToken).ConfigureAwait(false);

        return agentRun.Id;
    }

    /// <summary>
    /// P3 (3.2c): stamp the CONTINUE resume hint onto <paramref name="task"/> from the lineage-prior agent run at this
    /// cell, if one exists with a resumable session. Carries the transcript as a REF (<c>RestoredTranscriptArtifactId</c>)
    /// when the prior offloaded it, or inline bytes when it was small — never inlines a large transcript into task_jsonb.
    /// Both-or-neither (the service returns null unless a transcript is present), so a resume never lands without its
    /// transcript. A no-lineage / no-prior stage returns the task unchanged (byte-identical fresh run).
    ///
    /// <para>ONE task shape declines the hint outright: a gateway-format-fault respawn
    /// (<see cref="Supervisor.AgentRetryCauses.ApplyFormatFaultMitigation"/>) has ALREADY decided this attempt starts
    /// cold, because a mangled thinking block lives in the transcript any resume re-sends. On a fork (from-node rerun /
    /// map-branch) the lineage still holds a session at this cell, so without this guard the stage would re-stamp the
    /// resume triple the respawn just nulled — restoring the poisoned conversation while the degrade still reads as
    /// spent, so the node declines to buy a second respawn too, and the fork loses the run to the very fault the
    /// repair exists for. The mitigated envelope is the decision; this lookup does not overrule it.</para>
    /// </summary>
    private async Task<AgentTask> ApplyResumeHintAsync(AgentTask task, WorkflowRun run, string nodeId, string iterationKey, CancellationToken cancellationToken)
    {
        if (Supervisor.AgentRetryCauses.IsFormatFaultMitigated(task)) return task;

        if (await _agentRunService.FindResumableSessionAsync(run.TeamId, run.ParentRunId, nodeId, iterationKey, cancellationToken).ConfigureAwait(false) is not { } prior)
            return task;

        return task with { ResumeFromSessionId = prior.SessionId, RestoredTranscript = prior.InlineTranscript, RestoredTranscriptArtifactId = prior.TranscriptArtifactId };
    }

    /// <summary>
    /// Stage the child run for a <c>flow.subworkflow</c> suspension: read the target + inputs from
    /// the suspend payload and create the child via <see cref="ISubworkflowService"/> (NOT dispatched
    /// yet). Returns the child run id, which becomes the wait's correlation token.
    /// </summary>
    private async Task<Guid> StageSubworkflowChildAsync(NodeExecution exec, SuspensionToken token, CancellationToken cancellationToken)
    {
        var payload = token.Payload;

        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("workflowId", out var widEl)
            || !Guid.TryParse(widEl.GetString(), out var childWorkflowId))
            throw new SubworkflowStartException("Sub-workflow node is missing a valid 'workflowId'.");

        int? version = payload.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.Number && vEl.TryGetInt32(out var v) ? v : null;
        var inputs = payload.TryGetProperty("inputs", out var inEl) && inEl.ValueKind == JsonValueKind.Object ? inEl : EmptyJsonObject();

        return await _subworkflowService.StageChildRunAsync(exec.Run, childWorkflowId, version, SealChildInputs(inputs, exec.Scope), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The child's inputs were resolved in THIS scope, so its request row gets them masked and the exact copy sealed
    /// together with the parent secret values they embed — the child opens that copy to build its scope and keeps
    /// those values as secrets (<see cref="NodeRunScope.InheritedSecretValues"/>), which its own variable rows could
    /// never name. Inputs embedding no secret are staged byte-identical, unsealed.
    /// </summary>
    private SealedPayload SealChildInputs(JsonElement inputs, NodeRunScope scope) =>
        _lifetimeScope.Resolve<WorkflowSensitivePayloadSealer>().Seal(inputs, PersistenceSecretRedactor.FromScope(scope));

    /// <summary>For a Timer suspension the node puts an ISO-8601 <c>wake_at</c> in the token payload.</summary>
    private static DateTimeOffset? ReadWakeAt(SuspensionToken token)
    {
        if (token.Payload.ValueKind != JsonValueKind.Object) return null;
        if (!token.Payload.TryGetProperty("wake_at", out var w) || w.ValueKind != JsonValueKind.String) return null;

        return DateTimeOffset.TryParse(w.GetString(), out var dt) ? dt : null;
    }

    private async Task LoadResolvedWaitsAsync(Guid runId, WalkerState state, CancellationToken cancellationToken)
    {
        // ORDERED so the NodeId-keyed last-write is the FRESHEST resolution, not PostgreSQL heap order — a
        // multi-park node (agent.supervisor, plan.confirm) accumulates resolved waits across its parks, and an
        // unordered scan let a STALE answer win the slot. Payload-reading multi-park nodes should still read
        // their OWN wait rows (the durable, iteration-scoped source); this makes the injected slot sane anyway.
        var waits = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => w.RunId == runId)
            .OrderBy(w => w.ResolvedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        InjectWaitAnswers(waits, state.ResumePayloads);
        RecordPendingBoardCardWaits(waits, NoIteration, state.ResumePayloads, state.PendingWaitIds);
    }

    /// <summary>
    /// Tracks top-level / loop-body <see cref="WorkflowWaitKinds.BoardCard"/> cells that STILL have a Pending wait
    /// on replay (when a parallel sibling resolved first via immediate <c>ResumeWaitAsync</c>). Mirrors
    /// <see cref="RehydrateMapBranchAsync"/>'s still-suspended check so the re-walk preserves the sibling wait's
    /// existing row, <c>WaitId</c>, and original <c>WakeAt</c> deadline instead of replacing it with a fresh timeout.
    /// </summary>
    private static void RecordPendingBoardCardWaits(
        IEnumerable<WorkflowRunWait> waits,
        string iterationKey,
        IDictionary<string, JsonElement> resumePayloads,
        IDictionary<string, Guid> pendingWaitIds)
    {
        foreach (var wait in waits.OrderBy(w => w.CreatedAt))
        {
            if (wait.IterationKey == iterationKey
                && wait.Status == WorkflowWaitStatuses.Pending
                && wait.WaitKind == WorkflowWaitKinds.BoardCard
                && !resumePayloads.ContainsKey(wait.NodeId))
            {
                pendingWaitIds[wait.NodeId] = wait.Id;
            }
        }
    }

    /// <summary>
    /// The ONE rule all three replay readers — the top-level walk, a map branch, a loop pass — apply when they turn a
    /// node's wait rows into its <c>ResumePayload</c>: only a <see cref="WorkflowWaitStatuses.Resolved"/> wait carries an
    /// ANSWER. A Pending wait has none yet, and a <see cref="WorkflowWaitStatuses.Discarded"/> one — closed by a cancel's
    /// or terminal's teardown — still holds the node's own REQUEST (the approval prompt, the agent task, the timer's
    /// wake_at). Replaying that as the answer is what made Continue fail a capped agent on its own task and read an
    /// approval as rejected; skipped, the node finds no answer and re-parks a fresh wait exactly as a first run would.
    /// Rows apply in the order given, so the caller's order decides which resolution wins a node's slot. internal so
    /// the rule is unit-pinned directly (<c>WorkflowWaitReplayTests</c>).
    /// </summary>
    internal static void InjectWaitAnswers(IEnumerable<WorkflowRunWait> waits, IDictionary<string, JsonElement> resumePayloads)
    {
        foreach (var wait in waits.Where(w => w.Status == WorkflowWaitStatuses.Resolved))
            resumePayloads[wait.NodeId] = ParseResumePayload(wait.PayloadJson);
    }

    private static JsonElement ParseResumePayload(string? payloadJson) =>
        string.IsNullOrWhiteSpace(payloadJson) ? EmptyJsonObject() : JsonDocument.Parse(payloadJson).RootElement.Clone();

    private static JsonElement EmptyJsonObject() => JsonDocument.Parse("{}").RootElement.Clone();

    private bool ShouldSkip(NodeDefinition node, WalkerState state)
    {
        // The trigger / any root never skips on incoming-edge logic (it has no incoming).
        var manifest = _nodeRegistry.Resolve(node.TypeKey).Manifest;
        if (manifest.Kind == NodeKind.Trigger) return false;

        var incoming = state.IncomingByNodeId.GetValueOrDefault(node.Id, Array.Empty<EdgeDefinition>());
        if (incoming.Count == 0) return false;

        // Skip iff EVERY incoming edge is "dead" — either source skipped/failed, or source's
        // routing hints excluded this edge's handle. Even ONE live edge means the node runs.
        return incoming.All(edge => !state.EdgeLive.GetValueOrDefault(edge, false));
    }

    /// <summary>
    /// Run one node, honouring its optional retry-on-failure policy. The shape is a bounded
    /// attempt loop: run once → on suspend, park; on success/skip, finalise + advance; on a
    /// genuine failure (returned Fail OR thrown), retry if attempts remain (Warn-logged + a
    /// bounded in-process backoff), else write node.failed and return Failure. A null policy
    /// resolves to a single attempt — behaviour-identical to the pre-retry engine.
    ///
    /// <para>The resolved Inputs/Config + the resume payload are computed ONCE and constant
    /// across attempts; node.started is emitted ONCE before the loop (the run-node view ignores
    /// the per-retry <c>log</c> records and projects status from the node.* records only).</para>
    /// </summary>
    private async Task<NodeRunOutcome> ExecuteNodeAsync(WorkflowRun run, NodeDefinition node, NodeRunScope scope, WalkerState state, CancellationToken cancellationToken, string iterationKey = NoIteration)
    {
        // On a resumed run the node was suspended; rehydrate loaded its resolved wait's payload
        // into state.ResumePayloads. The node knows it's being resumed via this.
        var resumePayload = state.ResumePayloads.TryGetValue(node.Id, out var rp) ? rp : (JsonElement?)null;

        // If a parallel top-level / loop-body BoardCard wait is STILL Pending during a sibling's immediate replay,
        // keep its existing wait row (and original WakeAt / scheduled deadline job) intact instead of re-executing
        // the node and replacing the wait with a brand-new timeout. Re-check live wait state so a concurrent
        // resolution that landed right after rehydration is picked up immediately.
        if (resumePayload is null && state.PendingWaitIds.TryGetValue(node.Id, out var pendingWaitId))
        {
            var existingWait = await _db.WorkflowRunWait.AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == pendingWaitId, cancellationToken)
                .ConfigureAwait(false);

            if (existingWait?.Status == WorkflowWaitStatuses.Pending)
                return new NodeRunOutcome(NodeStatus.Suspended, null, null, null);

            if (existingWait?.Status == WorkflowWaitStatuses.Resolved)
                resumePayload = ParseResumePayload(existingWait.PayloadJson);
        }

        var runtime = _nodeRegistry.Resolve(node.TypeKey);
        var resolvedConfig = VariableResolver.ResolveBag(node.Config, scope);
        var resolvedInputs = VariableResolver.ResolveBag(node.Inputs, scope);

        var (redactedInputs, redactedConfig) = BuildRedactedRecordPayloads(node, resolvedInputs, resolvedConfig, scope);
        var startedAt = DateTimeOffset.UtcNow;
        // Capture the node.started record id so this node's external-call records chain back
        // to it via parent_record_id. The NodeObservability handle carries the link.
        var parentRecordId = await _recordLogger.NodeStartedAsync(run.Id, node.Id, iterationKey, redactedInputs, redactedConfig, cancellationToken).ConfigureAwait(false);

        var exec = new NodeExecution(run, node, runtime, scope, state, resolvedInputs, resolvedConfig, redactedConfig, parentRecordId, resumePayload, startedAt, iterationKey);

        // D7-3 rerun side-effect gate: on a from-node rerun, a re-run side-effecting node parks for human
        // approval before it can re-fire (approve → run it; reject → skip it). Returns null for every other
        // node (normal/replay run, or a pure node) so the standard execution proceeds unchanged.
        var gateOutcome = await ApplyRerunSideEffectGateAsync(exec, cancellationToken).ConfigureAwait(false);
        if (gateOutcome is { } gated) return gated;

        var plan = RetryPlan.From(node.Retry);
        var lastError = "Node failed.";

        // A SUSPEND-capable node's retry budget must survive suspend cycles: a resumed failure (the staged agent
        // run / child workflow came back failed) re-enters this method fresh, so the in-process counter alone would
        // restart at 1 every cycle — an unbounded respawn loop. The durable attempt.failed records LogRetryAndWait
        // writes are the cross-cycle ledger: count them so this entry CONTINUES the budget instead of resetting it.
        // Only a resumed entry pays the read — a plain in-process node keeps the historical zero-IO path.
        var priorAttempts = exec.ResumePayload is not null && plan.RetriesOnFailure
            ? await CountAttemptFailuresAsync(run.Id, node.Id, iterationKey, cancellationToken).ConfigureAwait(false)
            : 0;

        for (var attempt = 1 + priorAttempts; attempt <= plan.MaxAttempts; attempt++)
        {
            var attemptStartedAt = DateTimeOffset.UtcNow;
            var (result, thrown) = await RunNodeOnceAsync(exec, cancellationToken).ConfigureAwait(false);

            // A suspend parks the run by design — never a failure, never retried. A sub-workflow
            // suspend stages its child here; if the child can't be started, that's a clean node
            // failure (composes with the error branch), not a suspend.
            if (result is { Status: NodeStatus.Suspended })
            {
                try
                {
                    await SuspendNodeAsync(exec, result, cancellationToken).ConfigureAwait(false);
                    return new NodeRunOutcome(NodeStatus.Suspended, null, null, null);
                }
                catch (SubworkflowStartException ex)
                {
                    return await FinalizeFailureAsync(exec, ex.Message, thrown: null, carried: null, cancellationToken).ConfigureAwait(false);
                }
                catch (AgentRunAdmissionException ex)
                {
                    // The fail-closed admission cap refused this agent run at staging — a clean node failure (like a
                    // failed sub-workflow start), so the agent.run node routes to its error edge and, inside a map
                    // branch, the map's continue-on-error / terminate policy applies. NOT a crash, NOT a leaked wait.
                    return await FinalizeFailureAsync(exec, ex.Message, thrown: null, carried: null, cancellationToken).ConfigureAwait(false);
                }
            }

            // Success / Skipped — persist + compute the effects to merge into scope/state, advance.
            if (result != null && result.Status != NodeStatus.Failure)
                return await FinalizeNonFailureAsync(exec, result, cancellationToken).ConfigureAwait(false);

            // Genuine failure (returned Fail or threw). A TERMINAL fault (a typed non-retryable exception, or a node that
            // marked its Fail non-retryable) fails fast — never burn the remaining attempts with backoff on an auth /
            // bad-request / content-length error. A retryable fault that carries a provider Retry-After uses it as the
            // next attempt's backoff (clamped). Everything else retries per the node plan (unchanged).
            var (retryable, retryAfter) = ClassifyFailure(thrown);
            lastError = result?.Error ?? thrown?.Message ?? lastError;

            // The node's own verdict composes with the exception classification: a returned Fail marked
            // non-retryable (a human-owed NeedsReview, the user's own cancel) is deterministic — never re-run.
            retryable = retryable && (result?.Retryable ?? true);

            if (!retryable || attempt >= plan.MaxAttempts)
                return await FinalizeFailureAsync(exec, lastError, thrown ?? result?.Cause, result?.CarriedFailure, cancellationToken).ConfigureAwait(false);

            await LogRetryAndWaitAsync(exec, attempt, plan, lastError, attemptStartedAt, retryAfter, cancellationToken).ConfigureAwait(false);

            // A failure DELIVERED BY A RESUME cannot be retried by re-reading the same settled payload — the retry
            // must re-run the node FRESH so it re-stages its work (a new agent run, a new wait) and suspends again.
            // The durable attempt count above keeps the budget honest across those cycles, so the respawn can never
            // run away. In-process (non-suspending) retries keep the payload untouched (it is null for them anyway).
            //
            // The retiring payload rides forward one cycle as PriorAttemptPayload before being cleared — a node
            // whose failed attempt captured a resumable session (agent.run's sessionId/sessionTranscript) reads it
            // on the fresh pass to warm-continue instead of cold-starting, mirroring the supervisor's own
            // ApplyRetryResumeHintAsync for its subtask retries. A node with no such payload shape just finds
            // nothing to read.
            if (exec.ResumePayload is not null) exec = exec with { PriorAttemptPayload = exec.ResumePayload, ResumePayload = null };
        }

        // Defensive: the loop always returns on its final attempt.
        return await FinalizeFailureAsync(exec, lastError, thrown: null, carried: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// D7-3 rerun side-effect gate. On a from-node RERUN, a side-effecting node must not silently re-fire:
    /// <list type="bullet">
    ///   <item>First reach (no resume payload) → park on an Approval wait (<see cref="SuspendNodeAsync"/>) and
    ///         return a Suspended outcome; <see cref="AdvanceAfterNodeSettled"/> then lands the run Suspended.</item>
    ///   <item>Resumed + approved → return null so the caller runs the node for real (fires the side effect).</item>
    ///   <item>Resumed + rejected → write node.skipped and return Skipped, so the effect never fires (downstream
    ///         with no other live input is skipped, mirroring an untaken branch).</item>
    /// </list>
    /// Returns null when no gate applies. Reused upstream cells never reach here — they're pre-seeded + settled.
    /// The gate guarantees no SILENT re-fire and exactly-once on the happy path; a crash AFTER an approved fire
    /// but BEFORE node.completed commits is the engine-wide at-least-once boundary for ANY side-effecting node
    /// (the gate is about human confirmation, not crash-atomicity — unchanged from a normal run).
    /// </summary>
    private async Task<NodeRunOutcome?> ApplyRerunSideEffectGateAsync(NodeExecution exec, CancellationToken cancellationToken)
    {
        if (!Rerun.RerunSideEffectGate.ShouldGate(exec.Run.RunRequest?.SourceType, exec.Runtime.Manifest))
            return null;

        if (exec.ResumePayload is not { } approval)
        {
            var token = Rerun.RerunSideEffectGate.BuildApprovalToken(exec.Node.Id, exec.Runtime.Manifest.DisplayName);
            await SuspendNodeAsync(exec, NodeResult.Suspend(token), cancellationToken).ConfigureAwait(false);
            return new NodeRunOutcome(NodeStatus.Suspended, null, null, null);
        }

        if (Rerun.RerunSideEffectGate.IsApproved(approval))
            return null;   // approved → fall through and run the node (fire the side effect)

        // Rejected → skip the node so its side effect never fires.
        await _recordLogger.NodeSkippedAsync(exec.Run.Id, exec.Node.Id, exec.IterationKey, reason: "rerun side-effect re-fire rejected by operator", cancellationToken).ConfigureAwait(false);
        return new NodeRunOutcome(NodeStatus.Skipped, null, null, null);
    }

    /// <summary>
    /// One attempt at the node's <c>RunAsync</c>. Returns the <see cref="NodeResult"/> on a clean
    /// return; on a thrown exception returns <c>(null, message)</c> so the retry loop can treat it
    /// as a failure. Cancellation and the secret-leak guard are re-thrown — they're not retryable:
    /// a cancel stops the run, and a leak is a contract violation that must surface its detailed
    /// message (the loop would otherwise mask it as a generic node failure). So is a
    /// <see cref="RunSupersededException"/> from staging the node fenced on this walk's claim: the walk
    /// stands down, and recording it as the node's failure would write that failure into the revived run.
    /// </summary>
    private async Task<(NodeResult? Result, Exception? Thrown)> RunNodeOnceAsync(NodeExecution exec, CancellationToken cancellationToken)
    {
        try
        {
            var context = BuildNodeRunContext(exec);

            // The generation this walk claimed rides along with the node, for staging it commits in a transaction of its
            // own (the supervisor's spawn wave) to fence on, as this engine fences its own park.
            using var claim = RunGenerationFence.Claim(exec.Run.Id, _generation);

            // Recording (make "record EVERY in-process model call" literally true, not just supervisor.decision): push the
            // run/node correlation + this engine's SCOPED ledger writer + offloader for the duration of the node, so the
            // singleton RecordingLLMClientDecorator captures the interaction.* triple of ANY model call the node makes
            // (llm.complete, the plan-author's planner + critic, a future model-calling node) with ZERO per-node wiring.
            // A more-specific inner Push (e.g. the supervisor's per-turn "supervisor.decision") nests + wins for its call.
            //
            // The ledger + prices come off THIS engine instance's own scope, which is already per-node for a
            // parallel wave (RunNodeInChildScopeAsync resolves a fresh engine per node precisely so two nodes never
            // share one EF change-tracker) — so a node's admission write can never collide with a sibling's.
            using var recording = Llm.LlmCallContext.Push(await BuildNodeCallScopeAsync(exec, cancellationToken).ConfigureAwait(false));

            var result = await exec.Runtime.RunAsync(context, cancellationToken).ConfigureAwait(false);
            return (result, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (RunSupersededException) { throw; }
        catch (WorkflowSecretLeakException) { throw; }
        catch (WorkflowRedactedOutputsUnrecoverableException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError("Node {NodeId} threw {ExceptionType}: {Message}", exec.Node.Id, ex.GetType().Name, RedactForPersistence(exec.Scope, ex.Message));
            return (null, ex);   // the EXCEPTION (not just its message) so the retry loop can classify a typed retryable-vs-terminal fault
        }
    }

    /// <summary>
    /// The baseline model-call scope every node runs under — the identity cell (run, node, iteration, the node's
    /// TypeKey as the plane name) plus this engine's record logger / offloader / completeness writer.
    ///
    /// <para>BUDGETED under the run's own declared ceiling when it has one (<see cref="Budget.RunCostCap"/> reads
    /// the launch-stamped route provenance — the same column the Room shows the cap from), so every model call a
    /// node makes (<c>llm.complete</c>, the launch classifier, the plan author's planner + critic) is admitted
    /// against that cap and REFUSED once it is spent. Previously every one of them was Unbudgeted even on a capped
    /// run: a $2 launch could spend unboundedly through its own nodes while the Room displayed the $2 ceiling, and
    /// only an agent attempt or a nested supervisor turn was ever metered. The team's operator-typed prices ride
    /// along, because under a cap an unpriceable model is REFUSED (D1 fail-closed) and a pool model priced only on
    /// its own credential row must not be mistaken for one.</para>
    ///
    /// <para>A run that declares NO ceiling stays explicitly Unbudgeted: still never blocked, but logged and
    /// recorded under an "unbudgeted:" kind (excluded from every committed sum) so an un-metered call is visible
    /// by name instead of vanishing. A more specific caller nested above (a supervisor turn, a grader) pushes its
    /// own scope that wins for its own calls, capped or not.</para>
    /// </summary>
    private async Task<Llm.LlmCallScope> BuildNodeCallScopeAsync(NodeExecution exec, CancellationToken cancellationToken)
    {
        var scope = new Llm.LlmCallScope(exec.Run.Id, exec.Run.TeamId, exec.Node.Id, exec.IterationKey, exec.Node.TypeKey, _recordLogger, _offloader,
            Budget: _lifetimeScope.Resolve<Budget.IBudgetLedger>(), CaptureRedactor: PersistenceSecretRedactor.FromScope(exec.Scope), Completeness: _completenessWriter);

        if (Budget.RunCostCap.Of(exec.Run) is not { } capUsd)
            return scope.Unbudgeted("the run declares no cost cap; a nested caller (e.g. a supervisor turn) pushes its own budgeted scope that wins for its own calls");

        var prices = await Agents.Cost.ModelPriceResolver.LoadAsync(_db, exec.Run.TeamId, cancellationToken).ConfigureAwait(false);

        return scope with { CapUsd = capUsd, ModelPrices = prices };
    }

    /// <summary>The durable attempt ledger: how many <c>attempt.failed</c> records this (run, node, iteration) has already written — the cross-suspend-cycle base for the retry budget, so a respawned suspend-node CONTINUES its budget on re-entry instead of resetting it (see <see cref="ExecuteNodeAsync"/>).</summary>
    private async Task<int> CountAttemptFailuresAsync(Guid runId, string nodeId, string iterationKey, CancellationToken cancellationToken) =>
        await _db.WorkflowRunRecord.CountAsync(r => r.RunId == runId && r.NodeId == nodeId && r.IterationKey == iterationKey && r.RecordType == WorkflowRunRecordTypes.AttemptFailed, cancellationToken).ConfigureAwait(false);

    /// <summary>Decide whether a node failure should be RETRIED and any provider backoff. A thrown <see cref="IRetryClassifiedException"/> anywhere in the chain (e.g. an LLM auth/rate-limit fault that propagated from the llm.complete node, the supervisor decider, or a flow.map branch) is authoritative; everything else retries per the node plan (the prior status-blind default). Internal (not private) so the classification is unit-pinned directly via InternalsVisibleTo.</summary>
    internal static (bool Retryable, TimeSpan? RetryAfter) ClassifyFailure(Exception? thrown)
    {
        for (var e = thrown; e is not null; e = e.InnerException)
            if (e is IRetryClassifiedException c) return (c.IsRetryable, c.RetryAfter);

        return (true, null);
    }

    /// <summary>
    /// Finalise a Success / Skipped attempt: persist the node.completed (or node.failed for a
    /// node-returned Skip — unchanged from before), then RETURN the effects (scope outputs, routing
    /// hints, Terminal outputs) for the walker to merge single-threaded via <see cref="MergeNodeOutcome"/>.
    /// This method itself writes only the DB (own scope's record logger) — no shared scope/state
    /// mutation — so a node can run in its own DI scope under parallel execution without racing.
    /// The secret-leak guard fires here (Terminal capture, reading scope); its exception propagates
    /// to the run-level handler — it is NOT swallowed or retried.
    /// </summary>
    private async Task<NodeRunOutcome> FinalizeNonFailureAsync(NodeExecution exec, NodeResult result, CancellationToken cancellationToken)
    {
        var duration = DateTimeOffset.UtcNow - exec.StartedAt;
        await PersistNodeResultAsync(exec, result, duration, cancellationToken).ConfigureAwait(false);

        var scopeOutputs = result.Status == NodeStatus.Success && result.Outputs.Count > 0 ? result.Outputs : null;
        var terminalOutputs = result.Status == NodeStatus.Success && exec.Runtime.Manifest.Kind == NodeKind.Terminal && exec.ResolvedInputs.Count > 0
            ? CaptureTerminalOutputs(exec.Node, exec.ResolvedInputs, exec.Scope)
            : null;

        return new NodeRunOutcome(result.Status, scopeOutputs, result.RoutingHints, terminalOutputs);
    }

    /// <summary>
    /// Finalise a terminal failure (returned Fail or thrown, retries exhausted): write the node.failed
    /// record (own scope's record logger) and RETURN the error as the node's <c>error</c> scope output
    /// so a downstream error-branch handler can read <c>{{nodes.&lt;id&gt;.outputs.error.message}}</c>
    /// once the walker merges it. The scope write happens in <see cref="MergeNodeOutcome"/>; it's
    /// harmless when the node has no error edge — the run fails and scope is dropped.
    /// </summary>
    private async Task<NodeRunOutcome> FinalizeFailureAsync(NodeExecution exec, string error, Exception? thrown, PersistedFailure? carried, CancellationToken cancellationToken)
    {
        // What an exception declares wins; failing that, the failure the node itself read back from where it happened (a sub-workflow's child run).
        var failure = ProviderFailureCapture.From(thrown, RepositoryActedOn(exec)) ?? carried;

        await _recordLogger.NodeFailedAsync(exec.Run.Id, exec.Node.Id, exec.IterationKey, RedactForPersistence(exec.Scope, error), DateTimeOffset.UtcNow - exec.StartedAt, failure, cancellationToken).ConfigureAwait(false);
        return new NodeRunOutcome(NodeStatus.Failure, BuildErrorOutput(error, exec.Node.Id), null, null);
    }

    /// <summary>The repository the node was acting on, when it declares an input for one and the input resolved to an id — read off the manifest's own declaration, so no node is named here. Lets a provider failure that names no credential (a 401) be traced to the one the repository runs through.</summary>
    private static Guid? RepositoryActedOn(NodeExecution exec) =>
        exec.Runtime.Manifest.RepositoryInput is { } spec && exec.ResolvedInputs.TryGetValue(spec.InputKey, out var value) && value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id) ? id : null;

    /// <summary>
    /// The node's <c>error</c> output bag — <c>{ "error": { "message": ..., "node": ... } }</c>,
    /// referenced by a handler as <c>{{nodes.&lt;id&gt;.outputs.error.message}}</c> / <c>.error.node</c>.
    /// <c>node</c> (the failing node's id) lets a shared/fan-in handler tell which node failed.
    /// Shared by the in-walk failure path and the durable rehydrate so both reconstruct the same shape.
    /// </summary>
    private static IReadOnlyDictionary<string, JsonElement> BuildErrorOutput(string? error, string nodeId) =>
        new Dictionary<string, JsonElement> { ["error"] = JsonSerializer.SerializeToElement(new { message = error ?? "Node failed.", node = nodeId }) };

    /// <summary>A provider Retry-After is honored as the backoff but CLAMPED to this ceiling — a gateway sending a huge value (e.g. 3600s) must not wedge the run; past this the attempt still waits the cap and a later attempt / the error branch handles a persistent limit.</summary>
    private const double RetryAfterCapSeconds = 60;

    /// <summary>
    /// Surface a failed attempt that WILL be retried: an append-only Warn <c>log</c> record naming
    /// the attempt, the (truncated) error, and the wait — so the run-detail timeline tells the
    /// retry story — then await the bounded backoff. Cancelling during the wait throws
    /// OperationCanceledException, which propagates to the run-level cancel handler.
    /// </summary>
    private async Task LogRetryAndWaitAsync(NodeExecution exec, int attempt, RetryPlan plan, string error, DateTimeOffset attemptStartedAt, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        // A provider Retry-After (a 429/503) overrides the plan's backoff for THIS attempt, clamped to a sane ceiling.
        var delay = retryAfter is { } ra ? TimeSpan.FromSeconds(Math.Min(ra.TotalSeconds, RetryAfterCapSeconds)) : plan.Delay;
        var delaySeconds = delay.TotalSeconds;

        // Durable, queryable record of THIS failed attempt — chained to the node.started row (parent_record_id),
        // carrying the attempt index, the full per-attempt error, how long it ran, and the backoff before the next
        // try. This is the structured retry history (reconstructable from the DB), keyed to the node's iteration
        // so a map-branch / loop-iteration retry is addressable. The Warn line below stays for the live timeline.
        var persistedError = RedactForPersistence(exec.Scope, error);
        await _recordLogger.AttemptFailedAsync(exec.Run.Id, exec.Node.Id, exec.IterationKey, attempt, plan.MaxAttempts, persistedError, DateTimeOffset.UtcNow - attemptStartedAt, delaySeconds, exec.ParentRecordId, cancellationToken).ConfigureAwait(false);

        var waitHint = delaySeconds > 0 ? $" Retrying in {delaySeconds:0.##}s." : " Retrying now.";
        var message = $"Attempt {attempt}/{plan.MaxAttempts} failed: {Truncate(persistedError, 200)}.{waitHint}";

        await _recordLogger.LogAsync(exec.Run.Id, exec.Node.Id, Lifecycle.LogLevel.Warn, message, cancellationToken).ConfigureAwait(false);

        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";

    private static string RedactForPersistence(NodeRunScope scope, string value) => PersistenceSecretRedactor.FromScope(scope).Redact(value).Value ?? PersistenceSecretRedactor.Marker;

    /// <summary>
    /// Build the redacted Inputs/Config pair the ledger persists. The node itself receives
    /// unredacted values via <see cref="NodeRunContext"/> (so it can use the real API key /
    /// token to call its provider); ONLY the persistence path gets the marker form. Keeps
    /// <c>workflow_run_record.payload_json</c> clean of plaintext secrets without
    /// compromising node functionality. Config persistence answers "what model / timeout /
    /// temperature was this node running with".
    /// </summary>
    private (IReadOnlyDictionary<string, JsonElement> Inputs, IReadOnlyDictionary<string, JsonElement> Config) BuildRedactedRecordPayloads(NodeDefinition node, IReadOnlyDictionary<string, JsonElement> resolvedInputs, IReadOnlyDictionary<string, JsonElement> resolvedConfig, NodeRunScope scope)
    {
        var redactedInputs = _redactor.RedactBag(node.Inputs, resolvedInputs, scope.SecretPaths);
        var redactedConfig = _redactor.RedactBag(node.Config, resolvedConfig, scope.SecretPaths);
        var exact = PersistenceSecretRedactor.FromScope(scope);
        return (exact.Redact(redactedInputs).Value, exact.Redact(redactedConfig).Value);
    }

    /// <summary>
    /// Immutable per-node-execution context the retry loop + its finalise helpers thread around.
    /// Built once in <see cref="ExecuteNodeAsync"/>; the resolved Inputs/Config + ResumePayload are
    /// identical across retry attempts (the engine resolves them once, not per attempt). Packs the
    /// values into one argument so the helpers stay under Rule 1's 5-param cap — a data holder with
    /// no behaviour.
    /// </summary>
    private sealed record NodeExecution(WorkflowRun Run, NodeDefinition Node, INodeRuntime Runtime, NodeRunScope Scope, WalkerState State, IReadOnlyDictionary<string, JsonElement> ResolvedInputs, IReadOnlyDictionary<string, JsonElement> ResolvedConfig, IReadOnlyDictionary<string, JsonElement> RedactedConfig, Guid ParentRecordId, JsonElement? ResumePayload, DateTimeOffset StartedAt, string IterationKey, JsonElement? PriorAttemptPayload = null);

    /// <summary>
    /// Assemble the <see cref="NodeRunContext"/> the node sees. Pulls the per-node logger
    /// name from the runtime's TypeKey and binds observability to the node.started record so
    /// external_call.* records chain back via parent_record_id.
    /// </summary>
    private NodeRunContext BuildNodeRunContext(NodeExecution exec)
    {
        var nodeLogger = _loggerFactory.CreateLogger($"Workflow.{exec.Runtime.TypeKey}.{exec.Node.Id}");
        var redactor = PersistenceSecretRedactor.FromScope(exec.Scope);
        var observability = new NodeObservability(new NodeObservationBinding(_recordLogger, _artifactStore, exec.Run.Id, exec.Node.Id, exec.Run.TeamId, exec.ParentRecordId, redactor, _completenessWriter));

        return new NodeRunContext
        {
            Inputs = exec.ResolvedInputs,
            Config = exec.ResolvedConfig,
            RedactedConfig = exec.RedactedConfig,
            RawInputs = exec.Node.Inputs,
            RawConfig = exec.Node.Config,
            Scope = exec.Scope,
            Logger = nodeLogger,
            Observability = observability,
            PersistenceRedactor = redactor,
            ResumePayload = exec.ResumePayload,
            PriorAttemptPayload = exec.PriorAttemptPayload,
            NodeId = exec.Node.Id,
            IncomingNodeIds = DirectPredecessorIds(exec),
            // The node's own clamped retry policy, from the same RetryPlan the loop above runs on — so a node that
            // decides anything by "will a failure of mine be retried" reads the engine's answer instead of guessing.
            RetriesOnFailure = RetryPlan.From(exec.Node.Retry).RetriesOnFailure,
        };
    }

    /// <summary>
    /// This node's direct graph predecessors: the distinct source ids of every edge pointing into it, read from the
    /// walk scope's pre-computed <see cref="WalkerState.IncomingByNodeId"/> index (so a node inside a loop/map body
    /// resolves against that body's edges, not the top-level graph). Feeds <see cref="NodeRunContext.IncomingNodeIds"/>.
    /// </summary>
    private static IReadOnlyList<string> DirectPredecessorIds(NodeExecution exec) =>
        exec.State.IncomingByNodeId.TryGetValue(exec.Node.Id, out var incoming)
            ? incoming.Select(e => e.From).Distinct().ToList()
            : Array.Empty<string>();

    /// <summary>
    /// Write the <c>node.completed</c> / <c>node.failed</c> ledger record for a node whose
    /// <c>RunAsync</c> returned (i.e. did not throw). The branching is by <see cref="NodeStatus"/>;
    /// thrown exceptions go through <see cref="ExecuteNodeAsync"/>'s catch handlers instead.
    ///
    /// <para>Before the LEDGER write, an oversize output VALUE (a large HTTP body / LLM completion) is offloaded
    /// to the content-addressed artifact store and replaced by a compact ref (<see cref="NodeOutputArtifacts"/>),
    /// so the append-only run-record ledger never accumulates unbounded blobs. The in-process scope keeps the
    /// FULL values (merged separately via <see cref="MergeNodeOutcome"/>), so this offload is invisible to a
    /// single-pass walk — refs are re-inflated only when scope is rebuilt from the ledger on replay.</para>
    /// </summary>
    private async Task PersistNodeResultAsync(NodeExecution exec, NodeResult result, TimeSpan duration, CancellationToken cancellationToken)
    {
        if (result.Status == NodeStatus.Success)
            await CompleteNodeWithOffloadAsync(new NodeCompletionPersistence(exec.Run.Id, exec.Run.TeamId, exec.Node.Id, exec.IterationKey, result.Outputs, result.RoutingHints, duration, PersistenceSecretRedactor.FromScope(exec.Scope)), cancellationToken).ConfigureAwait(false);
        else
            await _recordLogger.NodeFailedAsync(exec.Run.Id, exec.Node.Id, exec.IterationKey, RedactForPersistence(exec.Scope, result.Error ?? "Node returned non-success without error message."), duration, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Write a successful node's <c>node.completed</c> ledger record with its oversize output VALUES offloaded to
    /// the artifact store (<see cref="NodeOutputArtifacts"/>) so the append-only ledger never accumulates unbounded
    /// blobs. Shared by the leaf path and the map / loop container aggregates (each keeps the FULL values in scope
    /// separately, so this offload is invisible to a single-pass walk).
    ///
    /// <para>FAIL-OPEN on a store error (the side-effect-vs-settlement boundary): the node's <c>RunAsync</c> already
    /// fired its side effect by the time we get here, so if the offload itself throws (artifact DB / blob-backend IO)
    /// we must STILL settle the node — fall back to writing the full inline outputs (one oversize row beats a
    /// re-dispatch re-firing a non-idempotent side effect). A tripped cancel token is the exception: it re-throws so
    /// the run lands Cancelled (a terminal run never re-walks, so the node can't re-fire).</para>
    /// </summary>
    private async Task CompleteNodeWithOffloadAsync(NodeCompletionPersistence completion, CancellationToken cancellationToken)
    {
        var redaction = completion.Redactor.Redact(completion.Outputs);
        IReadOnlyDictionary<string, JsonElement> ledgerOutputs;

        try
        {
            ledgerOutputs = await NodeOutputArtifacts.OffloadLargeAsync(_artifactStore, completion.TeamId, redaction.Value, ArtifactStoreConfig.InlineThresholdBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Workflows.Artifacts.Exceptions.ArtifactStorageDestinationUnavailableException ex)
        {
            // The team CONFIGURED a destination and it refused the bytes — an operator's misconfiguration, not
            // transient IO, so it repeats for every node of every run until they fix it. Settling is still
            // mandatory (the side effect already fired), but a LogWarning would leave the only symptom a green run
            // over an empty destination. Record it so it reaches the run's own timeline.
            _logger.LogError("Run {RunId} node {NodeId}: the configured storage destination refused the node's outputs ({Code}); settling with redacted inline outputs so the node never re-fires its side effect", completion.RunId, completion.NodeId, DestinationProblemOf(ex));

            await RecordStorageUnavailableAsync(completion, ex, cancellationToken).ConfigureAwait(false);
            await NoticeOutputsNotOffloadedAsync(completion, $"The configured storage destination refused the node's outputs ({DestinationProblemOf(ex)}).").ConfigureAwait(false);

            ledgerOutputs = redaction.Value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Run {RunId} node {NodeId}: output offload failed ({FailureType}); writing node.completed with redacted inline outputs so the node is recorded settled and never re-fires its side effect", completion.RunId, completion.NodeId, ex.GetType().Name);

            await NoticeOutputsNotOffloadedAsync(completion, $"The node's outputs could not be offloaded ({ex.GetType().Name}).").ConfigureAwait(false);

            ledgerOutputs = redaction.Value;
        }

        if (!redaction.Changed)
        {
            await _recordLogger.NodeCompletedAsync(completion.RunId, completion.NodeId, completion.IterationKey, ledgerOutputs, completion.RoutingHints, completion.Duration, cancellationToken).ConfigureAwait(false);
            return;
        }

        var redacted = new RedactedNodeCompletion(completion.RunId, completion.NodeId, completion.IterationKey, ledgerOutputs, completion.RoutingHints, completion.Duration);

        try
        {
            // Owns its transaction deliberately (not ScopedTransaction.OwnOrJoinAsync): the catch below re-writes the
            // record through a FRESH scope, which is only correct because disposing this one discards the first
            // write. Joined, that discard would be a no-op and the node would settle twice.
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var recordId = await WriteRedactedCompletionAsync(_recordLogger, redacted, cancellationToken).ConfigureAwait(false);
            await _sensitivePayloadStore.SaveNodeOutputsAsync(recordId, completion.RunId, completion.TeamId, completion.Outputs, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Settling is still mandatory (the side effect already fired) but the ORIGINALS are now gone: they
            // lived only in this process. The record written here carries that admission, so a later rehydrate
            // refuses it instead of handing the redaction marker downstream as if it were the secret.
            _logger.LogError("Run {RunId} node {NodeId}: encrypted recovery payload could not commit atomically ({FailureType}); settling a redacted record whose originals are UNRECOVERABLE — a resume that needs them will fail this run", completion.RunId, completion.NodeId, ex.GetType().Name);
            await using var fallbackScope = _lifetimeScope.BeginLifetimeScope();
            await WriteRedactedCompletionAsync(fallbackScope.Resolve<IRunRecordLogger>(), redacted, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Write a <c>node.completed</c> whose outputs are a redaction stand-in, claiming so on the row when the
    /// logger offers that capability (Rule 7 sibling — <see cref="IRedactedNodeOutputLedger"/>, feature-detected
    /// here and nowhere else). A logger that does NOT offer it writes the plain unclaimed row, which readers
    /// treat as trustworthy — the conservative pre-existing default, never an upgrade of an unclaimed row.
    /// </summary>
    private static async Task<Guid> WriteRedactedCompletionAsync(IRunRecordLogger logger, RedactedNodeCompletion completion, CancellationToken cancellationToken) =>
        logger is IRedactedNodeOutputLedger ledger
            ? await ledger.NodeCompletedRedactedAsync(completion, cancellationToken).ConfigureAwait(false)
            : await logger.NodeCompletedAsync(completion.RunId, completion.NodeId, completion.IterationKey, completion.RedactedOutputs, completion.RoutingHints, completion.Duration, cancellationToken).ConfigureAwait(false);

    private sealed record NodeCompletionPersistence(Guid RunId, Guid TeamId, string NodeId, string IterationKey, IReadOnlyDictionary<string, JsonElement> Outputs, IReadOnlyList<string>? RoutingHints, TimeSpan Duration, PersistenceSecretRedactor Redactor);

    /// <summary>WHICH refusal this was, as a stable token: routing policy refused before the provider was reached, or the transfer itself did not commit. The IFailure code is one constant for both, so it cannot tell the two apart.</summary>
    private static string DestinationProblemOf(Workflows.Artifacts.Exceptions.ArtifactStorageDestinationUnavailableException ex) =>
        ex.RoutingProblem?.ToString() ?? ex.TransferProblem?.ToString() ?? "Unknown";

    /// <summary>
    /// Append the storage-unavailable record, swallowing any failure of THAT write. This runs inside the offload
    /// fail-open, whose whole purpose is that the node settles: a ledger hiccup while reporting a storage problem
    /// must not stop node.completed from being written, or the node re-dispatches and re-fires its side effect.
    /// </summary>
    /// <summary>
    /// Records that this node's outputs are in the ledger rather than at their destination.
    ///
    /// <para>Settling the node is not in question: its side effect already fired, so re-firing it would be worse than
    /// a large row. What was missing is the ACCOUNTING. Without this the run reports success while the bytes an
    /// operator configured a bucket for are in this database instead, and nothing downstream can tell that run apart
    /// from one whose storage worked. A gap makes the completeness plane refuse a complete verdict, which is the
    /// difference between a green run that is trustworthy and one that merely looks it.</para>
    ///
    /// <para>Best-effort by necessity: this is already the failure path, and a gap that cannot be written must not
    /// take down a node that has to settle. A lost gap leaves the run claiming complete data it does not have — the
    /// same false claim, one layer further out — which is why the write is attempted before the node is recorded and
    /// its own failure is logged at Warning rather than swallowed silently.</para>
    /// </summary>
    private async Task NoticeOutputsNotOffloadedAsync(NodeCompletionPersistence completion, string detail)
    {
        try
        {
            await _completenessWriter.NoticeAsync(new WorkflowRunCaptureGap
            {
                Id = Guid.NewGuid(), TeamId = completion.TeamId, WorkflowRunId = completion.RunId,
                SubjectKind = Messages.Contracts.WorkflowRunDataOwnerKinds.NodeOutput, SubjectId = completion.NodeId,
                RangeKind = CaptureGapRangeKind.Unbounded, Reason = CaptureGapReason.WriteRefused,
                ReasonDetail = detail, CaptureSource = "in-process",
                NoticedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Run {RunId} node {NodeId}: the node's outputs stayed inline after a storage failure and the capture gap recording that could not be written, so this run may report complete data it does not have", completion.RunId, completion.NodeId);
        }
    }

    private async Task RecordStorageUnavailableAsync(NodeCompletionPersistence completion, Workflows.Artifacts.Exceptions.ArtifactStorageDestinationUnavailableException ex, CancellationToken cancellationToken)
    {
        try
        {
            await _recordLogger.NodeStorageUnavailableAsync(completion.RunId, completion.NodeId, completion.IterationKey, completion.Redactor.Redact(ex.Message).Value ?? "Storage unavailable.", DestinationProblemOf(ex), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception recordFailure) when (recordFailure is not OperationCanceledException)
        {
            _logger.LogWarning("Run {RunId} node {NodeId}: could not record the storage-unavailable signal ({FailureType}); the node still settles", completion.RunId, completion.NodeId, recordFailure.GetType().Name);
        }
    }

    /// <summary>
    /// The effects a per-node execution wants merged into shared run scope/state. Computed DURING
    /// execution (in the node's own DI scope, so two parallel nodes don't race) but APPLIED by the
    /// walker single-threaded via <see cref="MergeNodeOutcome"/>. A null field means "leave it":
    /// <list type="bullet">
    /// <item><see cref="ScopeOutputs"/> — the node's <c>nodes.&lt;id&gt;.outputs</c> entry: a successful
    /// node's outputs, or a failed node's <c>error</c> output. Null on a Skip / suspend / output-less success.</item>
    /// <item><see cref="RoutingHints"/> — which output handles steer downstream edges (branch nodes). Null = follow all.</item>
    /// <item><see cref="TerminalOutputs"/> — a successful Terminal's resolved Inputs become the run's WorkflowOutputs. Null otherwise.</item>
    /// </list>
    /// </summary>
    private readonly record struct NodeRunOutcome(NodeStatus Status, IReadOnlyDictionary<string, JsonElement>? ScopeOutputs, IReadOnlyList<string>? RoutingHints, IReadOnlyDictionary<string, JsonElement>? TerminalOutputs);

    /// <summary>
    /// Apply a node execution's returned effects into the shared run scope/state — the SINGLE place
    /// the walker mutates shared state for a per-node run. Always runs on the walker thread (even when
    /// nodes execute in parallel), so concurrent executions never race on scope.Nodes /
    /// state.RoutingHints / state.WorkflowOutputs / state.Statuses. Null effect fields are left untouched.
    /// </summary>
    private static void MergeNodeOutcome(NodeDefinition node, NodeRunOutcome outcome, NodeRunScope scope, WalkerState state)
    {
        state.Statuses[node.Id] = outcome.Status;

        if (outcome.ScopeOutputs != null)
            scope.Nodes[node.Id] = outcome.ScopeOutputs;

        if (outcome.RoutingHints != null)
            state.RoutingHints[node.Id] = new HashSet<string>(outcome.RoutingHints);

        if (outcome.TerminalOutputs != null)
            state.WorkflowOutputs = outcome.TerminalOutputs;
    }

    /// <summary>
    /// Terminal nodes' resolved <c>Inputs</c> ARE the workflow's declared outputs. The engine
    /// already resolved the Inputs map before <c>RunAsync</c> — each key was bound to
    /// <c>{{some.ref}}</c> pointing at upstream values. We capture the resolved dict as the
    /// run's <c>WorkflowOutputs</c> so external consumers see what the workflow produced.
    /// Last Terminal wins (operators with multiple terminals should use logic.if to ensure
    /// only one fires per run).
    ///
    /// <para>Secret-leak guard: secrets are designed for in-process consumption (HTTP auth
    /// headers, LLM API keys). Persisting them into <c>workflow_run.OutputsJson</c> would
    /// (a) leave plaintext in the runs table accessible to anyone with run-view permission,
    /// and (b) leak them to external callers that consume the workflow's declared output
    /// contract. <see cref="EnsureNoSecretInTerminalOutputs"/> scans the Terminal's raw
    /// Inputs template (BEFORE resolution) for any <c>{{path}}</c> / <c>$ref</c> that
    /// targets a known secret path, throws <see cref="WorkflowSecretLeakException"/>, and
    /// the surrounding catch in <see cref="ExecuteNodeAsync"/> propagates it to the run-
    /// level handler.</para>
    /// </summary>
    private static IReadOnlyDictionary<string, JsonElement> CaptureTerminalOutputs(NodeDefinition node, IReadOnlyDictionary<string, JsonElement> resolvedInputs, NodeRunScope scope)
    {
        EnsureNoSecretInTerminalOutputs(node, resolvedInputs, scope);
        return resolvedInputs;
    }

    private async Task MarkSkippedAsync(WorkflowRun run, NodeDefinition node, WalkerState state, CancellationToken cancellationToken, string iterationKey = NoIteration)
    {
        state.Statuses[node.Id] = NodeStatus.Skipped;
        // The view treats a node.skipped record as the cell's terminal state — no node.started
        // is emitted for skipped nodes, so the projection's started_at column is NULL for them.
        await _recordLogger.NodeSkippedAsync(run.Id, node.Id, iterationKey, reason: "all-incoming-dead", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Empty iteration key — used for every non-flow.iterate node. Aliases the shared
    /// <see cref="WorkflowIterationKeys.TopLevel"/> so the engine, the rerun seeder, and the rerun
    /// reusability resolver all read the same sentinel (no silent drift if it ever changes).</summary>
    private const string NoIteration = WorkflowIterationKeys.TopLevel;

    private sealed class NodeFailureException : Exception
    {
        public NodeFailureException(string message) : base(message) { }
        public NodeFailureException(string message, Exception innerException) : base(message, innerException) { }
        public NodeFailureException(string message, FailedCell? failedCell) : base(message) { FailedCell = failedCell; }

        /// <summary>The cell whose unhandled failure ended the container this ended, when a body node did — what the container reads its failure from. Null for a container that failed on its own (a budget, a binding that is not an array).</summary>
        public FailedCell? FailedCell { get; }
    }

    /// <summary>A node at an iteration key: the cell a container's failure is traced back to.</summary>
    private sealed record FailedCell(string NodeId, string IterationKey);

    /// <summary>Thrown to abort the walk when a node parks the run. Caught in RunAfterClaimAsync, which sets Suspended.</summary>
    private sealed class RunSuspendedException : Exception
    {
        public RunSuspendedException(string nodeId) : base($"Run suspended on node '{nodeId}'.") { }
    }

    /// <summary>
    /// Per-run mutable bookkeeping for the frontier walker. Lives only for the duration of
    /// <see cref="WalkGraphAsync"/> — gets garbage-collected when the run ends. Pre-computes
    /// node + edge lookups so the inner loop is O(1) per check.
    /// </summary>
    private sealed class WalkerState
    {
        public WalkerState(WorkflowDefinition definition)
        {
            NodeById = definition.Nodes.ToDictionary(n => n.Id);
            IncomingByNodeId = definition.Nodes.ToDictionary(
                n => n.Id,
                n => (IReadOnlyList<EdgeDefinition>)definition.Edges.Where(e => e.To == n.Id).ToList());
            OutgoingByNodeId = definition.Nodes.ToDictionary(
                n => n.Id,
                n => (IReadOnlyList<EdgeDefinition>)definition.Edges.Where(e => e.From == n.Id).ToList());
        }

        public IReadOnlyDictionary<string, NodeDefinition> NodeById { get; }
        public IReadOnlyDictionary<string, IReadOnlyList<EdgeDefinition>> IncomingByNodeId { get; }
        public IReadOnlyDictionary<string, IReadOnlyList<EdgeDefinition>> OutgoingByNodeId { get; }

        /// <summary>FIFO queue of node ids ready to consider for execution.</summary>
        public Queue<string> Ready { get; } = new();

        /// <summary>Final status of each executed/skipped node. Presence here = "this node has been resolved".</summary>
        public Dictionary<string, NodeStatus> Statuses { get; } = new();

        /// <summary>Per branch node: which output handle names the result chose. Edges outside this set are "dead".</summary>
        public Dictionary<string, HashSet<string>> RoutingHints { get; } = new();

        /// <summary>Per edge: whether it's "live" (source succeeded AND handle is selected). Drives ShouldSkip.</summary>
        public Dictionary<EdgeDefinition, bool> EdgeLive { get; } = new();

        /// <summary>Per suspended-then-resumed node: the resolved wait's payload, injected as the node's ResumePayload on re-run.</summary>
        public Dictionary<string, JsonElement> ResumePayloads { get; } = new();

        /// <summary>Nodes in this walk scope that still hold an unresolved Pending BoardCard wait on partial replay, mapped to that wait's Id.</summary>
        public Dictionary<string, Guid> PendingWaitIds { get; } = new();

        /// <summary>
        /// Last successful Terminal node's resolved Inputs — written to workflow_run.OutputsJson
        /// at the end of the walk. Empty when no Terminal ran with any Inputs declared.
        /// </summary>
        public IReadOnlyDictionary<string, JsonElement> WorkflowOutputs { get; set; } = new Dictionary<string, JsonElement>();
    }
}
