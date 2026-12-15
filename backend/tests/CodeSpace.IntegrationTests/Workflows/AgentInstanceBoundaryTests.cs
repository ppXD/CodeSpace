using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Failures;
using CodeSpace.Messages.Queries.Agents;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentInstanceBoundaryTests(PostgresFixture fixture)
{
    [Fact]
    public async Task All_management_writes_require_ownership_even_for_admins()
    {
        var t = await DeviceTeam.Create(fixture);
        var id = (await t.Send(t.Binding())).InstanceId;
        async Task Denied(Func<Task> write) => (await Should.ThrowAsync<AgentInstanceException>(write)).Kind.ShouldBe(FailureKind.Forbidden);
        await Denied(() => t.Send(new RotateAgentInstanceCredentialCommand(id, 1), t.Admin));
        await Denied(() => t.Send(new ReplaceAgentInstanceLabelsCommand(id, 1, ["web"]), t.Admin));
        await Denied(() => t.Send(new ReplaceAgentInstanceGrantsCommand(id, 1, []), t.Admin));
        await Denied(() => t.Send(new SubmitAgentInstanceTrialCommand(id, t.Repository, Guid.NewGuid()), t.Admin));
        foreach (var action in new[] { "settings", "pause", "resume", "revoke" })
            await Denied(() => t.Send(new ChangeAgentInstanceStateCommand(id, 1, action, AutoAcceptEnabled: true), t.Admin));
        (await t.Send(new GetAgentInstanceQuery(id))).Version.ShouldBe(1L);
    }

    private sealed class Source(AgentInstanceAssignment assignment) : IAgentInstanceAssignmentReader
    {
        public Task<AgentInstanceAssignment?> ReadAsync(Guid teamId, Guid executionRequestId, CancellationToken ct) =>
            Task.FromResult<AgentInstanceAssignment?>(assignment);
    }

    [Fact]
    public async Task Missing_label_or_grant_denies_even_manual()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding());
        using var scope = fixture.BeginScope();
        var auth = scope.Resolve<IAgentInstanceAuthVerifier>();
        var device = (await auth.VerifyTokenAsync(binding.RawToken!, default)).ShouldNotBeNull();
        var source = new Source(new(binding.InstanceId, t.Member, t.Repository, ["Web"],
            new(AgentDispatchSourceKinds.BoardCard, Guid.NewGuid(), Guid.NewGuid(), 1,
                new AgentTask { RepositoryId = t.Repository, Harness = device.Harness, Goal = "检查" }, DateTimeOffset.UtcNow.AddMinutes(2))));
        async Task<bool> Eligible(string mode)
        {
            using var check = fixture.BeginScope();
            var db = check.Resolve<CodeSpaceDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var ports = new AgentInstancePorts(db, TimeProvider.System, source);
            return (await ports.CheckAsync(new(device, Guid.NewGuid(), mode), default)).Assignment != null;
        }
        await t.Send(new ReplaceAgentInstanceLabelsCommand(binding.InstanceId, 1, ["web"]));
        (await Eligible("Manual")).ShouldBeFalse();
        await t.Send(new ReplaceAgentInstanceLabelsCommand(binding.InstanceId, 2, ["Web"]));
        (await Eligible("Manual")).ShouldBeTrue();
        (await Eligible("Auto")).ShouldBeFalse();
        await t.Send(new ReplaceAgentInstanceLabelsCommand(binding.InstanceId, 3, []));
        (await Eligible("Manual")).ShouldBeFalse();
        await t.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, 4, "pause"));
        await t.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, 5, "resume"));
        (await Eligible("Manual")).ShouldBeFalse();
        await t.Send(new ReplaceAgentInstanceLabelsCommand(binding.InstanceId, 6, ["Web"]));
        (await Eligible("Manual")).ShouldBeTrue();
        await t.Send(new ReplaceAgentInstanceGrantsCommand(binding.InstanceId, 7, []));
        (await Eligible("Manual")).ShouldBeFalse();
        (await scope.Resolve<CodeSpaceDbContext>().AgentRun.AnyAsync(r => r.TeamId == t.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task Expired_credential_and_revoked_heartbeat_are_rejected()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding());
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var auth = scope.Resolve<IAgentInstanceAuthVerifier>();
        (await auth.VerifyTokenAsync("not-an-instance-token", default)).ShouldBeNull();
        var now = DateTimeOffset.UtcNow;
        await db.AgentInstanceCredential.Where(c => c.AgentInstanceId == binding.InstanceId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.IssuedAt, now.AddDays(-2)).SetProperty(c => c.ExpiresAt, now.AddDays(-1)));
        (await auth.VerifyTokenAsync(binding.RawToken!, default)).ShouldBeNull();
        await t.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, 1, "revoke"));
        await scope.Resolve<IAgentInstancePresenceRecorder>().RecordHeartbeatAsync(new(t.Id, binding.InstanceId, now), default);
        (await db.AgentInstancePresence.AnyAsync(p => p.AgentInstanceId == binding.InstanceId)).ShouldBeFalse();
    }

    [Fact]
    public async Task Equal_timestamps_do_not_skip_or_repeat_devices_or_history()
    {
        var t = await DeviceTeam.Create(fixture);
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var first = await t.Send(t.Binding());
        var id = first.InstanceId;
        for (var n = 0; n < 50; n++) await AgentInstanceSeed.CreateAsync(fixture, t.Id, t.Member);
        var now = DateTimeOffset.UtcNow;
        await db.AgentInstance.Where(i => i.TeamId == t.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.CreatedDate, now));
        var page = await t.Send(new ListAgentInstancesQuery());
        page.Items.Count.ShouldBe(50);
        var end = await t.Send(new ListAgentInstancesQuery { Cursor = page.NextCursor.ShouldNotBeNull() });
        end.NextCursor.ShouldBeNull();
        page.Items.Concat(end.Items).Select(x => x.Id).Distinct().Count().ShouldBe(51);
        await scope.Resolve<IAgentInstancePresenceRecorder>().RecordHeartbeatAsync(new(t.Id, id, now), default);
        var dispatch = scope.Resolve<IAgentDispatchService>();
        var expected = new List<Guid>();
        for (var n = 0; n < 51; n++)
        {
            var result = await t.Send(new SubmitAgentInstanceTrialCommand(id, t.Repository, Guid.NewGuid()));
            result.Notified.ShouldBeFalse();
            expected.Add(result.AgentRunId);
            await dispatch.RequestCancelAsync(t.Id, result.AgentRunId);
        }
        await db.AgentRun.Where(r => r.TeamId == t.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedDate, now));
        var runs = await t.Send(new ListAgentInstanceRunsQuery(id));
        runs.Items.Count.ShouldBe(50);
        var rest = await t.Send(new ListAgentInstanceRunsQuery(id, runs.NextCursor.ShouldNotBeNull()));
        rest.NextCursor.ShouldBeNull();
        runs.Items.Concat(rest.Items).Select(r => r.AgentRunId).Order().ShouldBe(expected.Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Notification_sees_committed_row_and_does_not_start_execution(bool autoAccept)
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding() with { AutoAcceptEnabled = autoAccept });
        using var scope = fixture.BeginScope();
        await scope.Resolve<IAgentInstancePresenceRecorder>().RecordHeartbeatAsync(new(t.Id, binding.InstanceId, DateTimeOffset.UtcNow), default);
        Guid? observed = null;
        using var registration = scope.Resolve<IAgentInstanceConnectionRegistry>().Register(binding.InstanceId, async (frame, ct) =>
        {
            frame.Type.ShouldBe("WorkAvailable");
            frame.Payload.EnumerateObject().Single().Name.ShouldBe("executionRequestId");
            var request = frame.Payload.GetProperty("executionRequestId").GetGuid();
            using var independent = fixture.BeginScope();
            var row = await independent.Resolve<CodeSpaceDbContext>().AgentRunDispatch.SingleAsync(d => d.ExecutionRequestId == request, ct);
            row.LeaseGeneration.ShouldBe(0L);
            observed = row.AgentRunId;
        }, () => { });
        var result = await t.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, t.Repository, Guid.NewGuid()));
        result.Notified.ShouldBeTrue();
        result.DispatchState.ShouldBe("Queued");
        observed.ShouldBe(result.AgentRunId);
        var next = await t.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, t.Repository, Guid.NewGuid()));
        next.Notified.ShouldBeTrue();
        next.ExecutionRequestId.ShouldNotBe(result.ExecutionRequestId);
        next.AgentRunId.ShouldNotBe(result.AgentRunId);
        observed.ShouldBe(next.AgentRunId);
    }
}
