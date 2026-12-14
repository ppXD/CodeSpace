using Autofac;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.IntegrationTests.Infrastructure.Jobs;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentDispatchRecoveryAndOutboxFlowTests(PostgresFixture fixture)
{
    private static Task MarkUncertainAsync(CodeSpaceDbContext db, Guid runId) => db.AgentRunDispatch
        .Where(row => row.AgentRunId == runId).ExecuteUpdateAsync(update => update.SetProperty(row => row.DispatchState, "Uncertain"));

    [Fact]
    public async Task Reconnect_checks_session_rotates_lease_and_fences_the_original_device()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var old = await seed.StartAsync(service);
        await MarkUncertainAsync(scope.Resolve<CodeSpaceDbContext>(), old.AgentRunId);
        (await service.ReconcileReconnectAsync(seed.Instance, new(old.AgentRunId, "other"))).Error.ShouldBe("Stale");
        var lease = (await service.ReconcileReconnectAsync(seed.Instance, new(old.AgentRunId, "session"))).Lease.ShouldNotBeNull();
        lease.LeaseGeneration.ShouldBe(2);
        lease.LeaseId.ShouldNotBe(old.LeaseId);
        (await service.ClaimAsync(seed.Instance, seed.Claim)).Error.ShouldBe("Stale");
        (await service.CompleteAsync(seed.Instance, DispatchFixture.Completion(old))).Error.ShouldBe("Stale");
        (await service.CompleteAsync(seed.Instance, DispatchFixture.Completion(lease))).Error.ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_only_settles_immediately_before_permission(bool granted)
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var lease = (await service.ClaimAsync(seed.Instance, seed.Claim)).Lease!;
        if (granted) (await service.GrantStartAsync(seed.Instance, new(lease.AgentRunId, lease.LeaseId, 1))).Error.ShouldBeNull();
        (await service.RequestCancelAsync(seed.Instance.TeamId, lease.AgentRunId)).Error.ShouldBeNull();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var row = await db.AgentRunDispatch.SingleAsync(item => item.AgentRunId == lease.AgentRunId);
        row.CancelRequestedAt.ShouldNotBeNull();
        row.DispatchState.ShouldBe(granted ? "StartGranted" : "Settled");
        (await db.AgentRun.SingleAsync(run => run.Id == lease.AgentRunId)).Status.ShouldBe(granted ? AgentRunStatus.Queued : AgentRunStatus.Cancelled);
    }

    [Fact]
    public async Task Admin_force_release_frees_card_and_rejects_late_completion()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var old = await seed.StartAsync(service);
        var db = scope.Resolve<CodeSpaceDbContext>();
        await MarkUncertainAsync(db, old.AgentRunId);
        using var user = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        (await user.Resolve<IAgentDispatchService>().ForceReleaseAsync(seed.Instance.TeamId, old.AgentRunId, "offline")).Error.ShouldBe("Forbidden");
        using var admin = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId, Roles.Admin);
        (await admin.Resolve<IAgentDispatchService>().ForceReleaseAsync(seed.Instance.TeamId, old.AgentRunId, "offline")).Error.ShouldBeNull();
        (await service.ClaimAsync(seed.Instance, new(Guid.NewGuid(), Guid.NewGuid(), "Auto"))).Lease.ShouldNotBeNull();
        (await service.CompleteAsync(seed.Instance, DispatchFixture.Completion(old))).Error.ShouldBe("Stale");
        (await db.AgentRun.SingleAsync(run => run.Id == old.AgentRunId)).Status.ShouldBe(AgentRunStatus.Cancelled);
        (await db.AgentRunDispatchEvent.SingleAsync(row => row.AgentRunId == old.AgentRunId && row.EventSeq == 4)).EventKind.ShouldBe("ForceReleased");
    }

    [Fact]
    public async Task Builtin_enqueues_once_and_mirrors_running_and_terminal_states_without_a_lease()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        var jobs = scope.Resolve<InMemoryBackgroundJobClient>();
        using var manual = jobs.ManualExecution();
        var service = scope.Resolve<IAgentDispatchService>();
        var command = new SubmitBuiltInDispatchCommand(seed.Instance.TeamId, Guid.NewGuid(), seed.Assignment);
        var submitted = await service.SubmitBuiltInDispatchAsync(command);
        var runId = submitted.AgentRunId!.Value;
        (await service.SubmitBuiltInDispatchAsync(command)).ShouldBe(submitted);
        var call = jobs.Calls.Single(item => item.RunId == runId);
        call.ServiceType.ShouldBe(typeof(IAgentRunExecutor));
        call.MethodName.ShouldBe(nameof(IAgentRunExecutor.ExecuteAsync));
        call.Queue.ShouldBe(HangfireConstants.AgentQueue);
        var db = scope.Resolve<CodeSpaceDbContext>();
        var dispatch = db.AgentRunDispatch.AsNoTracking().Where(row => row.AgentRunId == runId);
        var queued = await dispatch.SingleAsync();
        queued.LeaseGeneration.ShouldBe(0);
        queued.DispatchState.ShouldBe("Queued");
        var runs = db.AgentRun.Where(run => run.Id == runId);
        var run = await runs.AsNoTracking().SingleAsync();
        run.AgentHostType.ShouldBe("builtin");
        run.AgentInstanceId.ShouldBeNull();
        await runs.ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, AgentRunStatus.Running));
        await service.SyncBuiltInDispatchesAsync();
        (await dispatch.SingleAsync()).DispatchState.ShouldBe("Started");
        await runs.ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, AgentRunStatus.Succeeded));
        await service.SyncBuiltInDispatchesAsync();
        await service.SyncBuiltInDispatchesAsync();
        (await dispatch.SingleAsync()).DispatchState.ShouldBe("Settled");
        (await db.AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == runId && row.EventKind == "Delivered")).ShouldBe(1);
    }
}
