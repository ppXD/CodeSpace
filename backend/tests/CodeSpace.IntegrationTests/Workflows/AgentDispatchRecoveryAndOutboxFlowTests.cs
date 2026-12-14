using Autofac;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Jobs.RecurringJobs;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Dispatch.Ports;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.IntegrationTests.Infrastructure.Jobs;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using MediatR;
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
        var reconciler = new AgentDispatchReconcilerRecurringJob(scope.Resolve<IMediator>());
        await reconciler.Execute();
        await reconciler.Execute();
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconciliation_propagates_cancellation_but_isolates_a_failed_save_and_retries_it(bool builtIn)
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var parent = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        using var scope = parent.BeginLifetimeScope(builder => builder.RegisterInstance(seed).As<IAgentInstanceEligibilityReader>());
        using var manual = scope.Resolve<InMemoryBackgroundJobClient>().ManualExecution();
        var service = scope.Resolve<IAgentDispatchService>();
        var db = scope.Resolve<CodeSpaceDbContext>();
        async Task<Guid> PrepareAsync()
        {
            seed.CardId = Guid.NewGuid();
            if (builtIn)
            {
                var submitted = await service.SubmitBuiltInDispatchAsync(new(seed.Instance.TeamId, Guid.NewGuid(), seed.Assignment));
                var runId = submitted.AgentRunId!.Value;
                await db.AgentRun.Where(run => run.Id == runId).ExecuteUpdateAsync(update => update.SetProperty(run => run.Status, AgentRunStatus.Succeeded));
                return runId;
            }
            var instance = seed.Instance with { AgentInstanceId = Guid.NewGuid() };
            var lease = (await service.ClaimAsync(instance, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Lease!;
            await DispatchFixture.ExpireAsync(db, lease.AgentRunId);
            return lease.AgentRunId;
        }

        var first = await PrepareAsync();
        var second = await PrepareAsync();
        Exception failure = new OperationCanceledException();
        using var faulty = scope.BeginLifetimeScope(builder => builder.RegisterType<CodeSpaceDbContext>()
            .InstancePerLifetimeScope().OnActivated(args => args.Instance.SavingChanges += (_, _) =>
            {
                if (args.Instance.ChangeTracker.Entries<AgentRunDispatch>().Any(entry => entry.Entity.AgentRunId == first))
                    throw failure;
            }));
        async Task ReconcileAsync(ILifetimeScope target)
        {
            if (builtIn) await target.Resolve<IAgentDispatchService>().SyncBuiltInDispatchesAsync();
            else await target.Resolve<AgentDispatchOutboxService>().SweepExpiredLeasesAsync();
        }
        Task<string> StateAsync(Guid runId) => db.AgentRunDispatch.Where(row => row.AgentRunId == runId)
            .Select(row => row.DispatchState).SingleAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => ReconcileAsync(faulty));
        (await StateAsync(second)).ShouldBe(builtIn ? "Queued" : "Leased");
        failure = new InvalidOperationException("save failed");
        await ReconcileAsync(faulty);
        (await StateAsync(first)).ShouldBe(builtIn ? "Queued" : "Leased");
        (await StateAsync(second)).ShouldBe("Settled");
        await ReconcileAsync(scope);
        (await StateAsync(first)).ShouldBe("Settled");
    }

    private sealed class BoardSink(Guid runId, Guid? otherRunId = null, Func<CancellationToken, Task>? onSecond = null) : IBoardExecutionEventSink
    {
        public List<BoardExecutionEventEnvelope> Attempts { get; } = [];
        public async Task<BoardEventDeliveryResult> DeliverAsync(BoardExecutionEventEnvelope envelope, CancellationToken cancellationToken)
        {
            Attempts.Add(envelope);
            if (envelope.AgentRunId == otherRunId) return new(true);
            if (envelope.AgentRunId != runId) return new(false);
            if (envelope.EventSeq != 2) return new(true);
            if (onSecond != null) await onSecond(cancellationToken);
            return new(Attempts.Count(item => item.AgentRunId == runId && item.EventSeq == 2) > 1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Board_sink_exception_commits_the_delivered_prefix_and_continues_other_runs(bool timeout)
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var first = await seed.StartAsync(service);
        seed.CardId = Guid.NewGuid();
        var other = (await service.ClaimAsync(seed.Instance with { AgentInstanceId = Guid.NewGuid() }, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Lease!;
        Exception failure = timeout ? new TaskCanceledException("sink timeout") : new InvalidOperationException("offline");
        var sink = new BoardSink(first.AgentRunId, other.AgentRunId, _ => throw failure);
        using var delivery = fixture.BeginScope(builder => builder.RegisterInstance(sink).As<IBoardExecutionEventSink>());
        var jobs = delivery.Resolve<AgentDispatchOutboxService>();
        (await jobs.DeliverPendingBoardEventsAsync()).ShouldBe(2);
        (await jobs.DeliverPendingBoardEventsAsync()).ShouldBe(0);
        sink.Attempts.Where(item => item.AgentRunId == first.AgentRunId).Select(item => item.EventSeq).ShouldBe(new long[] { 1, 2, 2 });
        var events = scope.Resolve<CodeSpaceDbContext>().AgentRunDispatchEvent;
        (await events.CountAsync(item => item.AgentRunId == other.AgentRunId && item.DeliveredAt != null)).ShouldBe(1);
        (await events.CountAsync(item => item.AgentRunId == first.AgentRunId && item.DeliveredAt != null)).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Board_sink_database_failure_neither_leaks_changes_nor_aborts_the_prefix(bool sqlError)
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var runId = (await seed.StartAsync(scope.Resolve<IAgentDispatchService>())).AgentRunId;
        using var delivery = fixture.BeginScope(builder => builder.Register<IBoardExecutionEventSink>(context =>
        {
            var sinkDb = context.Resolve<CodeSpaceDbContext>();
            return new BoardSink(runId, onSecond: async token =>
            {
                var run = await sinkDb.AgentRun.SingleAsync(row => row.Id == runId, token);
                run.Error = "uncommitted sink change";
                if (sqlError) await sinkDb.Database.ExecuteSqlRawAsync("SELECT 1 / 0", token);
                throw new InvalidOperationException("sink failed");
            });
        }).InstancePerLifetimeScope());

        (await delivery.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync()).ShouldBe(1);

        var db = scope.Resolve<CodeSpaceDbContext>();
        (await db.AgentRun.SingleAsync(row => row.Id == runId)).Error.ShouldBeNull();
        (await db.AgentRunDispatchEvent.Where(item => item.AgentRunId == runId && item.DeliveredAt != null)
            .Select(item => item.EventSeq).SingleAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Board_delivery_continues_other_runs_after_an_internal_save_timeout()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var first = (await service.ClaimAsync(seed.Instance, seed.Claim)).Lease!;
        seed.CardId = Guid.NewGuid();
        var other = (await service.ClaimAsync(seed.Instance with { AgentInstanceId = Guid.NewGuid() }, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Lease!;
        using var delivery = fixture.BeginScope(builder =>
        {
            builder.RegisterInstance(new BoardSink(first.AgentRunId, other.AgentRunId)).As<IBoardExecutionEventSink>();
            builder.RegisterType<CodeSpaceDbContext>().InstancePerLifetimeScope().OnActivated(args => args.Instance.SavingChanges += (_, _) =>
            {
                if (args.Instance.ChangeTracker.Entries<AgentRunDispatchEvent>().Any(entry => entry.Entity.AgentRunId == first.AgentRunId))
                    throw new TaskCanceledException("save timeout");
            });
        });

        (await delivery.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync()).ShouldBe(1);
        var events = scope.Resolve<CodeSpaceDbContext>().AgentRunDispatchEvent;
        (await events.SingleAsync(item => item.AgentRunId == first.AgentRunId)).DeliveredAt.ShouldBeNull();
        (await events.SingleAsync(item => item.AgentRunId == other.AgentRunId)).DeliveredAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task Board_delivery_isolates_a_failed_delivery_scope()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var first = (await service.ClaimAsync(seed.Instance, seed.Claim)).Lease!;
        seed.CardId = Guid.NewGuid();
        var other = (await service.ClaimAsync(seed.Instance with { AgentInstanceId = Guid.NewGuid() }, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Lease!;
        var sink = new BoardSink(first.AgentRunId, other.AgentRunId);
        var attempts = 0;
        using var delivery = fixture.BeginScope(builder => builder.Register<IBoardExecutionEventSink>(_ =>
            ++attempts == 1 ? throw new InvalidOperationException("sink unavailable") : sink));
        var jobs = delivery.Resolve<AgentDispatchOutboxService>();
        var delivered = await jobs.DeliverPendingBoardEventsAsync();
        delivered.ShouldBeGreaterThan(0);
        (delivered + await jobs.DeliverPendingBoardEventsAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task Board_delivery_propagates_cancellation_without_acknowledging_the_batch()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var runId = (await seed.StartAsync(scope.Resolve<IAgentDispatchService>())).AgentRunId;
        using var cancellation = new CancellationTokenSource();
        var sink = new BoardSink(runId, onSecond: token =>
        {
            cancellation.Cancel();
            return Task.FromCanceled(token);
        });
        using var delivery = fixture.BeginScope(builder => builder.RegisterInstance(sink).As<IBoardExecutionEventSink>());
        var error = await Should.ThrowAsync<TaskCanceledException>(() => delivery.Resolve<AgentDispatchOutboxService>()
            .DeliverPendingBoardEventsAsync(cancellation.Token));
        error.CancellationToken.ShouldBe(cancellation.Token);
        sink.Attempts.Where(item => item.AgentRunId == runId).Select(item => item.EventSeq).ShouldBe(new long[] { 1, 2 });
        (await scope.Resolve<CodeSpaceDbContext>().AgentRunDispatchEvent.AnyAsync(item => item.AgentRunId == runId && item.DeliveredAt != null)).ShouldBeFalse();
    }

    private sealed class AcceptBoardSink(Guid boardId) : IBoardExecutionEventSink
    {
        public Task<BoardEventDeliveryResult> DeliverAsync(BoardExecutionEventEnvelope envelope, CancellationToken cancellationToken) =>
            Task.FromResult(new BoardEventDeliveryResult(envelope.BoardId == boardId));
    }

    [Fact]
    public async Task Board_delivery_limits_each_batch_to_100_oldest_pending_runs_breaking_ties_by_run_id()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var runIds = new List<Guid>();
        for (var index = 0; index < 101; index++)
        {
            seed.CardId = Guid.NewGuid();
            var lease = (await service.ClaimAsync(seed.Instance, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Lease.ShouldNotBeNull();
            (await service.RequestCancelAsync(seed.Instance.TeamId, lease.AgentRunId)).Error.ShouldBeNull();
            runIds.Add(lease.AgentRunId);
        }
        runIds.Sort();
        var events = scope.Resolve<CodeSpaceDbContext>().AgentRunDispatchEvent.Where(item => runIds.Contains(item.AgentRunId));
        var oldest = runIds[^1];
        await events.ExecuteUpdateAsync(update => update.SetProperty(item => item.CreatedAt,
            item => item.AgentRunId == oldest && item.EventSeq == 1 ? DateTimeOffset.UnixEpoch : DateTimeOffset.UnixEpoch.AddDays(1)));
        using var delivery = fixture.BeginScope(builder => builder.RegisterInstance(new AcceptBoardSink(seed.BoardId)).As<IBoardExecutionEventSink>());
        var jobs = delivery.Resolve<AgentDispatchOutboxService>();

        (await jobs.DeliverPendingBoardEventsAsync()).ShouldBe(200);
        (await events.Where(item => item.DeliveredAt == null).Select(item => item.AgentRunId).Distinct().SingleAsync()).ShouldBe(runIds[^2]);
        (await jobs.DeliverPendingBoardEventsAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task Board_delivery_skips_a_locked_head_without_delivering_later_events()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var runId = (await seed.StartAsync(scope.Resolve<IAgentDispatchService>())).AgentRunId;
        var db = scope.Resolve<CodeSpaceDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM agent_run_dispatch_event WHERE agent_run_id = {runId} AND event_seq = 1 FOR UPDATE");
        var sink = new BoardSink(runId);
        using var delivery = fixture.BeginScope(builder => builder.RegisterInstance(sink).As<IBoardExecutionEventSink>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        (await delivery.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(timeout.Token)).ShouldBe(0);
        sink.Attempts.ShouldNotContain(item => item.AgentRunId == runId);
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
        await new AgentDispatchOutboxRecurringJob(delivery.Resolve<IMediator>()).Execute();
        (await scope.Resolve<CodeSpaceDbContext>().AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == runId && row.DeliveredAt != null)).ShouldBe(1);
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
        if (!granted) (await service.CompleteAsync(seed.Instance, DispatchFixture.Completion(lease))).Error.ShouldBe("Stale");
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
    public async Task Builtin_unique_conflict_replays_and_requeues_the_winning_run()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var parent = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        var jobs = parent.Resolve<InMemoryBackgroundJobClient>();
        using var manual = jobs.ManualExecution();
        var command = new SubmitBuiltInDispatchCommand(seed.Instance.TeamId, Guid.NewGuid(), seed.Assignment);
        var competing = new SubmitDuringAdmission(parent.Resolve<IAgentDispatchService>(), command);
        using var scope = parent.BeginLifetimeScope(builder => builder.RegisterInstance(competing).As<IAdmissionController>());

        var replay = await scope.Resolve<IAgentDispatchService>().SubmitBuiltInDispatchAsync(command);

        replay.AgentRunId.ShouldNotBeNull();
        replay.ShouldBe(competing.Winner);
        jobs.Calls.Count(call => call.RunId == replay.AgentRunId).ShouldBe(2);
        (await parent.Resolve<CodeSpaceDbContext>().AgentRun.CountAsync(run => run.TeamId == seed.Instance.TeamId)).ShouldBe(1);
    }

    private sealed class SubmitDuringAdmission(IAgentDispatchService service, SubmitBuiltInDispatchCommand command) : IAdmissionController
    {
        public SubmitBuiltInDispatchResult? Winner { get; private set; }

        public async Task EnsureAgentRunAdmittedAsync(Guid teamId, CancellationToken cancellationToken) =>
            Winner = await service.SubmitBuiltInDispatchAsync(command, cancellationToken);
    }

    [Fact]
    public async Task Builtin_retry_after_enqueue_failure_requeues_the_committed_run()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        var jobs = scope.Resolve<InMemoryBackgroundJobClient>();
        using var manual = jobs.ManualExecution();
        var command = new SubmitBuiltInDispatchCommand(seed.Instance.TeamId, Guid.NewGuid(), seed.Assignment);
        var service = scope.Resolve<IAgentDispatchService>();
        jobs.ThrowOnEnqueue = new InvalidOperationException("queue unavailable");
        await Should.ThrowAsync<InvalidOperationException>(() => service.SubmitBuiltInDispatchAsync(command));
        var db = scope.Resolve<CodeSpaceDbContext>();
        var dispatch = await db.AgentRunDispatch.SingleAsync(row => row.ExecutionRequestId == command.ExecutionRequestId);
        (await db.AgentRun.SingleAsync(run => run.Id == dispatch.AgentRunId)).Status.ShouldBe(AgentRunStatus.Queued);
        var changed = command with { Assignment = command.Assignment with { AssignmentRevision = 3 } };
        (await service.SubmitBuiltInDispatchAsync(changed)).Error.ShouldBe("Conflict");
        jobs.Calls.ShouldNotContain(call => call.RunId == dispatch.AgentRunId);
        (await service.SubmitBuiltInDispatchAsync(command)).ShouldBe(new SubmitBuiltInDispatchResult(null, dispatch.AgentRunId));
        jobs.Calls.Single(call => call.RunId == dispatch.AgentRunId).Queue.ShouldBe(HangfireConstants.AgentQueue);
        (await db.AgentRun.CountAsync(run => run.TeamId == seed.Instance.TeamId)).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Builtin_cancel_settles_once_and_fences_a_running_executor(bool running)
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        using var manual = scope.Resolve<InMemoryBackgroundJobClient>().ManualExecution();
        var service = scope.Resolve<IAgentDispatchService>();
        var runId = (await service.SubmitBuiltInDispatchAsync(new(seed.Instance.TeamId, Guid.NewGuid(), seed.Assignment))).AgentRunId!.Value;
        var db = scope.Resolve<CodeSpaceDbContext>();
        var runs = db.AgentRun.AsNoTracking().Where(run => run.Id == runId);
        if (running)
        {
            await runs.ExecuteUpdateAsync(update => update.SetProperty(run => run.Status, AgentRunStatus.Running));
            await service.SyncBuiltInDispatchesAsync();
        }
        var epoch = (await runs.SingleAsync()).FenceEpoch;
        (await service.RequestCancelAsync(seed.Instance.TeamId, runId)).Error.ShouldBeNull();
        (await service.RequestCancelAsync(seed.Instance.TeamId, runId)).Error.ShouldBeNull();
        var cancelled = await runs.SingleAsync();
        cancelled.Status.ShouldBe(AgentRunStatus.Cancelled);
        cancelled.FenceEpoch.ShouldBe(running ? epoch + 1 : epoch);
        cancelled.Error.ShouldNotBeNullOrWhiteSpace();
        (await db.AgentRunDispatch.SingleAsync(row => row.AgentRunId == runId)).DispatchState.ShouldBe("Settled");
        (await db.AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == runId && row.EventKind == "Cancelled")).ShouldBe(1);
    }

    [Fact]
    public async Task Builtin_cancel_waiting_on_a_concurrent_claim_cancels_the_new_running_epoch()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        using var manual = scope.Resolve<InMemoryBackgroundJobClient>().ManualExecution();
        var service = scope.Resolve<IAgentDispatchService>();
        var runId = (await service.SubmitBuiltInDispatchAsync(new(seed.Instance.TeamId, Guid.NewGuid(), seed.Assignment))).AgentRunId!.Value;
        var db = scope.Resolve<CodeSpaceDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var runs = db.AgentRun.Where(run => run.Id == runId);
        await runs.ExecuteUpdateAsync(update => update.SetProperty(run => run.Status, AgentRunStatus.Running)
            .SetProperty(run => run.FenceEpoch, 7));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cancellation = service.RequestCancelAsync(seed.Instance.TeamId, runId, timeout.Token);
        while (!await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
            """).SingleAsync(timeout.Token))
            await Task.Delay(10, timeout.Token);
        await transaction.CommitAsync();
        (await cancellation).Error.ShouldBeNull();
        var cancelled = await runs.AsNoTracking().SingleAsync();
        cancelled.Status.ShouldBe(AgentRunStatus.Cancelled);
        cancelled.FenceEpoch.ShouldBe(8);
    }

    [Fact]
    public async Task Builtin_requeues_only_while_queued_and_mirrors_running_and_terminal_states_without_a_lease()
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
        var calls = jobs.Calls.Where(item => item.RunId == runId).ToList();
        calls.Count.ShouldBe(2);
        calls.ShouldAllBe(call => call.ServiceType == typeof(IAgentRunExecutor)
            && call.MethodName == nameof(IAgentRunExecutor.ExecuteAsync) && call.Queue == HangfireConstants.AgentQueue);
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
        (await service.SubmitBuiltInDispatchAsync(command)).ShouldBe(submitted);
        await new AgentDispatchReconcilerRecurringJob(scope.Resolve<IMediator>()).Execute();
        (await dispatch.SingleAsync()).DispatchState.ShouldBe("Started");
        await runs.ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, AgentRunStatus.Succeeded));
        await service.SyncBuiltInDispatchesAsync();
        await service.SyncBuiltInDispatchesAsync();
        (await dispatch.SingleAsync()).DispatchState.ShouldBe("Settled");
        (await service.SubmitBuiltInDispatchAsync(command)).ShouldBe(submitted);
        jobs.Calls.Count(item => item.RunId == runId).ShouldBe(2);
        (await db.AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == runId && row.EventKind == "Delivered")).ShouldBe(1);
    }
}
