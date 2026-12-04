using System.Text.Json;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Services.Workflows.Dispatch;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Core.Services.Workflows.ExternalTriggers;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Reconciliation;
using CodeSpace.Messages.Dtos.Workflows;
using CodeSpace.UnitTests.Fleet;
using Shouldly;

namespace CodeSpace.UnitTests.Workflows;

[Trait("Category", "Unit")]
public sealed class WorkflowNodeRuntimeAdmissionTests
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    [Fact]
    public void Deferral_window_is_bounded_strictly_below_reconciler_stuck_enqueued_threshold()
    {
        WorkflowEngine.UnsupportedNodeDeferralWindow.ShouldBe(TimeSpan.FromMinutes(5));
        WorkflowEngine.UnsupportedNodeDeferralWindow.ShouldBeLessThan(StuckRunReconcilerService.EnqueuedStuckAfter,
            "a permanently missing node type must terminate before StuckRunReconciler reverts Enqueued -> Pending, preventing an unbounded re-enqueue cycle");
        WorkflowEngine.UnsupportedNodeRetryDelay.ShouldBe(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void FindMissingNodeTypeKeys_returns_distinct_sorted_unregistered_keys_and_ignores_registered_or_blank_ones()
    {
        var registry = new NodeRegistry([new TriggerManualNode(), new TerminalNode()]);
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new NodeDefinition { Id = "start", TypeKey = "trigger.manual", Config = EmptyObject, Inputs = EmptyObject },
                new NodeDefinition { Id = "ext", TypeKey = ExternalTriggerSlug.TypeKey, Config = EmptyObject, Inputs = EmptyObject },
                new NodeDefinition { Id = "futureB", TypeKey = "future.zeta", Config = EmptyObject, Inputs = EmptyObject },
                new NodeDefinition { Id = "futureA1", TypeKey = "future.alpha", ParentId = "loop1", Config = EmptyObject, Inputs = EmptyObject },
                new NodeDefinition { Id = "futureA2", TypeKey = "future.alpha", Config = EmptyObject, Inputs = EmptyObject },
                new NodeDefinition { Id = "blank", TypeKey = " ", Config = EmptyObject, Inputs = EmptyObject },
                new NodeDefinition { Id = "end", TypeKey = "builtin.terminal", Config = EmptyObject, Inputs = EmptyObject },
            ],
            Edges = [],
        };

        WorkflowEngine.FindMissingNodeTypeKeys(definition, registry)
            .ShouldBe(["future.alpha", "future.zeta", ExternalTriggerSlug.TypeKey]);
    }

    [Fact]
    public void External_trigger_workflows_always_select_the_guarded_workflow_queue_even_before_a_current_worker_heartbeats()
    {
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new NodeDefinition { Id = "start", TypeKey = ExternalTriggerSlug.TypeKey, Config = EmptyObject, Inputs = EmptyObject },
                new NodeDefinition { Id = "end", TypeKey = "builtin.terminal", Config = EmptyObject, Inputs = EmptyObject },
            ],
            Edges = [],
        };

        WorkflowDispatchQueue.Select(definition, FixedFleetCapabilities.WithPreviousVersionWorker)
            .ShouldBe(HangfireConstants.WorkflowQueue,
                "a pre-guard worker on 'default' cannot execute trigger.external safely; waiting on 'workflows' preserves the run until a current worker boots");
        WorkflowDispatchQueue.Select(definition, FixedFleetCapabilities.AllCurrent)
            .ShouldBe(HangfireConstants.WorkflowQueue);
    }

    [Fact]
    public void Compatible_workflows_prefer_the_guarded_workflow_queue_when_any_current_worker_is_live_and_fall_back_to_default_on_rollback()
    {
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new NodeDefinition { Id = "start", TypeKey = "trigger.manual", Config = EmptyObject, Inputs = EmptyObject },
                new NodeDefinition { Id = "end", TypeKey = "builtin.terminal", Config = EmptyObject, Inputs = EmptyObject },
            ],
            Edges = [],
        };

        WorkflowDispatchQueue.Select(definition, FixedFleetCapabilities.AllCurrent)
            .ShouldBe(HangfireConstants.WorkflowQueue,
                "while any current worker is live, routing to 'workflows' isolates runs from lingering stale workers on 'default'");
        WorkflowDispatchQueue.Select(definition, FixedFleetCapabilities.WithPreviousVersionWorker)
            .ShouldBe(HangfireConstants.DefaultQueue,
                "when all workers have been rolled back to pre-guard builds that only poll 'default', compatible workflows still run");
    }
}
