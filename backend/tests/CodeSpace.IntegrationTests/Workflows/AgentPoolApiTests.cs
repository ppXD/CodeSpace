using Autofac;
using CodeSpace.Api.Controllers;
using CodeSpace.Core.Authorization;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using CodeSpace.Messages.Queries.Agents;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentPoolApiTests(PostgresFixture fixture)
{
    private async Task<Guid> CreateInstanceAsync(
        DeviceTeam team,
        string bindingKey,
        Guid? ownerUserId = null,
        string dispatchScope = AgentInstanceDispatchScopes.TeamPool,
        bool autoAcceptEnabled = true,
        string lifecycleStatus = "Active",
        DateTimeOffset? lastSeenAt = null,
        IReadOnlyList<string>? labels = null,
        int maxConcurrentRuns = 1)
    {
        var owner = ownerUserId ?? team.Member;
        var binding = await team.Send(team.Binding(bindingKey) with { AutoAcceptEnabled = autoAcceptEnabled }, owner);
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var entity = await db.AgentInstance.SingleAsync(i => i.Id == binding.InstanceId);
        entity.DispatchScope = dispatchScope;
        entity.LifecycleStatus = lifecycleStatus;
        entity.PauseReason = lifecycleStatus == "Paused" ? "Manual" : null;
        entity.MaxConcurrentRuns = maxConcurrentRuns;
        if (lastSeenAt.HasValue)
        {
            db.AgentInstancePresence.Add(new AgentInstancePresence
            {
                TeamId = team.Id,
                AgentInstanceId = binding.InstanceId,
                LastSeenAt = lastSeenAt.Value,
                DeviceLabel = bindingKey,
            });
        }
        if (labels is { Count: > 0 })
        {
            foreach (var label in labels)
            {
                db.AgentInstanceLabel.Add(new AgentInstanceLabel
                {
                    TeamId = team.Id,
                    AgentInstanceId = binding.InstanceId,
                    LabelKey = label,
                });
            }
        }
        await db.SaveChangesAsync();
        return binding.InstanceId;
    }

    private async Task<Guid> CreateUserAsync(Guid teamId, TeamRole role)
    {
        var userId = Guid.NewGuid();
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        db.User.Add(new User { Id = userId, Name = $"u-{userId:N}", Email = $"{userId:N}@x" });
        db.TeamMembership.Add(new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = userId, Role = role });
        await db.SaveChangesAsync();
        return userId;
    }

    private async Task<(Guid CardId, Guid ExecutionRequestId)> SeedOpenPoolAssignmentAsync(
        Guid teamId,
        Guid ownerUserId,
        Guid poolId)
    {
        var groupId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var slug = $"pool-{boardId:N}";
        var deadline = DateTimeOffset.UtcNow.AddHours(2);
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO board_group (id, team_id, slug, name, created_by, last_modified_by)
            VALUES ({groupId}, {teamId}, {slug}, 'Pool group', {ownerUserId}, {ownerUserId});
            INSERT INTO board (id, team_id, group_id, slug, name, created_by, last_modified_by)
            VALUES ({boardId}, {teamId}, {groupId}, {slug}, 'Pool board', {ownerUserId}, {ownerUserId});
            INSERT INTO board_card (
                id, team_id, board_id, card_number, title, description_md, status, completion_policy,
                labels_jsonb, repository_id, active_lease_id, current_execution_request_id,
                assignment_revision, dispatch_mode, target_assignee_user_id, target_agent_instance_id,
                target_agent_pool_id, dispatch_deadline_at, current_agent_run_id, dispatch_managed,
                created_by, last_modified_by)
            VALUES (
                {cardId}, {teamId}, {boardId}, 1, 'pool card', 'pool delete guard test',
                'PendingDispatch', 'ExternalConfirm', '[]'::jsonb, NULL, NULL, {requestId},
                1, 'Pool', NULL, NULL,
                {poolId}, {deadline}, NULL, TRUE,
                {ownerUserId}, {ownerUserId});
            """);
        return (cardId, requestId);
    }

    private async Task<TResult> CallControllerAsync<TResult>(
        Guid userId,
        Guid teamId,
        Func<AgentPoolsController, Task<IActionResult>> action) where TResult : class, IActionResult
    {
        using var scope = fixture.BeginScopeAs(userId, teamId);
        var controller = new AgentPoolsController(scope.Resolve<IMediator>());
        var result = await action(controller);
        return result.ShouldBeOfType<TResult>();
    }

    [Fact]
    public async Task Create_list_get_and_update_enforce_slug_uniqueness_validation_and_version_concurrency()
    {
        var team = await DeviceTeam.Create(fixture);
        var otherTeam = await DeviceTeam.Create(fixture);

        var createdResult = await CallControllerAsync<CreatedResult>(
            team.Member,
            team.Id,
            c => c.Create(new CreateAgentPoolCommand
            {
                Name = "  Backend Pool  ",
                Slug = "backend-pool-1",
                Description = "  Handles backend cards  ",
                RoutingStrategy = AgentPoolRoutingStrategies.LeastBusy,
                DefaultSelector = new BoardDispatchSelector
                {
                    RequiredLabels = ["GPU", "gpu", "Linux"],
                    PreferredHarness = "  codex-cli  ",
                    RequiredCapabilities = ["Docker", "docker"],
                },
            }, CancellationToken.None));

        createdResult.StatusCode.ShouldBe(201);
        var created = createdResult.Value.ShouldBeOfType<AgentPoolDetailDto>();
        created.Name.ShouldBe("Backend Pool");
        created.Slug.ShouldBe("backend-pool-1");
        created.Description.ShouldBe("Handles backend cards");
        created.RoutingStrategy.ShouldBe(AgentPoolRoutingStrategies.LeastBusy);
        created.DefaultSelector.ShouldNotBeNull();
        created.DefaultSelector.Strategy.ShouldBe(AgentPoolRoutingStrategies.LeastBusy);
        created.DefaultSelector.RequiredLabels.ShouldBe(["gpu", "linux"]);
        created.DefaultSelector.PreferredHarness.ShouldBe("codex-cli");
        created.DefaultSelector.RequiredCapabilities.ShouldBe(["docker"]);
        created.MemberCount.ShouldBe(0);
        created.EffectiveMemberCount.ShouldBe(0);
        created.OnlineAutoMemberCount.ShouldBe(0);
        created.Members.ShouldBeEmpty();
        created.Version.ShouldBe(1L);

        // Invalid slugs and unsupported selector strategies return 400 Invalid.
        foreach (var badSlug in new[] { "", "UpperCase", "-leading-dash", "has space", new string('a', 65) })
        {
            var invalid = await Should.ThrowAsync<AgentInstanceException>(() => team.Send(new CreateAgentPoolCommand
            {
                Name = "Bad Slug",
                Slug = badSlug,
            }));
            invalid.Kind.ShouldBe(FailureKind.Invalid);
        }

        var badSelector = await Should.ThrowAsync<AgentInstanceException>(() => team.Send(new CreateAgentPoolCommand
        {
            Name = "Bad Selector",
            Slug = "bad-selector",
            DefaultSelector = new BoardDispatchSelector { Strategy = "round_robin" },
        }));
        badSelector.Kind.ShouldBe(FailureKind.Invalid);

        // Duplicate slug within same team returns 409 Conflict.
        var dup = await Should.ThrowAsync<AgentInstanceException>(() => team.Send(new CreateAgentPoolCommand
        {
            Name = "Duplicate",
            Slug = "backend-pool-1",
        }));
        dup.Kind.ShouldBe(FailureKind.Conflict);

        // Same slug in another team is allowed.
        var otherCreated = await otherTeam.Send(new CreateAgentPoolCommand
        {
            Name = "Other Team Pool",
            Slug = "backend-pool-1",
        });
        otherCreated.Id.ShouldNotBe(created.Id);

        // List and Get via controller.
        var listResult = await CallControllerAsync<OkObjectResult>(
            team.Member, team.Id, c => c.List(CancellationToken.None));
        var summaries = listResult.Value.ShouldBeAssignableTo<IReadOnlyList<AgentPoolSummaryDto>>().ShouldNotBeNull();
        summaries.Count.ShouldBe(1);
        summaries[0].Id.ShouldBe(created.Id);
        summaries[0].Slug.ShouldBe("backend-pool-1");

        var getResult = await CallControllerAsync<OkObjectResult>(
            team.Member, team.Id, c => c.Get(created.Id, CancellationToken.None));
        getResult.Value.ShouldBeOfType<AgentPoolDetailDto>().Id.ShouldBe(created.Id);

        // Update succeeds with current version, clears description on whitespace, normalizes selector.
        var patchResult = await CallControllerAsync<OkObjectResult>(
            team.Member,
            team.Id,
            c => c.Update(created.Id, new AgentPoolsController.UpdateInput(
                Version: created.Version,
                Name: "Backend Pool V2",
                Description: "   ",
                RoutingStrategy: null,
                DefaultSelector: new BoardDispatchSelector { RequiredLabels = ["Backend"] }),
                CancellationToken.None));
        var updated = patchResult.Value.ShouldBeOfType<AgentPoolDetailDto>();
        updated.Name.ShouldBe("Backend Pool V2");
        updated.Slug.ShouldBe("backend-pool-1");
        updated.Description.ShouldBeNull();
        updated.DefaultSelector.ShouldNotBeNull();
        updated.DefaultSelector.RequiredLabels.ShouldBe(["backend"]);
        updated.DefaultSelector.PreferredHarness.ShouldBeNull();
        updated.Version.ShouldBe(2L);

        // Stale version on PATCH returns 409 Conflict.
        var stale = await Should.ThrowAsync<AgentInstanceException>(() => team.Send(new UpdateAgentPoolCommand
        {
            Id = created.Id,
            Version = 1,
            Name = "Stale Update",
        }));
        stale.Kind.ShouldBe(FailureKind.Conflict);

        // Cross-team GET/PATCH/DELETE return 404 NotFound.
        (await Should.ThrowAsync<AgentInstanceException>(() => otherTeam.Send(new GetAgentPoolQuery(created.Id))))
            .Kind.ShouldBe(FailureKind.NotFound);
        (await Should.ThrowAsync<AgentInstanceException>(() => otherTeam.Send(new DeleteAgentPoolCommand(created.Id))))
            .Kind.ShouldBe(FailureKind.NotFound);

        // Deleting allows reusing the same slug within the team.
        await CallControllerAsync<NoContentResult>(
            team.Member, team.Id, c => c.Delete(created.Id, CancellationToken.None));
        var recreated = await team.Send(new CreateAgentPoolCommand
        {
            Name = "Recreated",
            Slug = "backend-pool-1",
        });
        recreated.Id.ShouldNotBe(created.Id);
    }

    [Fact]
    public async Task Put_members_allows_pool_scope_disabled_and_computes_effective_and_online_auto_counts()
    {
        var team = await DeviceTeam.Create(fixture);
        var now = DateTimeOffset.UtcNow;
        var deactivatedOwner = await CreateUserAsync(team.Id, TeamRole.Member);

        var onlineAutoId = await CreateInstanceAsync(
            team, "online-auto",
            dispatchScope: AgentInstanceDispatchScopes.TeamPool,
            autoAcceptEnabled: true,
            lifecycleStatus: "Active",
            lastSeenAt: now,
            labels: ["gpu"],
            maxConcurrentRuns: 3);
        var manualOnlyId = await CreateInstanceAsync(
            team, "manual-only",
            dispatchScope: AgentInstanceDispatchScopes.TeamPool,
            autoAcceptEnabled: false,
            lifecycleStatus: "Active",
            lastSeenAt: now,
            maxConcurrentRuns: 2);
        var offlineAutoId = await CreateInstanceAsync(
            team, "offline-auto",
            dispatchScope: AgentInstanceDispatchScopes.TeamPool,
            autoAcceptEnabled: true,
            lifecycleStatus: "Active",
            lastSeenAt: now.AddHours(-10),
            maxConcurrentRuns: 1);
        var scopeDisabledId = await CreateInstanceAsync(
            team, "scope-disabled",
            dispatchScope: AgentInstanceDispatchScopes.OwnerAssignedOnly,
            autoAcceptEnabled: true,
            lifecycleStatus: "Active",
            lastSeenAt: now,
            maxConcurrentRuns: 4);
        var pausedId = await CreateInstanceAsync(
            team, "paused",
            dispatchScope: AgentInstanceDispatchScopes.TeamPool,
            autoAcceptEnabled: true,
            lifecycleStatus: "Paused",
            lastSeenAt: now,
            maxConcurrentRuns: 2);
        var ownerInactiveId = await CreateInstanceAsync(
            team, "owner-inactive",
            ownerUserId: deactivatedOwner,
            dispatchScope: AgentInstanceDispatchScopes.TeamPool,
            autoAcceptEnabled: true,
            lifecycleStatus: "Active",
            lastSeenAt: now,
            maxConcurrentRuns: 2);

        string memberOwnerName;
        using (var deactivateScope = fixture.BeginScope())
        {
            var db = deactivateScope.Resolve<CodeSpaceDbContext>();
            await db.User.Where(u => u.Id == deactivatedOwner)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.DeactivatedAt, now));
            memberOwnerName = await db.User.AsNoTracking()
                .Where(u => u.Id == team.Member)
                .Select(u => u.Name)
                .SingleAsync();
        }

        // Seed 1 active leased run on onlineAutoId and 1 on scopeDisabledId (excluded from pool summary).
        var activeRun = await team.SeedHistoryRunAsync(
            onlineAutoId, status: AgentRunStatus.Running, dispatchState: AgentDispatchStates.Leased);
        var excludedRun = await team.SeedHistoryRunAsync(
            scopeDisabledId, status: AgentRunStatus.Running, dispatchState: AgentDispatchStates.Leased);
        using (var runScope = fixture.BeginScope())
        {
            var db = runScope.Resolve<CodeSpaceDbContext>();
            await db.AgentRunDispatch
                .Where(d => d.AgentRunId == activeRun.AgentRunId || d.AgentRunId == excludedRun.AgentRunId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.LeaseGeneration, 1));
        }

        var pool = await team.Send(new CreateAgentPoolCommand { Name = "Mixed Pool", Slug = "mixed-pool" });
        var putResult = await CallControllerAsync<OkObjectResult>(
            team.Member,
            team.Id,
            c => c.ReplaceMembers(pool.Id, new AgentPoolsController.ReplaceMembersInput(
                Version: pool.Version,
                Members:
                [
                    new(onlineAutoId, 250),
                    new(manualOnlyId), // default weight = 100
                    new(offlineAutoId, 120),
                    new(scopeDisabledId),
                    new(pausedId),
                    new(ownerInactiveId),
                ]), CancellationToken.None));

        var detail = putResult.Value.ShouldBeOfType<AgentPoolDetailDto>();
        detail.Version.ShouldBe(2L);
        detail.MemberCount.ShouldBe(6);
        detail.EffectiveMemberCount.ShouldBe(3); // onlineAuto + manualOnly + offlineAuto
        detail.OnlineAutoMemberCount.ShouldBe(1); // onlineAuto only

        var byId = detail.Members.ToDictionary(m => m.AgentInstanceId);

        byId[onlineAutoId].Weight.ShouldBe(250);
        byId[onlineAutoId].ActiveRunCount.ShouldBe(1);
        byId[onlineAutoId].ConnectionStatus.ShouldBe("Online");
        byId[onlineAutoId].EffectiveInPool.ShouldBeTrue();
        byId[onlineAutoId].AutoDispatchEligible.ShouldBeTrue();
        byId[onlineAutoId].IneligibleReason.ShouldBeNull();
        byId[onlineAutoId].Labels.ShouldBe(["gpu"]);
        byId[onlineAutoId].OwnerUserId.ShouldBe(team.Member);
        byId[onlineAutoId].OwnerName.ShouldBe(memberOwnerName);

        byId[manualOnlyId].Weight.ShouldBe(100);
        byId[manualOnlyId].EffectiveInPool.ShouldBeTrue();
        byId[manualOnlyId].AutoDispatchEligible.ShouldBeFalse();
        byId[manualOnlyId].IneligibleReason.ShouldBeNull(); // never AutoAcceptDisabled

        byId[offlineAutoId].Weight.ShouldBe(120);
        byId[offlineAutoId].ConnectionStatus.ShouldBe("Offline");
        byId[offlineAutoId].EffectiveInPool.ShouldBeTrue();
        byId[offlineAutoId].AutoDispatchEligible.ShouldBeFalse();
        byId[offlineAutoId].IneligibleReason.ShouldBeNull();

        byId[scopeDisabledId].EffectiveInPool.ShouldBeFalse();
        byId[scopeDisabledId].AutoDispatchEligible.ShouldBeFalse();
        byId[scopeDisabledId].IneligibleReason.ShouldBe("PoolScopeDisabled");

        byId[pausedId].EffectiveInPool.ShouldBeFalse();
        byId[pausedId].AutoDispatchEligible.ShouldBeFalse();
        byId[pausedId].IneligibleReason.ShouldBe("Paused");

        byId[ownerInactiveId].EffectiveInPool.ShouldBeFalse();
        byId[ownerInactiveId].AutoDispatchEligible.ShouldBeFalse();
        byId[ownerInactiveId].IneligibleReason.ShouldBe("OwnerInactive");
        byId[ownerInactiveId].OwnerName.ShouldBe($"u-{deactivatedOwner:N}");

        // List summary matches detail counts and aggregates capacity/active runs over effective members only.
        var summary = (await team.Send(new ListAgentPoolsQuery())).Single();
        summary.MemberCount.ShouldBe(6);
        summary.EffectiveMemberCount.ShouldBe(3);
        summary.OnlineAutoMemberCount.ShouldBe(1);
        summary.TotalSlots.ShouldBe(6); // onlineAuto (3) + manualOnly (2) + offlineAuto (1)
        summary.ActiveRunCount.ShouldBe(1); // excludes active run on scopeDisabledId

        // Viewer can read summary/detail, and Labels stay hidden for non-owner Viewer.
        var viewerDetail = await team.Send(new GetAgentPoolQuery(pool.Id), team.Viewer);
        viewerDetail.MemberCount.ShouldBe(6);
        viewerDetail.Members.Single(m => m.AgentInstanceId == onlineAutoId).Labels.ShouldBeNull();

        // Stale version rejected with 409 Conflict.
        var stale = await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new ReplaceAgentPoolMembersCommand(pool.Id, pool.Version, [new(onlineAutoId)])));
        stale.Kind.ShouldBe(FailureKind.Conflict);

        // Replacing members removes omitted ones and updates weight.
        var shrunk = await team.Send(new ReplaceAgentPoolMembersCommand(
            pool.Id, detail.Version, [new(onlineAutoId, 300)]));
        shrunk.Version.ShouldBe(3L);
        shrunk.MemberCount.ShouldBe(1);
        shrunk.EffectiveMemberCount.ShouldBe(1);
        shrunk.OnlineAutoMemberCount.ShouldBe(1);
        shrunk.Members.Single().Weight.ShouldBe(300);
    }

    [Fact]
    public async Task Put_members_rejects_cross_team_revoked_duplicate_and_invalid_weights()
    {
        var team = await DeviceTeam.Create(fixture);
        var otherTeam = await DeviceTeam.Create(fixture);
        var validId = await CreateInstanceAsync(team, "valid");
        var revokedId = await CreateInstanceAsync(team, "revoked", lifecycleStatus: "Revoked");
        var foreignId = await CreateInstanceAsync(otherTeam, "foreign");

        var pool = await team.Send(new CreateAgentPoolCommand { Name = "Strict Pool", Slug = "strict-pool" });
        var seeded = await team.Send(new ReplaceAgentPoolMembersCommand(pool.Id, pool.Version, [new(validId)]));

        (await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new ReplaceAgentPoolMembersCommand(pool.Id, seeded.Version, [new(foreignId)]))))
            .Kind.ShouldBe(FailureKind.NotFound);

        (await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new ReplaceAgentPoolMembersCommand(pool.Id, seeded.Version, [new(revokedId)]))))
            .Kind.ShouldBe(FailureKind.Conflict);

        (await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new ReplaceAgentPoolMembersCommand(pool.Id, seeded.Version, [new(validId), new(validId)]))))
            .Kind.ShouldBe(FailureKind.Invalid);

        foreach (var badWeight in new[] { 0, -5, 1001 })
        {
            (await Should.ThrowAsync<AgentInstanceException>(() =>
                team.Send(new ReplaceAgentPoolMembersCommand(pool.Id, seeded.Version, [new(validId, badWeight)]))))
                .Kind.ShouldBe(FailureKind.Invalid);
        }

        // Rejected calls leave existing pool members and version unchanged.
        var intact = await team.Send(new GetAgentPoolQuery(pool.Id));
        intact.Version.ShouldBe(seeded.Version);
        intact.Members.Select(m => m.AgentInstanceId).ShouldBe([validId]);
    }

    [Fact]
    public async Task Delete_conflicts_while_unclosed_pool_assignment_exists_and_soft_deletes_after_close()
    {
        var team = await DeviceTeam.Create(fixture);
        var pool = await team.Send(new CreateAgentPoolCommand { Name = "Guarded Pool", Slug = "guarded-pool" });
        var (_, requestId) = await SeedOpenPoolAssignmentAsync(team.Id, team.Member, pool.Id);

        var conflict = await Should.ThrowAsync<AgentInstanceException>(() =>
            team.Send(new DeleteAgentPoolCommand(pool.Id)));
        conflict.Kind.ShouldBe(FailureKind.Conflict);

        // Close the pool assignment.
        using (var closeScope = fixture.BeginScope())
        {
            var db = closeScope.Resolve<CodeSpaceDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE agent_dispatch_board_assignment
                SET closed_at = NOW(), close_reason = 'Cancelled', updated_at = NOW()
                WHERE execution_request_id = {requestId}
                """);
        }

        var deleted = await CallControllerAsync<NoContentResult>(
            team.Member, team.Id, c => c.Delete(pool.Id, CancellationToken.None));
        deleted.StatusCode.ShouldBe(204);

        (await team.Send(new ListAgentPoolsQuery())).ShouldBeEmpty();
        (await Should.ThrowAsync<AgentInstanceException>(() => team.Send(new GetAgentPoolQuery(pool.Id))))
            .Kind.ShouldBe(FailureKind.NotFound);

        using var verifyScope = fixture.BeginScope();
        var verifyDb = verifyScope.Resolve<CodeSpaceDbContext>();
        var row = await verifyDb.AgentPool.AsNoTracking().SingleAsync(p => p.Id == pool.Id);
        row.DeletedDate.ShouldNotBeNull();
    }

    [Fact]
    public async Task Viewer_can_read_pools_but_cannot_mutate_them()
    {
        var team = await DeviceTeam.Create(fixture);
        var pool = await team.Send(new CreateAgentPoolCommand { Name = "Perm Pool", Slug = "perm-pool" });

        (await team.Send(new ListAgentPoolsQuery(), team.Viewer)).Count.ShouldBe(1);
        (await team.Send(new GetAgentPoolQuery(pool.Id), team.Viewer)).Id.ShouldBe(pool.Id);

        (await Should.ThrowAsync<TenantAccessDeniedException>(() =>
            team.Send(new CreateAgentPoolCommand { Name = "Nope", Slug = "nope" }, team.Viewer)))
            .Reason.ShouldContain(TeamPermissions.AgentsWrite);

        (await Should.ThrowAsync<TenantAccessDeniedException>(() =>
            team.Send(new UpdateAgentPoolCommand { Id = pool.Id, Version = pool.Version, Name = "Nope" }, team.Viewer)))
            .Reason.ShouldContain(TeamPermissions.AgentsWrite);

        (await Should.ThrowAsync<TenantAccessDeniedException>(() =>
            team.Send(new ReplaceAgentPoolMembersCommand(pool.Id, pool.Version, []), team.Viewer)))
            .Reason.ShouldContain(TeamPermissions.AgentsWrite);

        (await Should.ThrowAsync<TenantAccessDeniedException>(() =>
            team.Send(new DeleteAgentPoolCommand(pool.Id), team.Viewer)))
            .Reason.ShouldContain(TeamPermissions.AgentsWrite);
    }
}
