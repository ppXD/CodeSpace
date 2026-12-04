using System.Text.Json;
using Autofac;
using CodeSpace.Core.Authorization;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Fleet;
using CodeSpace.Core.Services.Jobs;
using CodeSpace.Core.Services.Workflows;
using CodeSpace.Core.Services.Workflows.Dispatch;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Core.Services.Workflows.ExternalTriggers;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Settings.Logging;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.IntegrationTests.Infrastructure.Jobs;
using CodeSpace.IntegrationTests.Workflows.Infrastructure;
using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Commands.Workflows;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Workflows;
using CodeSpace.Messages.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Fleet;

/// <summary>
/// Proves that rolling worker deploys and mixed-version fleets never poison workflow runs with
/// <c>Engine bootstrap failure (InvalidOperationException): No INodeRuntime registered for TypeKey '...'</c>:
/// <list type="number">
///   <item>A previous-version worker lacking <c>trigger.external</c> (both on initial pickup AND on post-suspension
///   resume) leaves the run <c>Enqueued</c> with zero premature ledger writes and reschedules it; a current worker
///   then claims and completes it cleanly.</item>
///   <item>If no capable worker ever arrives within <see cref="WorkflowEngine.UnsupportedNodeDeferralWindow"/>, the
///   run terminates deterministically in <c>Failure</c> naming the missing <c>TypeKey</c> and <see cref="BuildIdentity"/>.</item>
///   <item><see cref="WorkflowRunDispatcher"/> routes <c>trigger.external</c> runs unconditionally to
///   <see cref="HangfireConstants.WorkflowQueue"/>, routes compatible runs to <see cref="HangfireConstants.WorkflowQueue"/>
///   whenever any current worker is live (isolating from stale <c>default</c> workers), and falls back to
///   <see cref="HangfireConstants.DefaultQueue"/> only during a full rollback to pre-guard workers.</item>
/// </list>
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class RollingWorkerNodeRuntimeAdmissionFlowTests
{
    private readonly PostgresFixture _fixture;

    public RollingWorkerNodeRuntimeAdmissionFlowTests(PostgresFixture fixture) { _fixture = fixture; }

    [Fact]
    public async Task A_stale_worker_lacking_trigger_external_yields_both_initial_and_resumed_walks_so_a_current_worker_completes_the_run()
    {
        using var fleet = new HangfireFleetHarness(_fixture.ConnectionString);
        fleet.AnnounceCurrentWorker();
        fleet.AnnouncePreviousVersionWorker();

        var jobs = ResolveJobClient();
        using var manual = jobs.ManualExecution();

        var (teamId, userId) = await WorkflowsTestSeed.SeedTeamAsync(_fixture);
        var workflowId = await CreateExternalTriggerSleepWorkflowAsync(teamId, userId);
        var runId = await StagePendingExternalRunAsync(workflowId, teamId, """{"greeting":"hello"}""");

        // Dispatch puts the run into Enqueued on the guarded 'workflows' queue.
        using (var apiScope = fleet.BeginScope(_fixture))
        {
            jobs.Clear();
            (await apiScope.Resolve<IWorkflowRunDispatcher>().DispatchAsync(runId, CancellationToken.None)).ShouldBeTrue();
        }
        jobs.Calls.ShouldContain(c => c.ServiceType == typeof(IWorkflowEngine) && c.MethodName == nameof(IWorkflowEngine.ExecuteRunAsync) && c.Queue == HangfireConstants.WorkflowQueue);

        // Pass 1a: a draining previous-version worker (whose INodeRegistry lacks trigger.external) picks up first.
        // It MUST leave the run Enqueued without emitting run.started or run.failed, and schedule a retry.
        jobs.Clear();
        await DriveEngineWithoutNodeAsync(fleet, runId, ExternalTriggerSlug.TypeKey, new FixedTimeProvider(DateTimeOffset.UtcNow));

        var afterStalePass1 = await LoadRunAsync(runId);
        afterStalePass1.Status.ShouldBe(WorkflowRunStatus.Enqueued, "a draining worker lacking trigger.external must yield without claiming or failing the run");
        afterStalePass1.Error.ShouldBeNull();
        (await CountLedgerRecordsAsync(runId)).ShouldBe(0, "yielding pre-claim writes zero premature ledger records");
        jobs.Calls.ShouldContain(c => c.ServiceType == typeof(IWorkflowEngine) && c.MethodName == nameof(IWorkflowEngine.ExecuteRunAsync) && c.Queue == HangfireConstants.WorkflowQueue);

        // Pass 1b: a current worker picks up the still-Enqueued run, executes trigger.external, and parks on flow.sleep.
        using (var currentWorkerScope = fleet.BeginScope(_fixture))
        {
            await currentWorkerScope.Resolve<IWorkflowEngine>().ExecuteRunAsync(runId, CancellationToken.None);
        }

        (await LoadRunAsync(runId)).Status.ShouldBe(WorkflowRunStatus.Suspended, "current worker executes trigger.external and suspends cleanly at flow.sleep");
        var waitId = await LoadPendingWaitIdAsync(runId);

        // Resume the sleep wait -> run transitions Suspended -> Pending -> Enqueued.
        using (var resumeScope = fleet.BeginScope(_fixture))
        {
            (await resumeScope.Resolve<IWorkflowResumeService>().ResumeWaitAsync(runId, waitId, null, CancellationToken.None)).ShouldBeTrue();
        }
        (await LoadRunAsync(runId)).Status.ShouldBe(WorkflowRunStatus.Enqueued);

        // Pass 2a: even after trigger.external is already settled Success, if a stale worker picks up the resumed walk,
        // it MUST yield pre-claim rather than crashing inside RehydrateTerminalOutputs.
        jobs.Clear();
        await DriveEngineWithoutNodeAsync(fleet, runId, ExternalTriggerSlug.TypeKey, new FixedTimeProvider(DateTimeOffset.UtcNow));
        (await LoadRunAsync(runId)).Status.ShouldBe(WorkflowRunStatus.Enqueued, "resumed walk must also yield cleanly when picked up by a worker lacking trigger.external");

        // Pass 2b: current worker picks up Pass 2 and drives the run to Success with trigger outputs intact.
        using (var currentWorkerScope = fleet.BeginScope(_fixture))
        {
            await currentWorkerScope.Resolve<IWorkflowEngine>().ExecuteRunAsync(runId, CancellationToken.None);
        }

        var completed = await LoadRunAsync(runId);
        completed.Status.ShouldBe(WorkflowRunStatus.Success);
        completed.Error.ShouldBeNull();
        completed.OutputsJson.ShouldContain("hello");
    }

    [Fact]
    public async Task Once_the_deferral_window_expires_with_no_capable_worker_the_run_fails_cleanly_naming_the_missing_type_and_worker_build()
    {
        using var fleet = new HangfireFleetHarness(_fixture.ConnectionString);
        fleet.AnnouncePreviousVersionWorker();

        var jobs = ResolveJobClient();
        using var manual = jobs.ManualExecution();

        var (teamId, userId) = await WorkflowsTestSeed.SeedTeamAsync(_fixture);
        var workflowId = await CreateExternalTriggerSleepWorkflowAsync(teamId, userId);
        var runId = await StagePendingExternalRunAsync(workflowId, teamId, "{}");

        using (var apiScope = fleet.BeginScope(_fixture))
        {
            (await apiScope.Resolve<IWorkflowRunDispatcher>().DispatchAsync(runId, CancellationToken.None)).ShouldBeTrue();
        }

        var clock = new FixedTimeProvider(DateTimeOffset.UtcNow + WorkflowEngine.UnsupportedNodeDeferralWindow + TimeSpan.FromSeconds(5));
        await DriveEngineWithoutNodeAsync(fleet, runId, ExternalTriggerSlug.TypeKey, clock);

        var failed = await LoadRunAsync(runId);
        failed.Status.ShouldBe(WorkflowRunStatus.Failure, "past the bounded deferral window, a permanently unsupported node must fail rather than loop forever");
        failed.Error.ShouldNotBeNull();
        failed.Error!.ShouldContain($"No INodeRuntime registered for TypeKey '{ExternalTriggerSlug.TypeKey}'");
        failed.Error.ShouldContain(BuildIdentity.Value);
    }

    [Fact]
    public async Task Dispatcher_isolates_runs_onto_workflows_queue_when_any_current_worker_is_live_and_falls_back_to_default_on_rollback()
    {
        var jobs = ResolveJobClient();
        using var manual = jobs.ManualExecution();

        var (teamId, userId) = await WorkflowsTestSeed.SeedTeamAsync(_fixture);
        var manualWorkflowId = await CreateManualWorkflowAsync(teamId, userId);
        var externalWorkflowId = await CreateExternalTriggerSleepWorkflowAsync(teamId, userId);

        // 1. Mixed fleet (rolling deploy / forgotten stale worker on 'default'): manual workflow still goes to 'workflows'.
        using (var mixedFleet = new HangfireFleetHarness(_fixture.ConnectionString))
        {
            mixedFleet.AnnounceCurrentWorker();
            mixedFleet.AnnouncePreviousVersionWorker();

            var manualRunId = await StagePendingManualRunAsync(manualWorkflowId, teamId);
            jobs.Clear();
            using var scope = mixedFleet.BeginScope(_fixture);
            (await scope.Resolve<IWorkflowRunDispatcher>().DispatchAsync(manualRunId, CancellationToken.None)).ShouldBeTrue();
            jobs.Calls.Single().Queue.ShouldBe(HangfireConstants.WorkflowQueue);
        }

        // 2. Rolled-back fleet (only previous-version 'default' workers live): manual workflow falls back to 'default',
        //    while external-trigger workflow stays on 'workflows' so the rolled-back worker never kills it.
        using (var rolledBackFleet = new HangfireFleetHarness(_fixture.ConnectionString))
        {
            rolledBackFleet.AnnouncePreviousVersionWorker();

            var manualRunId = await StagePendingManualRunAsync(manualWorkflowId, teamId);
            jobs.Clear();
            using (var scope = rolledBackFleet.BeginScope(_fixture))
            {
                (await scope.Resolve<IWorkflowRunDispatcher>().DispatchAsync(manualRunId, CancellationToken.None)).ShouldBeTrue();
            }
            jobs.Calls.Single().Queue.ShouldBe(HangfireConstants.DefaultQueue);

            var externalRunId = await StagePendingExternalRunAsync(externalWorkflowId, teamId, "{}");
            jobs.Clear();
            using (var scope = rolledBackFleet.BeginScope(_fixture))
            {
                (await scope.Resolve<IWorkflowRunDispatcher>().DispatchAsync(externalRunId, CancellationToken.None)).ShouldBeTrue();
            }
            jobs.Calls.Single().Queue.ShouldBe(HangfireConstants.WorkflowQueue);
        }
    }

    private async Task DriveEngineWithoutNodeAsync(HangfireFleetHarness fleet, Guid runId, string excludedTypeKey, TimeProvider clock)
    {
        using var staleWorkerScope = fleet.BeginScope(_fixture, builder =>
        {
            builder.Register(ctx => new NodeRegistry(ctx.Resolve<IEnumerable<INodeRuntime>>().Where(n => !string.Equals(n.TypeKey, excludedTypeKey, StringComparison.Ordinal))))
                .As<INodeRegistry>()
                .InstancePerLifetimeScope();
            builder.RegisterInstance(clock).As<TimeProvider>();
        });

        await staleWorkerScope.Resolve<IWorkflowEngine>().ExecuteRunAsync(runId, CancellationToken.None);
    }

    private InMemoryBackgroundJobClient ResolveJobClient()
    {
        using var scope = _fixture.BeginScope();
        return scope.Resolve<InMemoryBackgroundJobClient>();
    }

    private async Task<Guid> CreateExternalTriggerSleepWorkflowAsync(Guid teamId, Guid userId)
    {
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new NodeDefinition { Id = "start", TypeKey = ExternalTriggerSlug.TypeKey, Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.EmptyJson() },
                new NodeDefinition { Id = "nap", TypeKey = "flow.sleep", Config = WorkflowsTestSeed.Json("""{"seconds":60}"""), Inputs = WorkflowsTestSeed.EmptyJson() },
                new NodeDefinition { Id = "end", TypeKey = "builtin.terminal", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.Json("""{"echo":"{{ trigger.greeting }}"}""") },
            ],
            Edges =
            [
                new EdgeDefinition { From = "start", To = "nap" },
                new EdgeDefinition { From = "nap", To = "end" },
            ],
        };

        using var scope = _fixture.BeginScopeAs(userId, teamId, Roles.Admin);
        return await scope.Resolve<IMediator>().Send(new CreateWorkflowCommand
        {
            Name = "ext-skew-" + Guid.NewGuid().ToString("N")[..8],
            Definition = definition,
            Activations = [new WorkflowActivationInput { TypeKey = ExternalTriggerSlug.TypeKey, Config = WorkflowsTestSeed.EmptyJson(), Enabled = true }],
            Enabled = true,
        });
    }

    private async Task<Guid> CreateManualWorkflowAsync(Guid teamId, Guid userId)
    {
        using var scope = _fixture.BeginScopeAs(userId, teamId, Roles.Admin);
        return await scope.Resolve<IMediator>().Send(new CreateWorkflowCommand
        {
            Name = "man-skew-" + Guid.NewGuid().ToString("N")[..8],
            Definition = WorkflowsTestSeed.MinimalDefinition(),
            Activations = [],
            Enabled = true,
        });
    }

    private async Task<Guid> StagePendingExternalRunAsync(Guid workflowId, Guid teamId, string payloadJson) =>
        await StagePendingRunAsync(workflowId, teamId, ExternalTriggerSlug.TypeKey, WorkflowRunActorTypes.Webhook, payloadJson);

    private async Task<Guid> StagePendingManualRunAsync(Guid workflowId, Guid teamId) =>
        await StagePendingRunAsync(workflowId, teamId, WorkflowRunSourceTypes.Manual, "user", "{}");

    private async Task<Guid> StagePendingRunAsync(Guid workflowId, Guid teamId, string sourceType, string actorType, string payloadJson)
    {
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var now = DateTimeOffset.UtcNow;
        var requestId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        db.WorkflowRunRequest.Add(new WorkflowRunRequest
        {
            Id = requestId,
            TeamId = teamId,
            WorkflowId = workflowId,
            SourceType = sourceType,
            ActorType = actorType,
            ActorId = actorType == "user" ? SystemUsers.SeederId : null,
            NormalizedPayloadJson = payloadJson,
            Status = WorkflowRunRequestStatus.Consumed,
            ReceivedAt = now,
            VerifiedAt = now,
            NormalizedAt = now,
        });

        db.WorkflowRun.Add(new WorkflowRun
        {
            Id = runId,
            WorkflowId = workflowId,
            WorkflowVersion = 1,
            TeamId = teamId,
            RunRequestId = requestId,
            SourceType = sourceType,
            Status = WorkflowRunStatus.Pending,
            CreatedBy = SystemUsers.SeederId,
            LastModifiedBy = SystemUsers.SeederId,
        });

        await db.SaveChangesAsync();
        return runId;
    }

    private async Task<WorkflowRun> LoadRunAsync(Guid runId)
    {
        using var scope = _fixture.BeginScope();
        return await scope.Resolve<CodeSpaceDbContext>().WorkflowRun.AsNoTracking().SingleAsync(r => r.Id == runId);
    }

    private async Task<int> CountLedgerRecordsAsync(Guid runId)
    {
        using var scope = _fixture.BeginScope();
        return await scope.Resolve<CodeSpaceDbContext>().WorkflowRunRecord.AsNoTracking().CountAsync(r => r.RunId == runId);
    }

    private async Task<Guid> LoadPendingWaitIdAsync(Guid runId)
    {
        using var scope = _fixture.BeginScope();
        return await scope.Resolve<CodeSpaceDbContext>().WorkflowRunWait.AsNoTracking()
            .Where(w => w.RunId == runId && w.Status == WorkflowWaitStatuses.Pending)
            .Select(w => w.Id)
            .SingleAsync();
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
