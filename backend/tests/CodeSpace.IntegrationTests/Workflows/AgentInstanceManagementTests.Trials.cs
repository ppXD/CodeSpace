using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Failures;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

public sealed partial class AgentInstanceManagementTests
{
    private static IDisposable Connect(ILifetimeScope scope, Guid instanceId) =>
        scope.Resolve<IAgentInstanceConnectionRegistry>().Register(instanceId, (_, _) => Task.CompletedTask, () => { });

    private static Task<int> PendingCountAsync(CodeSpaceDbContext db, Guid instanceId) =>
        db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM agent_instance_trial WHERE agent_instance_id = {instanceId}")
            .SingleAsync();

    [Fact]
    public async Task Trial_claim_uses_the_model_active_at_claim_for_both_task_and_snapshot()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true, Model = "old" });
        using var scope = fixture.BeginScope();
        using var connected = Connect(scope, binding.InstanceId);
        var trial = await team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "model"));
        var device = (await scope.Resolve<IAgentInstanceAuthVerifier>().VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        await team.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, 1, "settings", Model: "updated"));
        var claim = await scope.Resolve<IAgentDispatchService>().ClaimAsync(device, new(trial.ExecutionRequestId, Guid.NewGuid(), AgentClaimModes.Auto), default);
        var runId = claim.Lease.ShouldNotBeNull().AgentRunId;
        var run = await scope.Resolve<CodeSpaceDbContext>().AgentRun.SingleAsync(row => row.Id == runId);
        using var snapshot = JsonDocument.Parse(run.AgentInstanceSnapshotJson!);
        snapshot.RootElement.GetProperty("model").GetString().ShouldBe("updated");
        claim.Task.ShouldNotBeNull().Model.ShouldBe("updated");
    }

    [Fact]
    public async Task Trial_pending_request_is_removed_only_when_claim_commits()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var device = (await scope.Resolve<IAgentInstanceAuthVerifier>().VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        var dispatch = scope.Resolve<IAgentDispatchService>();
        using var connected = Connect(scope, binding.InstanceId);
        var first = await team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "first"));
        var next = await team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "next"));
        var lease = (await dispatch.ClaimAsync(device, new(first.ExecutionRequestId, Guid.NewGuid(), AgentClaimModes.Auto), default)).Lease.ShouldNotBeNull();
        var claim = new ClaimDispatchCommand(next.ExecutionRequestId, Guid.NewGuid(), AgentClaimModes.Auto);
        (await dispatch.ClaimAsync(device, claim, default)).Error.ShouldBe("InstanceBusy");
        (await PendingCountAsync(db, binding.InstanceId)).ShouldBe(1);
        (await db.AgentRun.CountAsync(row => row.AgentInstanceId == binding.InstanceId)).ShouldBe(1);
        (await dispatch.ReleaseBeforeStartAsync(device, new(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "retry"), default)).Error.ShouldBeNull();
        (await dispatch.ClaimAsync(device, claim, default)).Task.ShouldNotBeNull().Goal.ShouldBe("next");
        (await PendingCountAsync(db, binding.InstanceId)).ShouldBe(0);
    }

    [Fact]
    public async Task Concurrent_claims_of_one_pending_trial_create_one_run()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        using var scope = fixture.BeginScope();
        using var other = fixture.BeginGovernanceOnScope();
        using var connected = Connect(scope, binding.InstanceId);
        var trial = await team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "race"));
        var device = (await scope.Resolve<IAgentInstanceAuthVerifier>().VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        var claim = new ClaimDispatchCommand(trial.ExecutionRequestId, Guid.NewGuid(), AgentClaimModes.Auto);
        var results = await Task.WhenAll(scope.Resolve<IAgentDispatchService>().ClaimAsync(device, claim, default),
            other.Resolve<IAgentDispatchService>().ClaimAsync(device, claim, default));
        var runId = results[0].Lease.ShouldNotBeNull().AgentRunId;
        results[1].Lease.ShouldNotBeNull().AgentRunId.ShouldBe(runId);
        var db = scope.Resolve<CodeSpaceDbContext>();
        (await db.AgentRun.CountAsync(row => row.AgentInstanceId == binding.InstanceId)).ShouldBe(1);
        (await db.AgentRunDispatchEvent.CountAsync(row => row.AgentRunId == runId)).ShouldBe(1);
        (await PendingCountAsync(db, binding.InstanceId)).ShouldBe(0);
    }

    [Fact]
    public async Task Trial_late_push_failure_does_not_erase_a_successful_retry()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        var command = new SubmitAgentInstanceTrialCommand(binding.InstanceId, "retry", Guid.NewGuid());
        using var scope = fixture.BeginScope();
        var connections = scope.Resolve<IAgentInstanceConnectionRegistry>();
        using var original = connections.Register(binding.InstanceId, async (_, _) =>
        {
            using var replacement = Connect(scope, binding.InstanceId);
            (await team.Send(command)).Dispatched.ShouldBeTrue();
            throw new System.Net.WebSockets.WebSocketException();
        }, () => { });
        (await Should.ThrowAsync<AgentInstanceException>(() => team.Send(command))).Kind.ShouldBe(FailureKind.Conflict);
        (await PendingCountAsync(scope.Resolve<CodeSpaceDbContext>(), binding.InstanceId)).ShouldBe(1);
    }

    [Fact]
    public async Task Trial_failed_replay_preserves_pending_request_until_expiry()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        using var scope = fixture.BeginScope();
        var command = new SubmitAgentInstanceTrialCommand(binding.InstanceId, "ping", Guid.NewGuid());
        using (Connect(scope, binding.InstanceId)) await team.Send(command);
        (await Should.ThrowAsync<AgentInstanceException>(() => team.Send(command))).Kind.ShouldBe(FailureKind.Conflict);
        var db = scope.Resolve<CodeSpaceDbContext>();
        (await PendingCountAsync(db, binding.InstanceId)).ShouldBe(1);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE agent_instance_trial SET created_at = now() - interval '6 minutes', expires_at = now() - interval '1 minute'
            WHERE agent_instance_id = {binding.InstanceId}
            """);
        var device = (await scope.Resolve<IAgentInstanceAuthVerifier>().VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        (await scope.Resolve<IAgentDispatchService>().ClaimAsync(device, new(command.RequestId!.Value, Guid.NewGuid(), AgentClaimModes.Auto), default))
            .Error.ShouldBe("Ineligible");
    }

    [Fact]
    public async Task Trial_capacity_is_shared_across_instances_and_expired_rows_release_slots()
    {
        var team = await DeviceTeam.Create(fixture);
        var first = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        var second = await team.Send(team.Binding("other") with { AutoAcceptEnabled = true });
        using var scope = fixture.BeginScope();
        using var connected = Connect(scope, first.InstanceId);
        using var another = Connect(scope, second.InstanceId);
        var db = scope.Resolve<CodeSpaceDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO agent_instance_trial (execution_request_id, team_id, agent_instance_id, prompt, created_at, expires_at)
            SELECT gen_random_uuid(), {team.Id}, {first.InstanceId}, 'seed', now(), now() + interval '5 minutes'
            FROM generate_series(1, 499 - (SELECT count(*) FROM agent_instance_trial WHERE expires_at > now()))
            """);
        async Task<bool> SubmitAsync(Guid instanceId)
        {
            try { return (await team.Send(new SubmitAgentInstanceTrialCommand(instanceId, "last slot"))).Dispatched; }
            catch (AgentInstanceException error) when (error.Kind == FailureKind.Conflict && error.Message.Contains("队列已满")) { return false; }
        }

        try
        {
            var results = await Task.WhenAll(SubmitAsync(first.InstanceId), SubmitAsync(second.InstanceId));
            results.Count(accepted => accepted).ShouldBe(1);
            (await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM agent_instance_trial").SingleAsync()).ShouldBe(500);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE agent_instance_trial SET created_at = now() - interval '6 minutes', expires_at = now() - interval '1 minute'
                WHERE team_id = {team.Id} AND prompt = 'seed'
                """);
            (await SubmitAsync(first.InstanceId)).ShouldBeTrue();
            (await PendingCountAsync(db, first.InstanceId) + await PendingCountAsync(db, second.InstanceId)).ShouldBe(2);
        }
        finally { await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM agent_instance_trial WHERE team_id = {team.Id}"); }
    }

    [Fact]
    public async Task Trial_pending_request_survives_database_scope_recreation()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        var requestId = Guid.NewGuid();
        using var other = fixture.BeginGovernanceOnScope();
        var device = (await other.Resolve<IAgentInstanceAuthVerifier>().VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        using (var original = fixture.BeginScope())
        using (original.Resolve<IAgentInstanceConnectionRegistry>().Register(binding.InstanceId, async (frame, token) =>
        {
            frame.Type.ShouldBe("WorkAvailable");
            var db = other.Resolve<CodeSpaceDbContext>();
            (await db.Database.SqlQuery<int>($"SELECT 1 AS \"Value\" FROM agent_instance_trial WHERE execution_request_id = {requestId}")
                .SingleOrDefaultAsync(token)).ShouldBe(1);
        }, () => { }))
        {
            var trial = await team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "ping", requestId));
            trial.ExecutionRequestId.ShouldBe(requestId);
        }

        var result = await other.Resolve<IAgentDispatchService>().ClaimAsync(device, new(requestId, Guid.NewGuid(), AgentClaimModes.Auto), default);
        result.Error.ShouldBeNull();
        result.Task.ShouldNotBeNull().Goal.ShouldBe("ping");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trial_replay_never_extends_the_original_window_even_after_cleanup(bool deletePending)
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        var command = new SubmitAgentInstanceTrialCommand(binding.InstanceId, "ping", Guid.NewGuid());
        using var scope = fixture.BeginScopeAs(team.Member, team.Id);
        var db = scope.Resolve<CodeSpaceDbContext>();
        var pushes = 0;
        using var connection = scope.Resolve<IAgentInstanceConnectionRegistry>().Register(binding.InstanceId,
            (_, _) => { pushes++; return Task.CompletedTask; }, () => { });
        var first = await team.Send(command);
        var pending = db.AgentInstanceTrial.Where(row => row.ExecutionRequestId == first.ExecutionRequestId);
        if (deletePending) await pending.ExecuteDeleteAsync();
        (await team.Send(command)).ExpiresAt.ShouldBe(first.ExpiresAt);
        pushes.ShouldBe(2);

        if (deletePending) await pending.ExecuteDeleteAsync();
        using var expired = scope.BeginLifetimeScope(builder => builder.RegisterInstance(
            new TrialClock(first.ExpiresAt)).As<TimeProvider>());
        var error = await Should.ThrowAsync<AgentInstanceException>(() => expired.Resolve<MediatR.IMediator>().Send(command));
        error.Kind.ShouldBe(FailureKind.Conflict);
        error.Code.ShouldBe("agent_instance_trial_request_expired");
        pushes.ShouldBe(2);
    }

    private sealed class TrialClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task Trial_pending_request_rejects_changed_parameters()
    {
        var team = await DeviceTeam.Create(fixture);
        var foreign = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        var other = await team.Send(team.Binding("other") with { AutoAcceptEnabled = true });
        var outside = await foreign.Send(foreign.Binding() with { AutoAcceptEnabled = true });
        using var scope = fixture.BeginScope();
        using var connected = Connect(scope, binding.InstanceId);
        using var second = Connect(scope, other.InstanceId);
        using var third = Connect(scope, outside.InstanceId);
        var command = new SubmitAgentInstanceTrialCommand(binding.InstanceId, "ping", Guid.NewGuid());
        var accepted = await team.Send(command);
        (await Should.ThrowAsync<AgentInstanceException>(() => team.Send(command with { Prompt = "changed" }))).Kind.ShouldBe(FailureKind.Conflict);
        (await Should.ThrowAsync<AgentInstanceException>(() => team.Send(command with { Id = other.InstanceId }))).Kind.ShouldBe(FailureKind.Conflict);
        (await Should.ThrowAsync<AgentInstanceException>(() => foreign.Send(command with { Id = outside.InstanceId }))).Kind.ShouldBe(FailureKind.Conflict);
        (await team.Send(command with { Prompt = " ping " })).ExpiresAt.ShouldBe(accepted.ExpiresAt);
        using var reader = fixture.BeginGovernanceOnScope();
        var device = (await reader.Resolve<IAgentInstanceAuthVerifier>().VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        (await reader.Resolve<IAgentDispatchService>().ClaimAsync(device, new(accepted.ExecutionRequestId, Guid.NewGuid(), AgentClaimModes.Auto), default))
            .Error.ShouldBeNull();
        (await Should.ThrowAsync<AgentInstanceException>(() => foreign.Send(command with { Id = outside.InstanceId }))).Kind.ShouldBe(FailureKind.Conflict);
    }
}
