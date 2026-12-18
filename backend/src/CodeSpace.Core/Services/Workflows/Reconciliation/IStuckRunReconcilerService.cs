namespace CodeSpace.Core.Services.Workflows.Reconciliation;

/// <summary>
/// Recovers <see cref="Persistence.Entities.WorkflowRun"/> rows that drifted out of their
/// expected state-machine trajectory. The dispatcher's CAS + the engine's CAS give us
/// no-double-execution; the reconciler is what gives us no-stuck-rows.
///
/// <para>Four failure modes covered:</para>
/// <list type="number">
///   <item><b>Stuck Pending</b> (created > 2 min ago, never advanced) — process crashed
///       between RunStarter.SaveChanges and IWorkflowRunDispatcher.DispatchAsync, OR the
///       dispatch threw mid-Hangfire-enqueue and reverted the row to Pending. Re-dispatch
///       is idempotent (CAS races a normal dispatcher safely).</item>
///   <item><b>Stuck Enqueued</b> (transitioned > 10 min ago, no worker picked up) — Hangfire
///       lost the job (storage outage, queue mis-routing, etc.). Revert the row to Pending
///       via CAS WHERE status='Enqueued' so the next tick re-dispatches it. The CAS
///       protects against racing a worker that's just now flipping to Running.</item>
///   <item><b>Abandoned Running</b> (status=Running, no ledger activity in 5 min, started
///       > 30 min ago) — engine crashed mid-run, OR worker host died, OR the run is hung
///       on an external call with no timeout. Mark Failure with an "abandoned" error so the
///       operator sees what happened + can Replay. We CANNOT auto-replay because the original
///       worker may have made side-effecting calls (POST comment, send Slack); replaying
///       would duplicate those.</item>
///   <item><b>Stranded Suspended</b> (status=Suspended > 2 min ago with ZERO pending waits) —
///       a resume resolved its wait in the narrow window AFTER an in-flight re-walk had already
///       passed that branch node, so the walk re-suspended the run while the resolver's
///       Suspended→Pending flip became a no-op (the run was momentarily Running). The run ends
///       Suspended with ALL waits Resolved and no dispatch coming — stranded forever. A legitimately
///       parked run always has a Pending wait, so it is excluded; we CAS Suspended→Pending then
///       re-dispatch (the resolved waits rehydrate as the suspended nodes' payloads on the re-walk).</item>
///   <item><b>Supervisor self-advance lost</b> (status=Suspended > 2 min ago with a pending
///       <c>SupervisorDecision</c> wait — PR-E E2) — a supervisor turn parks on a wait that
///       self-advances (no external work item), but the post-Suspended-commit <c>ResumeWaitAsync</c>
///       enqueue was lost (a crash between commit and enqueue, or a dropped Hangfire job). Unlike every
///       other wait this run will NEVER be woken externally, and the Stranded sweep excludes it (it HAS a
///       pending wait), so the reconciler re-fires the self-advance. The resume's own wait-status CAS makes
///       a re-fire racing a still-live original idempotent. The sweep always runs; runs with no pending
///       supervisor wait simply don't match it.</item>
///   <item><b>Abandoned-Running supervisor run</b> (status=Running, no ledger activity in 5 min, started
///       > 30 min ago, AND a non-terminal <c>SupervisorDecisionRecord</c> — PR-E P1-2) — a worker
///       died mid-supervisor-decision, leaving the run Running with a Pending/Running decision row the
///       frozen-replay path (PR-1) can finish deterministically. This sweep runs BEFORE the abandoned-Running
///       failure sweep so it RE-DISPATCHES the run (CAS Running→Pending) instead of failing it; the engine
///       re-walk rehydrates the in-flight decision and replays it exactly-once. BOUNDED: a deterministically
///       crashing run is recovered at most <see cref="StuckRunReconcilerService.MaxSupervisorRunRecoveries"/>
///       times (counted from durable <c>supervisor.run_recovered</c> ledger records), after which it falls
///       through to the abandoned-Running failure sweep and terminates cleanly — never an infinite loop.
///       The sweep always runs; runs with no non-terminal supervisor decision simply don't match it.</item>
///   <item><b>Stranded SupervisorInfraPark wait</b> (P4.3) — a <c>SupervisorInfraPark</c> wait (the P1.1
///       model-plane-outage park ladder) still Pending past its deadline by 2 min, on a Suspended run, means the
///       scheduled <c>ResumeByDeadlineAsync</c> Hangfire job was lost. Unlike Timer/SupervisorDecision/Subworkflow,
///       this wait kind had NO backstop until now — a lost deadline would strand the run on the park ladder
///       FOREVER, even once the model plane recovered. Re-fire the same deadline resume; idempotent against the
///       real (late) job via the resume's still-Pending gate.</item>
///   <item><b>Unwaited sub-workflow child</b> (a live <c>workflow.child</c> run past a 2-min staging grace that no live
///       run holds a Pending <c>Subworkflow</c> wait for) — its parent ended without reaching it (the engine's failure
///       cleanup cancels only a child still Pending or Enqueued; a stop's cancel of a child can fail), or moved on without
///       it (a Continue's re-walk stages a fresh child). Nothing will ever read its result, yet a timer or an agent can
///       keep it spending. Cancelled through the full run cancel, FIRST in the tick, so no sweep after it revives one;
///       every wake sweep also leaves out a child whose parent has finished, and the dispatcher refuses one.</item>
/// </list>
///
/// <para>Idempotent + safe to call concurrently from multiple replicas because every state
/// transition is an atomic CAS.</para>
/// </summary>
public interface IStuckRunReconcilerService
{
    Task<StuckRunReconcileSummary> ReconcileAsync(CancellationToken cancellationToken);
}

/// <summary>Diagnostic summary of one reconcile sweep. Returned for log surfacing + the recurring-job result.</summary>
public sealed record StuckRunReconcileSummary
{
    public int RedispatchedFromPending { get; init; }
    public int RevertedFromEnqueued { get; init; }
    public int MarkedAbandonedFromRunning { get; init; }
    public int RedispatchedFromStrandedSuspended { get; init; }

    /// <summary>Supervisor self-advances re-fired because the post-commit ResumeWaitAsync enqueue was lost (PR-E E2). 0 when no run has a stranded supervisor self-advance wait.</summary>
    public int RecoveredSupervisorAdvance { get; init; }

    /// <summary>Abandoned-Running supervisor runs with a recoverable in-flight decision that were re-dispatched instead of failed (PR-E P1-2). 0 when no run has a recoverable in-flight supervisor decision.</summary>
    public int RecoveredAbandonedSupervisorRun { get; init; }

    /// <summary>Active-rerun leases freed because their fork reached a terminal state (the backstop for the inline release the engine does on completion).</summary>
    public int ReleasedRerunLeases { get; init; }

    /// <summary>Stranded Timer waits re-fired because their scheduled wake was dropped (a lost Hangfire job past wake_at) — the automated twin of the operator reissue verb. 0 when no timer wake is overdue.</summary>
    public int RecoveredStrandedTimerWait { get; init; }

    /// <summary>Stranded SupervisorInfraPark waits re-fired because their scheduled deadline resume was dropped (P4.3) — the model-plane-outage park ladder's own backstop, closing the last un-backstopped bounded wait. The sweep is node-agnostic (it filters on wait kind alone), so A2's planner / synthesizer parks inherit it with no new code. 0 when no infra-park deadline is overdue.</summary>
    public int RecoveredStrandedSupervisorInfraParkWait { get; init; }

    /// <summary>Stranded Subworkflow parents re-fired because the child's inline on-completion resume was lost (a crash between the child's terminal commit and the resume). 0 when no parent is parked on a terminal child.</summary>
    public int RecoveredStrandedSubworkflowParent { get; init; }

    /// <summary>Sub-workflow children cancelled because no live run holds a Pending Subworkflow wait naming them — a parent that ended without reaching them, or moved on without them. 0 when every live child is waited for.</summary>
    public int CancelledUnwaitedChildRun { get; init; }

    /// <summary>Stranded <c>board.wait_card</c> waits resolved because their card already met the wait condition but the post-commit wake was lost (or the card moved in the park window). 0 when no board-card wait is overdue.</summary>
    public int RecoveredStrandedBoardCardWait { get; init; }

    public int Total => RedispatchedFromPending + RevertedFromEnqueued + MarkedAbandonedFromRunning + RedispatchedFromStrandedSuspended + RecoveredSupervisorAdvance + RecoveredAbandonedSupervisorRun + ReleasedRerunLeases + RecoveredStrandedTimerWait + RecoveredStrandedSupervisorInfraParkWait + RecoveredStrandedSubworkflowParent + RecoveredStrandedBoardCardWait + CancelledUnwaitedChildRun;
}
