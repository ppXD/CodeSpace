using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.IntegrationTests.Infrastructure.Jobs;
using CodeSpace.IntegrationTests.Workflows.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

internal sealed class DispatchFixture : IAgentInstanceEligibilityReader
{
    public required AuthenticatedAgentInstance Instance { get; init; }
    public Guid CardId { get; set; } = Guid.NewGuid();
    public Guid BoardId { get; } = Guid.NewGuid();
    public string Kind { get; set; } = "BoardCard";
    public ClaimDispatchCommand Claim { get; } = new(Guid.NewGuid(), Guid.NewGuid(), "Auto");
    public DispatchAssignment Assignment => new(Kind, CardId, Kind == "Trial" ? null : BoardId, 2,
        new AgentTask { Goal = "dispatch", Harness = "codex-cli" }, DateTimeOffset.UtcNow.AddHours(1));

    public static async Task<DispatchFixture> CreateAsync(PostgresFixture fixture)
    {
        var (team, user) = await WorkflowsTestSeed.SeedTeamAsync(fixture);
        return new DispatchFixture { Instance = await AgentInstanceSeed.ClientAsync(fixture, team, user) };
    }

    public Task<AuthenticatedAgentInstance> AnotherClientAsync(PostgresFixture fixture) =>
        AgentInstanceSeed.ClientAsync(fixture, Instance.TeamId, Instance.OwnerUserId);

    public ILifetimeScope Open(PostgresFixture fixture) => fixture.BeginScope(builder =>
        builder.RegisterInstance(this).As<IAgentInstanceEligibilityReader>());

    public Task<AgentInstanceEligibilityResult> CheckAsync(AgentInstanceEligibilityQuery query, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentInstanceEligibilityResult(Assignment));

    public static Task ExpireAsync(CodeSpaceDbContext db, Guid runId) => db.AgentRunDispatch
        .Where(row => row.AgentRunId == runId).ExecuteUpdateAsync(update => update
            .SetProperty(row => row.LeaseExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));

    public async Task<DispatchLease> StartAsync(IAgentDispatchService service)
    {
        var lease = (await service.ClaimAsync(Instance, Claim)).Lease.ShouldNotBeNull();
        (await service.GrantStartAsync(Instance, new(lease.AgentRunId, lease.LeaseId, 1))).Error.ShouldBeNull();
        var start = new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, 1, "session");
        (await service.MarkStartedAsync(Instance, start)).Error.ShouldBeNull();
        (await service.MarkStartedAsync(Instance, start)).Error.ShouldBeNull();
        return lease;
    }

    public static CompleteRunCommand Completion(DispatchLease lease) => new(lease.AgentRunId, lease.LeaseId,
        lease.LeaseGeneration, AgentRunStatus.Succeeded, JsonSerializer.SerializeToElement(new { summary = "done" }));
}

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentDispatchClaimAndLifecycleFlowTests(PostgresFixture fixture)
{
    private sealed class AtCapacity : IAdmissionController
    {
        public Task EnsureAgentRunAdmittedAsync(Guid teamId, CancellationToken cancellationToken) =>
            throw new AgentRunAdmissionException("At capacity");
    }

    [Fact]
    public async Task Admission_limit_returns_a_structured_rejection_without_creating_a_run()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var parent = seed.Open(fixture);
        using var scope = parent.BeginLifetimeScope(builder => builder.RegisterInstance(new AtCapacity()).As<IAdmissionController>());
        var result = await scope.Resolve<IAgentDispatchService>().ClaimAsync(seed.Instance, seed.Claim);
        result.Error.ShouldBe("CapacityExceeded");
        result.Lease.ShouldBeNull();
        (await scope.Resolve<CodeSpaceDbContext>().AgentRun.AnyAsync(run => run.TeamId == seed.Instance.TeamId)).ShouldBeFalse();
    }

    [Fact]
    public async Task Builtin_admission_limit_rejects_without_creating_a_run()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var parent = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        using var scope = parent.BeginLifetimeScope(builder => builder.RegisterInstance(new AtCapacity()).As<IAdmissionController>());
        var result = await scope.Resolve<IAgentDispatchService>().SubmitBuiltInDispatchAsync(new(seed.Instance.TeamId, Guid.NewGuid(), seed.Assignment));
        result.Error.ShouldBe("CapacityExceeded");
        result.AgentRunId.ShouldBeNull();
        (await scope.Resolve<CodeSpaceDbContext>().AgentRun.AnyAsync(run => run.TeamId == seed.Instance.TeamId)).ShouldBeFalse();
    }

    [Fact]
    public async Task Builtin_retry_after_the_persisted_deadline_does_not_enqueue_the_run()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = fixture.BeginScopeAs(seed.Instance.OwnerUserId, seed.Instance.TeamId);
        var jobs = scope.Resolve<InMemoryBackgroundJobClient>();
        using var manual = jobs.ManualExecution();
        var service = scope.Resolve<IAgentDispatchService>();
        var command = new SubmitBuiltInDispatchCommand(seed.Instance.TeamId, Guid.NewGuid(), seed.Assignment);
        jobs.ThrowOnEnqueue = new InvalidOperationException("queue unavailable");
        await Should.ThrowAsync<InvalidOperationException>(() => service.SubmitBuiltInDispatchAsync(command));
        var dispatch = scope.Resolve<CodeSpaceDbContext>().AgentRunDispatch
            .Where(row => row.ExecutionRequestId == command.ExecutionRequestId);
        var runId = await dispatch.Select(row => row.AgentRunId).SingleAsync();
        await dispatch.ExecuteUpdateAsync(update => update.SetProperty(row => row.DispatchDeadlineAt, DateTimeOffset.UtcNow.AddMinutes(-1)));

        (await service.SubmitBuiltInDispatchAsync(command)).Error.ShouldBe("Stale");
        jobs.Calls.ShouldNotContain(call => call.RunId == runId);
    }

    [Fact]
    public async Task Builtin_authority_denial_rejects_without_creating_a_run()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = fixture.BeginScopeAs(null, seed.Instance.TeamId);
        var result = await scope.Resolve<IAgentDispatchService>().SubmitBuiltInDispatchAsync(new(seed.Instance.TeamId, Guid.NewGuid(), seed.Assignment));
        result.Error.ShouldBe("Ineligible");
        result.AgentRunId.ShouldBeNull();
        (await scope.Resolve<CodeSpaceDbContext>().AgentRun.AnyAsync(run => run.TeamId == seed.Instance.TeamId)).ShouldBeFalse();
    }

    [Fact]
    public async Task Grant_replay_after_cancel_returns_original_permission_only_to_the_valid_lease()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var lease = (await service.ClaimAsync(seed.Instance, seed.Claim)).Lease.ShouldNotBeNull();
        var command = new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration);
        var granted = await service.GrantStartAsync(seed.Instance, command);
        granted.StartGrantedAt.ShouldNotBeNull();
        (await service.RequestCancelAsync(seed.Instance.TeamId, lease.AgentRunId)).Error.ShouldBeNull();

        (await service.GrantStartAsync(seed.Instance, command)).ShouldBe(granted);
        (await service.GrantStartAsync(seed.Instance, command with { LeaseId = Guid.NewGuid() })).Error.ShouldBe("Stale");
        (await scope.Resolve<CodeSpaceDbContext>().AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == lease.AgentRunId)).ShouldBe(2);
    }

    [Fact]
    public async Task Running_dispatch_renews_serializes_concurrent_progress_and_settles_once()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var lease = await seed.StartAsync(service);
        var db = scope.Resolve<CodeSpaceDbContext>();
        var runId = lease.AgentRunId;
        (await db.AgentRun.AsNoTracking().SingleAsync(run => run.Id == runId)).Status.ShouldBe(AgentRunStatus.Running);
        (await db.AgentRunDispatch.AsNoTracking().SingleAsync(row => row.AgentRunId == runId)).ExternalSessionRef.ShouldBe("session");
        var renewal = await service.RenewLeaseAsync(seed.Instance, new(runId, lease.LeaseId, 1));
        renewal.LeaseExpiresAt!.Value.ShouldBeGreaterThan(lease.LeaseExpiresAt);
        var reports = await Task.WhenAll(Enumerable.Range(0, 4).Select(index => service.ReportProgressAsync(seed.Instance,
            new(runId, lease.LeaseId, 1, Guid.NewGuid(), $"step {index}"))));
        reports.Select(report => report.EventSeq!.Value).Order().ShouldBe(new long[] { 4, 5, 6, 7 });
        var done = DispatchFixture.Completion(lease);
        (await service.CompleteAsync(seed.Instance, done)).Error.ShouldBeNull();
        (await service.CompleteAsync(seed.Instance, done)).Error.ShouldBeNull();
        var settled = await db.AgentRun.SingleAsync(run => run.Id == runId);
        settled.Status.ShouldBe(AgentRunStatus.Succeeded);
        var normalized = JsonSerializer.Deserialize<AgentRunResult>(settled.ResultJson!, AgentJson.Options)!;
        normalized.Status.ShouldBe(settled.Status);
        normalized.Summary.ShouldBe("done");
        normalized.ExitReason.ShouldNotBeNullOrWhiteSpace();
        (await db.AgentRunDispatch.SingleAsync(row => row.AgentRunId == runId)).DispatchState.ShouldBe("Settled");
        (await db.AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == runId)).ShouldBe(8);
        (await service.ClaimAsync(seed.Instance, new(Guid.NewGuid(), Guid.NewGuid(), "Auto"))).Lease.ShouldNotBeNull();
    }

    [Fact]
    public async Task Settled_completion_conflicts_on_changed_status_or_result_and_preserves_the_original_receipt()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var done = DispatchFixture.Completion(await seed.StartAsync(service));
        (await service.CompleteAsync(seed.Instance, done)).Error.ShouldBeNull();

        (await service.CompleteAsync(seed.Instance, done with { Status = AgentRunStatus.Failed })).Error.ShouldBe("Conflict");
        var changed = done with { Result = JsonSerializer.SerializeToElement(new { summary = "changed" }) };
        (await service.CompleteAsync(seed.Instance, changed)).Error.ShouldBe("Conflict");
        (await service.CompleteAsync(seed.Instance, done)).Error.ShouldBeNull();
        var events = scope.Resolve<CodeSpaceDbContext>().AgentRunDispatchEvent.Where(row => row.AgentRunId == done.AgentRunId);
        (await events.SingleAsync(row => row.EventSeq > 3)).EventKind.ShouldBe("Delivered");
    }

    [Fact]
    public async Task Progress_replays_original_receipt_after_settlement_and_detects_changed_messages()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var lease = await seed.StartAsync(service);
        var command = new ReportProgressCommand(lease.AgentRunId, lease.LeaseId, 1, Guid.NewGuid(), "progress");
        var receipt = await service.ReportProgressAsync(seed.Instance, command);
        receipt.EventSeq.ShouldBe(4);
        (await service.ReportProgressAsync(seed.Instance, command)).ShouldBe(receipt);
        (await service.CompleteAsync(seed.Instance, DispatchFixture.Completion(lease))).Error.ShouldBeNull();
        (await service.ReportProgressAsync(seed.Instance, command)).ShouldBe(receipt);
        (await service.ReportProgressAsync(seed.Instance, command with { Message = "changed" })).Error.ShouldBe("Conflict");
        (await service.ReportProgressAsync(seed.Instance, command with { ReportId = Guid.NewGuid() })).Error.ShouldBe("Stale");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stale_lease_cannot_report_renew_or_settle(bool wrongId)
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var lease = await seed.StartAsync(service);
        var stale = wrongId ? lease with { LeaseId = Guid.NewGuid() } : lease with { LeaseGeneration = 2 };
        (await service.ReportProgressAsync(seed.Instance, new(stale.AgentRunId, stale.LeaseId, stale.LeaseGeneration, Guid.NewGuid(), "late"))).Error.ShouldBe("Stale");
        (await service.RenewLeaseAsync(seed.Instance, new(stale.AgentRunId, stale.LeaseId, stale.LeaseGeneration))).Error.ShouldBe("Stale");
        (await service.CompleteAsync(seed.Instance, DispatchFixture.Completion(stale))).Error.ShouldBe("Stale");
        var db = scope.Resolve<CodeSpaceDbContext>();
        (await db.AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == lease.AgentRunId)).ShouldBe(3);
        (await db.AgentRun.SingleAsync(run => run.Id == lease.AgentRunId)).Status.ShouldBe(AgentRunStatus.Running);
    }

    [Fact]
    public async Task Dispatch_index_migration_excludes_existing_trials_without_fabricating_receipts()
    {
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TABLE agent_run_dispatch (agent_run_id int, source_kind text, agent_host_type text,
                dispatch_state text, created_at timestamptz) ON COMMIT DROP;
            CREATE TEMP TABLE agent_run_dispatch_event (agent_run_id int, event_seq bigint, created_at timestamptz,
                delivered_at timestamptz) ON COMMIT DROP;
            CREATE INDEX ix_agent_run_dispatch_event_undelivered ON agent_run_dispatch_event (created_at, agent_run_id, event_seq)
                WHERE delivered_at IS NULL;
            INSERT INTO agent_run_dispatch (agent_run_id, source_kind) VALUES (1, 'Trial'), (2, 'BoardCard');
            INSERT INTO agent_run_dispatch_event (agent_run_id, event_seq, delivered_at) VALUES
                (1, 1, NULL), (2, 1, NOW()), (2, 2, NULL);
            """);
        var script = Path.Combine(AppContext.BaseDirectory, "Persistence", "DbUpFiles", "0255_agent_run_dispatch_indexes.sql");
        await db.Database.ExecuteSqlRawAsync(await File.ReadAllTextAsync(script));

        var rows = await db.Database.SqlQueryRaw<string>("""
            SELECT concat(agent_run_id, ':', event_seq, ':', requires_delivery::text, ':', (delivered_at IS NOT NULL)::text) AS "Value"
            FROM agent_run_dispatch_event ORDER BY agent_run_id, event_seq
            """).ToListAsync();
        rows.ShouldBe(new[] { "1:1:false:false", "2:1:true:true", "2:2:true:false" });
    }

    [Fact]
    public async Task Only_board_events_require_delivery_and_trials_have_no_receipt()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var board = await seed.StartAsync(service);
        (await service.CompleteAsync(seed.Instance, DispatchFixture.Completion(board))).Error.ShouldBeNull();
        seed.Kind = "Trial";
        var trial = (await service.ClaimAsync(seed.Instance, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Lease.ShouldNotBeNull();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var pending = await db.Database.SqlQuery<Guid>($"""
            SELECT agent_run_id AS "Value" FROM agent_run_dispatch_event
            WHERE agent_run_id IN ({board.AgentRunId}, {trial.AgentRunId}) AND requires_delivery AND delivered_at IS NULL
            """).ToListAsync();
        pending.Count.ShouldBe(4);
        pending.ShouldAllBe(runId => runId == board.AgentRunId);
        (await db.AgentRunDispatchEvent.SingleAsync(item => item.AgentRunId == trial.AgentRunId)).DeliveredAt.ShouldBeNull();
    }

    [Fact]
    public async Task Claim_creates_agent_run_dispatch_and_claimed_event_atomically()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var result = await scope.Resolve<IAgentDispatchService>().ClaimAsync(seed.Instance, seed.Claim);
        var lease = result.Lease.ShouldNotBeNull();
        result.Task!.Goal.ShouldBe("dispatch");
        result.Task.ExecutionAuthority.ShouldBeNull();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var run = await db.AgentRun.SingleAsync(row => row.Id == lease.AgentRunId);
        run.AgentHostType.ShouldBe("client");
        run.AgentInstanceId.ShouldBe(seed.Instance.AgentInstanceId);
        run.Harness.ShouldBe(seed.Instance.Harness);
        run.Status.ShouldBe(AgentRunStatus.Queued);
        var dispatch = await db.AgentRunDispatch.SingleAsync(row => row.AgentRunId == run.Id);
        dispatch.DispatchState.ShouldBe("Leased");
        dispatch.LeaseGeneration.ShouldBe(1);
        var claimed = await db.AgentRunDispatchEvent.SingleAsync(row => row.AgentRunId == run.Id);
        claimed.EventSeq.ShouldBe(1);
        claimed.EventKind.ShouldBe("Claimed");
    }

    [Fact]
    public async Task Claim_replay_with_same_claim_request_id_returns_active_lease_and_rejects_after_expiry()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var lease = (await service.ClaimAsync(seed.Instance, seed.Claim)).Lease.ShouldNotBeNull();
        (await service.ClaimAsync(seed.Instance, seed.Claim)).Lease.ShouldBe(lease);
        await DispatchFixture.ExpireAsync(scope.Resolve<CodeSpaceDbContext>(), lease.AgentRunId);
        (await service.ClaimAsync(seed.Instance, seed.Claim)).Error.ShouldBe("Stale");
    }

    [Fact]
    public async Task Concurrent_claims_for_same_board_card_grant_exactly_one_lease()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var first = seed.Open(fixture);
        using var second = seed.Open(fixture);
        var other = await seed.AnotherClientAsync(fixture);
        var results = await Task.WhenAll(first.Resolve<IAgentDispatchService>().ClaimAsync(seed.Instance, seed.Claim),
            second.Resolve<IAgentDispatchService>().ClaimAsync(other,
                seed.Claim with { ClaimRequestId = Guid.NewGuid() }));
        results.Count(result => result.Lease != null).ShouldBe(1);
        results.Single(result => result.Lease == null).Error.ShouldBe("AlreadyClaimed");
        (await first.Resolve<CodeSpaceDbContext>().AgentRun.CountAsync(run => run.TeamId == seed.Instance.TeamId)).ShouldBe(1);
    }

    [Fact]
    public async Task Claim_rejects_auto_mode_when_auto_accept_disabled_but_allows_manual_mode()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var manual = seed.Instance with { AutoAcceptEnabled = false };
        (await service.ClaimAsync(seed.Instance with { OwnerUserId = Guid.NewGuid() }, seed.Claim)).Error.ShouldBe("Ineligible");
        (await service.ClaimAsync(manual, seed.Claim)).Error.ShouldBe("Ineligible");
        (await service.ClaimAsync(manual, seed.Claim with { Mode = "Manual" })).Lease.ShouldNotBeNull();
        seed.CardId = Guid.NewGuid();
        (await service.ClaimAsync(manual, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Error.ShouldBe("InstanceBusy");
    }

    [Fact]
    public async Task ReleaseBeforeStart_succeeds_before_GrantStart_and_is_rejected_after_GrantStart()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var instance = seed.Instance;
        var first = (await service.ClaimAsync(instance, seed.Claim)).Lease!;
        (await service.ReleaseBeforeStartAsync(instance, new(first.AgentRunId, first.LeaseId, 1, "workspace"))).Error.ShouldBeNull();
        (await service.CompleteAsync(instance, DispatchFixture.Completion(first))).Error.ShouldBe("Stale");
        var next = (await service.ClaimAsync(instance, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Lease!;
        var command = new GrantStartCommand(next.AgentRunId, next.LeaseId, 1);
        var grant = await service.GrantStartAsync(instance, command);
        grant.Error.ShouldBeNull();
        (await service.GrantStartAsync(instance, command)).ShouldBe(grant);
        (await service.ReleaseBeforeStartAsync(instance, new(next.AgentRunId, next.LeaseId, 1, "late"))).Error.ShouldNotBeNull();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var cancelled = await db.AgentRun.SingleAsync(run => run.Id == first.AgentRunId);
        cancelled.Status.ShouldBe(AgentRunStatus.Cancelled);
        JsonSerializer.Deserialize<AgentRunResult>(cancelled.ResultJson!, AgentJson.Options)!.Status.ShouldBe(AgentRunStatus.Cancelled);
        (await db.AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == next.AgentRunId)).ShouldBe(2);
    }
}
