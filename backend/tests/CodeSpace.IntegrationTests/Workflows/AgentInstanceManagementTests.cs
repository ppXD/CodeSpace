using System.Text.Json;
using Autofac;
using CodeSpace.Api.Controllers;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using CodeSpace.Messages.Queries.Agents;
using MediatR;
using Microsoft.AspNetCore.Mvc;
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

    public async Task<AgentRunDispatch> SeedHistoryRunAsync(Guid instanceId, DateTimeOffset? createdAt = null,
        string displayName = "原名称", string? snapshotJson = null, AgentRunStatus status = AgentRunStatus.Succeeded,
        string dispatchState = AgentDispatchStates.Settled)
    {
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var now = createdAt ?? DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid();
        var executionRequestId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var task = new AgentTask { Goal = "检查", Harness = "codex-cli", RepositoryId = Repository };
        db.AgentRun.Add(new AgentRun
        {
            Id = runId, TeamId = Id, Harness = "codex-cli", AgentHostType = AgentHostTypes.Client,
            AgentInstanceId = instanceId,
            AgentInstanceSnapshotJson = snapshotJson ?? JsonSerializer.Serialize(new { DisplayName = displayName }, AgentJson.Options),
            Status = status, TaskJson = JsonSerializer.Serialize(task, AgentJson.Options),
        });
        db.AgentDispatchRequest.Add(new AgentDispatchRequest
        {
            ExecutionRequestId = executionRequestId, TeamId = Id, SourceKind = AgentDispatchSourceKinds.BoardCard,
            SourceId = cardId, BoardId = boardId, RequestFingerprint = [1], CreatedAt = now,
        });
        await db.SaveChangesAsync();
        var dispatch = new AgentRunDispatch
        {
            AgentRunId = runId, TeamId = Id, AgentHostType = AgentHostTypes.Client, AgentInstanceId = instanceId,
            SourceKind = AgentDispatchSourceKinds.BoardCard, SourceId = cardId, BoardId = boardId,
            AssignmentRevision = 1, ExecutionRequestId = executionRequestId,
            RequestFingerprint = [1], DispatchState = dispatchState, CreatedAt = now, DispatchDeadlineAt = now.AddMinutes(5),
        };
        db.AgentRunDispatch.Add(dispatch);
        await db.SaveChangesAsync();
        return dispatch;
    }
}

[Collection(PostgresCollection.Name)]
public sealed partial class AgentInstanceManagementTests(PostgresFixture fixture)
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
    public async Task Run_control_commands_require_the_bound_owner_and_matching_instance()
    {
        var t = await DeviceTeam.Create(fixture);
        var deviceUser = Guid.NewGuid();
        using (var userScope = fixture.BeginScope())
        {
            var db = userScope.Resolve<CodeSpaceDbContext>();
            db.User.Add(new User { Id = deviceUser, Name = $"device-{deviceUser:N}", Email = $"{deviceUser:N}@x" });
            db.TeamMembership.Add(new TeamMembership
            {
                Id = Guid.NewGuid(), TeamId = t.Id, UserId = deviceUser, Role = TeamRole.Member,
            });
            await db.SaveChangesAsync();
        }
        var binding = await t.Send(t.Binding("owner") with { AutoAcceptEnabled = true }, deviceUser);
        var other = await t.Send(t.Binding("other") with { AutoAcceptEnabled = true }, deviceUser);
        var claimRequestId = Guid.NewGuid();
        var executionRequestId = Guid.NewGuid();
        using var scope = fixture.BeginScope();
        var controlDb = scope.Resolve<CodeSpaceDbContext>();
        await controlDb.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO agent_instance_trial (
                execution_request_id, team_id, agent_instance_id, prompt, created_at, expires_at)
            VALUES (
                {executionRequestId}, {t.Id}, {binding.InstanceId}, 'control',
                {DateTimeOffset.UtcNow}, {DateTimeOffset.UtcNow.AddMinutes(5)})
            """);
        var device = (await scope.Resolve<IAgentInstanceAuthVerifier>()
            .VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        var claimed = await scope.Resolve<IAgentDispatchService>().ClaimAsync(
            device, new(executionRequestId, claimRequestId, AgentClaimModes.Auto), default);
        var lease = claimed.Lease.ShouldNotBeNull();

        (await Should.ThrowAsync<AgentInstanceException>(() => t.Send(
            new ForceReleaseAgentRunCommand(binding.InstanceId, lease.AgentRunId, "other member"), t.Member)))
            .Kind.ShouldBe(FailureKind.Forbidden);
        var request = new RequestAgentRunCancelCommand(binding.InstanceId, lease.AgentRunId);
        (await Should.ThrowAsync<AgentInstanceException>(() => t.Send(request, t.Admin))).Kind
            .ShouldBe(FailureKind.Forbidden);
        (await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(new RequestAgentRunCancelCommand(other.InstanceId, lease.AgentRunId), deviceUser))).Kind
            .ShouldBe(FailureKind.NotFound);
        var accepted = await t.Send(request, deviceUser);
        accepted.AgentRunId.ShouldBe(lease.AgentRunId);
        accepted.Action.ShouldBe("cancel");
        (await t.Send(request, deviceUser)).DispatchState.ShouldBe(accepted.DispatchState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Force_release_requires_owner_or_global_admin_and_matching_team_and_device(bool asAdmin)
    {
        var team = await DeviceTeam.Create(fixture);
        var foreign = await DeviceTeam.Create(fixture);
        var device = await team.Send(team.Binding());
        var other = await team.Send(team.Binding("other"));
        var run = await team.SeedHistoryRunAsync(device.InstanceId, status: AgentRunStatus.Running,
            dispatchState: AgentDispatchStates.Uncertain);
        var command = new ForceReleaseAgentRunCommand(device.InstanceId, run.AgentRunId, "offline");
        using var admin = fixture.BeginScopeAs(team.Admin, team.Id, CodeSpace.Messages.Constants.Roles.Admin);
        using var outside = fixture.BeginScopeAs(team.Admin, foreign.Id, CodeSpace.Messages.Constants.Roles.Admin);
        (await Should.ThrowAsync<AgentInstanceException>(() => outside.Resolve<IMediator>().Send(command)))
            .Kind.ShouldBe(FailureKind.NotFound);
        (await Should.ThrowAsync<AgentInstanceException>(() => admin.Resolve<IMediator>().Send(command with { Id = other.InstanceId })))
            .Kind.ShouldBe(FailureKind.NotFound);
        (await Should.ThrowAsync<AgentInstanceException>(() => team.Send(command, team.Admin)))
            .Kind.ShouldBe(FailureKind.Forbidden);

        var result = asAdmin ? await admin.Resolve<IMediator>().Send(command) : await team.Send(command);
        result.DispatchState.ShouldBe(AgentDispatchStates.Settled);
        result.Action.ShouldBe("force-release");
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
    public async Task Deleted_team_rejects_token_and_heartbeat()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding());
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var auth = scope.Resolve<IAgentInstanceAuthVerifier>();
        var presence = scope.Resolve<IAgentInstancePresenceRecorder>();
        var device = (await auth.VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        var seen = DateTimeOffset.UnixEpoch;
        await presence.RecordHeartbeatAsync(new(t.Id, binding.InstanceId, seen), default);
        await db.Team.Where(x => x.Id == t.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedDate, DateTimeOffset.UtcNow));
        (await auth.VerifyTokenAsync(binding.RawToken!, default)).ShouldBeNull();
        await presence.RecordHeartbeatAsync(new(t.Id, binding.InstanceId, seen.AddMinutes(1)), default);
        (await db.AgentInstancePresence.SingleAsync(p => p.AgentInstanceId == binding.InstanceId)).LastSeenAt.ShouldBe(seen);
        await using var tx = await db.Database.BeginTransactionAsync();
        (await scope.Resolve<IAgentInstanceEligibilityReader>().CheckAsync(new(device, Guid.NewGuid(), "Manual"), default)).Assignment.ShouldBeNull();
    }

    [Fact]
    public async Task History_falls_back_when_snapshot_has_no_name()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding());
        await t.SeedHistoryRunAsync(binding.InstanceId, snapshotJson: "{}");
        (await t.Send(new ListAgentInstanceRunsQuery(binding.InstanceId))).Items.Single().DisplayName.ShouldBe("执行端");
    }

    [Fact]
    public async Task History_keeps_snapshot_after_rename_and_revoke()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding());
        await t.SeedHistoryRunAsync(binding.InstanceId, displayName: "原名称");
        using var scope = fixture.BeginScope();
        await scope.Resolve<CodeSpaceDbContext>().User.Where(u => u.Id == t.Member)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Name, "新名称"));
        await t.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, 1, "revoke"));
        var history = (await t.Send(new ListAgentInstanceRunsQuery(binding.InstanceId))).Items.Single();
        history.DisplayName.ShouldBe("原名称");
        history.SourceKind.ShouldBe("BoardCard");
        await Should.ThrowAsync<AgentInstanceException>(() => t.Send(new ListAgentInstanceRunsQuery(binding.InstanceId), t.Viewer));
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
        await port.RecordHeartbeatAsync(new(t.Id, id, now, "Host-A (11111111)"), default);
        await port.RecordHeartbeatAsync(new(t.Id, id, now.AddMinutes(-1), "Host-Old (00000000)"), default);
        await port.RecordHeartbeatAsync(new(Guid.NewGuid(), id, now.AddMinutes(1), "Host-Other (22222222)"), default);
        await port.RecordHeartbeatAsync(new(t.Id, id, now.AddSeconds(1)), default);
        var snapshot = await t.Send(new GetAgentInstanceQuery(id));
        snapshot.LastSeenAt.ShouldBe(now.AddSeconds(1));
        snapshot.DeviceLabel.ShouldBe("Host-A (11111111)");
        await port.RecordHeartbeatAsync(new(t.Id, id, now.AddSeconds(1), "Host-B (11111111)"), default);
        (await t.Send(new GetAgentInstanceQuery(id))).DeviceLabel.ShouldBe("Host-B (11111111)");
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

    [Fact]
    public async Task Register_normalizes_generic_harness_and_resolves_driver_key()
    {
        var t = await DeviceTeam.Create(fixture);
        var metis = await t.Send(t.Binding("metis") with { Harness = " metis-work " });
        var custom = await t.Send(t.Binding("custom") with { Harness = " custom-agent " });
        var explicitDriver = await t.Send(t.Binding("explicit") with { Harness = "custom-agent", DriverKey = " custom_driver.v1 " });
        var codex = await t.Send(t.Binding("codex") with { Harness = "codex-cli" });

        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var items = await db.AgentInstance.AsNoTracking()
            .Where(i => i.TeamId == t.Id)
            .ToDictionaryAsync(i => i.Id);

        items[metis.InstanceId].Harness.ShouldBe("metis-work");
        items[metis.InstanceId].DriverKey.ShouldBe("metis-host");

        items[custom.InstanceId].Harness.ShouldBe("custom-agent");
        items[custom.InstanceId].DriverKey.ShouldBe("custom-agent");

        items[explicitDriver.InstanceId].Harness.ShouldBe("custom-agent");
        items[explicitDriver.InstanceId].DriverKey.ShouldBe("custom_driver.v1");

        items[codex.InstanceId].Harness.ShouldBe("codex-cli");
        items[codex.InstanceId].DriverKey.ShouldBe("codex");
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("CustomAgent", null)]
    [InlineData("custom agent", null)]
    [InlineData("custom/agent", null)]
    [InlineData("-leading-dash", null)]
    [InlineData("custom-agent", "")]
    [InlineData("custom-agent", "   ")]
    [InlineData("custom-agent", "BadDriver")]
    [InlineData("custom-agent", "bad driver")]
    [InlineData("custom-agent", "bad/driver")]
    public async Task Register_rejects_invalid_harness_or_driver_key(string harness, string? driverKey)
    {
        var t = await DeviceTeam.Create(fixture);
        var ex = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(t.Binding("invalid") with { Harness = harness, DriverKey = driverKey }));
        ex.Kind.ShouldBe(FailureKind.Invalid);
        ex.Code.ShouldBe(FailureCodes.InvalidRequest);
    }

    [Fact]
    public async Task Register_rejects_overlong_harness_or_driver_key()
    {
        var t = await DeviceTeam.Create(fixture);
        var tooLong = new string('a', 65);
        var harnessEx = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(t.Binding("long-harness") with { Harness = tooLong }));
        harnessEx.Kind.ShouldBe(FailureKind.Invalid);
        harnessEx.Code.ShouldBe(FailureCodes.InvalidRequest);

        var driverEx = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(t.Binding("long-driver") with { Harness = "custom-agent", DriverKey = tooLong }));
        driverEx.Kind.ShouldBe(FailureKind.Invalid);
        driverEx.Code.ShouldBe(FailureCodes.InvalidRequest);
    }

    [Fact]
    public async Task Settings_updates_and_clears_model_without_clobbering_other_fields()
    {
        var t = await DeviceTeam.Create(fixture);
        var id = (await t.Send(t.Binding())).InstanceId;
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        async Task<AgentInstanceDto> PatchSettingsAsync(string json)
        {
            var body = JsonSerializer.Deserialize<AgentInstancesController.StateInput>(json, jsonOptions).ShouldNotBeNull();
            using var scope = fixture.BeginScopeAs(t.Member, t.Id);
            var result = await new AgentInstancesController(scope.Resolve<IMediator>()).Settings(id, body, default);
            return result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<AgentInstanceDto>();
        }

        var updatedModel = await PatchSettingsAsync("""{"version":1,"model":" openai/gpt-5 "}""");
        updatedModel.Model.ShouldBe("openai/gpt-5");
        updatedModel.AutoAcceptEnabled.ShouldBeFalse();
        updatedModel.Version.ShouldBe(2L);

        var idempotentModel = await PatchSettingsAsync("""{"version":1,"model":"openai/gpt-5"}""");
        idempotentModel.Model.ShouldBe("openai/gpt-5");
        idempotentModel.Version.ShouldBe(2L);

        var updatedAutoAccept = await PatchSettingsAsync("""{"version":2,"autoAcceptEnabled":true}""");
        updatedAutoAccept.AutoAcceptEnabled.ShouldBeTrue();
        updatedAutoAccept.Model.ShouldBe("openai/gpt-5");
        updatedAutoAccept.Version.ShouldBe(3L);

        var updatedBoth = await PatchSettingsAsync("""{"version":3,"autoAcceptEnabled":false,"model":"anthropic/claude-opus-4"}""");
        updatedBoth.AutoAcceptEnabled.ShouldBeFalse();
        updatedBoth.Model.ShouldBe("anthropic/claude-opus-4");
        updatedBoth.Version.ShouldBe(4L);

        var idempotentBoth = await PatchSettingsAsync("""{"version":4,"autoAcceptEnabled":false,"model":"anthropic/claude-opus-4"}""");
        idempotentBoth.Version.ShouldBe(4L);

        var clearedModel = await PatchSettingsAsync("""{"version":4,"model":""}""");
        clearedModel.Model.ShouldBeNull();
        clearedModel.AutoAcceptEnabled.ShouldBeFalse();
        clearedModel.Version.ShouldBe(5L);

        var idempotentClear = await PatchSettingsAsync("""{"version":5,"model":"   "}""");
        idempotentClear.Model.ShouldBeNull();
        idempotentClear.Version.ShouldBe(5L);
    }

    [Fact]
    public async Task Settings_rejects_overlong_model_and_empty_patch()
    {
        var t = await DeviceTeam.Create(fixture);
        var id = (await t.Send(t.Binding())).InstanceId;

        var overlong = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(new ChangeAgentInstanceStateCommand(id, 1, "settings", Model: new string('m', 129))));
        overlong.Kind.ShouldBe(FailureKind.Invalid);
        overlong.Code.ShouldBe(FailureCodes.InvalidRequest);

        var empty = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(new ChangeAgentInstanceStateCommand(id, 1, "settings")));
        empty.Kind.ShouldBe(FailureKind.Invalid);
        empty.Code.ShouldBe(FailureCodes.InvalidRequest);

        var maxLength = new string('m', 128);
        var accepted = await t.Send(new ChangeAgentInstanceStateCommand(id, 1, "settings", Model: maxLength));
        accepted.Model.ShouldBe(maxLength);
        accepted.Version.ShouldBe(2L);
    }

    [Fact]
    public async Task Trial_rejects_offline_or_manual_instance_without_leaving_pending_entry()
    {
        var t = await DeviceTeam.Create(fixture);
        var manual = await t.Send(t.Binding("manual"));
        var manualEx = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(new SubmitAgentInstanceTrialCommand(manual.InstanceId, "ping")));
        manualEx.Kind.ShouldBe(FailureKind.Conflict);

        var auto = await t.Send(t.Binding("offline") with { AutoAcceptEnabled = true });
        var requestId = Guid.NewGuid();
        var offlineEx = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(new SubmitAgentInstanceTrialCommand(auto.InstanceId, "ping", requestId)));
        offlineEx.Kind.ShouldBe(FailureKind.Conflict);

        using var scope = fixture.BeginScope();
        (await PendingCountAsync(scope.Resolve<CodeSpaceDbContext>(), auto.InstanceId)).ShouldBe(0);
    }

    [Fact]
    public async Task Trial_dispatches_claims_without_repo_and_exposes_progress_and_summary_in_history()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding("trial-online") with { AutoAcceptEnabled = true });
        var pushed = new List<WsEnvelope>();
        using var scope = fixture.BeginScope();
        var connections = scope.Resolve<IAgentInstanceConnectionRegistry>();
        using var conn = connections.Register(binding.InstanceId, (env, _) => { pushed.Add(env); return Task.CompletedTask; }, () => { });

        var requestId = Guid.NewGuid();
        var first = await t.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "check connectivity", requestId));
        first.Dispatched.ShouldBeTrue();
        first.ExecutionRequestId.ShouldBe(requestId);
        pushed.Count.ShouldBe(1);
        pushed[0].Type.ShouldBe("WorkAvailable");

        var db = scope.Resolve<CodeSpaceDbContext>();
        var pending = await db.AgentInstanceTrial.AsNoTracking().SingleAsync(row => row.ExecutionRequestId == requestId);
        (pending.ExpiresAt - pending.CreatedAt).ShouldBe(TimeSpan.FromMinutes(5));
        var replay = await t.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "check connectivity", requestId));
        replay.ExecutionRequestId.ShouldBe(first.ExecutionRequestId);
        replay.ExpiresAt.ShouldBe(pending.ExpiresAt);
        (await PendingCountAsync(db, binding.InstanceId)).ShouldBe(1);

        var auth = scope.Resolve<IAgentInstanceAuthVerifier>();
        var dispatch = scope.Resolve<IAgentDispatchService>();
        var device = (await auth.VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();

        var claim = await dispatch.ClaimAsync(device, new ClaimDispatchCommand(requestId, Guid.NewGuid(), AgentClaimModes.Auto), default);
        claim.Error.ShouldBeNull();
        claim.Lease.ShouldNotBeNull();
        claim.Task.ShouldNotBeNull();
        claim.Task.RepositoryId.ShouldBeNull();
        claim.Task.Goal.ShouldBe("check connectivity");
        (await db.AgentRunDispatch.SingleAsync(row => row.AgentRunId == claim.Lease.AgentRunId)).SourceId.ShouldBe(requestId);

        // While instance has an active lease, another trial must be rejected as busy.
        var busyEx = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "second trial")));
        busyEx.Kind.ShouldBe(FailureKind.Conflict);

        // Retrying the SAME RequestId while busy (already claimed) returns idempotently without Conflict or duplicate push.
        var pushesBeforeClaimedRetry = pushed.Count;
        var retryWhileBusy = await t.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "check connectivity", requestId));
        retryWhileBusy.ExecutionRequestId.ShouldBe(requestId);
        retryWhileBusy.Dispatched.ShouldBeTrue();
        pushed.Count.ShouldBe(pushesBeforeClaimedRetry);

        // Mismatched prompt with the same claimed RequestId is rejected as Conflict.
        var mismatchEx = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "different prompt", requestId)));
        mismatchEx.Kind.ShouldBe(FailureKind.Conflict);

        var lease = claim.Lease;
        (await dispatch.GrantStartAsync(device, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration), default)).Error.ShouldBeNull();
        (await dispatch.MarkStartedAsync(device, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "sess-1"), default)).Error.ShouldBeNull();
        (await dispatch.ReportProgressAsync(device, new ReportProgressCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, Guid.NewGuid(), "halfway done"), default)).Error.ShouldBeNull();
        var resultJson = JsonSerializer.SerializeToElement(new { summary = "trial ok" });
        (await dispatch.CompleteAsync(device, new CompleteRunCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, AgentRunStatus.Succeeded, resultJson), default)).Error.ShouldBeNull();

        // Retrying the SAME RequestId after settlement returns idempotently without pushing duplicate WorkAvailable.
        var retryAfterSettled = await t.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "check connectivity", requestId));
        retryAfterSettled.ExecutionRequestId.ShouldBe(requestId);
        retryAfterSettled.Dispatched.ShouldBeTrue();
        pushed.Count.ShouldBe(pushesBeforeClaimedRetry);

        var history = await t.Send(new ListAgentInstanceRunsQuery(binding.InstanceId));
        var run = history.Items.Single();
        run.AgentRunId.ShouldBe(lease.AgentRunId);
        run.SourceKind.ShouldBe(AgentDispatchSourceKinds.Trial);
        run.Status.ShouldBe(AgentRunStatus.Succeeded);
        run.Events.Single(e => e.EventKind == AgentDispatchEventKinds.ProgressReported).Message.ShouldBe("halfway done");
        run.Events.Single(e => e.EventKind == AgentDispatchEventKinds.Delivered).Message.ShouldBe("trial ok");
    }

    [Fact]
    public async Task Trial_cleans_up_pending_entry_when_push_throws()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding("trial-push-fail") with { AutoAcceptEnabled = true });
        using var scope = fixture.BeginScopeAs(t.Member, t.Id);
        var connections = scope.Resolve<IAgentInstanceConnectionRegistry>();
        using var cts = new CancellationTokenSource();
        using var conn = connections.Register(binding.InstanceId,
            (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            () => { });

        var requestId = Guid.NewGuid();
        var mediator = scope.Resolve<IMediator>();
        await Should.ThrowAsync<OperationCanceledException>(() =>
            mediator.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "ping", requestId), cts.Token));

        (await PendingCountAsync(scope.Resolve<CodeSpaceDbContext>(), binding.InstanceId)).ShouldBe(0);
    }

    [Fact]
    public async Task Trial_db_idempotency_validates_params_and_survives_cache_miss_and_disabled_auto_accept()
    {
        var t = await DeviceTeam.Create(fixture);
        var deviceA = await t.Send(t.Binding("trial-db-a") with { AutoAcceptEnabled = true });
        var deviceB = await t.Send(t.Binding("trial-db-b") with { AutoAcceptEnabled = true });

        var requestId = Guid.NewGuid();
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var deadline = now.AddMinutes(5);
        using (var seedScope = fixture.BeginScope())
        {
            var db = seedScope.Resolve<CodeSpaceDbContext>();
            var runId = Guid.NewGuid();
            var task = new AgentTask { Goal = "check connectivity", Harness = "codex-cli", AgentHostType = AgentHostTypes.Client };
            db.AgentRun.Add(new AgentRun
            {
                Id = runId,
                TeamId = t.Id,
                Harness = "codex-cli",
                AgentHostType = AgentHostTypes.Client,
                AgentInstanceId = deviceA.InstanceId,
                AgentInstanceSnapshotJson = JsonSerializer.Serialize(new { DisplayName = "设备 A" }, AgentJson.Options),
                Status = AgentRunStatus.Running,
                TaskJson = JsonSerializer.Serialize(task, AgentJson.Options),
            });
            db.AgentDispatchRequest.Add(new AgentDispatchRequest
            {
                ExecutionRequestId = requestId,
                TeamId = t.Id,
                SourceKind = AgentDispatchSourceKinds.Trial,
                SourceId = requestId,
                RequestFingerprint = [1],
                CreatedAt = now,
            });
            await db.SaveChangesAsync();
            db.AgentRunDispatch.Add(new AgentRunDispatch
            {
                AgentRunId = runId,
                TeamId = t.Id,
                AgentHostType = AgentHostTypes.Client,
                AgentInstanceId = deviceA.InstanceId,
                SourceKind = AgentDispatchSourceKinds.Trial,
                SourceId = requestId,
                ExecutionRequestId = requestId,
                RequestFingerprint = [1],
                DispatchState = AgentDispatchStates.Leased,
                LeaseGeneration = 1,
                CreatedAt = now,
                DispatchDeadlineAt = deadline,
            });
            await db.SaveChangesAsync();
        }

        // Turn off auto-accept on device A (which is also currently leased/busy and has no in-memory trial cache entry).
        var updated = await t.Send(new ChangeAgentInstanceStateCommand(deviceA.InstanceId, 1, "settings", AutoAcceptEnabled: false));
        updated.AutoAcceptEnabled.ShouldBeFalse();

        // a) Same RequestId + same prompt succeeds idempotently even after cache miss, auto-accept off, and active lease.
        var replay = await t.Send(new SubmitAgentInstanceTrialCommand(deviceA.InstanceId, "  check connectivity  ", requestId));
        replay.ExecutionRequestId.ShouldBe(requestId);
        replay.Dispatched.ShouldBeTrue();
        replay.ExpiresAt.ShouldBe(deadline);

        // b) Same RequestId + different prompt is rejected as Conflict.
        var promptMismatch = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(new SubmitAgentInstanceTrialCommand(deviceA.InstanceId, "different prompt", requestId)));
        promptMismatch.Kind.ShouldBe(FailureKind.Conflict);

        // c) Same RequestId on a different device instance (Active + AutoAccept + live WS) in the same team is rejected as Conflict without pushing WorkAvailable.
        var deviceBState = await t.Send(new GetAgentInstanceQuery(deviceB.InstanceId));
        deviceBState.LifecycleStatus.ShouldBe("Active");
        deviceBState.AutoAcceptEnabled.ShouldBeTrue();
        var pushedToB = new List<WsEnvelope>();
        using var connScope = fixture.BeginScope();
        var connections = connScope.Resolve<IAgentInstanceConnectionRegistry>();
        using var connB = connections.Register(deviceB.InstanceId, (env, _) => { pushedToB.Add(env); return Task.CompletedTask; }, () => { });

        var instanceMismatch = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(new SubmitAgentInstanceTrialCommand(deviceB.InstanceId, "check connectivity", requestId)));
        instanceMismatch.Kind.ShouldBe(FailureKind.Conflict);
        pushedToB.ShouldBeEmpty();

        // d) Prompt containing NUL character is rejected with InvalidRequest without pushing WorkAvailable.
        var nulPrompt = await Should.ThrowAsync<AgentInstanceException>(() =>
            t.Send(new SubmitAgentInstanceTrialCommand(deviceB.InstanceId, "check\0connectivity")));
        nulPrompt.Kind.ShouldBe(FailureKind.Invalid);
        nulPrompt.Code.ShouldBe(FailureCodes.InvalidRequest);
        pushedToB.ShouldBeEmpty();
    }

    [Fact]
    public async Task Multiple_profiles_share_device_key_sync_metadata_and_freeze_custom_display_name()
    {
        var t = await DeviceTeam.Create(fixture);
        var summary = new AgentInstanceCapabilitiesSummary
        {
            SkillNames = [" react ", "react", "ts-standards"],
            McpServerNames = ["figma"],
        };
        var first = await t.Send(new RegisterAgentInstanceCommand
        {
            HostAppId = "metis", HostAppName = "MetisWork", BindingKey = "dev-1:fe", Os = "macos",
            Harness = "metis-work", RepositoryIds = [t.Repository], AutoAcceptEnabled = true,
            DisplayName = "  Frontend Agent  ", Description = "Handles UI tasks",
            HostDeviceKey = "device-1", RequireLabelMatch = true, CapabilitiesSummary = summary,
        });
        var second = await t.Send(new RegisterAgentInstanceCommand
        {
            HostAppId = "metis", HostAppName = "MetisWork", BindingKey = "dev-1:be", Os = "macos",
            Harness = "metis-work", RepositoryIds = [t.Repository],
            HostDeviceKey = "device-1",
        });

        first.InstanceId.ShouldNotBe(second.InstanceId);

        var loaded = await t.Send(new GetAgentInstanceQuery(first.InstanceId));
        loaded.DisplayName.ShouldBe("Frontend Agent");
        loaded.Description.ShouldBe("Handles UI tasks");
        loaded.HostDeviceKey.ShouldBe("device-1");
        loaded.RequireLabelMatch.ShouldBeTrue();
        loaded.CapabilitiesSummary.ShouldNotBeNull();
        loaded.CapabilitiesSummary.SkillNames.ShouldBe(["react", "ts-standards"]);
        loaded.CapabilitiesSummary.McpServerNames.ShouldBe(["figma"]);

        // Idempotent replay with same metadata (different whitespace/duplication) does not bump version.
        var sameVersion = await t.Send(new ChangeAgentInstanceStateCommand(
            first.InstanceId, loaded.Version, "settings",
            DisplayName: "Frontend Agent",
            Description: "Handles UI tasks",
            HostDeviceKey: "device-1",
            RequireLabelMatch: true,
            CapabilitiesSummary: new AgentInstanceCapabilitiesSummary
            {
                SkillNames = ["react", "ts-standards"],
                McpServerNames = ["figma"],
            }));
        sameVersion.Version.ShouldBe(loaded.Version);

        // CreateExternalAsync freezes the custom DisplayName into the run snapshot.
        using (var scope = fixture.BeginScopeAs(t.Member, t.Id))
        {
            var runs = scope.Resolve<IExternalAgentRunService>();
            var run = await runs.CreateExternalAsync(
                new AgentTask { Goal = "Review PR", Harness = "metis-work", AgentHostType = AgentHostTypes.Client },
                t.Id, new AgentRunInstanceTarget(first.InstanceId, t.Member));
            var snapshot = JsonDocument.Parse(run.AgentInstanceSnapshotJson!).RootElement;
            snapshot.GetProperty("displayName").GetString().ShouldBe("Frontend Agent");
        }

        // Repeating RegisterAgentInstanceCommand for an existing binding keeps existing metadata unchanged.
        var rebind = await t.Send(new RegisterAgentInstanceCommand
        {
            HostAppId = "metis", HostAppName = "MetisWork", BindingKey = "dev-1:fe", Os = "macos",
            Harness = "metis-work", RepositoryIds = [t.Repository],
            DisplayName = "Should Not Overwrite", Description = "Ignored", HostDeviceKey = "other-device",
        });
        rebind.InstanceId.ShouldBe(first.InstanceId);
        rebind.Created.ShouldBeFalse();
        var afterRebind = await t.Send(new GetAgentInstanceQuery(first.InstanceId));
        afterRebind.DisplayName.ShouldBe("Frontend Agent");
        afterRebind.Description.ShouldBe("Handles UI tasks");
        afterRebind.HostDeviceKey.ShouldBe("device-1");

        // Passing null fields in settings (alongside an unchanged non-null flag) leaves existing metadata and capabilities intact.
        var keepNull = await t.Send(new ChangeAgentInstanceStateCommand(
            first.InstanceId, loaded.Version, "settings",
            AutoAcceptEnabled: true,
            DisplayName: null, Description: null, HostDeviceKey: null, CapabilitiesSummary: null));
        keepNull.Version.ShouldBe(loaded.Version);
        keepNull.DisplayName.ShouldBe("Frontend Agent");
        keepNull.Description.ShouldBe("Handles UI tasks");
        keepNull.HostDeviceKey.ShouldBe("device-1");
        keepNull.CapabilitiesSummary.ShouldNotBeNull();
        keepNull.CapabilitiesSummary.SkillNames.ShouldBe(["react", "ts-standards"]);

        // Non-owner member (including Admin) cannot update another member's instance settings.
        var denied = await Should.ThrowAsync<AgentInstanceException>(() => t.Send(
            new ChangeAgentInstanceStateCommand(first.InstanceId, loaded.Version, "settings", DisplayName: "Hijack"),
            actor: t.Admin));
        denied.Kind.ShouldBe(FailureKind.Forbidden);

        // Clearing optional text fields with empty strings restores default fallback name.
        var cleared = await t.Send(new ChangeAgentInstanceStateCommand(
            first.InstanceId, loaded.Version, "settings",
            DisplayName: "  ", Description: "", HostDeviceKey: "  ", RequireLabelMatch: false,
            CapabilitiesSummary: new AgentInstanceCapabilitiesSummary()));
        cleared.Version.ShouldBe(loaded.Version + 1);
        cleared.DisplayName.ShouldEndWith("·MetisWork");
        cleared.Description.ShouldBeNull();
        cleared.HostDeviceKey.ShouldBeNull();
        cleared.RequireLabelMatch.ShouldBeFalse();
        cleared.CapabilitiesSummary.ShouldBeNull();

        // Cloud instance with whitespace display_name still falls back to "云端执行端" in run snapshots.
        var cloudInstanceId = Guid.NewGuid();
        using (var scope = fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            db.AgentInstance.Add(new AgentInstance
            {
                Id = cloudInstanceId,
                TeamId = t.Id,
                OwnerUserId = t.Member,
                AgentHostType = AgentHostTypes.Cloud,
                BindingKey = $"cloud-{cloudInstanceId:N}",
                Harness = "codex-cli",
                DriverKey = "cloud-driver",
                DisplayName = "   ",
                LifecycleStatus = "Active",
                AutoAcceptEnabled = true,
            });
            await db.SaveChangesAsync();
        }
        var loadedCloud = await t.Send(new GetAgentInstanceQuery(cloudInstanceId));
        loadedCloud.DisplayName.ShouldBe("云端执行端");
        using (var scope = fixture.BeginScopeAs(t.Member, t.Id))
        {
            var runs = scope.Resolve<IExternalAgentRunService>();
            var cloudRun = await runs.CreateExternalAsync(
                new AgentTask { Goal = "Cloud task", Harness = "codex-cli", AgentHostType = AgentHostTypes.Cloud },
                t.Id, new AgentRunInstanceTarget(cloudInstanceId, t.Member));
            var cloudSnapshot = JsonDocument.Parse(cloudRun.AgentInstanceSnapshotJson!).RootElement;
            cloudSnapshot.GetProperty("displayName").GetString().ShouldBe("云端执行端");
        }
    }
}
