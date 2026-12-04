using CodeSpace.Core.Services.Identity;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Slugs;
using CodeSpace.Core.Services.Workflows.Dispatch;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Core.Services.Workflows.ExternalTriggers;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.RunSources;
using CodeSpace.Core.Services.Workflows.RunSources.Matchers;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Core.Services.Workflows.Reconciliation;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Workflows;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Decisions;
using CodeSpace.Messages.Dtos.Workflows;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CodeSpace.Core.Services.Workflows;

/// <summary>
/// Service-layer logic for workflow CRUD + manual-run dispatch + run-history reads. The
/// pipeline shape per Rule 4: each public method is a flat sequence of named calls. Tenant
/// isolation is enforced by passing teamId through every method (controllers feed it from
/// the X-Team-Id header via ICurrentTeam).
/// </summary>
public sealed class WorkflowService : IWorkflowService, IScopedDependency
{
    private readonly CodeSpaceDbContext _db;
    private readonly ICurrentUser _author;
    private readonly DefinitionValidator _validator;
    private readonly INodeRegistry _nodeRegistry;
    private readonly Lifecycle.IRunRecordLogger _recordLogger;
    private readonly IRunStarter _runStarter;
    private readonly RunSources.IRunFromSnapshotStarter _snapshotStarter;
    private readonly IWorkflowRunDispatcher _runDispatcher;
    private readonly Engine.IWorkflowResumeService _resumeService;
    private readonly IPostCommitActions _postCommit;
    private readonly WorkflowSensitivePayloadSealer _sealer;
    private readonly IAgentRunService _agentRunService;
    private readonly IRunningAgentCancellation _runningAgents;
    private readonly Rerun.IRerunCellSeeder _cellSeeder;
    private readonly Engine.IRunCancellationRegistry _cancellationRegistry;
    private readonly ILogger<WorkflowService> _logger;
    private readonly ExternalTriggerDefinitionSync _externalTriggers;

    /// <summary>Reason stamped on a branch agent run aborted by the kill-wave when an operator cancels its parent workflow run.</summary>
    private const string OperatorCancelledAgentReason = "Cancelled because its parent workflow run was cancelled by an operator.";

    /// <summary>Reason stamped on an agent run that was still queued when Continue revived its parent workflow run: the attempt that staged it had ended, and the continued run stages its own.</summary>
    private const string ContinuedRunAgentReason = "Cancelled before it started because its parent workflow run was continued; the continued run stages its own agents.";

    /// <summary>Reason stamped on an agent run that was still running when Continue revived its parent workflow run: the attempt it worked for had ended, and nothing of the continued run waits on it.</summary>
    private const string ContinuedRunRunningAgentReason = "Cancelled because its parent workflow run was continued; the attempt it worked for had ended, and the continued run stages its own agents.";

    /// <summary>What someone answering the question of a run that ended — its card or its Room decision — is told. The run's end closed the wait unanswered (Discarded): an operator's stop, or the engine's own cleanup when the run failed. Continue re-runs the step, which asks again: telling them the question was "already resolved" would say someone answered it.</summary>
    public const string EndedRunQuestionMessage = "This run ended (it was stopped or failed), so its question closed unanswered. It opens again when the run is continued.";

    public WorkflowService(CodeSpaceDbContext db, WorkflowDefinitionServices definition, WorkflowLaunchServices launch, WorkflowControlServices control, ILogger<WorkflowService> logger, ExternalTriggerDefinitionSync externalTriggers)
    {
        _db = db;
        _validator = definition.Validator;
        _nodeRegistry = definition.Nodes;
        _author = definition.Author;
        _recordLogger = launch.Records;
        _runStarter = launch.Starter;
        _snapshotStarter = launch.Snapshots;
        _runDispatcher = launch.Dispatcher;
        _resumeService = control.Resume;
        _postCommit = launch.PostCommit;
        _sealer = launch.Sealer;
        _agentRunService = control.Agents;
        _runningAgents = control.RunningAgents;
        _cellSeeder = control.Cells;
        _cancellationRegistry = control.Cancellation;
        _logger = logger;
        _externalTriggers = externalTriggers;
    }

    public async Task<IReadOnlyList<WorkflowSummary>> ListAsync(Guid teamId, CancellationToken cancellationToken)
    {
        var workflows = await _db.Workflow
            .Where(w => w.TeamId == teamId && w.DeletedDate == null)
            .OrderByDescending(w => w.LastModifiedDate)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (workflows.Count == 0) return Array.Empty<WorkflowSummary>();

        var ids = workflows.Select(w => w.Id).ToList();

        var activationTypeKeysByWorkflowId = await _db.WorkflowActivation
            .Where(a => ids.Contains(a.WorkflowId) && a.DeletedDate == null)
            .GroupBy(a => a.WorkflowId)
            .Select(g => new { WorkflowId = g.Key, TypeKeys = g.Select(a => a.TypeKey).Distinct().ToList() })
            .ToDictionaryAsync(x => x.WorkflowId, x => (IReadOnlyList<string>)x.TypeKeys, cancellationToken).ConfigureAwait(false);

        return workflows.Select(w => new WorkflowSummary
        {
            Id = w.Id,
            TeamId = w.TeamId,
            Slug = w.Slug,
            Name = w.Name,
            Description = w.Description,
            Enabled = w.Enabled,
            LatestVersion = w.LatestVersion,
            CreatedDate = w.CreatedDate,
            LastModifiedDate = w.LastModifiedDate,
            ActivationTypeKeys = activationTypeKeysByWorkflowId.GetValueOrDefault(w.Id, Array.Empty<string>())
        }).ToList();
    }

    public async Task<WorkflowDetail?> GetAsync(Guid workflowId, Guid teamId, CancellationToken cancellationToken)
    {
        var workflow = await LoadWorkflowAsync(workflowId, teamId, cancellationToken).ConfigureAwait(false);
        if (workflow == null) return null;

        var definition = JsonSerializer.Deserialize<WorkflowDefinition>(workflow.DefinitionJson, WorkflowJson.Options)
            ?? throw new InvalidOperationException($"Workflow {workflowId} has empty definition JSON.");

        var activations = await _db.WorkflowActivation
            .Where(a => a.WorkflowId == workflowId && a.DeletedDate == null)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return new WorkflowDetail
        {
            Id = workflow.Id,
            TeamId = workflow.TeamId,
            Slug = workflow.Slug,
            Name = workflow.Name,
            Description = workflow.Description,
            Enabled = workflow.Enabled,
            LatestVersion = workflow.LatestVersion,
            Definition = definition,
            Activations = activations.Select(MapActivation).ToList(),
            CreatedDate = workflow.CreatedDate,
            LastModifiedDate = workflow.LastModifiedDate
        };
    }

    public async Task<WorkflowDetail?> GetByRefAsync(string idOrSlug, Guid teamId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idOrSlug)) return null;

        // Resolve the URL ref to the workflow id, then reuse GetAsync (full detail + team-scope). Slug
        // FIRST, then a GUID fallback: a slug can be GUID-shaped (the CHECK allows 32 hex), so a GUID-first
        // branch would look up a random id and 404 a real row. Only a ref that matches no slug AND parses
        // as a GUID falls through to the legacy-id lookup — keeping old GUID links working.
        var workflowId = await _db.Workflow.AsNoTracking()
            .Where(w => w.TeamId == teamId && w.DeletedDate == null && w.Slug == idOrSlug)
            .Select(w => (Guid?)w.Id)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            ?? (Guid.TryParse(idOrSlug, out var id) ? id : Guid.Empty);

        if (workflowId == Guid.Empty) return null;

        return await GetAsync(workflowId, teamId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Guid> CreateAsync(Guid teamId, string name, string? description, WorkflowDefinition definition, IReadOnlyList<WorkflowActivationInput> activations, bool enabled, CancellationToken cancellationToken)
    {
        definition = ExternalTriggerDefinitionSync.Normalize(definition);
        ExternalTriggerDefinitionSync.ValidateSchemas(definition);
        definition = definition with { Inputs = ExternalTriggerInputProjection.Apply(definition.Inputs, definition) };
        EnsureValidDefinition(definition);
        await EnsureActivationRepositoriesHeldAsync(teamId, activations, cancellationToken).ConfigureAwait(false);

        var slug = await DeriveAvailableSlugAsync(teamId, name, cancellationToken).ConfigureAwait(false);

        var workflowId = Guid.NewGuid();
        var definitionJson = JsonSerializer.Serialize(definition, WorkflowJson.Options);
        var now = DateTimeOffset.UtcNow;

        _db.Workflow.Add(new Workflow
        {
            Id = workflowId,
            TeamId = teamId,
            Slug = slug,
            Name = name,
            Description = description,
            DefinitionJson = definitionJson,
            LatestVersion = 1,
            Enabled = enabled
        });

        // Every workflow_version row is a release: hash captures the canonical content,
        // CommittedAt seals the row (DB trigger rejects any later UPDATE/DELETE on a committed
        // row). DefinitionHash drives the replay-integrity check in WorkflowRun.
        _db.WorkflowVersion.Add(new WorkflowVersion
        {
            WorkflowId = workflowId,
            Version = 1,
            DefinitionJson = definitionJson,
            DefinitionHash = DefinitionHash.Compute(definition),
            CommittedAt = now,
            CreatedDate = now,
            CreatedBy = _author.Id ?? Guid.Empty,
        });

        foreach (var activation in activations) _db.WorkflowActivation.Add(BuildActivationRow(workflowId, activation));

        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (IsWorkflowSlugUniqueViolation(ex))
        {
            // Race-loss: a concurrent create derived the same slug before either write landed and
            // uq_workflow_team_slug_active caught the loser. The slug is auto-derived, so the caller
            // just retries the create (the pre-check then yields the next free -N variant).
            throw new InvalidOperationException($"A workflow with slug '{slug}' was created concurrently in this team. Please retry.", ex);
        }

        await _externalTriggers.SyncAsync(workflowId, teamId, definition, _author.Id ?? Guid.Empty, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Workflow created. WorkflowId={WorkflowId} TeamId={TeamId} Slug={Slug} Name={Name} Nodes={NodeCount} Edges={EdgeCount} Activations={ActivationCount} Enabled={Enabled}",
            workflowId, teamId, slug, name, definition.Nodes.Count, definition.Edges.Count, activations.Count, enabled);

        return workflowId;
    }

    public async Task UpdateAsync(Guid workflowId, Guid teamId, string name, string? description, WorkflowDefinition definition, IReadOnlyList<WorkflowActivationInput> activations, CancellationToken cancellationToken)
    {
        definition = ExternalTriggerDefinitionSync.Normalize(definition);
        ExternalTriggerDefinitionSync.ValidateSchemas(definition);
        definition = definition with { Inputs = ExternalTriggerInputProjection.Apply(definition.Inputs, definition) };
        EnsureValidDefinition(definition);
        await EnsureActivationRepositoriesHeldAsync(teamId, activations, cancellationToken).ConfigureAwait(false);

        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM workflow WHERE id = {workflowId} AND team_id = {teamId} FOR UPDATE", cancellationToken).ConfigureAwait(false);
        var workflow = await LoadWorkflowAsync(workflowId, teamId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Workflow {workflowId} not found in team {teamId}.");

        var newVersion = workflow.LatestVersion + 1;
        var definitionJson = JsonSerializer.Serialize(definition, WorkflowJson.Options);

        workflow.Name = name;
        workflow.Description = description;
        workflow.DefinitionJson = definitionJson;
        workflow.LatestVersion = newVersion;

        // Each update creates a new immutable release row. Existing rows are protected by the
        // workflow_version_enforce_immutability trigger; this INSERT is always for a NEW
        // version number (LatestVersion + 1) so the trigger doesn't fire.
        var nowUtc = DateTimeOffset.UtcNow;
        _db.WorkflowVersion.Add(new WorkflowVersion
        {
            WorkflowId = workflowId,
            Version = newVersion,
            DefinitionJson = definitionJson,
            DefinitionHash = DefinitionHash.Compute(definition),
            CommittedAt = nowUtc,
            CreatedDate = nowUtc,
            CreatedBy = _author.Id ?? Guid.Empty,
        });

        await ReplaceActivationsAsync(workflowId, activations, cancellationToken).ConfigureAwait(false);

        await _externalTriggers.SyncAsync(workflowId, teamId, definition, _author.Id ?? Guid.Empty, cancellationToken).ConfigureAwait(false);

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Workflow updated. WorkflowId={WorkflowId} TeamId={TeamId} NewVersion={Version} Nodes={NodeCount} Edges={EdgeCount} Activations={ActivationCount}",
            workflowId, teamId, newVersion, definition.Nodes.Count, definition.Edges.Count, activations.Count);
    }

    public async Task DeleteAsync(Guid workflowId, Guid teamId, CancellationToken cancellationToken)
    {
        var workflow = await LoadWorkflowAsync(workflowId, teamId, cancellationToken).ConfigureAwait(false);
        if (workflow == null) return;

        var now = DateTimeOffset.UtcNow;
        workflow.DeletedDate = now;

        var activations = await _db.WorkflowActivation.Where(a => a.WorkflowId == workflowId && a.DeletedDate == null).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var a in activations) a.DeletedDate = now;

        // Retiring the trigger row is what actually kills the credential: reveal/rotate/rename resolve the slug
        // through workflow_external_trigger alone. The digest and row keep the audit trail; the ciphertext does not
        // outlive the endpoint.
        var triggers = await _db.WorkflowExternalTrigger.Where(t => t.WorkflowId == workflowId && t.DeletedDate == null).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var t in triggers)
        {
            t.DeletedDate = now;
            t.KeyCiphertext = string.Empty;
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Workflow soft-deleted. WorkflowId={WorkflowId} TeamId={TeamId} ActivationsRemoved={ActivationCount} TriggersRemoved={TriggerCount}",
            workflowId, teamId, activations.Count, triggers.Count);
    }

    public async Task SetEnabledAsync(Guid workflowId, Guid teamId, bool enabled, CancellationToken cancellationToken)
    {
        var workflow = await LoadWorkflowAsync(workflowId, teamId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Workflow {workflowId} not found in team {teamId}.");

        var previous = workflow.Enabled;
        workflow.Enabled = enabled;
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (previous != enabled)
        {
            _logger.LogInformation(
                "Workflow enable flag changed. WorkflowId={WorkflowId} TeamId={TeamId} {From} -> {To}",
                workflowId, teamId, previous, enabled);
        }
    }

    public async Task<Guid> RunManuallyAsync(Guid workflowId, Guid teamId, Guid actorUserId, JsonElement? payload, CancellationToken cancellationToken)
    {
        var workflow = await LoadWorkflowAsync(workflowId, teamId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Workflow {workflowId} not found in team {teamId}.");

        var payloadJson = payload?.GetRawText() ?? "{}";

        // Unified run-start through IRunStarter. The manual / replay / webhook paths share one (request + run +
        // run.queued) staging path, varying only by the envelope they hand in — and that staging seam opens the run's
        // WorkSession generically (IWorkSessionService.ResolveForRunAsync), so a manual run needs no session code here.
        var runId = await _runStarter.StartAsync(new RunSourceEnvelope
        {
            TeamId = teamId,
            WorkflowId = workflowId,
            WorkflowVersion = workflow.LatestVersion,
            SourceType = WorkflowRunSourceTypes.Manual,
            ActorType = WorkflowRunActorTypes.User,
            ActorId = actorUserId,
            NormalizedPayloadJson = payloadJson,
            CreatedBy = actorUserId,
        }, cancellationToken).ConfigureAwait(false);

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Dispatch AFTER the command's transaction commits — RunAfterCommitAsync defers into the
        // post-commit drain while a transaction is open (the ICommand path here), so a Hangfire worker
        // can't fetch the job before the workflow_run row is visible (which would CAS-no-op and leave
        // the run stuck until the reconciler). The Pending→Enqueued CAS + the engine's Enqueued→Running
        // CAS still reject any duplicate; the reconciler backstops a dropped dispatch.
        await _postCommit.RunAfterCommitAsync(ct => _runDispatcher.DispatchAsync(runId, ct), cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Workflow manual run queued. WorkflowId={WorkflowId} TeamId={TeamId} RunId={RunId} Version={Version} PayloadSize={PayloadSize}",
            workflowId, teamId, runId, workflow.LatestVersion, payloadJson.Length);

        return runId;
    }

    public async Task<Guid> ReplayRunAsync(Guid originalRunId, Guid teamId, Guid actorUserId, CancellationToken cancellationToken)
    {
        var original = await LoadRunForForkAsync(originalRunId, teamId, cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadVariableSnapshotAsync(originalRunId, cancellationToken).ConfigureAwait(false);

        var replayRunId = await StageForkedRunAsync(original, snapshot, WorkflowRunSourceTypes.Replay, teamId, actorUserId, operationId: null, rerunFromNodeId: null, cancellationToken).ConfigureAwait(false);

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await DispatchAfterCommitAsync(replayRunId, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Workflow run replay queued. OriginalRunId={Original} ReplayRunId={Replay} Snapshot={IsSnapshot} TeamId={Team} SnapshotCount={SnapshotCount}",
            originalRunId, replayRunId, original.WorkflowId is null, teamId, snapshot.Count);

        return replayRunId;
    }

    public async Task<Guid> RerunFromNodeAsync(Guid originalRunId, string fromNodeId, Guid teamId, Guid actorUserId, CancellationToken cancellationToken)
    {
        var original = await LoadRunForForkAsync(originalRunId, teamId, cancellationToken).ConfigureAwait(false);

        // Plan over the EXACT definition the original ran (snapshot inline JSON or the pinned authored version) —
        // never today's LatestVersion — so the re-run closure + the pre-seed set match what actually executed.
        var definition = await LoadOriginalDefinitionAsync(original, cancellationToken).ConfigureAwait(false);
        var plan = Rerun.RerunFromNodePlanner.Plan(definition, fromNodeId);

        // Fail-closed, ALL before any write. (a) no UNSUPPORTED node may be in the re-run closure — a
        // suspendable agent/subworkflow/supervisor node or a Map/Loop/Try container (re-running those isn't
        // supported yet); a side-effecting node IS allowed (the engine approval-gates it at runtime, D7-3);
        // (b) every KEPT (reused) node must have settled cleanly in the original so there is an output to carry.
        EnsureNoUnsupportedNodeInClosure(definition, plan);
        var keptToSeed = await ResolveReusableKeptCellsAsync(originalRunId, definition, plan, cancellationToken).ConfigureAwait(false);

        var snapshot = await LoadVariableSnapshotAsync(originalRunId, cancellationToken).ConfigureAwait(false);

        var rerunRunId = await StageForkedRunAsync(original, snapshot, WorkflowRunSourceTypes.Rerun, teamId, actorUserId, operationId: null, rerunFromNodeId: fromNodeId, cancellationToken).ConfigureAwait(false);

        // Pre-seed the kept (reused) upstream cells onto the fork; the engine's RehydrateFromLedger then settles
        // them and the frontier resumes at fromNode. The sentinel (empty original snapshot) forces the replay
        // scope path. All these writes land in the command's ambient transaction; dispatch fires post-commit.
        await _cellSeeder.SeedKeptCellsAsync(originalRunId, rerunRunId, keptToSeed, writeEmptySnapshotSentinel: snapshot.Count == 0, cancellationToken).ConfigureAwait(false);

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await DispatchAfterCommitAsync(rerunRunId, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Workflow run rerun-from-node queued. OriginalRunId={Original} RerunRunId={Rerun} FromNode={FromNode} ReRun={ReRunCount} Reused={ReusedCount} Snapshot={IsSnapshot} TeamId={Team}",
            originalRunId, rerunRunId, fromNodeId, plan.ReRunNodeIds.Count, keptToSeed.Count, original.WorkflowId is null, teamId);

        return rerunRunId;
    }

    /// <summary>Re-run a SINGLE map branch — the <c>|branchIndices| == 1</c> degenerate case of <see cref="RerunMapBranchesAsync"/>.</summary>
    public Task<Guid> RerunMapBranchAsync(Guid originalRunId, string mapNodeId, int branchIndex, Guid teamId, Guid actorUserId, Guid? operationId, CancellationToken cancellationToken) =>
        RerunMapBranchesAsync(originalRunId, mapNodeId, new HashSet<int> { branchIndex }, teamId, actorUserId, operationId, cancellationToken);

    /// <summary>
    /// Re-run a SET of a top-level map's branches in ONE forked run: the chosen branches re-run fresh while every OTHER
    /// (reusable) sibling is REPLAYED from the original's ledger, then the map re-enters and re-aggregates over the mix.
    /// This is the single generic primitive both "rerun this branch" (a singleton) and "rerun these branches" compose
    /// from — never a second rerun path; one fork per call (never N forks looped over the set).
    /// </summary>
    public async Task<Guid> RerunMapBranchesAsync(Guid originalRunId, string mapNodeId, IReadOnlySet<int> branchIndices, Guid teamId, Guid actorUserId, Guid? operationId, CancellationToken cancellationToken)
    {
        var original = await LoadRunForForkAsync(originalRunId, teamId, cancellationToken).ConfigureAwait(false);
        var definition = await LoadOriginalDefinitionAsync(original, cancellationToken).ConfigureAwait(false);

        // Fail-closed, ALL before any write. (1) the target must be a TOP-LEVEL flow.map; (2) its body must be
        // re-runnable per the D7-5 allowlist (pure + purely-side-effecting [D7-3-gated] + agent.run [re-stage];
        // refuse other-suspendable / both-flagged / nested-container); (3) the original map must have reached a TERMINAL
        // AGGREGATE — Success OR a terminate-mode Failure (a Failure map provably has no parked sibling, so the clean
        // siblings replay and the failed siblings re-settle-as-failed via the TrySettleBranch Terminate arm; null /
        // Suspended / Running → refuse); (4) every requested branch index must be within the original fan-out. The plan
        // re-runs FROM the map (so it re-enters + its downstream synthesizer re-runs); the gate exempts ONLY this map
        // from the container refusal.
        EnsureTargetIsTopLevelMap(definition, mapNodeId);
        EnsureMapItemsReplayDeterministic(definition, mapNodeId);
        EnsureBranchBodyIsRerunnable(definition, mapNodeId);

        var plan = Rerun.RerunFromNodePlanner.Plan(definition, mapNodeId);
        EnsureNoUnsupportedNodeInClosure(definition, plan, exemptMapId: mapNodeId);

        await EnsureOriginalMapRerunnableAsync(originalRunId, mapNodeId, cancellationToken).ConfigureAwait(false);
        var branchCount = await ResolveOriginalBranchCountAsync(originalRunId, mapNodeId, cancellationToken).ConfigureAwait(false);
        EnsureBranchIndicesInRange(branchIndices, branchCount, mapNodeId);

        // The map is the re-run root, so it + its downstream are RE-RUN; everything upstream is KEPT (incl. the
        // node binding the map's items — guaranteeing the fork re-resolves the SAME element array, so the seeded
        // sibling indices align). Seed the kept upstream (D7-2) + every NON-chosen sibling branch cell.
        var keptToSeed = await ResolveReusableKeptCellsAsync(originalRunId, definition, plan, cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadVariableSnapshotAsync(originalRunId, cancellationToken).ConfigureAwait(false);

        var rerunRunId = await StageForkedRunAsync(original, snapshot, WorkflowRunSourceTypes.Rerun, teamId, actorUserId, operationId, rerunFromNodeId: mapNodeId, cancellationToken).ConfigureAwait(false);

        // Idempotency dedup hit: a fork carrying this operationId already committed (a double-submit / HTTP retry).
        // The staging returned Guid.Empty WITHOUT touching the ledger — return the PRIOR fork's id, never a second
        // fork and never re-seeded/re-dispatched side effects. Reachable only when operationId is set (else no key →
        // no unique constraint → never Guid.Empty), so the !.Value is safe.
        if (rerunRunId == Guid.Empty)
            return await ResolveDedupedForkAsync(operationId!.Value, teamId, cancellationToken).ConfigureAwait(false);

        // Acquire the active-rerun lease (one row per branch) AFTER the OperationId dedup short-circuit — so a
        // same-token retry returns the prior fork above and never trips the lease — and BEFORE seeding. A concurrent
        // DISTINCT-operation rerun whose branch set overlaps an in-flight one loses the lease insert on 23505 →
        // RerunAlreadyInProgressException, whose throw rolls back THIS fork with the command transaction.
        await AcquireRerunLeaseAsync(originalRunId, mapNodeId, branchIndices, rerunRunId, teamId, cancellationToken).ConfigureAwait(false);

        await _cellSeeder.SeedKeptCellsAsync(originalRunId, rerunRunId, keptToSeed, writeEmptySnapshotSentinel: snapshot.Count == 0, cancellationToken).ConfigureAwait(false);
        await _cellSeeder.SeedSiblingBranchCellsAsync(originalRunId, rerunRunId, mapNodeId, branchIndices, branchCount, cancellationToken).ConfigureAwait(false);

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await DispatchAfterCommitAsync(rerunRunId, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Workflow map-branch rerun queued. OriginalRunId={Original} RerunRunId={Rerun} Map={Map} Branches={Branches}/{BranchCount} Reused={ReusedCount} Snapshot={IsSnapshot} TeamId={Team}",
            originalRunId, rerunRunId, mapNodeId, string.Join(",", branchIndices.OrderBy(i => i)), branchCount, keptToSeed.Count, original.WorkflowId is null, teamId);

        return rerunRunId;
    }

    /// <summary>Gate: <paramref name="mapNodeId"/> must resolve to a TOP-LEVEL (ParentId==null) node whose manifest Kind is Map. Else 400.</summary>
    private void EnsureTargetIsTopLevelMap(WorkflowDefinition definition, string mapNodeId)
    {
        var node = definition.Nodes.FirstOrDefault(n => n.Id == mapNodeId)
            ?? throw new RerunTargetNotFoundException($"Map node '{mapNodeId}' not found in the run's definition.");

        if (node.ParentId != null)
            throw new RerunTargetNotFoundException($"Node '{mapNodeId}' is inside a container; only a top-level map's branch can be re-run.");

        if (!_nodeRegistry.Contains(node.TypeKey) || _nodeRegistry.Resolve(node.TypeKey).Manifest.Kind != NodeKind.Map)
            throw new RerunTargetNotFoundException($"Node '{mapNodeId}' is not a map; map-branch rerun requires a flow.map target.");
    }

    // The map's items binding re-resolves at execution time from scope. On a fork, BuildScopeForReplay FREEZES
    // trigger.* + plain wf/team + upstream node outputs (all KEPT+seeded), but RE-RESOLVES project.* and
    // secret-typed wf/team LIVE (project is never snapshotted; secrets honour rotation). If the map's items bind
    // to a live-re-resolved scope, an operator editing that variable between runs would change the branch space
    // — and the seeded siblings (indexed by the ORIGINAL fan-out) would misalign with the fork's elements →
    // silent wrong-element attribution. So sibling reuse is sound ONLY when items resolve from a frozen/kept
    // source (trigger / upstream node output / a literal array). Refuse the live-re-resolved scopes, fail-closed.
    private static readonly Regex LiveReResolvedItemsScope = new(@"\{\{\s*(project|wf|team|sys)\.", RegexOptions.Compiled);

    /// <summary>Gate: refuse when the map's <c>items</c> bind to a scope that re-resolves live on replay (project / wf /
    /// team / sys) — the branch space could differ on rerun, making sibling reuse unsound. A literal array or a
    /// trigger / upstream-node binding is frozen-or-kept and deterministic, so it is allowed.</summary>
    private static void EnsureMapItemsReplayDeterministic(WorkflowDefinition definition, string mapNodeId)
    {
        var mapNode = definition.Nodes.First(n => n.Id == mapNodeId);   // existence already enforced by EnsureTargetIsTopLevelMap

        if (mapNode.Inputs.ValueKind != JsonValueKind.Object
            || !mapNode.Inputs.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.String)
            return;   // a literal array / absent items is frozen in the definition → deterministic on replay

        if (LiveReResolvedItemsScope.IsMatch(items.GetString() ?? string.Empty))
            throw new RerunUpstreamNotReusableException(
                $"Map '{mapNodeId}' binds its items to a variable scope (project / wf / team / sys) that is re-resolved live on replay; the branch space could differ on rerun, so reusing the sibling branches would be unsound. Replay the whole run instead.");
    }

    /// <summary>Gate (D7-5): a re-run map branch body may contain — pure compute/read nodes; a PURELY side-effecting
    /// node (IsSideEffecting &amp;&amp; !CanSuspend, which parks on the D7-3 approval gate at runtime: approve → fire once /
    /// reject → skip); and an <c>agent.run</c> node (CanSuspend &amp;&amp; IsRerunnableWhenSuspendable, which re-stages a fresh
    /// AgentRun with NO human gate). It REFUSES — any OTHER suspendable node (wait_* strand the fork, subworkflow forks
    /// an ungated child closure, supervisor has a distinct per-turn shape, sleep unanalyzed); a node that is BOTH
    /// side-effecting AND suspendable (chat.post_message — the gate cannot compose with the node's own post-then-suspend);
    /// and a nested container (Map/Loop/Try — separate hard problem). The fail-closed allowlist lives in
    /// <see cref="Rerun.RerunBranchBodyPolicy"/>; this scans the DIRECT body subgraph (ParentId == mapNodeId).</summary>
    private void EnsureBranchBodyIsRerunnable(WorkflowDefinition definition, string mapNodeId)
    {
        // LOAD-BEARING: the one-level ParentId==mapNodeId scan is COMPLETE only because the policy refuses every direct
        // Map/Loop/Try (the only nesting mechanism) — no descendant of an admitted body can exist. A future
        // nested-container lift MUST add recursion here before the policy drops its container arm.
        // An unregistered TypeKey (a since-removed plugin in a frozen snapshot def) is fail-closed REFUSED, not a
        // 500: we can't prove it safe to re-run, so it joins the blocked list and surfaces the typed 422.
        var blocked = definition.Nodes
            .Where(n => n.ParentId == mapNodeId)
            .Where(n => !_nodeRegistry.Contains(n.TypeKey) || Rerun.RerunBranchBodyPolicy.IsRefusedAsBranchBody(_nodeRegistry.Resolve(n.TypeKey).Manifest))
            .Select(n => n.Id)
            .OrderBy(id => id)
            .ToList();

        if (blocked.Count > 0) throw new RerunBlockedByUnsupportedNodeException(blocked);
    }

    /// <summary>Gate: the original map must have reached a TERMINAL AGGREGATE — Success (every branch settled clean) OR
    /// Failure (a terminate-mode branch failure). A Failure map is reusable because the engine re-suspends while any
    /// branch is parked and only fails once suspended==0 (so a Failure map provably has NO parked/running sibling): the
    /// clean siblings replay and the failed siblings are re-settled-as-failed by the <c>TrySettleBranch</c> Terminate arm
    /// (this gate is sound ONLY co-shipped with that arm). A null (never ran) / Suspended / Running / Pending map has no
    /// clean aggregate to reuse → 422. A binding / ceiling / nesting failure throws BEFORE fan-out, leaving zero
    /// <c>"&lt;mapId&gt;#&lt;i&gt;"</c> rows → <see cref="ResolveOriginalBranchCountAsync"/> returns 0 →
    /// <see cref="EnsureBranchIndicesInRange"/> fail-closed-rejects every index, so a map-own failure can't reach a rerun.</summary>
    private async Task EnsureOriginalMapRerunnableAsync(Guid originalRunId, string mapNodeId, CancellationToken cancellationToken)
    {
        var status = await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => n.RunId == originalRunId && n.NodeId == mapNodeId && n.IterationKey == WorkflowIterationKeys.TopLevel)
            .Select(n => (NodeStatus?)n.Status)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (status is not (NodeStatus.Success or NodeStatus.Failure))
            throw new RerunUpstreamNotReusableException(
                $"Cannot re-run a branch of map '{mapNodeId}': it did not reach a terminal aggregate in run {originalRunId} (status {status?.ToString() ?? "never ran"}). Replay the whole run instead.");
    }

    /// <summary>The number of branches the original map fanned out over = the count of DISTINCT direct branch keys
    /// (<c>"&lt;mapId&gt;#&lt;i&gt;"</c>, integer i, no nested '/'). Branches are contiguous 0..N-1, so the distinct count is N.</summary>
    private async Task<int> ResolveOriginalBranchCountAsync(Guid originalRunId, string mapNodeId, CancellationToken cancellationToken)
    {
        var prefix = $"{mapNodeId}#";
        var keys = await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => n.RunId == originalRunId && n.IterationKey.StartsWith(prefix))
            .Select(n => n.IterationKey)
            .Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // Keep only DIRECT branch keys "<mapId>#<int>" (a nested descendant has "<mapId>#<i>/<inner>#<j>").
        var directIndices = new HashSet<int>();
        foreach (var key in keys)
        {
            var rest = key[prefix.Length..];
            if (!rest.Contains('/') && int.TryParse(rest, out var i) && i >= 0) directIndices.Add(i);
        }

        return directIndices.Count;
    }

    private static void EnsureBranchIndicesInRange(IReadOnlySet<int> branchIndices, int branchCount, string mapNodeId)
    {
        if (branchIndices.Count == 0)
            throw new RerunTargetNotFoundException($"No branch was specified to re-run for map '{mapNodeId}'.");

        foreach (var branchIndex in branchIndices)
            if (branchIndex < 0 || branchIndex >= branchCount)
                throw new RerunTargetNotFoundException(
                    $"Branch index {branchIndex} is out of range for map '{mapNodeId}' (the original fanned out over {branchCount} branch(es), valid indices 0..{branchCount - 1}).");
    }

    // ── Fork helpers — shared by replay + rerun (both fork a NEW run from the original; never mutate it) ──

    /// <summary>Load the original run (with its request) verifying team ownership; phantom / cross-team conflate to KeyNotFound (404).</summary>
    private async Task<WorkflowRun> LoadRunForForkAsync(Guid originalRunId, Guid teamId, CancellationToken cancellationToken) =>
        await _db.WorkflowRun.AsNoTracking()
            .Include(r => r.RunRequest)
            .Where(r => r.Id == originalRunId && r.TeamId == teamId)
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"WorkflowRun {originalRunId} not found in team {teamId}.");

    private async Task<List<WorkflowRunVariable>> LoadVariableSnapshotAsync(Guid runId, CancellationToken cancellationToken) =>
        await _db.WorkflowRunVariable.AsNoTracking().Where(v => v.RunId == runId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Stage a forked run from the original + clone its variable snapshot — STAGE-ONLY (caller saves + dispatches).
    /// The ONLY thing that differs by source is the definition: an authored run re-pins (WorkflowId, Version); a
    /// snapshot run carries its frozen definition inline (no re-validate/re-freeze — the engine's tamper-check
    /// passes because the hash travels with it). The cloned snapshot makes the engine take the REPLAY scope path
    /// (frozen plains + re-resolved secrets). Lineage (ParentRunId + causation) is stamped for both.
    /// </summary>
    private async Task<Guid> StageForkedRunAsync(WorkflowRun original, List<WorkflowRunVariable> snapshot, string sourceType, Guid teamId, Guid actorUserId, Guid? operationId, string? rerunFromNodeId, CancellationToken cancellationToken)
    {
        // A fork RIDES the parent's session — the SAME thread, consuming NO new turn (Correction 1): inherit the
        // parent's SessionId with a NULL TurnIndex, so a replay/rerun attaches to the timeline via ParentRunId and
        // never bumps the turn ordinal. A session-less parent ⇒ null ⇒ a session-less fork (byte-identical).
        var inheritedSession = original.SessionId is { } parentSessionId
            ? new SessionAssignment { SessionId = parentSessionId, TurnIndex = null }
            : null;

        // The client-minted idempotency token, ONLY when supplied — Replay / RerunFromNode pass operationId=null so
        // their request rows carry a NULL key (the partial unique index ignores nulls), staying byte-identical. A
        // duplicate submit reuses the same key → the starter raises 23505 → returns Guid.Empty (the dedup signal).
        var idempotencyKey = operationId?.ToString();

        // The lineage ROOT the fork inherits — the original's own root, or the original itself if it IS the root (a
        // first-time run). Every fork of a fork keeps the SAME root, so the whole chain collapses to one Runs-index entry.
        var rootRunId = original.RootRunId ?? original.Id;

        // A fork re-runs with the original's EXACT inputs, sealed again as any new row is: a previous-version worker may
        // execute the fork, so while one is live the copy is written exact rather than handing it the masked column.
        var payload = _sealer.SealCopy(original.RunRequest?.NormalizedPayloadJson ?? "{}", original.RunRequest?.SealedPayloadCiphertext);

        Guid forkRunId;
        if (original.WorkflowId is null)
            forkRunId = await _snapshotStarter.StageReplayFromSnapshotAsync(
                original.DefinitionSnapshotJson ?? throw new InvalidOperationException($"Snapshot run {original.Id} has no inline definition to fork."),
                original.DefinitionSnapshotHash ?? string.Empty,
                teamId, actorUserId, payload.PublicJson, sourceType,
                parentRunId: original.Id, rootRunId: rootRunId, rerunFromNodeId: rerunFromNodeId, causationRequestId: original.RunRequestId,
                original.ScopeRepositoryIds, original.ScopeProjectIds, original.ProjectionKind,
                session: inheritedSession, idempotencyKey: idempotencyKey, cancellationToken).ConfigureAwait(false);
        else
            forkRunId = await _runStarter.StartAsync(new RunSourceEnvelope
            {
                TeamId = teamId,
                WorkflowId = original.WorkflowId.Value,
                WorkflowVersion = original.WorkflowVersion!.Value,
                SourceType = sourceType,
                ActorType = WorkflowRunActorTypes.User,
                ActorId = actorUserId,
                NormalizedPayloadJson = payload.PublicJson,
                SealedPayloadCiphertext = payload.Ciphertext,
                CreatedBy = actorUserId,
                CausationRequestId = original.RunRequestId,
                ParentRunId = original.Id,
                RootRunId = rootRunId,
                RerunFromNodeId = rerunFromNodeId,
                ReleaseHashAtRun = original.ReleaseHashAtRun,
                Session = inheritedSession,
                IdempotencyKey = idempotencyKey,
            }, cancellationToken).ConfigureAwait(false);

        // Dedup hit: the starter found a committed request with this key and rolled its own insert back to Guid.Empty.
        // Surface it verbatim WITHOUT staging the variable snapshot — the caller returns the prior fork id untouched.
        if (forkRunId == Guid.Empty) return Guid.Empty;

        var now = DateTimeOffset.UtcNow;
        foreach (var s in snapshot)
            _db.WorkflowRunVariable.Add(new WorkflowRunVariable
            {
                Id = Guid.NewGuid(),
                RunId = forkRunId,
                Scope = s.Scope,
                Name = s.Name,
                ValueType = s.ValueType,
                ValuePlain = s.ValuePlain,
                CapturedAt = now,
            });

        return forkRunId;
    }

    /// <summary>
    /// Resolve the fork a prior submit of this <paramref name="operationId"/> already created — the idempotent
    /// answer to a double-submit / HTTP retry. The starter's 23505 proves a committed request carries this key, so
    /// the join is guaranteed to find exactly one run (team-scoped, defence-in-depth). A miss is a contract breach
    /// (the key vanished between the conflict and this read) — fail loud rather than return Guid.Empty as a "new" run.
    /// </summary>
    private async Task<Guid> ResolveDedupedForkAsync(Guid operationId, Guid teamId, CancellationToken cancellationToken)
    {
        var key = operationId.ToString();

        var priorForkId = await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.TeamId == teamId && r.RunRequest.IdempotencyKey == key)
            .Select(r => r.Id)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (priorForkId == Guid.Empty)
            throw new InvalidOperationException($"Rerun dedup hit for operation {operationId} but its prior fork was not found.");

        _logger.LogInformation("Workflow map-branch rerun deduplicated by operation id — returning the prior fork. OperationId={OperationId} ForkRunId={Fork} TeamId={Team}", operationId, priorForkId, teamId);

        return priorForkId;
    }

    /// <summary>
    /// Claim the active-rerun lease for every re-run branch (one in_progress row, keyed to the fork). The flush is
    /// forced HERE — not deferred to the command's outer SaveChanges — so the partial-unique 23505 (a concurrent
    /// rerun already holds an OVERLAPPING branch) is catchable and translatable to the typed
    /// <see cref="RerunAlreadyInProgressException"/>; throwing rolls the just-staged fork back with the command
    /// transaction. The EF per-SaveChanges savepoint inside that transaction keeps the 23505 from poisoning it.
    /// </summary>
    private async Task AcquireRerunLeaseAsync(Guid originalRunId, string mapNodeId, IReadOnlySet<int> branchIndices, Guid forkRunId, Guid teamId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;

        foreach (var branchIndex in branchIndices)
            _db.WorkflowRerunLease.Add(new WorkflowRerunLease
            {
                Id = Guid.NewGuid(),
                OriginalRunId = originalRunId,
                MapNodeId = mapNodeId,
                BranchIndex = branchIndex,
                ForkRunId = forkRunId,
                TeamId = teamId,
                Status = RerunLeaseStatuses.InProgress,
                CreatedAt = now,
            });

        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            throw new RerunAlreadyInProgressException(originalRunId, mapNodeId, branchIndices.OrderBy(i => i).ToList());
        }
    }

    /// <summary>
    /// Dispatch after the (transactional) commit, mirroring RunManuallyAsync — the command pipeline's
    /// TransactionalBehavior owns the commit, so RunAfterCommitAsync fires the dispatch only once the run's rows
    /// (and a rerun's pre-seeded cells) are durable; a worker can never pick up the run before then. The
    /// reconciler backstops a dropped dispatch.
    /// </summary>
    private async Task DispatchAfterCommitAsync(Guid runId, CancellationToken cancellationToken) =>
        await _postCommit.RunAfterCommitAsync(ct => _runDispatcher.DispatchAsync(runId, ct), cancellationToken).ConfigureAwait(false);

    /// <summary>Deserialize the EXACT definition the original ran — a snapshot run's inline frozen JSON, or an authored run's pinned version JSON. Mirrors the engine's definition-source fork.</summary>
    private async Task<WorkflowDefinition> LoadOriginalDefinitionAsync(WorkflowRun original, CancellationToken cancellationToken)
    {
        var json = original.WorkflowId is null
            ? original.DefinitionSnapshotJson ?? throw new InvalidOperationException($"Snapshot run {original.Id} has no inline definition.")
            : (await _db.WorkflowVersion.AsNoTracking().SingleAsync(v => v.WorkflowId == original.WorkflowId && v.Version == original.WorkflowVersion, cancellationToken).ConfigureAwait(false)).DefinitionJson;

        return System.Text.Json.JsonSerializer.Deserialize<WorkflowDefinition>(json, WorkflowJson.Options)
            ?? throw new InvalidOperationException($"Run {original.Id} has an empty definition.");
    }

    /// <summary>
    /// FAIL-CLOSED rerun-capability gate: a re-run node whose re-execution isn't supported yet is refused —
    /// a SUSPENDABLE node that did NOT opt in (<c>CanSuspend</c> &amp;&amp; !<c>IsRerunnableWhenSuspendable</c> —
    /// supervisor / flow.wait_* (approval/callback/action, which re-stage a wait that STRANDS because no external party
    /// re-issues the signal) / decision (re-prompts a human or self-wakes to a stale default — not a faithful re-stage) /
    /// chat.post_message with waitForResponse) or a CONTAINER (a Map/Loop/Try, which would re-run its whole body).
    /// agent.run, flow.subworkflow and flow.sleep OPT IN (IsRerunnableWhenSuspendable) and re-stage a fresh agent run /
    /// child / timer, so they are admitted. A purely SIDE-EFFECTING node (IsSideEffecting but not
    /// CanSuspend) is NOT refused here: the engine approval-gates it at runtime (D7-3); a node that is BOTH
    /// side-effecting and suspendable is refused via the CanSuspend arm (fail-closed wins). A node UPSTREAM
    /// (kept + reused, never re-executed) is always fine; only the re-run closure is scanned.
    /// </summary>
    private void EnsureNoUnsupportedNodeInClosure(WorkflowDefinition definition, RerunPlan plan, string? exemptMapId = null)
    {
        var typeByNode = definition.Nodes.ToDictionary(n => n.Id, n => n.TypeKey);

        var blocked = plan.ReRunNodeIds
            .Where(id => typeByNode.TryGetValue(id, out var typeKey) && (!_nodeRegistry.Contains(typeKey) || IsRerunUnsupported(_nodeRegistry.Resolve(typeKey).Manifest, id, exemptMapId)))
            .OrderBy(id => id)
            .ToList();

        if (blocked.Count > 0) throw new RerunBlockedByUnsupportedNodeException(blocked);
    }

    /// <summary><paramref name="exemptMapId"/> (D7-4) exempts EXACTLY that one map id from the container arm — it is the
    /// rerun-by-branch target, which re-enters + replays its siblings. Every OTHER map, every Loop/Try, and every
    /// suspendable node stays refused (fail-closed). The from-node path passes null → no exemption. Delegates to the
    /// generic <see cref="Rerun.RerunDispositions"/> seam (byte-identical to the prior CanSuspend/Map/Loop/Try disjunction).</summary>
    private static bool IsRerunUnsupported(NodeManifest manifest, string nodeId, string? exemptMapId) =>
        !Rerun.RerunDispositions.Admits(manifest, Rerun.RerunContext.FromNodeRoot, nodeId, exemptMapId);

    /// <summary>
    /// The kept (reused) top-level cells to pre-seed = the plan's KEPT set intersected with the original's
    /// actually-settled cells. A kept node that settled cleanly (Success / Skipped / Failure-with-error-edge) is
    /// reused; a kept node that did NOT settle cleanly (Running / Failure-without-error-edge) is a hard refuse —
    /// there is no reusable outcome. A kept node with NO cell never ran in the original (a dead branch); it is
    /// neither seeded nor refused — the engine re-skips it via edge-liveness from the reused routing hints.
    /// </summary>
    private async Task<IReadOnlySet<string>> ResolveReusableKeptCellsAsync(Guid originalRunId, WorkflowDefinition definition, RerunPlan plan, CancellationToken cancellationToken)
    {
        if (plan.KeptNodeIds.Count == 0) return plan.KeptNodeIds;

        var cells = await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => n.RunId == originalRunId && n.IterationKey == WorkflowIterationKeys.TopLevel && plan.KeptNodeIds.Contains(n.NodeId))
            .ToDictionaryAsync(n => n.NodeId, cancellationToken).ConfigureAwait(false);

        var seed = new HashSet<string>();
        foreach (var keptId in plan.KeptNodeIds)
        {
            if (!cells.TryGetValue(keptId, out var cell)) continue;   // never ran (dead branch) — engine re-skips

            var reusable = cell.Status is NodeStatus.Success or NodeStatus.Skipped
                || (cell.Status == NodeStatus.Failure && definition.Edges.Any(e => e.From == keptId && e.SourceHandle == WorkflowHandles.Error));

            if (!reusable)
                throw new RerunUpstreamNotReusableException(
                    $"Cannot reuse upstream node '{keptId}': it did not complete reusably in run {originalRunId} (status {cell.Status}). Re-run from an earlier node, or replay the whole run.");

            seed.Add(keptId);
        }

        return seed;
    }

    public async Task<bool> ApproveRunAsync(Guid runId, Guid teamId, Guid actorUserId, bool approved, string? comment, CancellationToken cancellationToken)
    {
        // Tenancy — the run's workflow must belong to the caller's team (404 conflated with not-yours).
        var exists = await _db.WorkflowRun
            .AnyAsync(r => r.Id == runId && r.TeamId == teamId, cancellationToken).ConfigureAwait(false);
        if (!exists) throw new KeyNotFoundException($"WorkflowRun {runId} not found in team {teamId}.");

        // Resolve the run's pending Approval wait — the OLDEST one, so two parallel approvals resolve
        // deterministically one click at a time and this run-level approve never collapses a sibling
        // approval / callback / timer wait. Approving a run parked only on a timer / callback, or one
        // that isn't suspended, finds no approval wait → no-op (the resume CAS would also reject it).
        var approvalWaitId = await _db.WorkflowRunWait
            .Where(w => w.RunId == runId && w.Status == WorkflowWaitStatuses.Pending && w.WaitKind == WorkflowWaitKinds.Approval)
            .OrderBy(w => w.CreatedAt)
            .Select(w => (Guid?)w.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (approvalWaitId is null) return false;

        var payload = JsonSerializer.Serialize(new
        {
            approved,
            comment = comment ?? string.Empty,
            by = actorUserId.ToString(),
            resumed_at = DateTimeOffset.UtcNow.ToString("o"),
        });

        var resumed = await _resumeService.ResumeWaitAsync(runId, approvalWaitId.Value, payload, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Run approval. RunId={RunId} TeamId={TeamId} Approved={Approved} By={Actor} Resumed={Resumed}",
            runId, teamId, approved, actorUserId, resumed);

        return resumed;
    }

    public async Task<ReissueWaitOutcome> ReissueWaitAsync(Guid runId, Guid waitId, Guid teamId, Guid actorUserId, string? payloadJson, CancellationToken cancellationToken)
    {
        // Tenancy — the wait's run must belong to the caller's team (404 conflated with not-yours / not-found). Load THIS
        // wait (by id, on this run) with its kind + status + cell, so the reissue targets exactly the operator's choice.
        var wait = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => w.Id == waitId && w.RunId == runId && _db.WorkflowRun.Any(r => r.Id == runId && r.TeamId == teamId))
            .Select(w => new { w.WaitKind, w.Status, w.NodeId, w.IterationKey })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (wait is null) throw new KeyNotFoundException($"WorkflowRunWait {waitId} not found on run {runId} in team {teamId}.");

        if (wait.Status != WorkflowWaitStatuses.Pending) return ReissueWaitOutcome.AlreadyResolved;

        if (!WorkflowWaitKinds.IsOperatorReissuable(wait.WaitKind)) return ReissueWaitOutcome.UnsupportedKind;

        // Timer → fire the wake NOW (null → ResumeWaitAsync stamps the standard wake marker, exactly as the scheduled
        // job would); Callback → the operator-supplied body, or an empty object. Then the SAME idempotent resolve-first
        // CAS every real signal uses — a real (late) signal that won the race between our read and here yields false.
        var payload = wait.WaitKind == WorkflowWaitKinds.Timer ? null : (payloadJson ?? "{}");

        var resolved = await _resumeService.ResumeWaitAsync(runId, waitId, payload, cancellationToken).ConfigureAwait(false);

        if (!resolved) return ReissueWaitOutcome.AlreadyResolved;

        await _recordLogger.WaitReissuedAsync(runId, wait.NodeId, wait.IterationKey, wait.WaitKind, waitId, actorUserId, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Workflow wait re-issued by operator. RunId={RunId} WaitId={WaitId} Kind={Kind} By={Actor}", runId, waitId, wait.WaitKind, actorUserId);

        return ReissueWaitOutcome.Reissued;
    }

    public async Task<bool> ContinueRunAsync(Guid runId, Guid teamId, CancellationToken cancellationToken)
    {
        // Tenancy + fail-closed: a foreign / phantom run is a clean 404 (the same KeyNotFoundException ApproveRunAsync
        // throws), never a leak of existence.
        var status = await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.Id == runId && r.TeamId == teamId)
            .Select(r => (WorkflowRunStatus?)r.Status)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (status is null) throw new KeyNotFoundException($"WorkflowRun {runId} not found in team {teamId}.");

        if (await HasFinishedAncestorAsync(runId, cancellationToken).ConfigureAwait(false)) return RefuseContinueUnderFinishedAncestor(runId);

        // Three IN-PLACE continues, all same-run-id revivals (never a fork, unlike replay / rerun-from-node): a STRANDED
        // Suspended run (the reconciler twin), a terminal FAILURE run (re-run the node[s] that halted it, where they
        // died), and a terminal CANCELLED run the operator stopped mid-flight (re-run the frontier the stop interrupted).
        // Success / Running can't continue in place.
        return status.Value switch
        {
            WorkflowRunStatus.Suspended => await ContinueStrandedSuspendedRunAsync(runId, teamId, cancellationToken).ConfigureAwait(false),
            WorkflowRunStatus.Failure => await ContinueFailedRunAsync(runId, teamId, cancellationToken).ConfigureAwait(false),
            WorkflowRunStatus.Cancelled => await ContinueCancelledRunAsync(runId, teamId, cancellationToken).ConfigureAwait(false),
            _ => false,
        };
    }

    /// <summary>
    /// A sub-workflow child whose ancestor has finished is not revived: no one waits for it, the dispatcher would refuse its
    /// re-dispatch, and the reconciler would cancel it — a <c>true</c> here would report a continue that never happens.
    /// </summary>
    private async Task<bool> HasFinishedAncestorAsync(Guid runId, CancellationToken cancellationToken) =>
        await RunAncestry.HasFinishedAncestorAsync(runId, async id => await _db.WorkflowRun.AsNoTracking().Where(r => r.Id == id).Select(r => new RunAncestry.Hop(r.SourceType, r.ParentRunId, r.Status)).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

    private bool RefuseContinueUnderFinishedAncestor(Guid runId)
    {
        _logger.LogWarning("Workflow run {RunId} not continued: it is a sub-workflow child whose parent has finished, so nothing waits for it. Continue the parent instead", runId);
        return false;
    }

    /// <summary>
    /// The user-triggered, single-run twin of the reconciler's stranded-Suspended re-dispatch
    /// (<c>StuckRunReconcilerService.RedispatchStrandedSuspendedAsync</c>) — it drives the EXACT continuation a stranded
    /// run would otherwise wait for the ≤2-min sweep to perform. Only a STRANDED Suspended run (Suspended with NO pending
    /// wait) continues: one still parked on a pending wait (approval / timer / callback) is legitimately waiting and
    /// resumes via /resume or its wait signal, not here. The twins deliberately DIVERGE on a completion-authority park
    /// (P4 durable Park): the reconciler skips it, while this verb is THE re-arbitration channel — the operator fixes
    /// the contract world, continues, and the replayed walk re-arbitrates against the then-current facts (clearing the
    /// park stamp so a re-park is a fresh decision, never a leftover).
    /// </summary>
    private async Task<bool> ContinueStrandedSuspendedRunAsync(Guid runId, Guid teamId, CancellationToken cancellationToken)
    {
        var hasPendingWait = await _db.WorkflowRunWait
            .AnyAsync(w => w.RunId == runId && w.Status == WorkflowWaitStatuses.Pending, cancellationToken).ConfigureAwait(false);

        if (hasPendingWait) return false;

        // CAS Suspended → Pending. 0 rows = the reconciler / a concurrent continue already flipped it → no-op (the
        // dispatcher's own Pending → Enqueued CAS is the final guard against a double-dispatch).
        var flipped = await _db.WorkflowRun
            .Where(r => r.Id == runId && r.TeamId == teamId && r.Status == WorkflowRunStatus.Suspended)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, WorkflowRunStatus.Pending)
                .SetProperty(r => r.CompletionParkedAt, (DateTimeOffset?)null), cancellationToken)
            .ConfigureAwait(false);

        if (flipped == 0) return false;

        // Dispatch AFTER the command's transaction commits (the same post-commit discipline as RunManuallyAsync), so
        // the dispatcher's Pending → Enqueued CAS sees the committed Pending, not a stale Suspended.
        await _postCommit.RunAfterCommitAsync(ct => _runDispatcher.DispatchAsync(runId, ct), cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Workflow run continued by operator. RunId={RunId} TeamId={TeamId}", runId, teamId);

        return true;
    }

    /// <summary>
    /// Revive a terminal FAILURE run IN PLACE (same run id) — the "resume where it died" bridge across the Failure
    /// boundary, the alternative to a forking replay / rerun-from-node. It RESETS the node(s) that halted the run — the
    /// top-level cells that failed WITHOUT an <c>error</c> edge, which is exactly what the engine's rehydrate re-throws
    /// on (an error-edged failure was HANDLED — its branch was taken — so it stays settled and is NOT re-run) — then
    /// flips Failure → Pending and re-dispatches. The reset is a fresh <c>node.started</c>: the latest-record-wins view
    /// projects it to <c>Running</c>, exactly the crash-recovery "Running → re-run" state the engine's rehydrate already
    /// re-executes, so the halting node re-runs while every succeeded upstream cell stays settled + reused and the
    /// never-run downstream runs after. Re-running the halting node is a manual RETRY (it never completed, so its side
    /// effect never fully committed); a succeeded side-effecting node is settled → never re-fired. Returns false when
    /// there is no unhandled failure to reset (e.g. the failure sits behind a handled branch) — use replay / rerun then.
    /// </summary>
    private async Task<bool> ContinueFailedRunAsync(Guid runId, Guid teamId, CancellationToken cancellationToken)
    {
        var run = await _db.WorkflowRun.AsNoTracking().SingleAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        var definition = await LoadOriginalDefinitionAsync(run, cancellationToken).ConfigureAwait(false);

        var failedNodeIds = await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => n.RunId == runId && n.IterationKey == WorkflowIterationKeys.TopLevel && n.Status == NodeStatus.Failure)
            .Select(n => n.NodeId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var toReset = failedNodeIds
            .Where(nodeId => !definition.Edges.Any(e => e.From == nodeId && e.SourceHandle == WorkflowHandles.Error))
            .ToList();

        if (toReset.Count == 0) return false;   // no unhandled failure to re-run in place → the caller falls back to replay / rerun

        if (!await ReviveTerminalRunAsync(runId, teamId, WorkflowRunStatus.Failure, cancellationToken).ConfigureAwait(false)) return false;

        // Reset each halting node so the re-walk RE-RUNS it (view → Running → rehydrate re-executes) instead of
        // re-failing. In the command's transaction with the CAS above, committed together before the post-commit dispatch.
        foreach (var nodeId in toReset)
            await _recordLogger.NodeStartedAsync(runId, nodeId, WorkflowIterationKeys.TopLevel, EmptyNodeBag, EmptyNodeBag, cancellationToken).ConfigureAwait(false);

        await DispatchRevivedRunAfterCommitAsync(runId, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Failed workflow run continued in place by operator. RunId={RunId} TeamId={TeamId} ResetNodes={ResetNodes}", runId, teamId, string.Join(",", toReset));

        return true;
    }

    /// <summary>
    /// Revive a terminal CANCELLED run IN PLACE (same run id) — the Cancelled analogue of <see cref="ContinueFailedRunAsync"/>,
    /// for a run the operator STOPPED mid-flight. A stop trips the walk at its next safe checkpoint and
    /// <c>EnsureRunCancelledAsync</c> flips ONLY the run row, so the node(s) the walk was driving are left FIRED-but-not-
    /// terminal — the one mid-execution stays <c>Running</c> (its agent was torn down), a node parked on a wait stays
    /// <c>Suspended</c> (the stop's teardown closed its wait <c>Discarded</c>, unanswered). The walk's own dedup ("a node
    /// that already fired in any state is skipped") means a plain re-dispatch would SKIP them, so we RESET each interrupted
    /// node with a fresh <c>node.started</c> (the latest-record-wins view projects it to <c>Running</c> — exactly the
    /// crash-recovery "Running → re-run" state the engine's rehydrate re-executes), CAS Cancelled → Pending, and
    /// re-dispatch. The run resumes where the stop hit: every succeeded upstream cell stays settled + reused (never re-run),
    /// each interrupted node re-runs FROM THE START as a manual retry (it never completed, so its side effect never fully
    /// committed), and never-run downstream runs after. An agent step stages a NEW agent run on a fresh conversation — the
    /// interrupted agent's conversation is not continued: the stop cleared its session checkpoint, and the resume lookup
    /// reads only this run's ANCESTORS, never the run itself. A parked step finds no answer on its Discarded wait and parks
    /// again, exactly as a first run would. Returns false (→ the caller falls back to replay / rerun-from-node) when
    /// nothing fired-but-incomplete remains — e.g. a stop that landed exactly on a wave boundary with no node in flight.
    /// </summary>
    private async Task<bool> ContinueCancelledRunAsync(Guid runId, Guid teamId, CancellationToken cancellationToken)
    {
        // The frontier the stop interrupted: TOP-LEVEL nodes that FIRED but did not reach a terminal — Running (mid-
        // execution) or Suspended (parked on a now-cancelled wait). Succeeded/Skipped upstream is reused; a Failure here
        // was already handled (an unhandled one lands the run in Failure, not Cancelled) so it is not the stop's frontier.
        var frontier = await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => n.RunId == runId && n.IterationKey == WorkflowIterationKeys.TopLevel
                        && (n.Status == NodeStatus.Running || n.Status == NodeStatus.Suspended))
            .Select(n => n.NodeId)
            .Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (frontier.Count == 0) return false;   // nothing fired-but-incomplete to resume → the caller falls back to replay / rerun

        if (!await ReviveTerminalRunAsync(runId, teamId, WorkflowRunStatus.Cancelled, cancellationToken).ConfigureAwait(false)) return false;

        // Reset each interrupted node so the re-walk RE-RUNS it (view → Running → rehydrate re-executes) instead of the
        // dedup skipping it as "already fired". In the command's transaction with the CAS above, committed together
        // before the post-commit dispatch — the exact discipline ContinueFailedRunAsync uses.
        foreach (var nodeId in frontier)
            await _recordLogger.NodeStartedAsync(runId, nodeId, WorkflowIterationKeys.TopLevel, EmptyNodeBag, EmptyNodeBag, cancellationToken).ConfigureAwait(false);

        await DispatchRevivedRunAfterCommitAsync(runId, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Cancelled workflow run continued in place by operator. RunId={RunId} TeamId={TeamId} ResumedNodes={ResumedNodes}", runId, teamId, string.Join(",", frontier));

        return true;
    }

    /// <summary>
    /// The revive both in-place continues of a terminal run share, in one transaction (the command's, or its own). First
    /// the CAS: <paramref name="terminal"/> → Pending as a NEW generation, atomically claiming the revive (false = a
    /// concurrent continue / replay already moved it). The bump is the fence: the walk that ended the run — or one the
    /// reconciler gave up on that is still alive — and a stop's post-commit teardown still in flight both carry the old
    /// generation, and lose to it from here on. The finish time and error go in the same statement: the revived run is
    /// live again and they no longer describe it; its next terminal writes its own.
    ///
    /// <para>Then what the ended attempt left pending is closed (<see cref="CloseEndedAttemptAsync"/>). The bump comes
    /// first because it takes the run row's lock: a park, a supervisor decision or spawn wave of the old walk either
    /// committed before it, and the close sees what it staged, or is refused at its own fence on the old generation.
    /// The cancelled agents' side effects — process kills, credential revokes, spend settlement — and the cancels of the
    /// ended attempt's children run once that commit is visible (<see cref="FinishRunningCancelsAsync"/>,
    /// <see cref="CancelEndedAttemptChildrenAsync"/>), ahead of the revived walk's dispatch.</para>
    /// </summary>
    private async Task<bool> ReviveTerminalRunAsync(Guid runId, Guid teamId, WorkflowRunStatus terminal, CancellationToken cancellationToken)
    {
        EndedAttempt ended;

        await using (var transaction = await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false))
        {
            if (!await BumpToNewGenerationAsync(runId, teamId, terminal, cancellationToken).ConfigureAwait(false)) return false;

            ended = await CloseEndedAttemptAsync(runId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await FinishRunningCancelsAsync(ended.RunningAgents, cancellationToken).ConfigureAwait(false);
        await CancelEndedAttemptChildrenAsync(ended.Children, teamId, cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>The revive's CAS: <paramref name="terminal"/> → Pending one generation on, the finish time and error cleared (see <see cref="ReviveTerminalRunAsync"/>).</summary>
    private async Task<bool> BumpToNewGenerationAsync(Guid runId, Guid teamId, WorkflowRunStatus terminal, CancellationToken cancellationToken) =>
        await _db.WorkflowRun
            .Where(r => r.Id == runId && r.TeamId == teamId && r.Status == terminal)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, WorkflowRunStatus.Pending)
                .SetProperty(r => r.Generation, r => r.Generation + 1)
                .SetProperty(r => r.CompletedAt, (DateTimeOffset?)null)
                .SetProperty(r => r.Error, (string?)null), cancellationToken).ConfigureAwait(false) == 1;

    /// <summary>
    /// Close what the ended attempt left, so the revived run starts from the state the stop's teardown — or the engine's
    /// failure cleanup — leaves when it runs first, whether it has run yet or not, and never from less. Every still-Pending
    /// wait goes Discarded: closed unanswered, so its step parks a fresh one instead of the revived walk adopting it (a
    /// re-entered map branch) or re-parking on it (a supervisor's agent barrier). Every agent still Queued or Running is
    /// cancelled: nothing the ended attempt started can be picked up by a worker, reclaimed by the revived supervisor, or
    /// folded onto its tape as still running. A Running agent gets only its row flipped here
    /// (<see cref="IRunningAgentCancellation"/>), and every sub-workflow child still live is read here and cancelled after
    /// commit — whether staged, walking or parked, since the revived walk stages its own and nothing waits for the old one
    /// any more; both are returned for that. A stop's teardown landing afterwards finds nothing of the revived run's: its
    /// close is keyed by the stopped attempt's own agents and children, its run-wide close is fenced on the stopped
    /// generation, and every CAS it takes on what was already cancelled here simply loses — which also makes this the only
    /// kill a Continue after a Failure gets, since that path has no teardown.
    /// </summary>
    private async Task<EndedAttempt> CloseEndedAttemptAsync(Guid runId, CancellationToken cancellationToken)
    {
        var children = await LiveChildRunIdsAsync(runId, cancellationToken).ConfigureAwait(false);

        var waitsDiscarded = await DiscardPendingWaitsAsync(runId, cancellationToken).ConfigureAwait(false);
        var queuedCancelled = await CancelQueuedAgentsAsync(runId, cancellationToken).ConfigureAwait(false);
        var runningCancelled = await CancelRunningAgentRowsAsync(runId, cancellationToken).ConfigureAwait(false);

        if (waitsDiscarded + queuedCancelled + runningCancelled.Count + children.Count > 0)
            _logger.LogInformation("Continue closed what the ended attempt left. RunId={RunId} WaitsDiscarded={WaitsDiscarded} QueuedAgentsCancelled={QueuedAgentsCancelled} RunningAgentsCancelled={RunningAgentsCancelled} ChildrenToCancel={ChildrenToCancel}", runId, waitsDiscarded, queuedCancelled, runningCancelled.Count, children.Count);

        return new EndedAttempt(runningCancelled, children);
    }

    /// <summary>What the revive leaves for after its commit: the Running agents it flipped, and the live sub-workflow children it read.</summary>
    private sealed record EndedAttempt(IReadOnlyList<Guid> RunningAgents, IReadOnlyList<Guid> Children);

    /// <summary>
    /// The run's sub-workflow children not yet finished, read inside the revive's transaction — before the revived walk is
    /// dispatched, so none of them is a child it staged. By parent, not by the run's waits: the engine's failure cleanup or a
    /// stop's teardown may already have closed the wait that named a child still walking.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> LiveChildRunIdsAsync(Guid runId, CancellationToken cancellationToken) =>
        await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.ParentRunId == runId && r.SourceType == WorkflowRunSourceTypes.ChildWorkflow && WorkflowRunState.NonTerminal.Contains(r.Status))
            .OrderBy(r => r.CreatedDate)
            .Select(r => r.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Cancel the ended attempt's children through the full cancel once the revive's commit is visible, so each child's own
    /// teardown kills its agents and cancels its own children in turn; one child's failure strands neither its siblings nor
    /// the Continue. On <see cref="CancellationToken.None"/>, as the running agents' finishes: owed to a revive that has
    /// committed. One whose cancel fails is left to the stuck-run reconciler, which cancels a child no live run waits for.
    /// </summary>
    private async Task CancelEndedAttemptChildrenAsync(IReadOnlyList<Guid> children, Guid teamId, CancellationToken cancellationToken)
    {
        if (children.Count == 0) return;

        await _postCommit.RunAfterCommitAsync(_ => CancelChildRunsAsync(children, teamId, CancellationToken.None), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Close the run's still-Pending waits as Discarded, which no replay reader treats as an answer; returns how many.</summary>
    private async Task<int> DiscardPendingWaitsAsync(Guid runId, CancellationToken cancellationToken) =>
        await _db.WorkflowRunWait
            .Where(w => w.RunId == runId && w.Status == WorkflowWaitStatuses.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, WorkflowWaitStatuses.Discarded).SetProperty(w => w.ResolvedAt, (DateTimeOffset?)DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);

    /// <summary>Cancel the run's still-Queued agent runs through the agent service's Queued-guarded CAS — one a worker claimed a moment ago is Running by then, and <see cref="CancelRunningAgentRowsAsync"/> takes it; returns how many.</summary>
    private async Task<int> CancelQueuedAgentsAsync(Guid runId, CancellationToken cancellationToken)
    {
        var queued = await _db.AgentRun.AsNoTracking().Where(r => r.WorkflowRunId == runId && r.Status == AgentRunStatus.Queued).Select(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

        var cancelled = 0;

        foreach (var agentId in queued)
        {
            if (await _agentRunService.CancelQueuedAsync(agentId, ContinuedRunAgentReason, cancellationToken).ConfigureAwait(false)) cancelled++;
        }

        return cancelled;
    }

    /// <summary>Flip the run's still-Running agent runs to Cancelled with the epoch-fenced CAS alone (the owning worker loses its fence and stops them), in this transaction; returns the ones flipped, whose side effects run after commit.</summary>
    private async Task<IReadOnlyList<Guid>> CancelRunningAgentRowsAsync(Guid runId, CancellationToken cancellationToken)
    {
        var running = await _db.AgentRun.AsNoTracking().Where(r => r.WorkflowRunId == runId && r.Status == AgentRunStatus.Running).OrderBy(r => r.Id).Select(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

        var cancelled = new List<Guid>(running.Count);

        foreach (var agentId in running)
        {
            if (await _runningAgents.CancelRunningRowAsync(agentId, ContinuedRunRunningAgentReason, cancellationToken).ConfigureAwait(false)) cancelled.Add(agentId);
        }

        return cancelled;
    }

    /// <summary>
    /// The rest of each Running cancel the revive flipped — expire its decisions, settle its spend claims, revoke its
    /// credential, close its harness execution, kill its process — once the revive's commit is visible: joined to a
    /// command, after the command commits and ahead of the revived walk's dispatch. Each is its own best-effort action,
    /// so one agent's failed kill neither stops the others' nor fails the Continue that already committed. Each runs on
    /// <see cref="CancellationToken.None"/>, as the stop's teardown does: it is owed to a revive that has committed, and
    /// a request that went away after that commit must not leave a flipped agent with its decisions, spend claims and
    /// harness execution still open.
    /// </summary>
    private async Task FinishRunningCancelsAsync(IReadOnlyList<Guid> runningCancelled, CancellationToken cancellationToken)
    {
        foreach (var agentId in runningCancelled)
            await _postCommit.RunAfterCommitAsync(_ => FinishRunningCancelQuietlyAsync(agentId), cancellationToken).ConfigureAwait(false);
    }

    private async Task FinishRunningCancelQuietlyAsync(Guid agentId)
    {
        try
        {
            await _runningAgents.FinishRunningCancelAsync(agentId, AgentRunAbandonCause.OperatorCancelled, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A continued run's cancelled agent {AgentRunId} could not finish its cancel; its owning worker stops it on its lost fence, and the reconciler's cancelled-agent sweep backs that up", agentId);
        }
    }

    /// <summary>Dispatch the revived run once the Continue's commit is visible, on <see cref="CancellationToken.None"/> like the running agents' kills registered ahead of it: a request that went away after the commit must not leave the continued run Pending with nothing to walk it until the reconciler's sweep.</summary>
    private async Task DispatchRevivedRunAfterCommitAsync(Guid runId, CancellationToken cancellationToken) =>
        await _postCommit.RunAfterCommitAsync(_ => _runDispatcher.DispatchAsync(runId, CancellationToken.None), cancellationToken).ConfigureAwait(false);

    private static readonly IReadOnlyDictionary<string, JsonElement> EmptyNodeBag = new Dictionary<string, JsonElement>();

    public async Task<CancelRunOutcome?> CancelRunAsync(Guid runId, Guid teamId, CancellationToken cancellationToken)
    {
        // Tenancy + fail-closed: read the run's current status only if it's the caller's team. A foreign / phantom
        // run returns null (the controller maps that to 404) — never a silent success, never a leak of existence.
        var current = await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.Id == runId && r.TeamId == teamId)
            .Select(r => new { r.Status, r.Generation })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (current is null) return null;

        // Already terminal → idempotent no-op. Report the existing terminal status so the caller shows "already
        // finished" rather than a spurious cancel.
        if (WorkflowRunState.IsTerminal(current.Status))
            return new CancelRunOutcome { Cancelled = false, Status = current.Status, AgentRunsCancelled = 0 };

        // Status-guarded CAS from ANY non-terminal state → Cancelled (a pure UPDATE, not a tracked save on xmin, so
        // it never races the engine's own heartbeat-driven concurrency). 0 rows = the run reached a terminal state
        // between the read and the flip (the engine completed it, or a concurrent cancel won) → no-op, re-read. Pinned
        // to the generation read with the status, so the teardown below is handed exactly the generation this stopped.
        await using var terminalTransaction = await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false);
        var flipped = await _db.WorkflowRun
            .Where(r => r.Id == runId && r.TeamId == teamId && r.Status == current.Status && r.Generation == current.Generation)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, WorkflowRunStatus.Cancelled)
                // Stopping a parked run ENDS the park, so the stamp goes out with the terminal — the same clearing
                // Continue and the engine's own success / failure terminals perform. Left behind, it outlives the state
                // it describes: the lesson distiller labels a stamped row "Parked" whatever its status, and
                // ActionableSuspendPredicate reads it as a run still awaiting a person.
                .SetProperty(r => r.CompletionParkedAt, (DateTimeOffset?)null)
                .SetProperty(r => r.CompletedAt, (DateTimeOffset?)DateTimeOffset.UtcNow), cancellationToken)
            .ConfigureAwait(false);

        if (flipped == 0) return await ReReadTerminalOutcomeAsync(runId, teamId, cancellationToken).ConfigureAwait(false);

        // The terminal row and matching ledger fact are one commit. Teardown is a recoverable ceremony and runs only
        // after this truth is visible, so a process-kill or child-cleanup failure cannot leave a terminal without tape.
        await _recordLogger.RunCancelledAsync(runId, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        var stopped = await ReadStoppedAttemptAsync(runId, current.Generation, cancellationToken).ConfigureAwait(false);
        await terminalTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        await DeferTeardownAsync(runId, teamId, current.Generation, stopped, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Workflow run cancelled by operator. RunId={RunId} TeamId={TeamId} From={From} BranchAgentsTargeted={BranchAgentsTargeted}", runId, teamId, current.Status, stopped.Agents.Count);

        return new CancelRunOutcome { Cancelled = true, Status = WorkflowRunStatus.Cancelled, AgentRunsCancelled = stopped.Agents.Count };
    }

    /// <summary>
    /// Hand the cancelled run's teardown to the post-commit drain, so both halves of it happen strictly AFTER the
    /// terminal flip is durable — which is what the ceremony has always claimed and, since this method started
    /// joining its caller's transaction, is no longer true of running it inline.
    ///
    /// <para>It is not only a comment: tripping the registry while the flip is uncommitted wakes an engine walk on
    /// this host, whose <c>EnsureRunCancelledAsync</c> does a <c>WHERE Status = Running</c> UPDATE on the very row
    /// this uncommitted transaction holds — so the walk blocks on a different connection while THIS transaction goes
    /// on to write <c>agent_run</c> rows in the kill-wave. That is a cross-connection lock wait with a deadlock
    /// shape, and the process kills the wave performs are in the middle of it.</para>
    ///
    /// <para>With no ambient transaction the drain runs the action immediately, so a direct caller sees the same
    /// synchronous teardown it always did.</para>
    ///
    /// <para>Running after the commit also means a Continue can land before the teardown finishes — or before it
    /// starts. The agents and children the stop ends are therefore the ones <paramref name="stopped"/> captured inside
    /// the flip's own transaction, plus any the old walk staged at the stopped <paramref name="generation"/> since; the
    /// run-wide steps — tripping the walk, closing the remaining waits — check the generation atomically with the read or
    /// write they guard, and do nothing once a Continue has moved it: the waits and the walk live by then are the revived
    /// run's.</para>
    ///
    /// <para>The teardown runs on <see cref="CancellationToken.None"/>, not the token of the request that asked for the
    /// stop: it follows a terminal that has committed, and every step of it is owed to that terminal — a request that
    /// went away (a closed tab, a client timeout) must not strand the run's agents, children or waits half torn down.</para>
    /// </summary>
    private async Task DeferTeardownAsync(Guid runId, Guid teamId, int generation, StoppedAttempt stopped, CancellationToken cancellationToken) =>
        await _postCommit.RunAfterCommitAsync(async _ =>
        {
            // Trip the in-process walk's token so an actively-running engine walk on THIS host stops cooperatively
            // at its next safe checkpoint instead of running every remaining node under CancellationToken.None. A
            // no-op when no walk is running here (a parked run, or one walking on another replica — that one is
            // caught by the engine's wave-boundary status re-read). Skipped once a Continue revived the run: a walk
            // registered here by then is the revived one, and tripping it would stop the run the operator continued.
            await TripStoppedWalkQuietlyAsync(runId, generation).ConfigureAwait(false);

            var agentRunsCancelled = await TearDownCancelledRunAsync(runId, teamId, generation, stopped, CancellationToken.None).ConfigureAwait(false);

            _logger.LogInformation("Workflow run {RunId} teardown complete. AgentRunsCancelled={AgentRunsCancelled}", runId, agentRunsCancelled);
        }, cancellationToken).ConfigureAwait(false);

    /// <summary>Trip the stopped walk unless a Continue revived the run, logging — never throwing — a failure: the teardown after it is still owed, and a walk left untripped still stops at its next wave boundary.</summary>
    private async Task TripStoppedWalkQuietlyAsync(Guid runId, int generation)
    {
        try
        {
            if (await IsStillAtGenerationAsync(runId, generation, CancellationToken.None).ConfigureAwait(false)) _cancellationRegistry.Cancel(runId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tripping the stopped walk of run {RunId} failed; the walk stops at its next wave boundary instead, and the rest of the teardown still runs", runId);
        }
    }

    /// <summary>Whether no Continue has revived the run since the stop at <paramref name="generation"/>.</summary>
    private async Task<bool> IsStillAtGenerationAsync(Guid runId, int generation, CancellationToken cancellationToken) =>
        await _db.WorkflowRun.AsNoTracking().AnyAsync(r => r.Id == runId && r.Generation == generation, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The work a stop at <paramref name="generation"/> ends: the branch agent runs still Queued or Running, and the
    /// sub-workflow children its pending waits staged. Read first inside the flip's own transaction — where the
    /// generation cannot move — so the teardown is handed exactly the stopped attempt's work even when a Continue lands
    /// before it runs; the agent count is also what the caller is told, since the wave itself runs after the commit and
    /// logs what it actually flipped. Read again at teardown time for what the old walk staged after the flip — a read
    /// that finds nothing once a Continue has moved the generation, because by then new work is the revived walk's.
    /// </summary>
    private async Task<StoppedAttempt> ReadStoppedAttemptAsync(Guid runId, int generation, CancellationToken cancellationToken) =>
        new(await LiveBranchAgentsAsync(runId, generation, cancellationToken).ConfigureAwait(false), await StagedChildRunIdsAsync(runId, generation, cancellationToken).ConfigureAwait(false));

    /// <summary>The live branch agent runs of the run, read in the same statement that checks the run is still at <paramref name="generation"/>.</summary>
    private async Task<IReadOnlyList<BranchAgent>> LiveBranchAgentsAsync(Guid runId, int generation, CancellationToken cancellationToken) =>
        await _db.AgentRun.AsNoTracking()
            .Where(r => r.WorkflowRunId == runId && (r.Status == AgentRunStatus.Queued || r.Status == AgentRunStatus.Running)
                && _db.WorkflowRun.Any(p => p.Id == runId && p.Generation == generation))
            .Select(r => new BranchAgent(r.Id, r.Status))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>The child runs the run's pending Subworkflow waits staged (each wait's token is its child run id), read in the same statement that checks the run is still at <paramref name="generation"/>.</summary>
    private async Task<IReadOnlyList<Guid>> StagedChildRunIdsAsync(Guid runId, int generation, CancellationToken cancellationToken)
    {
        var tokens = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => w.RunId == runId && w.WaitKind == WorkflowWaitKinds.Subworkflow && w.Status == WorkflowWaitStatuses.Pending
                && _db.WorkflowRun.Any(r => r.Id == runId && r.Generation == generation))
            .Select(w => w.Token)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return ChildRunIds(tokens);
    }

    /// <summary>A Subworkflow wait's token is its child run id; one that does not parse names no child.</summary>
    private static IReadOnlyList<Guid> ChildRunIds(IEnumerable<string> tokens) =>
        tokens.Select(t => Guid.TryParse(t, out var id) ? id : (Guid?)null).Where(id => id.HasValue).Select(id => id!.Value).ToList();

    /// <summary>A branch agent run the stop ends, with the status it was read in (the kill-wave's first CAS is chosen by it).</summary>
    private sealed record BranchAgent(Guid Id, AgentRunStatus Status);

    /// <summary>The stopped attempt's work: its live branch agents and its staged child runs.</summary>
    private sealed record StoppedAttempt(IReadOnlyList<BranchAgent> Agents, IReadOnlyList<Guid> Children)
    {
        /// <summary>This attempt plus what a later read found; a later read's status is the fresher one.</summary>
        public StoppedAttempt Union(StoppedAttempt later) => new(later.Agents.Concat(Agents).DistinctBy(a => a.Id).ToList(), Children.Union(later.Children).ToList());
    }

    /// <summary>The flip lost the CAS (the run went terminal between read and write). Re-read its now-terminal status as a clean no-op outcome.</summary>
    private async Task<CancelRunOutcome> ReReadTerminalOutcomeAsync(Guid runId, Guid teamId, CancellationToken cancellationToken)
    {
        var status = await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.Id == runId && r.TeamId == teamId)
            .Select(r => r.Status)
            .SingleAsync(cancellationToken).ConfigureAwait(false);

        return new CancelRunOutcome { Cancelled = false, Status = status, AgentRunsCancelled = 0 };
    }

    /// <summary>
    /// Tear down a just-cancelled run: close the waits the stopped attempt's agents and children answer, KILL-WAVE those
    /// branch agent runs (Queued + Running), cancel those sub-workflow children through this same cancel, and close the
    /// run's other still-pending waits so none dangle. The work is the <paramref name="stopped"/> attempt's plus whatever
    /// the old walk staged at the stopped <paramref name="generation"/> since; the run-wide close is fenced on that
    /// generation (see <see cref="DeferTeardownAsync"/>). Returns how many branch agent runs the kill-wave flipped.
    ///
    /// <para>Each step is best-effort on its own (<see cref="TearDownStepAsync{T}"/>), as is each agent's kill and each
    /// child's cancel inside its step: the run is already Cancelled, so one failure never aborts the cancel, and never
    /// costs what comes after it — a failed read or wait close still leaves the kill-wave to run. The reconciler's
    /// parent-run-terminal guard re-cleans an agent run a failure missed, and the stuck-run reconciler cancels a child a
    /// failure left live — staged or started — since no live run waits for it any more.</para>
    ///
    /// <para>Neither wait close waits on a row lock: both skip a wait another transaction holds. That is how a Continue
    /// landing mid-teardown is met — its revive discards every Pending wait of the run in its own transaction and holds
    /// them to its commit, so the teardown never queues behind it, and the two can no longer deadlock over waits each
    /// locks in its own order. A skipped wait is the revive's to close when it commits; one it releases by rolling back
    /// is closed by a later pass (<see cref="CloseWaitsSkippingHeldOnesAsync"/>).</para>
    /// </summary>
    private async Task<int> TearDownCancelledRunAsync(Guid runId, Guid teamId, int generation, StoppedAttempt stopped, CancellationToken cancellationToken)
    {
        var attempt = await TearDownStepAsync(async () => stopped.Union(await ReadStoppedAttemptAsync(runId, generation, cancellationToken).ConfigureAwait(false)), stopped, "read what the stopped walk staged since", runId).ConfigureAwait(false);

        await TearDownStepAsync(() => CloseStoppedAttemptWaitsAsync(runId, attempt, cancellationToken), "close the stopped attempt's waits", runId).ConfigureAwait(false);

        var agentRunsCancelled = await TearDownStepAsync(() => KillWaveBranchAgentsAsync(attempt.Agents, cancellationToken), 0, "kill the stopped attempt's agents", runId).ConfigureAwait(false);

        await TearDownStepAsync(() => CancelChildRunsAsync(attempt.Children, teamId, cancellationToken), "cancel the stopped attempt's children", runId).ConfigureAwait(false);

        await TearDownStepAsync(() => CancelPendingWaitsAsync(runId, generation, cancellationToken), "close the run's remaining waits", runId).ConfigureAwait(false);

        return agentRunsCancelled;
    }

    /// <summary>One best-effort teardown step: a failure is logged and the teardown goes on with <paramref name="fallback"/>. The reconciler's parent-run-terminal guard re-cleans an agent run a failed step missed while the run stays stopped, and the stuck-run reconciler cancels a sub-workflow child one left live.</summary>
    private async Task<T> TearDownStepAsync<T>(Func<Task<T>> step, T fallback, string stepName, Guid runId)
    {
        try
        {
            return await step().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run {RunId} was cancelled but the teardown step to {Step} failed; the rest of the teardown still runs — the reconcilers catch an orphaned agent run or sub-workflow", runId, stepName);
            return fallback;
        }
    }

    private async Task TearDownStepAsync(Func<Task> step, string stepName, Guid runId) =>
        await TearDownStepAsync(async () => { await step().ConfigureAwait(false); return true; }, true, stepName, runId).ConfigureAwait(false);

    /// <summary>
    /// Close the pending waits the stopped attempt's agents and children would answer, BEFORE they are killed. The kill
    /// lands each agent Cancelled — a result its completion hands back through the step's wait — and, left open, that
    /// wait became the answer a Continue replays, so the continued step failed on the stop's own kill. Closed, the step
    /// finds no answer and parks a fresh one. A Continue that beat the teardown has already closed them in its revive (and
    /// the fenced close in <see cref="CancelPendingWaitsAsync"/> skips its run), so this then finds nothing left. Keyed by
    /// the stopped attempt's own agent and child ids, so no wait the revived walk parked is among them. A wait another
    /// transaction holds is skipped, not waited for, and passed over again once it may have cleared
    /// (<see cref="CloseWaitsSkippingHeldOnesAsync"/>).
    /// </summary>
    private async Task CloseStoppedAttemptWaitsAsync(Guid runId, StoppedAttempt attempt, CancellationToken cancellationToken)
    {
        var tokens = attempt.Agents.Select(a => a.Id).Concat(attempt.Children).Select(id => id.ToString()).ToArray();

        if (tokens.Length == 0) return;

        Task Close() => _db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE workflow_run_wait SET status = {WorkflowWaitStatuses.Discarded}, resolved_at = {DateTimeOffset.UtcNow}
            WHERE id IN (SELECT id FROM workflow_run_wait WHERE run_id = {runId} AND status = {WorkflowWaitStatuses.Pending} AND token = ANY({tokens}) FOR UPDATE SKIP LOCKED)
            """, cancellationToken);

        Task<int> StillPending() => _db.WorkflowRunWait.AsNoTracking().CountAsync(w => w.RunId == runId && w.Status == WorkflowWaitStatuses.Pending && tokens.Contains(w.Token), cancellationToken);

        await CloseWaitsSkippingHeldOnesAsync(runId, "stopped-attempt waits", Close, StillPending).ConfigureAwait(false);
    }

    /// <summary>How many more passes a teardown wait close makes over waits it had to skip, and the pause before each: long enough for the transaction holding them — typically a Continue's revive — to end.</summary>
    private const int SkippedWaitRetries = 3;

    private static readonly TimeSpan SkippedWaitRetryDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// A teardown wait close (<paramref name="close"/>, which skips a wait another transaction holds), passed again while
    /// any of its waits is still Pending, up to <see cref="SkippedWaitRetries"/> more times. The holder is usually a
    /// Continue's revive, which closes those waits itself when it commits. One that rolls back instead releases them
    /// still Pending under the Cancelled run, where the stopped attempt's kill would answer them and a later Continue
    /// replay that as the step's result — so a later pass closes them once the lock clears. What a holder keeps past the
    /// last pass is logged.
    /// </summary>
    private async Task CloseWaitsSkippingHeldOnesAsync(Guid runId, string waits, Func<Task> close, Func<Task<int>> stillPending)
    {
        var left = 0;

        for (var pass = 0; pass <= SkippedWaitRetries; pass++)
        {
            if (pass > 0) await Task.Delay(SkippedWaitRetryDelay).ConfigureAwait(false);

            await close().ConfigureAwait(false);

            left = await stillPending().ConfigureAwait(false);

            if (left == 0) return;
        }

        _logger.LogWarning("Run {RunId} teardown could not close {Count} {Waits}: another transaction still held them after {Passes} passes", runId, left, waits, SkippedWaitRetries + 1);
    }

    /// <summary>
    /// The kill-wave: abort each of the stopped attempt's branch <c>AgentRun</c>s by its live status — Queued via the
    /// agent service's Queued-guarded CAS (a worker that just claimed it loses, untouched), Running via the epoch-fenced
    /// Running CAS + a durable process kill. Each is best-effort + idempotent; a worker landing a run terminal in the same
    /// instant simply loses the CAS, so no in-flight completion is trampled. Only the agents handed in are touched: a
    /// Continue that landed first stages its own, and none of them is among these.
    /// </summary>
    private async Task<int> KillWaveBranchAgentsAsync(IReadOnlyList<BranchAgent> branchAgents, CancellationToken cancellationToken)
    {
        var cancelled = 0;

        foreach (var agent in branchAgents)
            if (await KillBranchAgentQuietlyAsync(agent, cancellationToken).ConfigureAwait(false)) cancelled++;

        return cancelled;
    }

    /// <summary>Kill one branch agent, logging — never throwing — a failure: the other agents, the children and the waits are still owed, and the agent-run reconciler's parent-run-terminal guard re-cleans an agent left live.</summary>
    private async Task<bool> KillBranchAgentQuietlyAsync(BranchAgent agent, CancellationToken cancellationToken)
    {
        try
        {
            return await KillBranchAgentAsync(agent.Id, agent.Status, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Killing branch agent run {AgentRunId} failed; the rest of the teardown still runs, and the agent-run reconciler re-cleans it under the finished parent", agent.Id);
            return false;
        }
    }

    /// <summary>
    /// Kill one branch agent, closing the snapshot-vs-claim TOCTOU: a branch agent's executor is dispatched at
    /// suspend time, so one read Queued can be claimed Queued → Running between the snapshot and this call. We try
    /// the CAS for its snapshot status first; if a snapshot-Queued agent lost the Queued CAS (0 rows), re-read its
    /// LIVE status and fall through to <see cref="IAgentRunService.CancelRunningAsync"/> when it's now Running — so a
    /// concurrently-claimed agent is still killed rather than orphaned live under a Cancelled parent. The extra
    /// round-trip is paid ONLY on the lost-CAS path. Both CASes are idempotent + status/epoch-guarded, so at most
    /// one wins and a run another worker legitimately landed terminal is never trampled.
    /// </summary>
    private async Task<bool> KillBranchAgentAsync(Guid agentId, AgentRunStatus snapshotStatus, CancellationToken cancellationToken)
    {
        if (snapshotStatus == AgentRunStatus.Running)
            return await _agentRunService.CancelRunningAsync(agentId, OperatorCancelledAgentReason, AgentRunAbandonCause.OperatorCancelled, cancellationToken).ConfigureAwait(false);

        if (await _agentRunService.CancelQueuedAsync(agentId, OperatorCancelledAgentReason, cancellationToken).ConfigureAwait(false))
            return true;

        // Lost the Queued CAS: a worker claimed it Queued → Running after the snapshot. Re-read its live status and
        // kill the now-Running agent (otherwise it runs on under a Cancelled parent — the exact orphan the kill-wave
        // exists to prevent). Any other status = already terminal → genuinely nothing to do.
        var liveStatus = await _db.AgentRun.AsNoTracking()
            .Where(r => r.Id == agentId)
            .Select(r => (AgentRunStatus?)r.Status)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (liveStatus != AgentRunStatus.Running) return false;

        return await _agentRunService.CancelRunningAsync(agentId, OperatorCancelledAgentReason, AgentRunAbandonCause.OperatorCancelled, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancel the stopped attempt's sub-workflow children through this same cancel, whatever each has reached — staged,
    /// walking, or parked on its own agents — so each child's own teardown kills its agents and cancels its own children
    /// in turn. Cancelling only a staged child let one already started run on under a Cancelled parent, toward a wait
    /// this teardown had closed. A child that finished first keeps its terminal: the cancel reads it terminal, or loses
    /// its status CAS to the finish. Only the children handed in are touched — a revived walk's child is never among them.
    /// </summary>
    private async Task CancelChildRunsAsync(IReadOnlyList<Guid> ids, Guid teamId, CancellationToken cancellationToken)
    {
        foreach (var id in ids)
            await CancelChildRunQuietlyAsync(id, teamId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancel one child, logging — never throwing — a failure: its siblings and the parent's remaining waits are still owed, and the single UPDATE this replaced cancelled every staged child at once.</summary>
    private async Task CancelChildRunQuietlyAsync(Guid childRunId, Guid teamId, CancellationToken cancellationToken)
    {
        try
        {
            await CancelRunAsync(childRunId, teamId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cancelling sub-workflow child run {ChildRunId} failed; its siblings and its parent's remaining waits are still torn down. Nothing waits for it now, so the dispatcher will not queue it and the stuck-run reconciler cancels it", childRunId);
        }
    }

    /// <summary>
    /// Close the cancelled run's still-pending waits so none dangle (the wait state is now moot — the run is
    /// terminal). Flips them <c>Discarded</c> with <c>ResolvedAt</c>, mirroring the engine's own terminal-cleanup
    /// (<c>CancelPendingWaitsAndChildrenAsync</c>): a closed wait drops out of every reconciler sweep + the run-detail's
    /// resume affordance, and — unlike <c>Resolved</c>, which a real answer writes — is never replayed as an answer, so
    /// a later Continue re-parks the step instead of feeding it the request its payload still holds. The UPDATE itself
    /// checks the run is still at the stopped <paramref name="generation"/>: a wait the revived walk parked is visible to
    /// it only once the Continue's bump is too, so the revived run's fresh waits are never closed. A wait another
    /// transaction holds is skipped, not waited for, and passed over again once it may have cleared
    /// (<see cref="CloseWaitsSkippingHeldOnesAsync"/>).
    /// </summary>
    private async Task CancelPendingWaitsAsync(Guid runId, int generation, CancellationToken cancellationToken)
    {
        Task Close() => _db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE workflow_run_wait SET status = {WorkflowWaitStatuses.Discarded}, resolved_at = {DateTimeOffset.UtcNow}
            WHERE id IN (SELECT w.id FROM workflow_run_wait w WHERE w.run_id = {runId} AND w.status = {WorkflowWaitStatuses.Pending}
                         AND EXISTS (SELECT 1 FROM workflow_run r WHERE r.id = {runId} AND r.generation = {generation}) FOR UPDATE OF w SKIP LOCKED)
            """, cancellationToken);

        Task<int> StillPending() => _db.WorkflowRunWait.AsNoTracking().CountAsync(w => w.RunId == runId && w.Status == WorkflowWaitStatuses.Pending && _db.WorkflowRun.Any(r => r.Id == runId && r.Generation == generation), cancellationToken);

        await CloseWaitsSkippingHeldOnesAsync(runId, "remaining waits", Close, StillPending).ConfigureAwait(false);
    }

    /// <summary>Cap on a single page — clamps a caller-supplied limit so an unbounded page can't be requested.</summary>
    public const int MaxRunsPageSize = 100;

    public async Task<IReadOnlyList<WorkflowRunSummary>> ListRunsAsync(Guid workflowId, Guid teamId, int limit, CancellationToken cancellationToken)
    {
        await EnsureWorkflowVisibleAsync(workflowId, teamId, cancellationToken).ConfigureAwait(false);

        return await _db.WorkflowRun
            .Where(r => r.WorkflowId == workflowId)
            .OrderByDescending(r => r.CreatedDate).ThenByDescending(r => r.Id)
            .Take(limit)
            .Select(ToSummaryExpr)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The base team-runs query both pagination paths share. Excludes NESTED-EXECUTION runs — a flow.subworkflow
    /// child (SourceType `workflow.child`) runs inside its parent's Run Room, not as its own index row — and any run
    /// carrying a non-null <see cref="WorkflowRun.Purpose"/> (e.g. a TaskLaunch qualification/benchmark cell, which
    /// launches through the real Launch entry as the team's own borrowed Owner but is not real work; see
    /// <c>WorkflowRunPurposes</c>). NOT a ParentRunId filter: a replay / rerun fork also carries ParentRunId (its
    /// lineage to the original), yet is a top-level run the user launched and expects here. Agent runs are a
    /// separate entity, never WorkflowRun rows. TeamId is on the run directly, so snapshot / task runs (null
    /// WorkflowId) are included.
    ///
    /// LINEAGE COLLAPSE: a run + every replay/rerun fork of it share ONE lineage root (<c>RootRunId ?? Id</c>); the
    /// index shows only the LATEST attempt of each lineage, so a rerun supersedes its predecessors in-place rather than
    /// stacking a second row. Collapse runs over the UNFILTERED base (so "is this the newest attempt?" looks at the
    /// whole lineage), THEN <see cref="ApplyFilter"/> narrows the surviving representatives — a resolved failure (latest
    /// attempt succeeded) drops out of a Failed filter, matching the NeedsAttention "resolved by a successful child" rule.
    /// </summary>
    private IQueryable<WorkflowRun> TeamRunsQuery(Guid teamId, RunListFilter filter) =>
        ApplyFilter(CollapseToLatestPerLineage(teamId), filter);

    /// <summary>
    /// The team's top-level runs, one row per lineage — keep a run only when NO other run in the same team shares its
    /// lineage root with a strictly-greater <c>(CreatedDate, Id)</c> ordinal (the same total order the index pages by).
    /// A never-rerun run (root = its own Id, no newer sibling) always survives → byte-identical to the pre-collapse list.
    /// </summary>
    private IQueryable<WorkflowRun> CollapseToLatestPerLineage(Guid teamId) =>
        _db.WorkflowRun.Where(r => r.TeamId == teamId && r.SourceType != WorkflowRunSourceTypes.ChildWorkflow && r.Purpose == null
            && !_db.WorkflowRun.Any(o => o.TeamId == teamId && o.SourceType != WorkflowRunSourceTypes.ChildWorkflow && o.Purpose == null
                && (o.RootRunId ?? o.Id) == (r.RootRunId ?? r.Id)
                && (o.CreatedDate > r.CreatedDate || (o.CreatedDate == r.CreatedDate && o.Id.CompareTo(r.Id) > 0))));

    public async Task<RunPage> ListTeamRunsAsync(Guid teamId, RunListFilter filter, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var keyset = RunCursor.Decode(cursor);
        var take = Math.Clamp(limit, 1, MaxRunsPageSize);

        var query = TeamRunsQuery(teamId, filter);

        // Keyset: "strictly after" the cursor row under (created_date DESC, id DESC) is the tuple < comparison.
        // r.Id.CompareTo translates to a Postgres uuid comparison (its native byte order) — the SAME order the index
        // and ORDER BY use, so C# never needs to (and must not) compare GUIDs itself (its order differs from uuid's).
        if (keyset is { } c)
            query = query.Where(r => r.CreatedDate < c.CreatedDate || (r.CreatedDate == c.CreatedDate && r.Id.CompareTo(c.Id) < 0));

        // Fetch one extra row to know whether a further page exists without a second COUNT query.
        var rows = await query
            .OrderByDescending(r => r.CreatedDate).ThenByDescending(r => r.Id)
            .Take(take + 1)
            .Select(ToSummaryExpr)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var hasMore = rows.Count > take;
        var items = hasMore ? rows.GetRange(0, take) : rows;
        var nextCursor = hasMore ? new RunCursor(items[^1].CreatedDate, items[^1].Id).Encode() : null;

        return new RunPage { Items = items, NextCursor = nextCursor };
    }

    public async Task<RunPage> ListTeamRunsPageAsync(Guid teamId, RunListFilter filter, int page, int pageSize, CancellationToken cancellationToken)
    {
        var take = Math.Clamp(pageSize, 1, MaxRunsPageSize);
        var skip = Math.Max(0, page - 1) * take;   // 1-based; a page <= 0 clamps to the first page, past-the-end yields an empty list

        var query = TeamRunsQuery(teamId, filter);

        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        var items = await query
            .OrderByDescending(r => r.CreatedDate).ThenByDescending(r => r.Id)
            .Skip(skip).Take(take)
            .Select(ToSummaryExpr)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return new RunPage { Items = items, TotalCount = total };
    }

    public async Task<RunSummary> SummarizeTeamRunsAsync(Guid teamId, RunListFilter filter, DateTimeOffset todayStart, CancellationToken cancellationToken)
    {
        var query = TeamRunsQuery(teamId, filter);

        // A run parked on agent / machine waits is auto-resuming WORK, not a thing a human must act on. So LIVE is
        // "actively progressing, no human needed" (running/queued + auto-resuming suspends), and NEEDS-REVIEW is the
        // human-actionable (Approval/Action) suspends only — both ride the shared attention predicate.
        var attention = ExpressionPredicate.Or(HasPendingDecisionPredicate(), NeedsAttentionNonDecisionPredicate(DateTimeOffset.UtcNow));

        var tally = await query.GroupBy(_ => 1).Select(g => new
        {
            Failed = g.Count(r => r.Status == WorkflowRunStatus.Failure),
            Suspended = g.Count(r => r.Status == WorkflowRunStatus.Suspended),
            Today = g.Count(r => r.CreatedDate >= todayStart),
        }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        var live = await query
            .Where(r => r.Status == WorkflowRunStatus.Pending || r.Status == WorkflowRunStatus.Enqueued || r.Status == WorkflowRunStatus.Running || r.Status == WorkflowRunStatus.Suspended)
            .Where(ExpressionPredicate.Not(attention))
            .CountAsync(cancellationToken).ConfigureAwait(false);

        // This card == the attention ZONE list (statuses:[Suspended], needsAttention:true, hasPendingDecision:false),
        // because `Suspended ∧ attention ∧ ¬decision` reduces to `actionable ∧ ¬decision` ONLY while the other attention
        // disjuncts (Failure / Running-stuck) stay status-disjoint from Suspended. Keep them so, or the card/zone diverge.
        var needingReview = await query
            .Where(ActionableSuspendPredicate())
            .Where(ExpressionPredicate.Not(HasPendingDecisionPredicate()))
            .CountAsync(cancellationToken).ConfigureAwait(false);

        return new RunSummary
        {
            Live = live,
            Failed = tally?.Failed ?? 0,
            Suspended = tally?.Suspended ?? 0,
            SuspendedNeedingReview = needingReview,
            Today = tally?.Today ?? 0,
        };
    }

    /// <summary>
    /// Compose the generic run filter — each dimension is an optional AND-narrowing predicate, applied at this single
    /// site so a new filter dimension is one line here, never a new query. Order is irrelevant (all AND); the keyset +
    /// ORDER BY are applied by the caller AFTER this so the index drives the scan. Index coverage per dimension is
    /// documented on <see cref="RunListFilter"/> (workflow + date-window seek; bare status / source recheck).
    /// </summary>
    private IQueryable<WorkflowRun> ApplyFilter(IQueryable<WorkflowRun> query, RunListFilter filter)
    {
        if (filter.WorkflowIds is { Count: > 0 } workflowIds) query = query.Where(r => r.WorkflowId != null && workflowIds.Contains(r.WorkflowId.Value));
        if (filter.Statuses is { Count: > 0 } statuses) query = query.Where(r => statuses.Contains(r.Status));
        if (filter.SourceTypes is { Count: > 0 } sourceTypes) query = query.Where(r => sourceTypes.Contains(r.SourceType));
        // Npgsql translates `array.Any(x => list.Contains(x))` to the Postgres array-overlap operator
        // `scope_repository_ids && @ids` — GIN-sargable (the 0065 GIN indexes). Verified via ToQueryString; do NOT
        // "simplify" to .Overlaps() (that binds to the Span method, not Npgsql) or it stops translating.
        if (filter.RepositoryIds is { Count: > 0 } repositoryIds) query = query.Where(r => r.ScopeRepositoryIds.Any(id => repositoryIds.Contains(id)));
        if (filter.ProjectIds is { Count: > 0 } projectIds) query = query.Where(r => r.ScopeProjectIds.Any(id => projectIds.Contains(id)));
        if (filter.ActorIds is { Count: > 0 } actorIds) query = query.Where(r => r.ActorId != null && actorIds.Contains(r.ActorId.Value));
        if (filter.RunKinds is { Count: > 0 } runKinds) query = query.Where(r => runKinds.Contains(r.RunKind));
        if (filter.ProjectionKinds is { Count: > 0 } projectionKinds) query = query.Where(r => r.ProjectionKind != null && projectionKinds.Contains(r.ProjectionKind));
        // The agent set is RUNTIME-evolving (the supervisor spawns per turn), so this is an EXISTS over agent_run — NOT a run column.
        if (filter.AgentDefinitionIds is { Count: > 0 } agentDefinitionIds)
            query = query.Where(r => _db.AgentRun.Any(a => a.WorkflowRunId == r.Id && a.AgentDefinitionId != null && agentDefinitionIds.Contains(a.AgentDefinitionId.Value)));
        if (filter.Since is { } since) query = query.Where(r => r.CreatedDate >= since);
        if (filter.Until is { } until) query = query.Where(r => r.CreatedDate < until);

        if (filter.HasPendingDecision is { } wantsDecision)
        {
            var pending = HasPendingDecisionPredicate();
            query = query.Where(wantsDecision ? pending : ExpressionPredicate.Not(pending));
        }

        if (filter.NeedsAttention is { } wantsAttention)
        {
            var attention = ExpressionPredicate.Or(HasPendingDecisionPredicate(), NeedsAttentionNonDecisionPredicate(DateTimeOffset.UtcNow));
            query = query.Where(wantsAttention ? attention : ExpressionPredicate.Not(attention));
        }

        return query;
    }

    /// <summary>
    /// The non-decision components of the broad NeedsAttention union — each a thing a HUMAN must act on:
    /// <list type="bullet">
    /// <item>a human-actionable suspend: Suspended on a pending Approval / Action wait. EXCLUDES self-advancing waits
    ///   (SupervisorDecision / SupervisorAgentWaits) and machine waits (Timer / Callback / Subworkflow / AgentRun) — a
    ///   supervisor run parked between turns is Suspended but needs no human. (Decision waits are the OTHER half of the
    ///   union, via <see cref="HasPendingDecisionPredicate"/>.)</item>
    /// <item>an UNRESOLVED failure: Failed with no successful replay/rerun (a fork stamps <c>parent_run_id</c> at the
    ///   original, so a successful child means the failure was already resolved).</item>
    /// <item>a genuinely STUCK running run: started past <c>RunningStuckAfter</c> AND no ledger progress within
    ///   <c>LedgerLivenessWindow</c> — the reconciler's OWN liveness signal. NOT <c>LastModifiedDate</c>: the lifecycle
    ///   transitions via <c>ExecuteUpdateAsync</c> and progress is the append-only ledger, neither of which bumps the
    ///   run row, so its audit timestamp does not track liveness.</item>
    /// </list>
    /// </summary>
    private Expression<Func<WorkflowRun, bool>> NeedsAttentionNonDecisionPredicate(DateTimeOffset now) =>
        ExpressionPredicate.Or(ActionableSuspendPredicate(), r =>
            (r.Status == WorkflowRunStatus.Failure
                && !_db.WorkflowRun.Any(child => child.ParentRunId == r.Id && child.Status == WorkflowRunStatus.Success))
            || (r.Status == WorkflowRunStatus.Running && r.StartedAt < now - StuckRunReconcilerService.RunningStuckAfter
                && !_db.WorkflowRunRecord.Any(rec => rec.RunId == r.Id && rec.OccurredAt >= now - StuckRunReconcilerService.LedgerLivenessWindow)));

    /// <summary>
    /// A HUMAN-actionable suspend: Suspended on a pending Approval / Action wait, OR stamped by the completion
    /// authority. EXCLUDES self-advancing waits (SupervisorDecision / SupervisorAgentWaits) and machine waits (Timer /
    /// Callback / Subworkflow / AgentRun) — a run parked on those auto-resumes (e.g. a fan-out waiting on its agent runs
    /// is WORKING), so it needs no human and belongs in the Live set, not Needs-attention. A completion park is the
    /// opposite: it holds NO wait at all and the stranded-run reconciler deliberately skips a stamped row, so nothing
    /// will ever resume it but a person — counting it Live claimed progress that could not happen. The single source
    /// for "a suspend a person must act on"; both disjuncts stay inside Suspended, which
    /// <see cref="SummarizeTeamRunsAsync"/>'s card/zone equivalence depends on.
    /// </summary>
    private Expression<Func<WorkflowRun, bool>> ActionableSuspendPredicate() => r =>
        r.Status == WorkflowRunStatus.Suspended
        && (r.CompletionParkedAt != null
            || _db.WorkflowRunWait.Any(w => w.RunId == r.Id && w.Status == WorkflowWaitStatuses.Pending
                && (w.WaitKind == WorkflowWaitKinds.Approval || w.WaitKind == WorkflowWaitKinds.Action)));

    /// <summary>
    /// EXISTS a pending decision for the run, on EITHER park backend: a node-grain <c>workflow_run_wait</c> in
    /// Decision/Pending, or an agent-grain <c>tool_call_ledger</c> decision.request in AwaitingApproval (approved_at
    /// null) reached via the run's agent runs. Backed by the two 0064 partial indexes.
    /// </summary>
    private Expression<Func<WorkflowRun, bool>> HasPendingDecisionPredicate() => r =>
        _db.WorkflowRunWait.Any(w => w.RunId == r.Id && w.WaitKind == WorkflowWaitKinds.Decision && w.Status == WorkflowWaitStatuses.Pending)
        || _db.AgentRun.Any(a => a.WorkflowRunId == r.Id
            && _db.ToolCallLedger.Any(t => t.AgentRunId == a.Id && t.ToolKind == DecisionToolKinds.DecisionRequest
                && t.Status == ToolCallLedgerStatus.AwaitingApproval && t.ApprovedAt == null));

    /// <summary>
    /// In-SQL projection to the history-row shape — selects only the summary columns (no over-fetch) and LEFT JOINs
    /// the parent workflow for its display name (null for a snapshot / task run). Shared by both run-list queries.
    /// Instance (not static) so the <c>AttemptCount</c> correlated count can reach <c>_db</c>; <c>RootRunId</c> is the
    /// lineage key (<c>RootRunId ?? Id</c>) the index collapses on, and the count tallies every run sharing it.
    /// </summary>
    private Expression<Func<WorkflowRun, WorkflowRunSummary>> ToSummaryExpr => r => new WorkflowRunSummary
    {
        Id = r.Id,
        RunNumber = r.RunNumber,
        WorkflowId = r.WorkflowId,
        WorkflowVersion = r.WorkflowVersion,
        WorkflowName = r.Workflow != null ? r.Workflow.Name : null,
        SessionTitle = r.SessionId == null ? null : _db.WorkSession.Where(s => s.Id == r.SessionId).Select(s => s.Title).FirstOrDefault(),
        SourceType = r.SourceType,
        RunKind = r.RunKind,
        RepositoryIds = r.ScopeRepositoryIds,
        WasSuspended = _db.WorkflowRunWait.Any(w => w.RunId == r.Id),
        Status = r.Status,
        Outcome = r.Outcome,
        Parked = r.Status == WorkflowRunStatus.Suspended && r.CompletionParkedAt != null,
        Error = r.Error,
        StartedAt = r.StartedAt,
        CompletedAt = r.CompletedAt,
        CreatedDate = r.CreatedDate,
        RootRunId = r.RootRunId ?? r.Id,
        AttemptCount = _db.WorkflowRun.Count(o => o.TeamId == r.TeamId && o.SourceType != WorkflowRunSourceTypes.ChildWorkflow && (o.RootRunId ?? o.Id) == (r.RootRunId ?? r.Id)),
        RootSourceType = _db.WorkflowRun.Where(o => o.Id == (r.RootRunId ?? r.Id)).Select(o => o.SourceType).FirstOrDefault() ?? r.SourceType,
        HasSession = r.SessionId != null,
    };

    public async Task<RunAttemptsResponse?> ListRunAttemptsAsync(Guid runId, Guid teamId, CancellationToken cancellationToken)
    {
        var run = await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.Id == runId && r.TeamId == teamId)
            .Select(r => new { r.Id, r.RootRunId })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (run == null) return null;

        var rootKey = run.RootRunId ?? run.Id;

        // Every run in the lineage, oldest first under the SAME (CreatedDate, Id) order the index ranks by — so the last
        // one is exactly the representative the runs list shows. AsNoTracking read of summary columns only.
        var lineage = await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.TeamId == teamId && r.SourceType != WorkflowRunSourceTypes.ChildWorkflow && (r.RootRunId ?? r.Id) == rootKey)
            .OrderBy(r => r.CreatedDate).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.Status, r.SourceType, r.CreatedDate, r.RerunFromNodeId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var attempts = lineage.Select((r, i) => new RunAttemptSummary
        {
            RunId = r.Id,
            AttemptNumber = i + 1,
            Status = r.Status,
            SourceType = r.SourceType,
            RerunFromNodeId = r.RerunFromNodeId,
            CreatedDate = r.CreatedDate,
            IsLatest = i == lineage.Count - 1,
        }).ToList();

        return new RunAttemptsResponse { RootRunId = rootKey, Attempts = attempts };
    }

    public async Task<CellAttemptsResponse?> ListCellAttemptsAsync(Guid runId, string nodeId, string iterationKey, Guid teamId, CancellationToken cancellationToken)
    {
        var run = await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.Id == runId && r.TeamId == teamId)
            .Select(r => new { r.Id, r.RootRunId })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (run == null) return null;

        var rootKey = run.RootRunId ?? run.Id;
        var lineage = await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.TeamId == teamId && r.SourceType != WorkflowRunSourceTypes.ChildWorkflow && (r.RootRunId ?? r.Id) == rootKey)
            .OrderBy(r => r.CreatedDate).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.CreatedDate })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var lineageIds = lineage.Select(x => x.Id).ToList();

        // The cell's node row (the VIEW gives its per-attempt outcome) + the agent run wait, across the lineage.
        var statusByRun = (await _db.WorkflowRunNode.AsNoTracking()
            .Where(n => lineageIds.Contains(n.RunId) && n.NodeId == nodeId && n.IterationKey == iterationKey)
            .Select(n => new { n.RunId, n.Status }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(n => n.RunId, n => n.Status);
        var agentByRun = (await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => lineageIds.Contains(w.RunId) && w.WaitKind == WorkflowWaitKinds.AgentRun && w.NodeId == nodeId && w.IterationKey == iterationKey)
            .Select(w => new { w.RunId, w.Token }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(w => w.RunId, w => w.Token);

        // THIS attempt's own metrics (spend/timing/model) — so switching shows the picked attempt's figures, not the
        // merged latest's. Computed off each attempt's agent run via the same reader the phase tiles use.
        var agentRunIds = agentByRun.Values.Where(t => Guid.TryParse(t, out _)).Select(Guid.Parse).ToList();
        var now = DateTimeOffset.UtcNow;
        var toolCounts = await Tasks.Phases.AgentMetricsReader.ToolCountsByAgentAsync(_db, teamId, agentRunIds, cancellationToken).ConfigureAwait(false);
        var metricsByAgent = (await _db.AgentRun.AsNoTracking()
                .Where(a => a.TeamId == teamId && agentRunIds.Contains(a.Id))
                .Select(a => new { a.Id, a.Status, a.StartedAt, a.CompletedAt, a.ResultJson, a.TaskJson, a.Error })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(a => a.Id, a => Tasks.Phases.AgentMetricsReader.Build(a.Id, a.Status, a.StartedAt, a.CompletedAt, a.ResultJson, a.TaskJson, a.Error, toolCounts.GetValueOrDefault(a.Id), now));

        // Only the attempts that actually RAN the cell (have a node row); attempt number is the run's lineage position.
        var ran = lineage.Select((r, i) => (r.Id, r.CreatedDate, AttemptNumber: i + 1)).Where(x => statusByRun.ContainsKey(x.Id)).ToList();

        var attempts = ran.Select((x, idx) =>
        {
            var agentRunId = agentByRun.GetValueOrDefault(x.Id);
            var m = agentRunId != null && Guid.TryParse(agentRunId, out var arid) ? metricsByAgent.GetValueOrDefault(arid) : null;
            return new CellAttempt
            {
                AttemptNumber = x.AttemptNumber,
                RunId = x.Id,
                AgentRunId = agentRunId,
                Status = statusByRun[x.Id],
                CreatedDate = x.CreatedDate,
                IsLatest = idx == ran.Count - 1,
                DurationMs = m?.DurationMs,
                InputTokens = m?.InputTokens,
                OutputTokens = m?.OutputTokens,
                CostUsd = m?.CostUsd,
                FilesChanged = m?.FilesChanged,
                ToolCount = m?.ToolCount,
                Model = m?.Model,
            };
        }).ToList();

        return new CellAttemptsResponse { Attempts = attempts };
    }

    public async Task<WorkflowRunDetail?> GetRunByRefAsync(string idOrNumber, Guid teamId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idOrNumber)) return null;

        // Resolve the URL ref (a GUID from a legacy link, or the team-scoped run number from the clean
        // URL) to the run id, then reuse GetRunAsync. Number match is team-scoped (uq_workflow_run_team_number).
        Guid runId;
        if (Guid.TryParse(idOrNumber, out var id))
            runId = id;
        else if (long.TryParse(idOrNumber, out var number))
            runId = await _db.WorkflowRun.AsNoTracking()
                .Where(r => r.TeamId == teamId && r.RunNumber == number)
                .Select(r => (Guid?)r.Id)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? Guid.Empty;
        else
            return null;

        if (runId == Guid.Empty) return null;

        return await GetRunAsync(runId, teamId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowRunDetail?> GetRunAsync(Guid runId, Guid teamId, CancellationToken cancellationToken, bool mergeLineage = true)
    {
        var run = await LoadRunDetailHeaderAsync(runId, cancellationToken).ConfigureAwait(false);
        if (run == null) return null;

        // Tenancy via the denormalised run.TeamId — same value as run.Workflow.TeamId for an authored
        // run, and the ONLY team source for a snapshot run (which has no parent Workflow row).
        if (run.TeamId != teamId) return null;

        // LINEAGE-MERGED projection (default): a rerun fork only re-executes the chosen node/branch; the reused ones
        // live on earlier attempts. So the detail merges across the WHOLE lineage — for each (node, iteration) it shows
        // the LATEST attempt that ran it — and a map fan-out then shows EVERY branch (reused + freshly re-run), not just
        // the one re-run. A single-attempt run is byte-identical (its lineage is itself, the dedup keeps its rows).
        // mergeLineage: false scopes STRICTLY to THIS run's own cells — the Session Room's per-attempt view, where a
        // FULL rerun re-ran every cell, so the merge would collapse every attempt to the latest's nodes.
        var rootKey = run.RootRunId ?? run.Id;
        var createdByRun = mergeLineage
            ? (await _db.WorkflowRun.AsNoTracking()
                .Where(r => r.TeamId == teamId && r.SourceType != WorkflowRunSourceTypes.ChildWorkflow && (r.RootRunId ?? r.Id) == rootKey)
                .Select(r => new { r.Id, r.CreatedDate })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToDictionary(x => x.Id, x => x.CreatedDate)
            : new Dictionary<Guid, DateTimeOffset> { [run.Id] = run.CreatedDate };
        var lineageIds = createdByRun.Keys.ToList();

        var allNodes = await LoadLineageCellsAsync(lineageIds, cancellationToken).ConfigureAwait(false);
        var nodes = LatestPerCell(allNodes, n => (n.NodeId, n.IterationKey), n => n.RunId, createdByRun).OrderBy(n => n.StartedAt).ToList();
        var normalizedPayload = SafeParseJson(run.RequestNormalizedPayloadJson);
        var outputs = SafeParseJson(run.OutputsJson);

        // The outstanding wait (if any) — drives the run-detail's resume affordance. Stays on the REQUESTED run (the
        // lineage head); only the latest attempt can be parked. Latest pending wins (one per node at a time).
        var pending = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => w.RunId == runId && w.Status == WorkflowWaitStatuses.Pending)
            .OrderByDescending(w => w.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        // Per-node child-run + agent-run links — merged over the lineage the same latest-wins way, so a reused
        // branch links to its agent run on the earlier attempt and the re-run one to the latest.
        var childRunByNode = await LoadSubworkflowChildLinksAsync(lineageIds, createdByRun, cancellationToken).ConfigureAwait(false);
        var agentRunByNode = await LoadAgentRunLinksAsync(lineageIds, createdByRun, cancellationToken).ConfigureAwait(false);

        // The exact graph this run executed — the VERSION-PINNED snapshot (the exact JSON this run ran),
        // NOT the workflow's current definition. Feeds the run canvas faithfully, and gives each iterated
        // row its owning container's kind (disambiguating a map branch "<mapId>#<i>" from a loop body
        // "<loopId>#<i>", which share a shape).
        var definition = await LoadRunDefinitionAsync(run, cancellationToken).ConfigureAwait(false);
        var typeKeyByNodeId = definition?.Nodes.ToDictionary(node => node.Id, node => node.TypeKey)
            ?? new Dictionary<string, string>();

        // This run's settled top-level cell statuses feed the rerun gate's kept-upstream-reusability check (gate c).
        var topLevelStatusByNodeId = nodes
            .Where(n => n.IterationKey == WorkflowIterationKeys.TopLevel)
            .ToDictionary(n => n.NodeId, n => n.Status);

        var rerunnableNodeIds = ComputeRerunnableTopLevelNodeIds(definition, topLevelStatusByNodeId);

        return new WorkflowRunDetail
        {
            Id = run.Id,
            RunNumber = run.RunNumber,
            WorkflowId = run.WorkflowId,
            WorkflowVersion = run.WorkflowVersion,
            SourceType = run.RequestSourceType ?? string.Empty,
            ParentRunId = run.ParentRunId,
            NormalizedPayload = normalizedPayload,
            Status = run.Status,
            Error = run.Error,
            StartedAt = run.StartedAt,
            CompletedAt = run.CompletedAt,
            CreatedDate = run.CreatedDate,
            Nodes = nodes.Select(n => MapRunNode(n, childRunByNode, agentRunByNode, typeKeyByNodeId, rerunnableNodeIds)).ToList(),
            Definition = definition,
            Outputs = outputs,
            PendingWait = pending == null ? null : new WorkflowRunWaitInfo
            {
                Id = pending.Id,
                NodeId = pending.NodeId,
                Kind = pending.WaitKind,
                // A Callback's token alone resumes the run anonymously; only the RunsControl-gated reveal hands it out.
                Token = WorkflowWaitKinds.ProjectedToken(pending.WaitKind, pending.Token),
                WakeAt = pending.WakeAt,
                Payload = SafeParseJson(pending.PayloadJson),
            },
        };
    }

    /// <summary>
    /// The run-detail header: an <c>AsNoTracking</c> projection of exactly the columns
    /// <see cref="GetRunAsync"/> reads, replacing a tracked <c>Include(Workflow).Include(RunRequest)</c> graph load
    /// whose <c>Workflow</c> half was never read at all.
    ///
    /// <para>Safe to stop tracking, rather than merely cheaper: nothing on this path writes. The callers are the
    /// run-detail query handlers plus the read-only Journal / Room / phase-board / timeline projectors those queries
    /// drive; no command handler reaches <see cref="GetRunAsync"/>, and <c>TransactionalBehavior</c> — the request-level
    /// flush that could otherwise write back a tracked entity — is constrained to <c>ICommand</c> and never runs for
    /// these. So dropping the tracked graph (and the <c>xmin</c> concurrency token it pinned) changes no write.</para>
    /// </summary>
    private async Task<RunDetailHeader?> LoadRunDetailHeaderAsync(Guid runId, CancellationToken cancellationToken) =>
        await _db.WorkflowRun.AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => new RunDetailHeader
            {
                Id = r.Id,
                TeamId = r.TeamId,
                RunNumber = r.RunNumber,
                WorkflowId = r.WorkflowId,
                WorkflowVersion = r.WorkflowVersion,
                DefinitionSnapshotJson = r.DefinitionSnapshotJson,
                ParentRunId = r.ParentRunId,
                RootRunId = r.RootRunId,
                Status = r.Status,
                Error = r.Error,
                StartedAt = r.StartedAt,
                CompletedAt = r.CompletedAt,
                CreatedDate = r.CreatedDate,
                OutputsJson = r.OutputsJson,
                RequestSourceType = r.RunRequest.SourceType,
                RequestNormalizedPayloadJson = r.RunRequest.NormalizedPayloadJson,
            })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The lineage's cells, projected to the columns the detail maps. Leaves <c>routing_hints_jsonb</c> — the durable
    /// walker's column, which the detail never reads — in the database. <c>workflow_run_node</c> is a keyless view
    /// (<c>HasNoKey().ToView(…)</c>), so this read was never tracked; the projection narrows what crosses the wire,
    /// not what EF holds.
    /// </summary>
    private async Task<List<RunDetailCell>> LoadLineageCellsAsync(IReadOnlyCollection<Guid> lineageIds, CancellationToken cancellationToken) =>
        await _db.WorkflowRunNode
            .Where(n => lineageIds.Contains(n.RunId))
            .Select(n => new RunDetailCell
            {
                RunId = n.RunId,
                NodeId = n.NodeId,
                IterationKey = n.IterationKey,
                Status = n.Status,
                InputsJson = n.InputsJson,
                OutputsJson = n.OutputsJson,
                Error = n.Error,
                StartedAt = n.StartedAt,
                CompletedAt = n.CompletedAt,
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>The run columns <see cref="GetRunAsync"/> reads, plus the two it reads through the request nav. Private to the read — it crosses no seam; the seam-crossing shape is <see cref="WorkflowRunDetail"/>.</summary>
    private sealed record RunDetailHeader
    {
        public required Guid Id { get; init; }
        public required Guid TeamId { get; init; }
        public required long RunNumber { get; init; }
        public Guid? WorkflowId { get; init; }
        public int? WorkflowVersion { get; init; }
        public string? DefinitionSnapshotJson { get; init; }
        public Guid? ParentRunId { get; init; }
        public Guid? RootRunId { get; init; }
        public required WorkflowRunStatus Status { get; init; }
        public string? Error { get; init; }
        public DateTimeOffset? StartedAt { get; init; }
        public DateTimeOffset? CompletedAt { get; init; }
        public required DateTimeOffset CreatedDate { get; init; }
        public required string OutputsJson { get; init; }
        public string? RequestSourceType { get; init; }
        public string? RequestNormalizedPayloadJson { get; init; }
    }

    /// <summary>One <c>workflow_run_node</c> cell, narrowed to what <see cref="MapRunNode"/> and the lineage merge read.</summary>
    private sealed record RunDetailCell
    {
        public required Guid RunId { get; init; }
        public required string NodeId { get; init; }
        public required string IterationKey { get; init; }
        public required NodeStatus Status { get; init; }
        public required string InputsJson { get; init; }
        public required string OutputsJson { get; init; }
        public string? Error { get; init; }
        public DateTimeOffset? StartedAt { get; init; }
        public DateTimeOffset? CompletedAt { get; init; }
    }

    public IReadOnlyList<NodeManifestDto> ListNodeManifests()
    {
        return _nodeRegistry.All.Select(n => new NodeManifestDto
        {
            TypeKey = n.TypeKey,
            DisplayName = n.Manifest.DisplayName,
            Category = n.Manifest.Category,
            Kind = n.Manifest.Kind,
            Description = n.Manifest.Description,
            IconKey = n.Manifest.IconKey,
            ConfigSchema = n.Manifest.ConfigSchema,
            InputSchema = n.Manifest.InputSchema,
            OutputSchema = n.Manifest.OutputSchema,
            IsManual = n.Manifest.IsManual,
            IsSideEffecting = n.Manifest.IsSideEffecting,
            CanSuspend = n.Manifest.CanSuspend,
            AlwaysRequiresApproval = n.Manifest.AlwaysRequiresApproval,
            Outputs = n.Manifest.Outputs?.Select(o => new NodeOutputHandleDto { Name = o.Name, DisplayName = o.DisplayName, Description = o.Description }).ToList(),
            Presets = n.Manifest.Presets?.Select(p => new NodePresetDto { Id = p.Id, Label = p.Label, Description = p.Description, Config = p.Config, Inputs = p.Inputs }).ToList()
        }).ToList();
    }

    public IReadOnlyList<SystemVariableDto> ListSystemVariables()
    {
        return SystemScopeKeys.Descriptors
            .Select(d => new SystemVariableDto { Key = d.Key, Type = d.Type, Description = d.Description })
            .ToList();
    }

    private void EnsureValidDefinition(WorkflowDefinition definition)
    {
        var result = _validator.Validate(definition);
        if (result.IsValid) return;

        _logger.LogWarning(
            "Workflow definition rejected by validator. ErrorCount={ErrorCount} Errors={Errors}",
            result.Errors.Count, string.Join(" | ", result.Errors));

        throw new WorkflowValidationException(result.Errors);
    }

    /// <summary>
    /// Every repository an activation names must be one this team holds. The dispatcher already offers a team only
    /// its own repositories' events, so a foreign id can never fire — which is exactly why it must not be stored: it
    /// would look like a configured trigger that silently never runs, and it is the shape a cross-tenant subscription
    /// takes. Ownership, not liveness: a repository the team has since removed still belongs to it, and refusing
    /// that would block every later edit of the workflow over a reference the ingestion gate already makes inert.
    /// </summary>
    private async Task EnsureActivationRepositoriesHeldAsync(Guid teamId, IReadOnlyList<WorkflowActivationInput> activations, CancellationToken cancellationToken)
    {
        var named = activations.SelectMany(a => ActivationRepositoryReferences.Read(a.Config)).Distinct().ToList();

        if (named.Count == 0) return;

        var held = await _db.Repository.AsNoTracking().Where(r => r.TeamId == teamId && named.Contains(r.Id)).Select(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var foreign = named.Except(held).ToList();

        if (foreign.Count == 0) return;

        _logger.LogWarning("Workflow activations rejected: they name repositories outside the team. TeamId={TeamId} Repositories={Repositories}", teamId, string.Join(", ", foreign));

        throw new WorkflowValidationException(foreign.Select(id => $"An activation names repository {id}, which is not a repository of this team.").ToList());
    }

    // ── Slug generation ── the workflow's clean-URL handle. Display-only (never a variable-path
    // contract key like Project's), so it auto-suffixes on collision instead of refusing, and an
    // unusable name falls back to "workflow" rather than throwing — a workflow name is free text.

    private const string FallbackSlug = "workflow";

    /// <summary>
    /// Kebab-case slug from a name: lowercase, keep <c>[a-z0-9_]</c>, collapse every other run to a
    /// single hyphen, trim, cap 64. Mirrors <c>ProjectService.SlugifyName</c> / the 0099 backfill SQL
    /// exactly (pinned by unit test). Empty (punctuation-only name) → <see cref="FallbackSlug"/>.
    /// Public + static so it's unit-tested directly and stays in lockstep with the migration.
    /// </summary>
    public static string SlugifyName(string? name)
    {
        var slug = Slug.Slugify(name);
        return slug.Length == 0 ? FallbackSlug : slug;
    }

    /// <summary>
    /// The base slug, or a <c>-N</c> variant when the base (or a prior variant) is already taken by an
    /// alive workflow in the team. Mirrors <c>AgentDefinitionService.DeriveAvailableSlugAsync</c>; the
    /// final SaveChanges still translates a lost race via <see cref="IsWorkflowSlugUniqueViolation"/>.
    /// </summary>
    private async Task<string> DeriveAvailableSlugAsync(Guid teamId, string? name, CancellationToken cancellationToken)
    {
        var baseSlug = SlugifyName(name);

        var taken = (await _db.Workflow.AsNoTracking()
            .Where(w => w.TeamId == teamId && w.DeletedDate == null && w.Slug.StartsWith(SlugDeduper.ProbePrefix(baseSlug)))
            .Select(w => w.Slug)
            .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);

        return SlugDeduper.DeriveAvailable(baseSlug, taken, ReservedSlugs);
    }

    /// <summary>
    /// Slugs that would be shadowed by a literal <c>api/workflows/…</c> GET route — ASP.NET gives those
    /// literals precedence over the <c>{idOrSlug}</c> parameter, so a workflow slugged to one would be
    /// unreachable. Forced to a <c>-N</c> variant at derivation. <c>external-triggers</c> was added after
    /// the 0099 backfill and is repaired by 0252 for existing rows.
    /// </summary>
    private static readonly HashSet<string> ReservedSlugs =
        new(new[] { "runs", "node-manifests", "system-variables", "decisions", "external-triggers" }, StringComparer.Ordinal);

    private static bool IsWorkflowSlugUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException { SqlState: "23505" } pg
            && (pg.ConstraintName?.Contains("uq_workflow_team_slug", StringComparison.Ordinal) ?? false);

    private async Task<Workflow?> LoadWorkflowAsync(Guid workflowId, Guid teamId, CancellationToken cancellationToken)
    {
        return await _db.Workflow
            .SingleOrDefaultAsync(w => w.Id == workflowId && w.TeamId == teamId && w.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task EnsureWorkflowVisibleAsync(Guid workflowId, Guid teamId, CancellationToken cancellationToken)
    {
        var exists = await _db.Workflow.AnyAsync(w => w.Id == workflowId && w.TeamId == teamId && w.DeletedDate == null, cancellationToken).ConfigureAwait(false);
        if (!exists) throw new KeyNotFoundException($"Workflow {workflowId} not found in team {teamId}.");
    }

    private async Task ReplaceActivationsAsync(Guid workflowId, IReadOnlyList<WorkflowActivationInput> activations, CancellationToken cancellationToken)
    {
        var existing = await _db.WorkflowActivation.Where(a => a.WorkflowId == workflowId && a.DeletedDate == null).ToListAsync(cancellationToken).ConfigureAwait(false);

        foreach (var a in existing) a.DeletedDate = DateTimeOffset.UtcNow;
        foreach (var input in activations) _db.WorkflowActivation.Add(BuildActivationRow(workflowId, input));
    }

    private static WorkflowActivation BuildActivationRow(Guid workflowId, WorkflowActivationInput input) => new()
    {
        Id = Guid.NewGuid(),
        WorkflowId = workflowId,
        TypeKey = input.TypeKey,
        ConfigJson = input.Config.GetRawText(),
        Enabled = input.Enabled
    };

    private static WorkflowActivationSummary MapActivation(WorkflowActivation a) => new()
    {
        Id = a.Id,
        TypeKey = a.TypeKey,
        Enabled = a.Enabled,
        Config = SafeParseJson(a.ConfigJson)
    };

    /// <summary>
    /// Maps each <c>flow.subworkflow</c> node to the child run it spawned. Keyed by
    /// <c>(NodeId, IterationKey)</c> so a sub-workflow inside a loop links each iteration to its own
    /// child. The Subworkflow wait row is unique per (run, node, iteration) and persists after it
    /// resolves, so the link holds for both suspended and completed steps.
    /// </summary>
    private async Task<IReadOnlyDictionary<(string NodeId, string IterationKey), string>> LoadSubworkflowChildLinksAsync(IReadOnlyCollection<Guid> lineageIds, IReadOnlyDictionary<Guid, DateTimeOffset> createdByRun, CancellationToken cancellationToken)
    {
        var waits = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => lineageIds.Contains(w.RunId) && w.WaitKind == WorkflowWaitKinds.Subworkflow)
            .Select(w => new { w.RunId, w.NodeId, w.IterationKey, w.Token })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return LatestPerCell(waits, w => (w.NodeId, w.IterationKey), w => w.RunId, createdByRun).ToDictionary(w => (w.NodeId, w.IterationKey), w => w.Token);
    }

    /// <summary>
    /// Maps each <c>agent.run</c> node to the agent run it spawned, keyed by <c>(NodeId, IterationKey)</c> —
    /// from the AgentRun wait row (its token IS the agent-run id), which persists post-resolution so the link
    /// holds whether the step is still suspended or finished. Lets the UI stream that run's live timeline.
    /// Merged over the lineage (latest attempt per cell wins), so a reused branch links to its earlier agent run.
    /// </summary>
    private async Task<IReadOnlyDictionary<(string NodeId, string IterationKey), string>> LoadAgentRunLinksAsync(IReadOnlyCollection<Guid> lineageIds, IReadOnlyDictionary<Guid, DateTimeOffset> createdByRun, CancellationToken cancellationToken)
    {
        var waits = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => lineageIds.Contains(w.RunId) && w.WaitKind == WorkflowWaitKinds.AgentRun)
            .Select(w => new { w.RunId, w.NodeId, w.IterationKey, w.Token })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return LatestPerCell(waits, w => (w.NodeId, w.IterationKey), w => w.RunId, createdByRun).ToDictionary(w => (w.NodeId, w.IterationKey), w => w.Token);
    }

    /// <summary>
    /// The lineage merge: per <c>(NodeId, IterationKey)</c> cell, keep the row from the LATEST attempt that ran it
    /// by the lineage's canonical <c>(CreatedDate, Id)</c> order. The Id tiebreak compares the GUID's lowercase string
    /// ORDINALLY — the .NET equivalent of Postgres uuid byte order — so a created-date tie resolves to the SAME
    /// attempt the runs index + attempt ladder call latest (their Id tiebreak runs in uuid order; .NET Guid order
    /// differs). For a single-attempt run this is a no-op (one row per cell).
    /// </summary>
    private static IEnumerable<T> LatestPerCell<T>(IEnumerable<T> rows, Func<T, (string, string)> cell, Func<T, Guid> runId, IReadOnlyDictionary<Guid, DateTimeOffset> createdByRun) =>
        rows.GroupBy(cell).Select(g => g.OrderByDescending(x => createdByRun[runId(x)]).ThenByDescending(x => runId(x).ToString(), StringComparer.Ordinal).First());

    /// <summary>
    /// One cell → its summary. <see cref="WorkflowRunNodeSummary.Outputs"/> is the LEDGER's outputs verbatim: an
    /// oversize value stays the compact <c>{"$artifact_ref":…}</c> pointer the engine wrote, and the callers that read
    /// an output's content exchange it for the bytes through <see cref="Artifacts.IRunNodeOutputInflater"/> for the
    /// cells they actually read.
    /// </summary>
    private static WorkflowRunNodeSummary MapRunNode(
        RunDetailCell n,
        IReadOnlyDictionary<(string NodeId, string IterationKey), string> childRunByNode,
        IReadOnlyDictionary<(string NodeId, string IterationKey), string> agentRunByNode,
        IReadOnlyDictionary<string, string> typeKeyByNodeId,
        IReadOnlySet<string> rerunnableTopLevelNodeIds) => new()
    {
        NodeId = n.NodeId,
        IterationKey = n.IterationKey,
        ContainerKind = ResolveContainerKind(n.IterationKey, typeKeyByNodeId),
        Status = n.Status,
        Inputs = SafeParseJson(n.InputsJson),
        Outputs = SafeParseJson(n.OutputsJson),
        Error = n.Error,
        StartedAt = n.StartedAt,
        CompletedAt = n.CompletedAt,
        ChildRunId = childRunByNode.GetValueOrDefault((n.NodeId, n.IterationKey)),
        AgentRunId = agentRunByNode.GetValueOrDefault((n.NodeId, n.IterationKey)),
        // Only a TOP-LEVEL node is a from-node rerun target; an iterated (container-body) row is never one.
        RerunnableFromHere = n.IterationKey == WorkflowIterationKeys.TopLevel && rerunnableTopLevelNodeIds.Contains(n.NodeId),
    };

    /// <summary>
    /// The top-level node ids a from-node rerun would ACCEPT as a target — computed via the EXACT three gates the rerun
    /// endpoint enforces: (a) <see cref="RerunFromNodePlanner.Plan"/>'s forward closure, (b) the same
    /// <c>IsRerunUnsupported</c> predicate <see cref="EnsureNoUnsupportedNodeInClosure"/> throws on (no suspendable /
    /// container node in the re-run closure), AND (c) the kept-upstream-reusability check
    /// <see cref="ResolveReusableKeptCellsAsync"/> throws on (every KEPT top-level cell that ran must have settled
    /// reusably). So the run-detail flag NEVER diverges from what <c>POST /rerun-from-node</c> accepts. Gate (c) is
    /// run-STATE dependent (a node can become rerunnable once a failed sibling settles reusably), so the flag reflects
    /// THIS run's top-level cell statuses. Empty when the run has no pinned definition.
    /// </summary>
    private IReadOnlySet<string> ComputeRerunnableTopLevelNodeIds(WorkflowDefinition? definition, IReadOnlyDictionary<string, NodeStatus> topLevelStatusByNodeId)
    {
        if (definition is null) return new HashSet<string>();

        var typeByNode = definition.Nodes.ToDictionary(node => node.Id, node => node.TypeKey);

        return definition.Nodes
            .Where(node => node.ParentId == null)
            .Select(node => node.Id)
            .Where(id => IsRerunnableFromNode(definition, typeByNode, topLevelStatusByNodeId, id))
            .ToHashSet();
    }

    /// <summary>Whether the from-node rerun gate would ACCEPT this node — its forward closure holds no suspendable / container node (gate b) AND every kept upstream cell that ran settled reusably (gate c). A container-internal / unknown id (the planner rejects) is not a target. Pure reuse of the gate predicates; never a re-implementation.</summary>
    private bool IsRerunnableFromNode(WorkflowDefinition definition, IReadOnlyDictionary<string, string> typeByNode, IReadOnlyDictionary<string, NodeStatus> topLevelStatusByNodeId, string nodeId)
    {
        RerunPlan plan;
        try { plan = Rerun.RerunFromNodePlanner.Plan(definition, nodeId); }
        catch (RerunTargetNotFoundException) { return false; }

        // Gate (b): no suspendable / container node in the re-run closure. A closure node whose type is no longer
        // loaded (deregistered since the run) conservatively blocks — the run-detail poll must never throw on it (the
        // endpoint's Resolve would; the flag stays false so the UI hides the would-fail button).
        if (plan.ReRunNodeIds.Any(id => !typeByNode.TryGetValue(id, out var typeKey) || !_nodeRegistry.Contains(typeKey) || IsRerunUnsupported(_nodeRegistry.Resolve(typeKey).Manifest, id, exemptMapId: null)))
            return false;

        // Gate (c): a kept upstream cell that RAN (has a status) must have settled reusably — else the endpoint throws
        // RerunUpstreamNotReusableException. A kept node with no cell never ran (a dead branch) and is fine.
        return plan.KeptNodeIds.All(keptId => !topLevelStatusByNodeId.TryGetValue(keptId, out var status) || IsKeptCellReusable(definition, keptId, status));
    }

    /// <summary>The EXACT reusability predicate <see cref="ResolveReusableKeptCellsAsync"/> applies to a kept top-level cell: it settled Success / Skipped, or it Failed but routes an error edge.</summary>
    private static bool IsKeptCellReusable(WorkflowDefinition definition, string nodeId, NodeStatus status) =>
        status is NodeStatus.Success or NodeStatus.Skipped
        || (status == NodeStatus.Failure && definition.Edges.Any(e => e.From == nodeId && e.SourceHandle == WorkflowHandles.Error));

    /// <summary>
    /// nodeId → typeKey for the run's VERSION-PINNED definition (the exact JSON it executed, not the
    /// workflow's current draft). Mirrors how the engine + <c>ActorIdentityRequirementGate</c> read the
    /// pinned <c>WorkflowVersion.DefinitionJson</c>. Empty when the version row is missing or unparsable
    /// (so every row falls back to a <c>null</c> container kind — no crash, just no badge).
    /// </summary>
    /// <summary>
    /// The EXACT definition this run executed — a snapshot run's inline JSON, or an authored run's
    /// version-pinned <c>workflow_version</c> JSON. NOT the workflow's current definition, so the run-detail
    /// (and the canvas it feeds) stays faithful to how the run actually ran even after later edits.
    /// Resilient: <c>null</c> if that snapshot can't be loaded (missing version row / corrupt JSON).
    /// </summary>
    private async Task<WorkflowDefinition?> LoadRunDefinitionAsync(RunDetailHeader run, CancellationToken cancellationToken)
    {
        var definitionJson = run.DefinitionSnapshotJson ?? await _db.WorkflowVersion.AsNoTracking()
            .Where(v => v.WorkflowId == run.WorkflowId && v.Version == run.WorkflowVersion)
            .Select(v => v.DefinitionJson)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        return definitionJson == null ? null : JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowJson.Options);
    }

    /// <summary>
    /// The <c>TypeKey</c> of the container that owns a row's INNERMOST iteration, or <c>null</c> for a
    /// top-level row. The engine builds each iteration-key segment as <c>"&lt;containerId&gt;#&lt;index&gt;"</c>
    /// (<c>/</c>-joined when nested), so the leaf container id is the text before the LAST <c>#</c> of the
    /// LAST <c>/</c>-segment — we look that id up in the pinned definition. An unknown id (forward-compat /
    /// stale version) yields <c>null</c>.
    /// </summary>
    private static string? ResolveContainerKind(string iterationKey, IReadOnlyDictionary<string, string> typeKeyByNodeId)
    {
        if (string.IsNullOrEmpty(iterationKey)) return null;

        var lastSegment = iterationKey[(iterationKey.LastIndexOf('/') + 1)..];
        var hash = lastSegment.LastIndexOf('#');
        if (hash <= 0) return null;

        var containerId = lastSegment[..hash];
        return typeKeyByNodeId.GetValueOrDefault(containerId);
    }

    /// <summary>Delegates to <see cref="WorkflowJsonSafeParse.SafeParse(string?)"/>.</summary>
    private static JsonElement SafeParseJson(string? raw) => WorkflowJsonSafeParse.SafeParse(raw);
}
