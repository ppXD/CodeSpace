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
        foreach (var action in new[] { "settings", "pause", "resume", "revoke" })
            await Denied(() => t.Send(new ChangeAgentInstanceStateCommand(id, 1, action, AutoAcceptEnabled: true), t.Admin));
        (await t.Send(new GetAgentInstanceQuery(id))).Version.ShouldBe(1L);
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
        var expected = new List<Guid>();
        for (var n = 0; n < 51; n++)
            expected.Add((await t.SeedHistoryRunAsync(id, createdAt: now)).AgentRunId);
        await db.AgentRun.Where(r => r.TeamId == t.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedDate, now));
        var runs = await t.Send(new ListAgentInstanceRunsQuery(id));
        runs.Items.Count.ShouldBe(50);
        var rest = await t.Send(new ListAgentInstanceRunsQuery(id, runs.NextCursor.ShouldNotBeNull()));
        rest.NextCursor.ShouldBeNull();
        runs.Items.Concat(rest.Items).Select(r => r.AgentRunId).Order().ShouldBe(expected.Order());
    }
}
