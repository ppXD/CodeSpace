using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using CodeSpace.Messages.Queries.Agents;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

internal sealed class DeviceTeam(PostgresFixture fixture)
{
    public Guid Id { get; } = Guid.NewGuid();
    public Guid Member { get; } = Guid.NewGuid();
    public Guid Admin { get; } = Guid.NewGuid();
    public Guid Viewer { get; } = Guid.NewGuid();
    public Guid Repository { get; private set; }

    public static async Task<DeviceTeam> Create(PostgresFixture fixture)
    {
        var team = new DeviceTeam(fixture);
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        db.Team.Add(new Team { Id = team.Id, Name = "Team", Slug = $"t-{team.Id:N}" });
        foreach (var (id, role) in new[] { (team.Member, TeamRole.Member), (team.Admin, TeamRole.Admin), (team.Viewer, TeamRole.Viewer) })
        {
            db.User.Add(new User { Id = id, Name = $"user-{id:N}", Email = $"{id:N}@x" });
            db.TeamMembership.Add(new TeamMembership { Id = Guid.NewGuid(), TeamId = team.Id, UserId = id, Role = role });
        }
        await db.SaveChangesAsync();
        team.Repository = await AgentInstanceSeed.CreateRepositoryAsync(fixture, team.Id);
        return team;
    }

    public RegisterAgentInstanceCommand Binding(string key = "desktop") => new()
    {
        HostAppId = "codex", HostAppName = "Codex", BindingKey = key, Os = "linux", Harness = "codex-cli",
        RepositoryIds = [Repository]
    };

    public async Task<T> Send<T>(IRequest<T> request, Guid? actor = null)
    {
        using var scope = fixture.BeginScopeAs(actor ?? Member, Id);
        return await scope.Resolve<IMediator>().Send(request);
    }
}

[Collection(PostgresCollection.Name)]
public sealed class AgentInstanceManagementTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Admin_cannot_mutate_other_members_device()
    {
        var t = await DeviceTeam.Create(fixture);
        var id = (await t.Send(t.Binding())).InstanceId;
        var admin = await t.Send(new GetAgentInstanceQuery(id), t.Admin);
        admin.AllowedActions.ShouldBeEmpty();
        var denied = await Should.ThrowAsync<AgentInstanceException>(() => t.Send(new ChangeAgentInstanceStateCommand(id, 1, "pause"), t.Admin));
        denied.Kind.ShouldBe(FailureKind.Forbidden);
        var other = await DeviceTeam.Create(fixture);
        foreach (var target in new[] { id, Guid.NewGuid() })
            (await Should.ThrowAsync<AgentInstanceException>(() => other.Send(new GetAgentInstanceQuery(target)))).Kind.ShouldBe(FailureKind.NotFound);
        var viewer = await t.Send(new GetAgentInstanceQuery(id), t.Viewer);
        viewer.RepositoryIds.ShouldBeNull();
        viewer.Labels.ShouldBeNull();
        admin.Labels.ShouldNotBeNull();
        (await t.Send(new GetAgentInstanceQuery(id))).Version.ShouldBe(1L);
    }

    [Fact]
    public async Task Global_admin_without_membership_can_read_only_live_teams()
    {
        var t = await DeviceTeam.Create(fixture);
        var other = await DeviceTeam.Create(fixture);
        var id = (await t.Send(t.Binding())).InstanceId;
        using var scope = fixture.BeginScopeAs(other.Member, t.Id, CodeSpace.Messages.Constants.Roles.Admin);
        var mediator = scope.Resolve<IMediator>();
        var device = await mediator.Send(new GetAgentInstanceQuery(id));
        device.RepositoryIds!.ShouldContain(t.Repository);
        device.AllowedActions.ShouldBeEmpty();
        await scope.Resolve<CodeSpaceDbContext>().Team.Where(x => x.Id == t.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedDate, DateTimeOffset.UtcNow));
        await Should.ThrowAsync<AgentInstanceException>(() => mediator.Send(new GetAgentInstanceQuery(id)));
    }

    [Fact]
    public async Task Concurrent_binding_returns_one_id_and_one_secret()
    {
        var t = await DeviceTeam.Create(fixture);
        var results = await Task.WhenAll(t.Send(t.Binding()), t.Send(t.Binding()));
        results.Select(x => x.InstanceId).Distinct().Count().ShouldBe(1);
        results.Count(x => x.RawToken != null && x.Created).ShouldBe(1);
        var id = results[0].InstanceId;
        (await t.Send(t.Binding("laptop"))).InstanceId.ShouldNotBe(id);
        (await t.Send(t.Binding() with { HostAppId = "another" })).InstanceId.ShouldNotBe(id);
        var device = await t.Send(new GetAgentInstanceQuery(id));
        device.ConnectionStatus.ShouldBe("NeverConnected");
        device.AutoAcceptEnabled.ShouldBeFalse();
        device.RepositoryIds!.ShouldBe(new[] { t.Repository });
    }

    [Fact]
    public async Task Replace_removes_missing_labels_atomically()
    {
        var t = await DeviceTeam.Create(fixture);
        var id = (await t.Send(t.Binding())).InstanceId;
        await t.Send(new ReplaceAgentInstanceLabelsCommand(id, 1, ["frontend", "web"]));
        var cmd = new ReplaceAgentInstanceLabelsCommand(id, 2, [" web ", "web"]);
        (await t.Send(cmd)).Labels!.ShouldBe(new[] { "web" });
        (await Should.ThrowAsync<AgentInstanceException>(() => t.Send(cmd))).Code.ShouldBe(AgentInstanceErrorCodes.VersionConflict);
        await Should.ThrowAsync<AgentInstanceException>(() => t.Send(cmd with { Version = 3, Labels = [" "] }));
        (await t.Send(new GetAgentInstanceQuery(id))).Labels!.ShouldBe(new[] { "web" });
    }

    [Fact]
    public async Task Foreign_repository_rejects_entire_replacement()
    {
        var t = await DeviceTeam.Create(fixture);
        var foreign = await DeviceTeam.Create(fixture);
        var ids = new[] { t.Repository, foreign.Repository };
        await Should.ThrowAsync<AgentInstanceException>(() => t.Send(t.Binding() with { RepositoryIds = ids }));
        var result = await t.Send(t.Binding());
        result.Created.ShouldBeTrue();
        var id = result.InstanceId;
        await Should.ThrowAsync<AgentInstanceException>(() => t.Send(new ReplaceAgentInstanceGrantsCommand(id, 1, ids)));
        (await t.Send(new GetAgentInstanceQuery(id))).RepositoryIds!.ShouldBe(new[] { t.Repository });
        (await t.Send(new ReplaceAgentInstanceGrantsCommand(id, 1, []))).RepositoryIds!.ShouldBeEmpty();
    }

    [Fact]
    public async Task Logout_preserves_manual_pause_and_other_installations()
    {
        var t = await DeviceTeam.Create(fixture);
        var id = (await t.Send(t.Binding() with { AutoAcceptEnabled = true })).InstanceId;
        var other = (await t.Send(t.Binding("other"))).InstanceId;
        await t.Send(new ChangeAgentInstanceStateCommand(id, 1, "pause"));
        var paused = await t.Send(new ChangeAgentInstanceStateCommand(id, 2, "pause", "Logout"));
        paused.PauseReason.ShouldBe("Manual");
        paused.AutoAcceptEnabled.ShouldBeTrue();
        (await t.Send(t.Binding())).RawToken.ShouldBeNull();
        (await t.Send(new GetAgentInstanceQuery(other))).LifecycleStatus.ShouldBe("Active");
        var active = await t.Send(new ChangeAgentInstanceStateCommand(id, paused.Version, "resume"));
        (await t.Send(new ChangeAgentInstanceStateCommand(id, active.Version, "pause", "Logout"))).PauseReason.ShouldBe("Logout");
    }

    [Fact]
    public async Task Rotate_rejects_old_digest_and_never_replays_plaintext()
    {
        var t = await DeviceTeam.Create(fixture);
        var first = await t.Send(t.Binding());
        var rotate = new RotateAgentInstanceCredentialCommand(first.InstanceId, 1);
        var second = await t.Send(rotate);
        second.RawToken.ShouldNotBeNull().ShouldNotBe(first.RawToken);
        await Should.ThrowAsync<AgentInstanceException>(() => t.Send(rotate));
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var rows = await db.AgentInstanceCredential.Where(x => x.AgentInstanceId == first.InstanceId).ToListAsync();
        rows.Count.ShouldBe(2);
        rows.Count(x => x.RevokedAt == null).ShouldBe(1);
        var auth = scope.Resolve<IAgentInstanceAuthVerifier>();
        (await auth.VerifyTokenAsync(first.RawToken!, default)).ShouldBeNull();
        (await auth.VerifyTokenAsync(second.RawToken!, default)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Paused_can_maintain_but_not_claim_and_revoke_cannot_be_undone()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding());
        using var scope = fixture.BeginScope();
        var auth = scope.Resolve<IAgentInstanceAuthVerifier>();
        var id = binding.InstanceId;
        await t.Send(new ChangeAgentInstanceStateCommand(id, 1, "pause"));
        var paused = (await auth.VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        paused.CanMaintainLease.ShouldBeTrue();
        paused.CanClaim.ShouldBeFalse();
        await t.Send(new ChangeAgentInstanceStateCommand(id, 2, "revoke"));
        (await auth.VerifyTokenAsync(binding.RawToken!, default)).ShouldBeNull();
        await Should.ThrowAsync<AgentInstanceException>(() => t.Send(new ChangeAgentInstanceStateCommand(id, 3, "resume")));
        (await t.Send(t.Binding())).InstanceId.ShouldNotBe(id);
    }

    [Fact]
    public async Task Late_heartbeat_cannot_move_last_seen_back()
    {
        var t = await DeviceTeam.Create(fixture);
        var id = (await t.Send(t.Binding())).InstanceId;
        using var scope = fixture.BeginScope();
        var port = scope.Resolve<IAgentInstancePresenceRecorder>();
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await port.RecordHeartbeatAsync(new(t.Id, id, now), default);
        await port.RecordHeartbeatAsync(new(t.Id, id, now.AddMinutes(-1)), default);
        await port.RecordHeartbeatAsync(new(Guid.NewGuid(), id, now.AddMinutes(1)), default);
        (await t.Send(new GetAgentInstanceQuery(id))).LastSeenAt.ShouldBe(now);
        var threshold = TimeSpan.FromSeconds(10);
        AgentInstancePresencePolicy.ConnectionStatus(now, now + threshold, threshold).ShouldBe("Online");
        AgentInstancePresencePolicy.ConnectionStatus(now, now + threshold + TimeSpan.FromTicks(1), threshold).ShouldBe("Offline");
    }

    [Fact]
    public async Task Filtered_page_is_team_scoped_and_does_not_count_builtin()
    {
        var t = await DeviceTeam.Create(fixture);
        var other = await DeviceTeam.Create(fixture);
        await other.Send(other.Binding());
        (await t.Send(new ListAgentInstancesQuery())).Items.ShouldBeEmpty();
        var id = (await t.Send(t.Binding())).InstanceId;
        await t.Send(t.Binding("second") with { Os = "windows" });
        var query = new ListAgentInstancesQuery { AgentHostType = "client", Harness = "codex-cli", Os = "linux",
            ConnectionStatus = "NeverConnected", AcceptanceStatus = "Manual" };
        (await t.Send(query)).Items.Single().Id.ShouldBe(id);
        (await t.Send(query with { ConnectionStatus = "Online" })).Items.ShouldBeEmpty();
    }
}
