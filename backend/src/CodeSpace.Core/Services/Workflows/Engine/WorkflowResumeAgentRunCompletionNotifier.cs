using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CodeSpace.Core.Services.Workflows.Engine;

/// <summary>
/// Resumes the <c>agent.run</c> node parked on a now-terminal agent run. When the executor finishes a
/// run a workflow node spawned (<see cref="AgentRun.WorkflowRunId"/> set), this maps the run's
/// <c>AgentRunResult</c> onto the node's resume payload — <c>{ status, summary, changedFiles, branch,
/// error }</c> — and resumes the workflow run, which re-runs the node so it turns that into outputs
/// (Succeeded) or a clean node failure (anything else, composing with retry + the error branch).
///
/// Best-effort + idempotent per the <see cref="IAgentRunCompletionNotifier"/> contract: a no-op for a run
/// with no workflow link or no still-pending wait (a replay / double-notify resolved the wait already),
/// and a resume failure is logged rather than thrown back into the executor — the agent run already
/// committed its terminal result, and the stuck-run reconciler is the backstop for a lost resume.
/// </summary>
public sealed class WorkflowResumeAgentRunCompletionNotifier : IAgentRunCompletionNotifier, IAgentRunCompletionConsumer
{
    private readonly CodeSpaceDbContext _db;
    private readonly IWorkflowResumeService _resumeService;
    private readonly ILogger<WorkflowResumeAgentRunCompletionNotifier> _logger;

    public WorkflowResumeAgentRunCompletionNotifier(CodeSpaceDbContext db, IWorkflowResumeService resumeService, ILogger<WorkflowResumeAgentRunCompletionNotifier> logger)
    {
        _db = db;
        _resumeService = resumeService;
        _logger = logger;
    }

    public async Task NotifyCompletedAsync(Guid agentRunId, CancellationToken cancellationToken)
    {
        var run = await _db.AgentRun.AsNoTracking().SingleOrDefaultAsync(r => r.Id == agentRunId, cancellationToken).ConfigureAwait(false);

        if (run is null || run.WorkflowRunId is null) return;

        try
        {
            await ResumeParkedNodeAsync(run, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent run {AgentRunId} completed but resuming workflow run {WorkflowRunId} failed", agentRunId, run.WorkflowRunId);
        }
    }

    /// <summary>
    /// Resume the parent run on THIS agent run's completion. Resolves ONLY this run's own AgentRun wait
    /// (its Token is the agent-run id) — never the sibling waits a parallel agent.run wave holds — so each
    /// node resumes with its own result. A no-op when no pending wait matches (replay / double-notify).
    /// </summary>
    private async Task ResumeParkedNodeAsync(AgentRun run, CancellationToken cancellationToken)
    {
        // Resume ONLY on a terminal run. A non-terminal status here means the notifier fired while the run
        // was still in flight — a completion racing the reconciler, or an inconsistent mid-transition row —
        // and resuming would hand the agent.run node a non-terminal "Running"/"Queued" status, which it can
        // only read as failure ("Agent run did not succeed: Running"). Skip: the reconciler terminalizes a
        // genuinely stuck run and re-fires this, so the node always resumes with a real terminal result.
        if (!AgentRunStateMachine.IsTerminal(run.Status))
        {
            _logger.LogWarning("Agent run {AgentRunId} resume skipped — status {Status} is not terminal; deferring to the reconciler", run.Id, run.Status);
            return;
        }

        var token = run.Id.ToString();

        var waitId = await _db.WorkflowRunWait.AsNoTracking()
            .Where(w => w.RunId == run.WorkflowRunId && w.WaitKind == WorkflowWaitKinds.AgentRun
                        && w.Token == token && w.Status == WorkflowWaitStatuses.Pending)
            .Select(w => (Guid?)w.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (waitId is null) return;

        await _resumeService.ResumeOnWaitCompletionAsync(run.WorkflowRunId!.Value, waitId.Value, BuildResumePayload(run), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Map the durable run + its <c>AgentRunResult</c> onto the flat payload the agent.run node reads on resume. Internal so a unit test can pin the projection (notably the DIFF-FREE per-repo change set) without a full resume flow.</summary>
    internal static string BuildResumePayload(AgentRun run)
    {
        var result = string.IsNullOrWhiteSpace(run.ResultJson) ? null : JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options);
        var dispatched = DispatchedTask(run);

        return JsonSerializer.Serialize(new
        {
            status = run.Status.ToString(),
            summary = result?.Summary,
            changedFiles = result?.ChangedFiles,
            branch = result?.ProducedBranch,
            // Multi-repo: the per-repo change set the agent.run node surfaces for a downstream git.open_change_set.
            // Null/empty for a single-repo run, so the node's single-repo outputs are unchanged. DIFF-FREE (the same
            // WithoutDiff projection the supervisor compact uses) — the node output exposes each repo's branch + base
            // for PR-open, NEVER the raw per-repo diff, exactly as it already excludes the top-level patch.
            repositoryResults = result?.RepositoryResults?.Select(r => r.WithoutDiff()).ToList(),
            changeSetId = result?.ChangeSetId,
            // Why a configured output review never examined this result in full — the node refuses to hand the branch
            // and change set above to a PR-open or change-set node while it is set.
            unreviewedReason = result?.UnreviewedReason,
            error = result?.Error ?? run.Error,
            // WHY the run ended (e.g. the fail-closed "acceptance-failed" re-grade) — the machine-readable half the
            // node's retry verdict keys on: a deterministic verdict failure must not be respawned as if transient.
            exitReason = result?.ExitReason,
            // P3.1: the grader's own detail string (e.g. "tests-timed-out" vs "tests-failed-exit-1") — lets the
            // node's retry verdict tell a grader INFRA fault (AgentAcceptanceContract.IsInfraFailure) from a
            // genuine failed check even though both share exitReason "acceptance-failed".
            acceptanceDetail = result?.AcceptanceDetail,
            // The executor's observed coding-CLI spend. The agent.run node owns the retry decision, so these durable
            // accounting facts must cross the wait boundary with the outcome they qualify.
            costUsd = result?.CostUsd,
            cumulativeCostUsd = result?.CumulativeCostUsd,
            costIndeterminate = result?.CostIndeterminate == true,
            // D3: the over-claim fact + the model the attempt ACTUALLY ran. The model falls back to the dispatched
            // task's own envelope (the executor keeps it truthful per round), because a harness that never names
            // its model in-stream would otherwise leave the next attempt blind about what already ran.
            contradiction = result?.Contradiction,
            model = result?.Model ?? dispatched?.Model,
            // Whether THIS attempt was itself the gateway-format-fault repair (a fresh conversation with extended
            // thinking disabled). Read off the dispatched envelope because that is where the repair is written, and
            // it is the bound on the repair: the node buys it once, so an attempt that already carried it and died
            // of the same fault is terminal instead of being respawned identically into a still-broken gateway.
            thinkingDisabled = dispatched is not null && Supervisor.AgentRetryCauses.IsFormatFaultMitigated(dispatched),
            // D3: the escalation the finished attempt says the NEXT one should apply — already RESOLVED against the
            // pool (only the executor can read it). The node's retry verdict keys on its `to`: a stronger model
            // means a deterministic acceptance failure is still worth respawning; a null `to` means it is not, and
            // the run stays terminal instead of re-burning the identical model. Null on every run that owes none.
            proposedEscalation = result?.ProposedEscalation,
            // Warm-resume triple (P2.3): unused on a Succeeded outcome, but on a RETRYABLE failure this is the exact
            // payload the engine carries forward as NodeRunContext.PriorAttemptPayload so agent.run's fresh respawn
            // can stamp AgentTask.ResumeFromSessionId/RestoredTranscript(ArtifactId) — the same triple
            // ApplyRetryResumeHintAsync reads for a supervisor-orchestrated subtask retry, just sourced from the
            // in-hand payload instead of a DB re-query.
            sessionId = run.SessionId,
            sessionTranscript = result?.SessionTranscript,
            sessionTranscriptArtifactId = result?.SessionTranscriptArtifactId,
            // 3c: the MID-RUN checkpoint, read off the ROW rather than the result — which is the whole point. An
            // attempt whose host died has no result at all (the reconciler's abandon writes none), so the two keys
            // above are null for exactly the population this one serves. Kept DISTINCT from them rather than merged,
            // because they do not mean the same thing to the respawn: a captured transcript comes from an attempt
            // that finished and left its workspace behind, while a checkpoint comes from one whose machine is gone
            // and whose unpublished work went with it — and only the second owes the agent that sentence.
            sessionTranscriptCheckpointArtifactId = run.SessionTranscriptCheckpointArtifactId,
            sessionTranscriptCheckpointAt = run.SessionTranscriptCheckpointAt,
            // The attempt this payload retires, so its successor can NAME it in a column instead of in prose.
            agentRunId = run.Id,
        }, AgentJson.Options);
    }

    /// <summary>The envelope this attempt was DISPATCHED with — the executor stamps the resolved (and, when it escalated, the escalated) model there at launch, and the format-fault repair writes its degrade into that same envelope's environment. BEST-EFFORT: everything read from it is metadata ABOUT the attempt, not the attempt's outcome, so an unreadable envelope degrades to "unknown" rather than failing the resume that carries the run's actual result.</summary>
    private static AgentTask? DispatchedTask(AgentRun run)
    {
        if (string.IsNullOrWhiteSpace(run.TaskJson)) return null;

        try { return JsonSerializer.Deserialize<AgentTask>(run.TaskJson, AgentJson.Options); }
        catch (JsonException) { return null; }
    }
}
