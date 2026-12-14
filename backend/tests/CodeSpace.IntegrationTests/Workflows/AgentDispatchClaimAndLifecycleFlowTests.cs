using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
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
        return new DispatchFixture { Instance = new(Guid.NewGuid(), team, user, "client", "codex-cli", "codex", "linux", null, "Active", true) };
    }

    public ILifetimeScope Open(PostgresFixture fixture) => fixture.BeginScope(builder =>
        builder.RegisterInstance(this).As<IAgentInstanceEligibilityReader>());

    public Task<AgentInstanceEligibilityResult> CheckAsync(AgentInstanceEligibilityQuery query, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentInstanceEligibilityResult(Assignment));

    public static Task ExpireAsync(CodeSpaceDbContext db, Guid runId) => db.AgentRunDispatch
        .Where(row => row.AgentRunId == runId).ExecuteUpdateAsync(update => update
            .SetProperty(row => row.LeaseExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
}

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentDispatchClaimAndLifecycleFlowTests(PostgresFixture fixture)
{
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
        var results = await Task.WhenAll(first.Resolve<IAgentDispatchService>().ClaimAsync(seed.Instance, seed.Claim),
            second.Resolve<IAgentDispatchService>().ClaimAsync(seed.Instance with { AgentInstanceId = Guid.NewGuid() },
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
        var next = (await service.ClaimAsync(instance, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Lease!;
        var command = new GrantStartCommand(next.AgentRunId, next.LeaseId, 1);
        var grant = await service.GrantStartAsync(instance, command);
        grant.Error.ShouldBeNull();
        (await service.GrantStartAsync(instance, command)).ShouldBe(grant);
        (await service.ReleaseBeforeStartAsync(instance, new(next.AgentRunId, next.LeaseId, 1, "late"))).Error.ShouldNotBeNull();
        var db = scope.Resolve<CodeSpaceDbContext>();
        (await db.AgentRun.SingleAsync(run => run.Id == first.AgentRunId)).Status.ShouldBe(AgentRunStatus.Cancelled);
        (await db.AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == next.AgentRunId)).ShouldBe(2);
    }
}
