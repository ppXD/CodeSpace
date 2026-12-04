namespace CodeSpace.Core.Constants;

public static class HangfireConstants
{
    /// <summary>The CONTROL-PLANE queue: short jobs — wait/resume, recurring reconcilers/expiry, webhook registration, and workflow runs when rolling back to a pre-guard worker pool. A dedicated worker pool processes it so a saturated agent pool can never starve them.</summary>
    public const string DefaultQueue = "default";

    /// <summary>The GUARDED WORKFLOW queue: <c>IWorkflowEngine.ExecuteRunAsync</c> dispatches. Polled only by control-plane workers that enforce pre-claim <c>INodeRuntime</c> admission, isolating workflow runs from stale or pre-guard workers that only poll <see cref="DefaultQueue"/>.</summary>
    public const string WorkflowQueue = "workflows";

    /// <summary>The AGENT queue: the long-running <c>IAgentRunExecutor</c> jobs (an agent.run run can hold a worker for minutes while a codex/claude child runs). Isolated onto its own worker pool so it can't starve the control plane. Pinned by a test (Rule 8).</summary>
    public const string AgentQueue = "agents";
}
