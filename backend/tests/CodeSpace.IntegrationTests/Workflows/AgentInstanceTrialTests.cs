using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Queries.Agents;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
public sealed class AgentInstanceTrialTests(PostgresFixture fixture)
{
    private async Task<(DeviceTeam Team, AuthenticatedAgentInstance Instance, SubmitAgentInstanceTrialCommand Command)> Online()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding() with { AutoAcceptEnabled = true });
        using var scope = fixture.BeginScope();
        var instance = (await scope.Resolve<IAgentInstanceAuthVerifier>().VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        await scope.Resolve<IAgentInstancePresenceRecorder>().RecordHeartbeatAsync(new(t.Id, binding.InstanceId, DateTimeOffset.UtcNow), default);
        return (t, instance, new(binding.InstanceId, t.Repository, Guid.NewGuid()));
    }

    private sealed class CountingAdmission : IAdmissionController
    {
        private int _count;
        public int Count => _count;
        public Task EnsureAgentRunAdmittedAsync(Guid teamId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Submission_replay_and_claim_share_one_admission()
    {
        var (t, instance, cmd) = await Online();
        var admission = new CountingAdmission();
        using var parent = fixture.BeginScopeAs(t.Member, t.Id);
        using var scope = parent.BeginLifetimeScope(b => b.RegisterInstance(admission).As<IAdmissionController>());
        var mediator = scope.Resolve<MediatR.IMediator>();
        var result = await mediator.Send(cmd);
        using var second = parent.BeginLifetimeScope(b => b.RegisterInstance(admission).As<IAdmissionController>());
        (await second.Resolve<MediatR.IMediator>().Send(cmd)).AgentRunId.ShouldBe(result.AgentRunId);
        var dispatch = scope.Resolve<IAgentDispatchService>();
        var claim = new ClaimDispatchCommand(result.ExecutionRequestId, Guid.NewGuid(), "Auto");
        var lease = (await dispatch.ClaimAsync(instance, claim)).Lease.ShouldNotBeNull();
        lease.AgentRunId.ShouldBe(result.AgentRunId);
        (await dispatch.ClaimAsync(instance, claim)).Lease.ShouldBe(lease);
        admission.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Submit_twice_returns_one_run()
    {
        var (t, _, cmd) = await Online();
        var results = await Task.WhenAll(t.Send(cmd), t.Send(cmd));
        results[0].AgentRunId.ShouldBe(results[1].AgentRunId);
        results[0].Notified.ShouldBeFalse();
        var anotherRepository = await AgentInstanceSeed.CreateRepositoryAsync(fixture, t.Id);
        (await Should.ThrowAsync<AgentInstanceException>(() => t.Send(cmd with { RepositoryId = anotherRepository })))
            .Code.ShouldBe(AgentInstanceErrorCodes.IdempotencyConflict);
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        (await db.AgentRun.CountAsync(r => r.TeamId == t.Id)).ShouldBe(1);
        var row = await db.AgentRunDispatch.SingleAsync(d => d.TeamId == t.Id);
        row.DispatchState.ShouldBe("Queued");
        row.LeaseGeneration.ShouldBe(0L);
        row.LeaseId.ShouldBeNull();
        var queued = await t.Send(new GetAgentInstanceQuery(cmd.Id));
        queued.AcceptanceStatus.ShouldBe("Auto");
        queued.AllowedActions.ShouldContain("trial");
        queued.AllowedActions.ShouldNotContain("rotate");
        (await db.BudgetReservation.AnyAsync(b => b.TeamId == t.Id)).ShouldBeFalse();
        await Should.ThrowAsync<AgentInstanceException>(() => t.Send(new RotateAgentInstanceCredentialCommand(cmd.Id, 1)));
    }

    [Fact]
    public async Task Claim_promotes_original_trial_once()
    {
        var (t, instance, cmd) = await Online();
        using var scope = fixture.BeginScope();
        var dispatch = scope.Resolve<IAgentDispatchService>();
        var trial = await t.Send(cmd);
        var second = await t.Send(cmd with { RequestId = Guid.NewGuid() });
        second.ExecutionRequestId.ShouldNotBe(trial.ExecutionRequestId);
        second.AgentRunId.ShouldNotBe(trial.AgentRunId);
        var claim = new ClaimDispatchCommand(trial.ExecutionRequestId, Guid.NewGuid(), "Auto");
        var replies = await Task.WhenAll(dispatch.ClaimAsync(instance, claim), dispatch.ClaimAsync(instance, claim));
        var lease = replies[0].Lease.ShouldNotBeNull();
        lease.AgentRunId.ShouldBe(trial.AgentRunId);
        lease.LeaseGeneration.ShouldBe(1L);
        replies[1].Lease.ShouldBe(lease);
        (await t.Send(cmd)).DispatchState.ShouldBe("Leased");
        var db = scope.Resolve<CodeSpaceDbContext>();
        var busy = await t.Send(new GetAgentInstanceQuery(cmd.Id));
        busy.AllowedActions.ShouldContain("trial");
        busy.AllowedActions.ShouldNotContain("rotate");
        var third = await t.Send(cmd with { RequestId = Guid.NewGuid() });
        third.ExecutionRequestId.ShouldNotBe(second.ExecutionRequestId);
        third.DispatchState.ShouldBe("Queued");
        (await dispatch.ClaimAsync(instance, new(second.ExecutionRequestId, Guid.NewGuid(), "Auto"))).Lease.ShouldBeNull();
        (await db.AgentRun.CountAsync(r => r.TeamId == t.Id)).ShouldBe(3);
        (await db.AgentRunDispatchEvent.CountAsync(e => e.AgentRunId == trial.AgentRunId)).ShouldBe(1);
        (await t.Send(new ChangeAgentInstanceStateCommand(cmd.Id, 1, "pause"))).LifecycleStatus.ShouldBe("Paused");
        (await dispatch.GrantStartAsync(instance, new(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
    }

    [Fact]
    public async Task Queue_expiry_cannot_cancel_an_already_claimed_trial()
    {
        var (t, instance, cmd) = await Online();
        var trial = await t.Send(cmd);
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var service = scope.Resolve<AgentDispatchService>();
        var claim = new ClaimDispatchCommand(trial.ExecutionRequestId, Guid.NewGuid(), "Auto");
        var granted = await scope.Resolve<IAgentDispatchService>().ClaimAsync(instance, claim);
        granted.Lease.ShouldNotBeNull();
        await db.AgentRunDispatch.Where(d => d.AgentRunId == trial.AgentRunId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DispatchDeadlineAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
        await service.ExpireTrialsAsync(default);
        var row = await db.AgentRunDispatch.AsNoTracking().SingleAsync(d => d.AgentRunId == trial.AgentRunId);
        row.DispatchState.ShouldBe(AgentDispatchStates.Leased);
        row.LeaseId.ShouldBe(granted.Lease!.LeaseId);
        (await db.AgentRunDispatchEvent.SingleAsync(e => e.AgentRunId == trial.AgentRunId)).EventKind.ShouldBe(AgentDispatchEventKinds.Claimed);
    }

    [Fact]
    public async Task A_different_device_cannot_claim_or_reuse_a_trial_request()
    {
        var (t, _, cmd) = await Online();
        var binding = await t.Send(t.Binding("another") with { AutoAcceptEnabled = true });
        var trial = await t.Send(cmd);
        using var scope = fixture.BeginScope();
        var other = (await scope.Resolve<IAgentInstanceAuthVerifier>().VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        var service = scope.Resolve<IAgentDispatchService>();
        var rejected = await service.ClaimAsync(other, new(trial.ExecutionRequestId, Guid.NewGuid(), "Manual"));
        rejected.Lease.ShouldBeNull();
        (await Should.ThrowAsync<AgentInstanceException>(() => t.Send(cmd with { Id = binding.InstanceId })))
            .Code.ShouldBe(AgentInstanceErrorCodes.IdempotencyConflict);
        var db = scope.Resolve<CodeSpaceDbContext>();
        (await db.AgentRunDispatch.SingleAsync(d => d.TeamId == t.Id)).LeaseGeneration.ShouldBe(0L);
        (await db.AgentRunDispatchEvent.AnyAsync(e => e.AgentRunId == trial.AgentRunId)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelled_trial_releases_capacity_without_board_delivery(bool expire)
    {
        var (t, instance, cmd) = await Online();
        var trial = await t.Send(cmd);
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var service = scope.Resolve<IAgentDispatchService>();
        if (expire)
        {
            await db.AgentRunDispatch.Where(r => r.AgentRunId == trial.AgentRunId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.DispatchDeadlineAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
            var claim = service.ClaimAsync(instance, new(trial.ExecutionRequestId, Guid.NewGuid(), "Auto"));
            await scope.Resolve<AgentDispatchService>().ExpireTrialsAsync(default);
            (await claim).Lease.ShouldBeNull();
            await scope.Resolve<AgentDispatchService>().ExpireTrialsAsync(default);
        }
        else await service.RequestCancelAsync(t.Id, trial.AgentRunId);
        (await db.AgentRun.SingleAsync(r => r.Id == trial.AgentRunId)).Status.ShouldBe(AgentRunStatus.Cancelled);
        (await db.AgentRunDispatchEvent.SingleAsync(e => e.AgentRunId == trial.AgentRunId)).RequiresDelivery.ShouldBeFalse();
        (await db.BudgetReservation.AnyAsync(b => b.TeamId == t.Id)).ShouldBeFalse();
        var available = await t.Send(new GetAgentInstanceQuery(cmd.Id));
        available.AllowedActions.ShouldContain("trial");
        available.AllowedActions.ShouldContain("rotate");
        (await t.Send(cmd with { RequestId = Guid.NewGuid() })).AgentRunId.ShouldNotBe(trial.AgentRunId);
    }

    [Fact]
    public async Task Deleted_team_rejects_token_and_previously_authenticated_claim()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding());
        using var scope = fixture.BeginScope();
        var auth = scope.Resolve<IAgentInstanceAuthVerifier>();
        var device = (await auth.VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        await scope.Resolve<IAgentInstancePresenceRecorder>().RecordHeartbeatAsync(new(t.Id, binding.InstanceId, DateTimeOffset.UtcNow), default);
        var trial = await t.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, t.Repository, Guid.NewGuid()));
        var db = scope.Resolve<CodeSpaceDbContext>();
        await db.Team.Where(x => x.Id == t.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedDate, DateTimeOffset.UtcNow));
        (await auth.VerifyTokenAsync(binding.RawToken!, default)).ShouldBeNull();
        await using var tx = await db.Database.BeginTransactionAsync();
        var check = await scope.Resolve<IAgentInstanceEligibilityReader>().CheckAsync(new(device, trial.ExecutionRequestId, "Manual"), default);
        check.Assignment.ShouldBeNull();
    }

    [Fact]
    public async Task History_falls_back_when_snapshot_has_no_name()
    {
        var (t, _, cmd) = await Online();
        var trial = await t.Send(cmd);
        using var scope = fixture.BeginScope();
        await scope.Resolve<CodeSpaceDbContext>().AgentRun.Where(x => x.Id == trial.AgentRunId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.AgentInstanceSnapshotJson, "{}"));
        (await t.Send(new ListAgentInstanceRunsQuery(cmd.Id))).Items.Single().DisplayName.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task History_keeps_snapshot_after_rename_and_revoke()
    {
        var (t, _, cmd) = await Online();
        var original = await t.Send(new GetAgentInstanceQuery(cmd.Id));
        var trial = await t.Send(cmd);
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await scope.Resolve<IAgentDispatchService>().RequestCancelAsync(t.Id, trial.AgentRunId);
        await db.User.Where(u => u.Id == t.Member).ExecuteUpdateAsync(s => s.SetProperty(u => u.Name, "新名称"));
        await t.Send(new ChangeAgentInstanceStateCommand(cmd.Id, 1, "revoke"));
        var history = (await t.Send(new ListAgentInstanceRunsQuery(cmd.Id))).Items.Single();
        history.DisplayName.ShouldBe(original.DisplayName);
        history.Events.Single().EventKind.ShouldBe("Cancelled");
        history.SourceKind.ShouldBe("Trial");
        await Should.ThrowAsync<AgentInstanceException>(() => t.Send(new ListAgentInstanceRunsQuery(cmd.Id), t.Viewer));
    }

    [Fact]
    public async Task Pause_or_removed_grant_blocks_queued_claim_even_with_old_authentication()
    {
        var (t, instance, cmd) = await Online();
        var trial = await t.Send(cmd);
        using var scope = fixture.BeginScope();
        var service = scope.Resolve<IAgentDispatchService>();
        var claim = new ClaimDispatchCommand(trial.ExecutionRequestId, Guid.NewGuid(), "Manual");
        await t.Send(new ChangeAgentInstanceStateCommand(cmd.Id, 1, "pause"));
        (await service.ClaimAsync(instance, claim)).Lease.ShouldBeNull();
        await t.Send(new ChangeAgentInstanceStateCommand(cmd.Id, 2, "resume"));
        await t.Send(new ReplaceAgentInstanceGrantsCommand(cmd.Id, 3, []));
        (await service.ClaimAsync(instance, claim)).Lease.ShouldBeNull();
    }
}
