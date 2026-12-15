using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentInstancePersistenceTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Five_tables_round_trip_with_audit_and_json()
    {
        var seed = (await DispatchFixture.CreateAsync(fixture)).Instance;
        var id = seed.AgentInstanceId;
        using var scope = fixture.BeginScopeAs(seed.OwnerUserId, seed.TeamId);
        var db = scope.Resolve<CodeSpaceDbContext>();
        var repoId = await AgentInstanceSeed.CreateRepositoryAsync(fixture, seed.TeamId);
        var now = DateTimeOffset.UtcNow;
        db.AgentInstancePresence.Add(new AgentInstancePresence
        {
            TeamId = seed.TeamId, AgentInstanceId = id, LastSeenAt = now, ClientVersion = "1.2",
            DeviceLabel = "Mac", ReportedCapabilitiesJson = "{\"v\":1}"
        });
        db.AgentInstanceLabel.Add(new AgentInstanceLabel { TeamId = seed.TeamId, AgentInstanceId = id, LabelKey = "web" });
        db.AgentInstanceCredential.Add(new AgentInstanceCredential
        {
            Id = Guid.NewGuid(), TeamId = seed.TeamId, AgentInstanceId = id,
            TokenDigest = Guid.NewGuid().ToByteArray(), IssuedAt = now, ExpiresAt = now.AddDays(1)
        });
        db.AgentInstanceRepositoryGrant.Add(new AgentInstanceRepositoryGrant
        {
            TeamId = seed.TeamId, AgentInstanceId = id, RepositoryId = repoId, GrantedByUserId = seed.OwnerUserId
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var instance = await db.AgentInstance.SingleAsync(x => x.Id == id);
        instance.CreatedBy.ShouldBe(seed.OwnerUserId);
        instance.Version.ShouldBe(1L);
        var presence = await db.AgentInstancePresence.SingleAsync(x => x.AgentInstanceId == id);
        presence.ClientVersion.ShouldBe("1.2");
        JsonSerializer.Deserialize<Dictionary<string, int>>(presence.ReportedCapabilitiesJson)!["v"].ShouldBe(1);
        (await db.AgentInstanceLabel.SingleAsync(x => x.AgentInstanceId == id)).LabelKey.ShouldBe("web");
        (await db.AgentInstanceCredential.SingleAsync(x => x.AgentInstanceId == id)).TokenDigest.Length.ShouldBe(16);
        (await db.AgentInstanceRepositoryGrant.SingleAsync(x => x.AgentInstanceId == id)).RepositoryId.ShouldBe(repoId);
    }

    [Fact]
    public async Task Claim_inserts_target_and_snapshot_once()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var lease = (await service.ClaimAsync(seed.Instance, seed.Claim)).Lease.ShouldNotBeNull();
        (await service.ClaimAsync(seed.Instance, seed.Claim)).Lease.ShouldBe(lease);
        var id = seed.Instance.AgentInstanceId;
        (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_instance SET host_app_name='Renamed', model='new' WHERE id={id}"))
            .ShouldBe(1);
        var run = await db.AgentRun.AsNoTracking().SingleAsync(r => r.AgentInstanceId == id);
        run.Id.ShouldBe(lease.AgentRunId);
        var json = await db.Database.SqlQuery<string>($"SELECT agent_instance_snapshot_jsonb::text AS \"Value\" FROM agent_run WHERE id={run.Id}").SingleAsync();
        using var snapshot = JsonDocument.Parse(json);
        var root = snapshot.RootElement;
        root.GetProperty("schemaVersion").GetInt32().ShouldBe(1);
        root.GetProperty("agentHostType").GetString().ShouldBe("client");
        root.GetProperty("displayName").GetString().ShouldEndWith("·Codex");
        root.GetProperty("harness").GetString().ShouldBe("codex-cli");
        root.GetProperty("os").GetString().ShouldBe("linux");
        root.GetProperty("driverKey").GetString().ShouldBe("codex");
        root.TryGetProperty("bindingKey", out _).ShouldBeFalse();
        root.TryGetProperty("driverConfig", out _).ShouldBeFalse();
        json.ShouldNotContain("Renamed");
    }

    [Fact]
    public async Task Foreign_or_missing_target_never_creates_a_run()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        var foreign = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        foreach (var id in new[] { foreign.Instance.AgentInstanceId, Guid.NewGuid() })
        {
            var result = await service.ClaimAsync(seed.Instance with { AgentInstanceId = id }, seed.Claim);
            result.Error.ShouldBe("Ineligible");
        }
        var db = scope.Resolve<CodeSpaceDbContext>();
        (await db.AgentRun.AnyAsync(r => r.TeamId == seed.Instance.TeamId)).ShouldBeFalse();
    }

    [Fact]
    public async Task Busy_instance_rolls_back_run_and_event()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var first = (await service.ClaimAsync(seed.Instance, seed.Claim)).Lease.ShouldNotBeNull();
        seed.CardId = Guid.NewGuid();
        var result = await service.ClaimAsync(seed.Instance, new(Guid.NewGuid(), Guid.NewGuid(), "Manual"));
        result.Error.ShouldBe("InstanceBusy");
        var db = scope.Resolve<CodeSpaceDbContext>();
        (await db.AgentRun.SingleAsync(r => r.TeamId == seed.Instance.TeamId)).Id.ShouldBe(first.AgentRunId);
        (await db.AgentRunDispatch.SingleAsync(d => d.TeamId == seed.Instance.TeamId)).AgentRunId.ShouldBe(first.AgentRunId);
        (await db.AgentRunDispatchEvent.CountAsync(e => e.AgentRunId == first.AgentRunId)).ShouldBe(1);
    }
}
