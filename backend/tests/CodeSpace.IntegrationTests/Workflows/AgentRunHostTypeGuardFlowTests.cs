using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.IntegrationTests.Workflows.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentRunHostTypeGuardFlowTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Claim_leaves_a_client_run_queued_and_unowned()
    {
        var runId = await SeedClientRunAsync(AgentRunStatus.Queued);
        using var scope = fixture.BeginScope();
        var service = scope.Resolve<IAgentRunService>();

        (await service.ClaimOwnershipAsync(runId, CancellationToken.None)).ShouldBeNull();
        var stored = await service.GetAsync(runId, CancellationToken.None);
        stored.Status.ShouldBe(AgentRunStatus.Queued);
        stored.OwnerId.ShouldBeNull();
        stored.FenceEpoch.ShouldBe(0);
        stored.AgentInstanceId.ShouldNotBeNull();
    }

    [Fact]
    public async Task Reattach_does_not_reserve_a_client_run_with_an_expired_lease()
    {
        var runId = await SeedClientRunAsync(AgentRunStatus.Running);
        using var scope = fixture.BeginScope();
        var service = scope.Resolve<IAgentRunService>();

        (await service.ReserveReattachAsync(runId, CancellationToken.None)).ShouldBeNull();
        var stored = await service.GetAsync(runId, CancellationToken.None);
        stored.ReattachReservationId.ShouldBeNull();
        stored.ReattachAttempts.ShouldBe(0);
        stored.FenceEpoch.ShouldBe(0);
    }

    [Theory]
    [InlineData(AgentRunStatus.Queued)]
    [InlineData(AgentRunStatus.Running)]
    public async Task Reconciler_leaves_stale_parentless_client_runs_alone(AgentRunStatus status)
    {
        var runId = await SeedClientRunAsync(status);
        using var scope = fixture.BeginScope();
        await scope.Resolve<IAgentRunReconcilerService>().ReconcileAsync(CancellationToken.None);

        var stored = await scope.Resolve<IAgentRunService>().GetAsync(runId, CancellationToken.None);
        stored.Status.ShouldBe(status);
        stored.FenceEpoch.ShouldBe(0);
    }

    private async Task<Guid> SeedClientRunAsync(AgentRunStatus status)
    {
        var (teamId, userId) = await WorkflowsTestSeed.SeedTeamAsync(fixture);
        using var scope = fixture.BeginScopeAs(userId, teamId);
        var db = scope.Resolve<CodeSpaceDbContext>();
        var stale = DateTimeOffset.UtcNow - AgentRunLiveness.Window - TimeSpan.FromMinutes(1);
        var task = new AgentTask { Goal = "host isolation", Harness = "codex-cli", AgentHostType = AgentHostTypes.Client };
        var target = await AgentInstanceSeed.CreateAsync(fixture, teamId, userId);
        var run = await scope.Resolve<IExternalAgentRunService>().CreateExternalAsync(task, teamId, new(target.Id, userId));
        DateTimeOffset? lease = status == AgentRunStatus.Running ? stale : null;
        await db.AgentRun.Where(item => item.Id == run.Id).ExecuteUpdateAsync(update => update
            .SetProperty(item => item.Status, status)
            .SetProperty(item => item.CreatedDate, stale)
            .SetProperty(item => item.LeaseExpiresAt, lease));
        return run.Id;
    }

    [Fact]
    public async Task Create_rejects_malformed_hosts_before_inserting_a_run()
    {
        var (teamId, userId) = await WorkflowsTestSeed.SeedTeamAsync(fixture);
        using var scope = fixture.BeginScopeAs(userId, teamId);
        var task = new AgentTask { Goal = "invalid host", Harness = "codex-cli", AgentHostType = "BuiltIn" };

        await Should.ThrowAsync<ArgumentException>(() => scope.Resolve<IAgentRunService>().CreateAsync(task, teamId, null, null));
        (await scope.Resolve<CodeSpaceDbContext>().AgentRun.AnyAsync(run => run.TeamId == teamId)).ShouldBeFalse();
    }

    [Fact]
    public async Task Migration_defaults_existing_and_new_rows_and_rejects_invalid_host_types()
    {
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("CREATE TEMP TABLE agent_run (id int PRIMARY KEY) ON COMMIT DROP; INSERT INTO agent_run VALUES (1)");
        await using var migration = db.Database.GetDbConnection().CreateCommand();
        migration.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Persistence", "DbUpFiles", "0253_agent_run_agent_host_type.sql"));
        await migration.ExecuteNonQueryAsync();
        await migration.ExecuteNonQueryAsync();
        await db.Database.ExecuteSqlRawAsync("INSERT INTO agent_run (id) VALUES (2)");
        (await db.Database.SqlQueryRaw<int>("SELECT id AS \"Value\" FROM agent_run WHERE agent_host_type = 'builtin' AND agent_instance_id IS NULL ORDER BY id")
            .ToListAsync()).ShouldBe(new[] { 1, 2 });

        var error = await Should.ThrowAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("UPDATE agent_run SET agent_host_type = 'BuiltIn'"));
        error.ConstraintName.ShouldBe("ck_agent_run_agent_host_type");
    }

    [Theory]
    [InlineData(null, "builtin")]
    [InlineData(" client ", "client")]
    [InlineData("cloud", "cloud")]
    public async Task Create_persists_the_normalized_host_without_defaulting_the_task(string? host, string expected)
    {
        var (teamId, userId) = await WorkflowsTestSeed.SeedTeamAsync(fixture);
        using var scope = fixture.BeginScopeAs(userId, teamId);
        var task = new AgentTask { Goal = "host selection", Harness = "codex-cli", AgentHostType = host };
        var runs = scope.Resolve<IAgentRunService>();
        var db = scope.Resolve<CodeSpaceDbContext>();
        if (host is null)
        {
            var created = await runs.CreateAsync(task, teamId, null, null);
            var stored = await db.AgentRun.AsNoTracking().SingleAsync(run => run.Id == created.Id);
            stored.AgentHostType.ShouldBe(expected);
            stored.AgentInstanceId.ShouldBeNull();
            stored.AgentInstanceSnapshotJson.ShouldBeNull();
            using var json = JsonDocument.Parse(stored.TaskJson);
            json.RootElement.TryGetProperty("agentHostType", out _).ShouldBeFalse();
            return;
        }

        await Should.ThrowAsync<ArgumentException>(() => runs.CreateAsync(task, teamId, null, null));
        (await db.AgentRun.AnyAsync(r => r.TeamId == teamId)).ShouldBeFalse();
        var target = await AgentInstanceSeed.CreateAsync(fixture, teamId, userId, expected);
        var external = await scope.Resolve<IExternalAgentRunService>().CreateExternalAsync(task, teamId,
            new(target.Id, target.OwnerUserId));
        var saved = await db.AgentRun.AsNoTracking().SingleAsync(r => r.Id == external.Id);
        saved.AgentHostType.ShouldBe(expected);
        saved.AgentInstanceId.ShouldBe(target.Id);
        saved.AgentInstanceSnapshotJson.ShouldNotBeNull();
    }
}
