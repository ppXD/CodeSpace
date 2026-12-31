using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using CodeSpace.Messages.Queries.Agents;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentConcurrencyClaimAndProjectionTests(PostgresFixture fixture)
{
    private static IDisposable Connect(ILifetimeScope scope, Guid instanceId) =>
        scope.Resolve<IAgentInstanceConnectionRegistry>().Register(instanceId, (_, _) => Task.CompletedTask, () => { });

    private static async Task<Guid> CreateBoardAsync(PostgresFixture fixture, Guid teamId, Guid ownerUserId)
    {
        var groupId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var slug = $"conc-{boardId:N}";
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO board_group (id, team_id, slug, name, created_by, last_modified_by)
            VALUES ({groupId}, {teamId}, {slug}, 'Concurrency group', {ownerUserId}, {ownerUserId});
            INSERT INTO board (id, team_id, group_id, slug, name, created_by, last_modified_by)
            VALUES ({boardId}, {teamId}, {groupId}, {slug}, 'Concurrency board', {ownerUserId}, {ownerUserId});
            """);
        return boardId;
    }

    private static async Task<Guid> SeedBoardDispatchAsync(
        PostgresFixture fixture,
        Guid teamId,
        Guid ownerUserId,
        Guid boardId,
        Guid instanceId,
        int cardNumber)
    {
        var cardId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var deadline = DateTimeOffset.UtcNow.AddHours(1);
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO board_card (
                id, team_id, board_id, card_number, title, description_md, status, completion_policy,
                labels_jsonb, repository_id, active_lease_id, current_execution_request_id,
                assignment_revision, dispatch_mode, target_assignee_user_id, target_agent_instance_id,
                dispatch_deadline_at, current_agent_run_id, dispatch_managed, created_by, last_modified_by)
            VALUES (
                {cardId}, {teamId}, {boardId}, {cardNumber}, {$"card-{cardNumber}"}, 'concurrency test',
                'PendingDispatch', 'ExternalConfirm', '[]'::jsonb, NULL, NULL, {requestId},
                1, 'Instance', {ownerUserId}, {instanceId},
                {deadline}, NULL, TRUE, {ownerUserId}, {ownerUserId})
            """);
        return requestId;
    }

    private async Task<ClaimDispatchResult> ClaimBoardCardAsync(
        AuthenticatedAgentInstance device,
        Guid executionRequestId,
        string mode = AgentClaimModes.Auto)
    {
        using var scope = fixture.BeginScope();
        return await scope.Resolve<IAgentDispatchService>().ClaimAsync(
            device,
            new ClaimDispatchCommand(executionRequestId, Guid.NewGuid(), mode),
            CancellationToken.None);
    }

    [Fact]
    public async Task ClaimAsync_allows_two_concurrent_board_runs_and_rejects_third_with_InstanceBusy()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding("conc-two") with
        {
            AutoAcceptEnabled = true,
            MaxConcurrentRuns = 2,
            SourceOrigin = AgentInstanceSourceOrigins.MetisBot
        });
        var boardId = await CreateBoardAsync(fixture, team.Id, team.Member);
        var req1 = await SeedBoardDispatchAsync(fixture, team.Id, team.Member, boardId, binding.InstanceId, 1);
        var req2 = await SeedBoardDispatchAsync(fixture, team.Id, team.Member, boardId, binding.InstanceId, 2);
        var req3 = await SeedBoardDispatchAsync(fixture, team.Id, team.Member, boardId, binding.InstanceId, 3);

        AuthenticatedAgentInstance device;
        using (var authScope = fixture.BeginScope())
        {
            device = (await authScope.Resolve<IAgentInstanceAuthVerifier>()
                .VerifyTokenAsync(binding.RawToken!, CancellationToken.None)).ShouldNotBeNull();
        }

        var dto = await team.Send(new GetAgentInstanceQuery(binding.InstanceId));
        dto.MaxConcurrentRuns.ShouldBe(2);
        dto.DispatchScope.ShouldBe(AgentInstanceDispatchScopes.OwnerAssignedOnly);
        dto.SourceOrigin.ShouldBe(AgentInstanceSourceOrigins.MetisBot);
        dto.ActiveRunCount.ShouldBe(0);

        var c1 = await ClaimBoardCardAsync(device, req1);
        c1.Error.ShouldBeNull();
        c1.Lease.ShouldNotBeNull();

        var c2 = await ClaimBoardCardAsync(device, req2);
        c2.Error.ShouldBeNull();
        c2.Lease.ShouldNotBeNull();
        c2.Lease.AgentRunId.ShouldNotBe(c1.Lease.AgentRunId);

        var c3 = await ClaimBoardCardAsync(device, req3);
        c3.Error.ShouldBe("InstanceBusy");
        c3.Lease.ShouldBeNull();

        using var verifyScope = fixture.BeginScope();
        var count = await verifyScope.Resolve<BoardDispatchLifecycleService>()
            .CountActiveDispatchesAsync(team.Id, binding.InstanceId, CancellationToken.None);
        count.ShouldBe(2);
    }

    [Fact]
    public async Task ClaimAsync_concurrent_race_never_exceeds_max_concurrent_runs()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding("conc-race") with
        {
            AutoAcceptEnabled = true,
            MaxConcurrentRuns = 2
        });
        var boardId = await CreateBoardAsync(fixture, team.Id, team.Member);
        var requestIds = new List<Guid>(4);
        for (var i = 1; i <= 4; i++)
            requestIds.Add(await SeedBoardDispatchAsync(fixture, team.Id, team.Member, boardId, binding.InstanceId, i));

        AuthenticatedAgentInstance device;
        using (var authScope = fixture.BeginScope())
        {
            device = (await authScope.Resolve<IAgentInstanceAuthVerifier>()
                .VerifyTokenAsync(binding.RawToken!, CancellationToken.None)).ShouldNotBeNull();
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = requestIds.Select(async reqId =>
        {
            await gate.Task;
            return await ClaimBoardCardAsync(device, reqId);
        }).ToArray();
        gate.SetResult();

        var results = await Task.WhenAll(tasks);
        results.Count(r => r.Error == null && r.Lease != null).ShouldBe(2);
        results.Count(r => r.Error == "InstanceBusy" && r.Lease == null).ShouldBe(2);

        using var verifyScope = fixture.BeginScope();
        var active = await verifyScope.Resolve<BoardDispatchLifecycleService>()
            .CountActiveDispatchesAsync(team.Id, binding.InstanceId, CancellationToken.None);
        active.ShouldBe(2);
    }

    [Fact]
    public async Task SubmitTrial_respects_instance_max_concurrent_runs()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding("trial-conc") with { AutoAcceptEnabled = true });

        using var scope = fixture.BeginScope();
        using var connected = Connect(scope, binding.InstanceId);
        var device = (await scope.Resolve<IAgentInstanceAuthVerifier>()
            .VerifyTokenAsync(binding.RawToken!, CancellationToken.None)).ShouldNotBeNull();
        var dispatch = scope.Resolve<IAgentDispatchService>();

        // MaxConcurrentRuns = 1: 1st trial claimed -> 2nd trial rejected.
        var first = await team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "first"));
        var claim1 = await dispatch.ClaimAsync(device, new ClaimDispatchCommand(first.ExecutionRequestId, Guid.NewGuid(), AgentClaimModes.Auto), CancellationToken.None);
        claim1.Error.ShouldBeNull();

        var rejectedAtOne = await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "second")));
        rejectedAtOne.Kind.ShouldBe(FailureKind.Conflict);
        rejectedAtOne.Message.ShouldBe("执行端并发槽位已满，请等待在途任务完成后再发起试运行。");

        // Increase MaxConcurrentRuns to 2 -> 2nd trial allowed and claimable.
        var updated = await team.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, 1, "settings", MaxConcurrentRuns: 2));
        updated.MaxConcurrentRuns.ShouldBe(2);

        var second = await team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "second"));
        second.Dispatched.ShouldBeTrue();
        var claim2 = await dispatch.ClaimAsync(device, new ClaimDispatchCommand(second.ExecutionRequestId, Guid.NewGuid(), AgentClaimModes.Auto), CancellationToken.None);
        claim2.Error.ShouldBeNull();

        // With 2 active runs and MaxConcurrentRuns = 2 -> 3rd trial rejected.
        var rejectedAtTwo = await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "third")));
        rejectedAtTwo.Kind.ShouldBe(FailureKind.Conflict);
        rejectedAtTwo.Message.ShouldBe("执行端并发槽位已满，请等待在途任务完成后再发起试运行。");
    }

    [Fact]
    public async Task Projection_returns_single_row_and_correct_acceptance_status_for_multi_run_instance()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding("proj-conc") with
        {
            AutoAcceptEnabled = true,
            MaxConcurrentRuns = 3
        });

        var repoA = team.Repository;
        var repoB = await AgentInstanceSeed.CreateRepositoryAsync(fixture, team.Id);
        using (var presenceScope = fixture.BeginScope())
        {
            var db = presenceScope.Resolve<CodeSpaceDbContext>();
            db.AgentInstancePresence.Add(new AgentInstancePresence
            {
                TeamId = team.Id,
                AgentInstanceId = binding.InstanceId,
                LastSeenAt = DateTimeOffset.UtcNow,
                DeviceLabel = "Mac-Multi",
                ReportedCapabilitiesJson = JsonSerializer.Serialize(new { mappedRepositoryIds = new[] { repoB, repoA } })
            });
            await db.SaveChangesAsync();
        }

        // 1 active Leased run out of 3 -> still Auto, single row, ActiveRunCount = 1.
        var run1 = await team.SeedHistoryRunAsync(binding.InstanceId, status: AgentRunStatus.Running, dispatchState: AgentDispatchStates.Leased);
        using (var updateScope = fixture.BeginScope())
        {
            var db = updateScope.Resolve<CodeSpaceDbContext>();
            await db.AgentRunDispatch.Where(d => d.AgentRunId == run1.AgentRunId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.LeaseGeneration, 1));
        }

        var onePage = await team.Send(new ListAgentInstancesQuery { AcceptanceStatus = "Auto" });
        onePage.Items.Count.ShouldBe(1);
        onePage.Items[0].ActiveRunCount.ShouldBe(1);
        onePage.Items[0].AcceptanceStatus.ShouldBe("Auto");
        onePage.Items[0].MappedRepositoryIds.ShouldNotBeNull();
        onePage.Items[0].MappedRepositoryIds!.ShouldBe(new[] { repoA, repoB }.Order().ToArray());

        // Viewer must not see MappedRepositoryIds; Admin sees them.
        var viewerDto = await team.Send(new GetAgentInstanceQuery(binding.InstanceId), team.Viewer);
        viewerDto.MappedRepositoryIds.ShouldBeNull();
        var adminDto = await team.Send(new GetAgentInstanceQuery(binding.InstanceId), team.Admin);
        adminDto.MappedRepositoryIds.ShouldNotBeNull();

        // 2 active runs out of 3 -> still Auto (and Manual when auto-accept off), single row, GetAsync does not throw.
        var run2 = await team.SeedHistoryRunAsync(binding.InstanceId, status: AgentRunStatus.Running, dispatchState: AgentDispatchStates.Started);
        using (var updateScope = fixture.BeginScope())
        {
            var db = updateScope.Resolve<CodeSpaceDbContext>();
            await db.AgentRunDispatch.Where(d => d.AgentRunId == run2.AgentRunId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.LeaseGeneration, 1));
        }

        var twoPage = await team.Send(new ListAgentInstancesQuery());
        twoPage.Items.Count.ShouldBe(1);
        twoPage.Items[0].ActiveRunCount.ShouldBe(2);
        twoPage.Items[0].AcceptanceStatus.ShouldBe("Auto");
        var twoDetail = await team.Send(new GetAgentInstanceQuery(binding.InstanceId));
        twoDetail.ActiveRunCount.ShouldBe(2);
        twoDetail.AcceptanceStatus.ShouldBe("Auto");

        // Turning off auto-accept while under capacity (2 < 3) shows Manual.
        var manualDetail = await team.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, 1, "settings", AutoAcceptEnabled: false));
        manualDetail.AcceptanceStatus.ShouldBe("Manual");
        manualDetail.ActiveRunCount.ShouldBe(2);

        // Lowering MaxConcurrentRuns to 2 (2 >= 2) switches AcceptanceStatus to Busy.
        var busyDetail = await team.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, manualDetail.Version, "settings", MaxConcurrentRuns: 2));
        busyDetail.AcceptanceStatus.ShouldBe("Busy");
        busyDetail.ActiveRunCount.ShouldBe(2);
        (await team.Send(new ListAgentInstancesQuery { AcceptanceStatus = "Busy" })).Items.Single().Id.ShouldBe(binding.InstanceId);

        // Marking one dispatch Uncertain switches AcceptanceStatus to Uncertain (even when raising cap back to 3).
        using (var updateScope = fixture.BeginScope())
        {
            var db = updateScope.Resolve<CodeSpaceDbContext>();
            await db.AgentRunDispatch.Where(d => d.AgentRunId == run2.AgentRunId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.DispatchState, AgentDispatchStates.Uncertain));
        }
        var uncertainFull = await team.Send(new GetAgentInstanceQuery(binding.InstanceId));
        uncertainFull.AcceptanceStatus.ShouldBe("Uncertain");
        uncertainFull.ActiveRunCount.ShouldBe(2);

        var uncertainUnderCap = await team.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, busyDetail.Version, "settings", MaxConcurrentRuns: 3));
        uncertainUnderCap.AcceptanceStatus.ShouldBe("Uncertain");
        uncertainUnderCap.ActiveRunCount.ShouldBe(2);
        (await team.Send(new ListAgentInstancesQuery { AcceptanceStatus = "Uncertain" })).Items.Single().Id.ShouldBe(binding.InstanceId);

        // Batch count helper returns aggregated counts per instance.
        using var batchScope = fixture.BeginScope();
        var batch = await batchScope.Resolve<BoardDispatchLifecycleService>()
            .CountActiveDispatchesBatchAsync(team.Id, [binding.InstanceId, Guid.NewGuid()], CancellationToken.None);
        batch[binding.InstanceId].ShouldBe(2);
        batch.Count.ShouldBe(1);
    }

    [Fact]
    public async Task UpdateSettings_enforces_owner_only_for_dispatch_scope_and_max_concurrent_runs()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding("settings-conc"));
        var id = binding.InstanceId;

        // Register validation: invalid MaxConcurrentRuns / SourceOrigin rejected.
        (await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(team.Binding("bad-max-0") with { MaxConcurrentRuns = 0 }))).Kind.ShouldBe(FailureKind.Invalid);
        (await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(team.Binding("bad-max-9") with { MaxConcurrentRuns = 9 }))).Kind.ShouldBe(FailureKind.Invalid);
        (await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(team.Binding("bad-origin") with { SourceOrigin = "unknown" }))).Kind.ShouldBe(FailureKind.Invalid);

        // Non-owner member (including Admin) cannot change MaxConcurrentRuns or DispatchScope.
        var adminScopeEx = await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new ChangeAgentInstanceStateCommand(id, 1, "settings", DispatchScope: AgentInstanceDispatchScopes.TeamPool), team.Admin));
        adminScopeEx.Kind.ShouldBe(FailureKind.Forbidden);

        var adminMaxEx = await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new ChangeAgentInstanceStateCommand(id, 1, "settings", MaxConcurrentRuns: 4), team.Admin));
        adminMaxEx.Kind.ShouldBe(FailureKind.Forbidden);

        // Invalid MaxConcurrentRuns and DispatchScope rejected for Owner.
        (await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new ChangeAgentInstanceStateCommand(id, 1, "settings", MaxConcurrentRuns: 0)))).Kind.ShouldBe(FailureKind.Invalid);
        (await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new ChangeAgentInstanceStateCommand(id, 1, "settings", MaxConcurrentRuns: 9)))).Kind.ShouldBe(FailureKind.Invalid);
        (await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new ChangeAgentInstanceStateCommand(id, 1, "settings", DispatchScope: "Global")))).Kind.ShouldBe(FailureKind.Invalid);

        // Valid Owner updates bump version; idempotent replays keep version unchanged.
        var updated = await team.Send(new ChangeAgentInstanceStateCommand(
            id, 1, "settings", MaxConcurrentRuns: 4, DispatchScope: AgentInstanceDispatchScopes.TeamPool));
        updated.MaxConcurrentRuns.ShouldBe(4);
        updated.DispatchScope.ShouldBe(AgentInstanceDispatchScopes.TeamPool);
        updated.Version.ShouldBe(2L);

        var replay = await team.Send(new ChangeAgentInstanceStateCommand(
            id, 1, "settings", MaxConcurrentRuns: 4, DispatchScope: AgentInstanceDispatchScopes.TeamPool));
        replay.Version.ShouldBe(2L);
    }
}
