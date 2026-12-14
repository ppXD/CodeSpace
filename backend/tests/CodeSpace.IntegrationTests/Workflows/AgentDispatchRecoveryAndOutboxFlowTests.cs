using Autofac;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Dispatch.Ports;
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
    [Theory]
    [InlineData("Leased")]
    [InlineData("StartGranted")]
    [InlineData("Started")]
    public async Task Expiry_releases_only_when_start_permission_has_not_been_issued(string state)
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var lease = state == "Started" ? await seed.StartAsync(service) : (await service.ClaimAsync(seed.Instance, seed.Claim)).Lease!;
        if (state == "StartGranted") (await service.GrantStartAsync(seed.Instance, new(lease.AgentRunId, lease.LeaseId, 1))).Error.ShouldBeNull();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await DispatchFixture.ExpireAsync(db, lease.AgentRunId);
        var jobs = scope.Resolve<AgentDispatchOutboxService>();
        await jobs.SweepExpiredLeasesAsync();
        await jobs.SweepExpiredLeasesAsync();
        var released = state == "Leased";
        var dispatch = await db.AgentRunDispatch.SingleAsync(row => row.AgentRunId == lease.AgentRunId);
        dispatch.DispatchState.ShouldBe(released ? "Settled" : "Uncertain");
        var events = await db.AgentRunDispatchEvent.Where(row => row.AgentRunId == lease.AgentRunId)
            .OrderBy(row => row.EventSeq).Select(row => row.EventKind).ToListAsync();
        events.Single(kind => kind is "ReleasedBeforeStart" or "MarkedUncertain").ShouldBe(released ? "ReleasedBeforeStart" : "MarkedUncertain");
        var other = seed.Instance with { AgentInstanceId = Guid.NewGuid() };
        var retry = await service.ClaimAsync(other, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"));
        retry.Error.ShouldBe(released ? null : "AlreadyClaimed");
        seed.CardId = Guid.NewGuid();
        var slot = await service.ClaimAsync(seed.Instance, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"));
        slot.Error.ShouldBe(released ? null : "InstanceBusy");
    }

    private sealed class BoardSink(Guid runId) : IBoardExecutionEventSink
    {
        public List<BoardExecutionEventEnvelope> Attempts { get; } = [];
        public Task<BoardEventDeliveryResult> DeliverAsync(BoardExecutionEventEnvelope envelope, CancellationToken cancellationToken)
        {
            Attempts.Add(envelope);
            return Task.FromResult(new BoardEventDeliveryResult(envelope.AgentRunId == runId &&
                (envelope.EventSeq != 2 || Attempts.Count(item => item.AgentRunId == runId && item.EventSeq == 2) > 1)));
        }
    }

    [Fact]
    public async Task Board_delivery_preserves_snapshots_retries_in_order_and_ignores_trials()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var lease = await seed.StartAsync(service);
        var runId = lease.AgentRunId;
        (await service.ReportProgressAsync(seed.Instance, new(runId, lease.LeaseId, 1, Guid.NewGuid(), "working"))).Error.ShouldBeNull();
        (await service.CompleteAsync(seed.Instance, DispatchFixture.Completion(lease))).Error.ShouldBeNull();
        seed.Kind = "Trial";
        var trial = (await service.ClaimAsync(seed.Instance, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Lease!;
        var sink = new BoardSink(runId);
        using var delivery = fixture.BeginScope(builder => builder.RegisterInstance(sink).As<IBoardExecutionEventSink>());
        var jobs = delivery.Resolve<AgentDispatchOutboxService>();
        (await jobs.DeliverPendingBoardEventsAsync()).ShouldBe(1);
        (await jobs.DeliverPendingBoardEventsAsync()).ShouldBe(4);
        (await jobs.DeliverPendingBoardEventsAsync()).ShouldBe(0);
        sink.Attempts.Any(item => item.AgentRunId == trial.AgentRunId).ShouldBeFalse();
        var events = sink.Attempts.Where(item => item.AgentRunId == runId).ToList();
        events.Select(item => item.EventSeq).ShouldBe(new long[] { 1, 2, 2, 3, 4, 5 });
        events.First().DispatchState.ShouldBe("Leased");
        events.First().RunStatus.ShouldBe(AgentRunStatus.Queued);
        events.Single(item => item.EventSeq == 4).Progress!.Message.ShouldBe("working");
        events.Last().Result!.Value.GetProperty("summary").GetString().ShouldBe("done");
        (await scope.Resolve<CodeSpaceDbContext>().AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == runId && row.DeliveredAt != null)).ShouldBe(5);
    }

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
        var report = new ReportProgressCommand(old.AgentRunId, old.LeaseId, 1, Guid.NewGuid(), "prior receipt");
        (await service.ReportProgressAsync(seed.Instance, report)).EventSeq.ShouldBe(4);
        await MarkUncertainAsync(db, old.AgentRunId);
        using var user = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        (await user.Resolve<IAgentDispatchService>().ForceReleaseAsync(seed.Instance.TeamId, old.AgentRunId, "offline")).Error.ShouldBe("Forbidden");
        using var admin = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId, Roles.Admin);
        (await admin.Resolve<IAgentDispatchService>().ForceReleaseAsync(seed.Instance.TeamId, old.AgentRunId, "offline")).Error.ShouldBeNull();
        (await service.ClaimAsync(seed.Instance, new(Guid.NewGuid(), Guid.NewGuid(), "Auto"))).Lease.ShouldNotBeNull();
        (await service.CompleteAsync(seed.Instance, DispatchFixture.Completion(old))).Error.ShouldBe("Stale");
        (await db.AgentRun.SingleAsync(run => run.Id == old.AgentRunId)).Status.ShouldBe(AgentRunStatus.Cancelled);
        (await db.AgentRunDispatchEvent.SingleAsync(row => row.AgentRunId == old.AgentRunId && row.EventSeq == 5)).EventKind.ShouldBe("ForceReleased");
        (await service.ReportProgressAsync(seed.Instance, report)).Error.ShouldBe("Stale");
    }

    [Theory]
    [InlineData(false, AgentRunStatus.Queued)]
    [InlineData(true, AgentRunStatus.Cancelled)]
    public async Task Orphan_sweep_preserves_stale_queued_builtin_dispatch_until_its_deadline(bool expired, AgentRunStatus expected)
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        using var manual = scope.Resolve<InMemoryBackgroundJobClient>().ManualExecution();
        var service = scope.Resolve<IAgentDispatchService>();
        var submitted = await service.SubmitBuiltInDispatchAsync(new(seed.Instance.TeamId, Guid.NewGuid(), seed.Assignment));
        submitted.Error.ShouldBeNull();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var runs = db.AgentRun.Where(run => run.Id == submitted.AgentRunId);
        var stale = DateTimeOffset.UtcNow - AgentRunLiveness.Window - TimeSpan.FromMinutes(1);
        await runs.ExecuteUpdateAsync(update => update.SetProperty(run => run.CreatedDate, stale));
        if (expired)
        {
            var deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.AgentRunDispatch.Where(row => row.AgentRunId == submitted.AgentRunId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.DispatchDeadlineAt, deadline));
        }

        await scope.Resolve<IAgentRunReconcilerService>().ReconcileAsync(CancellationToken.None);

        (await runs.AsNoTracking().SingleAsync()).Status.ShouldBe(expected);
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
