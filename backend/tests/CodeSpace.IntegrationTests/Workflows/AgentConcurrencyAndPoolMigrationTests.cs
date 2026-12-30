using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using DbUp;
using DbUp.ScriptProviders;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentConcurrencyAndPoolMigrationTests(PostgresFixture fixture)
{
    private const string MigrationScript = "0270_agent_concurrency_and_pools.sql";

    [Fact]
    public async Task Upgrade_backfills_cloud_source_origin_and_is_idempotent_on_rerun()
    {
        await using var db = await IsolatedDatabase.CreateAsync(fixture);
        var scriptDir = GetProductionScriptDirectory();
        var pre0270Dir = Directory.CreateTempSubdirectory("codespace-pre0270-");

        try
        {
            foreach (var file in Directory.EnumerateFiles(scriptDir, "*.sql", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (string.CompareOrdinal(name, MigrationScript) < 0)
                    File.Copy(file, Path.Combine(pre0270Dir.FullName, name));
            }

            var preUpgrade = DeployChanges.To.PostgresqlDatabase(db.ConnectionString)
                .WithScriptsFromFileSystem(pre0270Dir.FullName, new FileSystemScriptOptions { IncludeSubDirectories = true })
                .WithVariablesDisabled()
                .WithTransaction()
                .LogToNowhere()
                .Build()
                .PerformUpgrade();
            preUpgrade.Successful.ShouldBeTrue(preUpgrade.Error?.ToString());

            var userId = Guid.NewGuid();
            var teamId = Guid.NewGuid();
            var cloudInstanceId = Guid.NewGuid();
            var clientInstanceId = Guid.NewGuid();

            await using (var conn = new NpgsqlConnection(db.ConnectionString))
            {
                await conn.OpenAsync();
                await ExecuteAsync(conn, """
                    INSERT INTO app_user (id, email, name, created_date, created_by, last_modified_date, last_modified_by)
                    VALUES (@userId, @email, 'Migration Test User', NOW(), @userId, NOW(), @userId);
                    INSERT INTO team (id, slug, name, created_date, created_by, last_modified_date, last_modified_by)
                    VALUES (@teamId, @teamSlug, 'Migration Test Team', NOW(), @userId, NOW(), @userId);
                    INSERT INTO agent_instance (
                        id, team_id, owner_user_id, agent_host_type, os, harness, driver_key,
                        host_app_id, host_app_name, binding_key, created_by, last_modified_by)
                    VALUES
                        (@cloudId, @teamId, NULL, 'cloud', NULL, 'codex-cli', 'cloud-driver',
                         NULL, NULL, 'cloud-binding', @userId, @userId),
                        (@clientId, @teamId, @userId, 'client', 'macos', 'codex-cli', 'client-driver',
                         'metis-work', 'MetisWork', 'client-binding', @userId, @userId);
                    """,
                    Param("@userId", userId),
                    Param("@email", $"pool-mig-{userId:N}@example.test"),
                    Param("@teamId", teamId),
                    Param("@teamSlug", $"pool-mig-{teamId:N}"),
                    Param("@cloudId", cloudInstanceId),
                    Param("@clientId", clientInstanceId));
            }

            new DbUpRunner(db.ConnectionString).Run();
            new DbUpRunner(db.ConnectionString).Run();

            var migrationSql = await File.ReadAllTextAsync(Path.Combine(scriptDir, MigrationScript));
            await using (var conn = new NpgsqlConnection(db.ConnectionString))
            {
                await conn.OpenAsync();
                await ExecuteAsync(conn, migrationSql);

                await using (var cmd = new NpgsqlCommand("""
                    SELECT id, max_concurrent_runs, dispatch_scope, source_origin
                    FROM agent_instance
                    WHERE id IN (@cloudId, @clientId)
                    """, conn))
                {
                    cmd.Parameters.AddWithValue("@cloudId", cloudInstanceId);
                    cmd.Parameters.AddWithValue("@clientId", clientInstanceId);
                    var rows = new Dictionary<Guid, (int Max, string Scope, string Origin)>();
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                        rows[reader.GetGuid(0)] = (reader.GetInt32(1), reader.GetString(2), reader.GetString(3));

                    rows[cloudInstanceId].ShouldBe((1, AgentInstanceDispatchScopes.OwnerAssignedOnly, AgentInstanceSourceOrigins.Cloud));
                    rows[clientInstanceId].ShouldBe((1, AgentInstanceDispatchScopes.OwnerAssignedOnly, AgentInstanceSourceOrigins.Manual));
                }

                await using var oldIdx = new NpgsqlCommand(
                    "SELECT to_regclass('public.ux_agent_run_dispatch_active_instance_slot') IS NULL", conn);
                ((bool)(await oldIdx.ExecuteScalarAsync())!).ShouldBeTrue();

                await using var newIdx = new NpgsqlCommand(
                    "SELECT to_regclass('public.ix_agent_run_dispatch_active_instance') IS NOT NULL", conn);
                ((bool)(await newIdx.ExecuteScalarAsync())!).ShouldBeTrue();
            }
        }
        finally
        {
            if (Directory.Exists(pre0270Dir.FullName))
                Directory.Delete(pre0270Dir.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Pool_card_syncs_to_assignment_and_rejects_invalid_pool_rows_with_23514()
    {
        await using var db = await IsolatedDatabase.CreateAsync(fixture);
        new DbUpRunner(db.ConnectionString).Run();

        var userId = Guid.NewGuid();
        var teamId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var poolId = Guid.NewGuid();
        var selectorJson = """{"strategy":"least_busy","requiredLabels":["backend"],"preferredHarness":"codex-cli"}""";

        await using var conn = new NpgsqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        await ExecuteAsync(conn, """
            INSERT INTO app_user (id, email, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES (@userId, @email, 'Pool Guard User', NOW(), @userId, NOW(), @userId);
            INSERT INTO team (id, slug, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES (@teamId, @teamSlug, 'Pool Guard Team', NOW(), @userId, NOW(), @userId);
            INSERT INTO board_group (id, team_id, slug, name, created_date, created_by, last_modified_by)
            VALUES (@groupId, @teamId, @groupSlug, 'Pool Group', NOW(), @userId, @userId);
            INSERT INTO board (id, team_id, group_id, slug, name, created_date, created_by, last_modified_by)
            VALUES (@boardId, @teamId, @groupId, @boardSlug, 'Pool Board', NOW(), @userId, @userId);
            INSERT INTO agent_instance (
                id, team_id, owner_user_id, agent_host_type, os, harness, driver_key,
                host_app_id, host_app_name, binding_key, max_concurrent_runs, dispatch_scope,
                source_origin, created_by, last_modified_by)
            VALUES (
                @instanceId, @teamId, @userId, 'client', 'macos', 'codex-cli', 'client-driver',
                'metis-work', 'MetisWork', 'pool-guard-binding', 3, 'TeamPool',
                'manual', @userId, @userId);
            """,
            Param("@userId", userId),
            Param("@email", $"pool-guard-{userId:N}@example.test"),
            Param("@teamId", teamId),
            Param("@teamSlug", $"pool-guard-{teamId:N}"),
            Param("@groupId", groupId),
            Param("@groupSlug", $"pool-grp-{groupId:N}"),
            Param("@boardId", boardId),
            Param("@boardSlug", $"pool-brd-{boardId:N}"),
            Param("@instanceId", instanceId));

        // Verify EF Core mapping for AgentPool & AgentPoolMember works end-to-end.
        var dbOptions = new DbContextOptionsBuilder<CodeSpaceDbContext>()
            .UseNpgsql(db.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .Options;
        await using (var ef = new CodeSpaceDbContext(dbOptions))
        {
            ef.AgentPool.Add(new AgentPool
            {
                Id = poolId,
                TeamId = teamId,
                Name = "Backend Pool",
                Slug = "backend-pool",
                Description = "Shared backend pool",
                RoutingStrategy = AgentPoolRoutingStrategies.LeastBusy,
                DefaultSelectorJson = selectorJson,
                CreatedBy = userId,
                LastModifiedBy = userId,
            });
            ef.AgentPoolMember.Add(new AgentPoolMember
            {
                TeamId = teamId,
                PoolId = poolId,
                AgentInstanceId = instanceId,
                Weight = 100,
                AddedBy = userId,
            });
            await ef.SaveChangesAsync();

            var storedPool = await ef.AgentPool.AsNoTracking().SingleAsync(p => p.Id == poolId);
            storedPool.Version.ShouldBe(1);
            BoardDispatchSelector.Parse(storedPool.DefaultSelectorJson)!.PreferredHarness.ShouldBe("codex-cli");
        }

        // Valid Pool card inserts and syncs pool id + selector JSON into agent_dispatch_board_assignment.
        var validCardId = Guid.NewGuid();
        var validRequestId = Guid.NewGuid();
        await ExecuteAsync(conn, """
            INSERT INTO board_card (
                id, team_id, board_id, card_number, title, status,
                dispatch_managed, current_execution_request_id, assignment_revision,
                dispatch_mode, target_agent_pool_id, dispatch_selector_jsonb,
                dispatch_deadline_at, created_by, last_modified_by)
            VALUES (
                @cardId, @teamId, @boardId, 1, 'Valid Pool Card', 'PendingDispatch',
                TRUE, @reqId, 1,
                'Pool', @poolId, @selector::jsonb,
                NOW() + interval '1 hour', @userId, @userId);
            """,
            Param("@cardId", validCardId),
            Param("@teamId", teamId),
            Param("@boardId", boardId),
            Param("@reqId", validRequestId),
            Param("@poolId", poolId),
            Param("@selector", selectorJson),
            Param("@userId", userId));

        await using (var ef = new CodeSpaceDbContext(dbOptions))
        {
            var card = await ef.BoardCard.AsNoTracking().SingleAsync(c => c.Id == validCardId);
            card.TargetAgentPoolId.ShouldBe(poolId);
            BoardDispatchSelector.Parse(card.DispatchSelectorJson)!.RequiredLabels.ShouldBe(["backend"]);

            var assignment = await ef.AgentDispatchBoardAssignment.AsNoTracking()
                .SingleAsync(a => a.ExecutionRequestId == validRequestId);
            assignment.DispatchMode.ShouldBe(AgentDispatchTargetModes.Pool);
            assignment.TargetAgentPoolId.ShouldBe(poolId);
            assignment.TargetAssigneeUserId.ShouldBeNull();
            assignment.TargetAgentInstanceId.ShouldBeNull();
            BoardDispatchSelector.Parse(assignment.DispatchSelectorJson)!.PreferredHarness.ShouldBe("codex-cli");
        }

        // Pool card missing target_agent_pool_id -> 23514.
        var missingPoolEx = await Should.ThrowAsync<PostgresException>(() =>
            ExecuteAsync(conn, """
                INSERT INTO board_card (
                    id, team_id, board_id, card_number, title, status,
                    dispatch_managed, current_execution_request_id, assignment_revision,
                    dispatch_mode, target_agent_pool_id, dispatch_deadline_at,
                    created_by, last_modified_by)
                VALUES (
                    @cardId, @teamId, @boardId, 2, 'Missing Pool Card', 'PendingDispatch',
                    TRUE, @reqId, 1,
                    'Pool', NULL, NOW() + interval '1 hour',
                    @userId, @userId);
                """,
                Param("@cardId", Guid.NewGuid()),
                Param("@teamId", teamId),
                Param("@boardId", boardId),
                Param("@reqId", Guid.NewGuid()),
                Param("@userId", userId)));
        missingPoolEx.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);

        // Pool card with target_agent_instance_id set -> 23514.
        var mixedInstanceEx = await Should.ThrowAsync<PostgresException>(() =>
            ExecuteAsync(conn, """
                INSERT INTO board_card (
                    id, team_id, board_id, card_number, title, status,
                    dispatch_managed, current_execution_request_id, assignment_revision,
                    dispatch_mode, target_agent_pool_id, target_agent_instance_id,
                    dispatch_deadline_at, created_by, last_modified_by)
                VALUES (
                    @cardId, @teamId, @boardId, 3, 'Mixed Instance Card', 'PendingDispatch',
                    TRUE, @reqId, 1,
                    'Pool', @poolId, @instanceId,
                    NOW() + interval '1 hour', @userId, @userId);
                """,
                Param("@cardId", Guid.NewGuid()),
                Param("@teamId", teamId),
                Param("@boardId", boardId),
                Param("@reqId", Guid.NewGuid()),
                Param("@poolId", poolId),
                Param("@instanceId", instanceId),
                Param("@userId", userId)));
        mixedInstanceEx.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);

        // Pool card with target_assignee_user_id set -> 23514.
        var mixedUserEx = await Should.ThrowAsync<PostgresException>(() =>
            ExecuteAsync(conn, """
                INSERT INTO board_card (
                    id, team_id, board_id, card_number, title, status,
                    dispatch_managed, current_execution_request_id, assignment_revision,
                    dispatch_mode, target_agent_pool_id, target_assignee_user_id,
                    dispatch_deadline_at, created_by, last_modified_by)
                VALUES (
                    @cardId, @teamId, @boardId, 4, 'Mixed User Card', 'PendingDispatch',
                    TRUE, @reqId, 1,
                    'Pool', @poolId, @userId,
                    NOW() + interval '1 hour', @userId, @userId);
                """,
                Param("@cardId", Guid.NewGuid()),
                Param("@teamId", teamId),
                Param("@boardId", boardId),
                Param("@reqId", Guid.NewGuid()),
                Param("@poolId", poolId),
                Param("@userId", userId)));
        mixedUserEx.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);

        // Non-Pool card with target_agent_pool_id set -> 23514.
        var nonPoolWithPoolEx = await Should.ThrowAsync<PostgresException>(() =>
            ExecuteAsync(conn, """
                INSERT INTO board_card (
                    id, team_id, board_id, card_number, title, status,
                    dispatch_managed, current_execution_request_id, assignment_revision,
                    dispatch_mode, target_assignee_user_id, target_agent_pool_id,
                    dispatch_deadline_at, created_by, last_modified_by)
                VALUES (
                    @cardId, @teamId, @boardId, 5, 'Member With Pool Card', 'PendingDispatch',
                    TRUE, @reqId, 1,
                    'Member', @userId, @poolId,
                    NOW() + interval '1 hour', @userId, @userId);
                """,
                Param("@cardId", Guid.NewGuid()),
                Param("@teamId", teamId),
                Param("@boardId", boardId),
                Param("@reqId", Guid.NewGuid()),
                Param("@poolId", poolId),
                Param("@userId", userId)));
        nonPoolWithPoolEx.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);

        // Card with dispatch_mode = NULL and target_agent_pool_id set (no execution request) -> 23514.
        var nullModeWithPoolEx = await Should.ThrowAsync<PostgresException>(() =>
            ExecuteAsync(conn, """
                INSERT INTO board_card (
                    id, team_id, board_id, card_number, title, status,
                    dispatch_managed, current_execution_request_id,
                    dispatch_mode, target_agent_pool_id,
                    created_by, last_modified_by)
                VALUES (
                    @cardId, @teamId, @boardId, 6, 'Null Mode With Pool Card', 'PendingDispatch',
                    FALSE, NULL,
                    NULL, @poolId,
                    @userId, @userId);
                """,
                Param("@cardId", Guid.NewGuid()),
                Param("@teamId", teamId),
                Param("@boardId", boardId),
                Param("@poolId", poolId),
                Param("@userId", userId)));
        nullModeWithPoolEx.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);

        // Direct insert into agent_dispatch_board_assignment with invalid Pool row -> 23514.
        var directReqId = Guid.NewGuid();
        var directCardId = Guid.NewGuid();
        await ExecuteAsync(conn, """
            INSERT INTO agent_dispatch_request (execution_request_id, team_id, source_kind, source_id, board_id)
            VALUES (@reqId, @teamId, 'BoardCard', @cardId, @boardId);
            """,
            Param("@reqId", directReqId),
            Param("@teamId", teamId),
            Param("@cardId", directCardId),
            Param("@boardId", boardId));
        var directEx = await Should.ThrowAsync<PostgresException>(() =>
            ExecuteAsync(conn, """
                INSERT INTO agent_dispatch_board_assignment (
                    execution_request_id, team_id, board_id, card_id, assignment_revision,
                    dispatch_mode, target_agent_pool_id, dispatch_deadline_at)
                VALUES (
                    @reqId, @teamId, @boardId, @cardId, 1,
                    'Pool', NULL, NOW() + interval '1 hour');
                """,
                Param("@reqId", directReqId),
                Param("@teamId", teamId),
                Param("@boardId", boardId),
                Param("@cardId", directCardId)));
        directEx.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task Same_instance_can_hold_multiple_active_dispatches_after_0270()
    {
        await using var db = await IsolatedDatabase.CreateAsync(fixture);
        new DbUpRunner(db.ConnectionString).Run();

        var userId = Guid.NewGuid();
        var teamId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var run1 = Guid.NewGuid();
        var run2 = Guid.NewGuid();
        var req1 = Guid.NewGuid();
        var req2 = Guid.NewGuid();
        var card1 = Guid.NewGuid();
        var card2 = Guid.NewGuid();
        var boardId = Guid.NewGuid();

        await using var conn = new NpgsqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        await ExecuteAsync(conn, """
            INSERT INTO app_user (id, email, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES (@userId, @email, 'Multi Slot User', NOW(), @userId, NOW(), @userId);
            INSERT INTO team (id, slug, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES (@teamId, @teamSlug, 'Multi Slot Team', NOW(), @userId, NOW(), @userId);
            INSERT INTO agent_instance (
                id, team_id, owner_user_id, agent_host_type, os, harness, driver_key,
                host_app_id, host_app_name, binding_key, max_concurrent_runs, created_by, last_modified_by)
            VALUES (
                @instanceId, @teamId, @userId, 'client', 'macos', 'codex-cli', 'client-driver',
                'metis-work', 'MetisWork', 'multi-slot-binding', 2, @userId, @userId);
            INSERT INTO agent_dispatch_request (execution_request_id, team_id, source_kind, source_id, board_id)
            VALUES
                (@req1, @teamId, 'BoardCard', @card1, @boardId),
                (@req2, @teamId, 'BoardCard', @card2, @boardId);
            INSERT INTO agent_run (id, team_id, harness, status, agent_host_type, agent_instance_id,
                                   agent_instance_snapshot_jsonb, created_by, last_modified_by)
            VALUES
                (@run1, @teamId, 'codex-cli', 'Running', 'client', @instanceId, '{}'::jsonb, @userId, @userId),
                (@run2, @teamId, 'codex-cli', 'Running', 'client', @instanceId, '{}'::jsonb, @userId, @userId);
            INSERT INTO agent_run_dispatch (
                agent_run_id, team_id, agent_host_type, agent_instance_id, source_kind, source_id,
                board_id, execution_request_id, assignment_revision, request_fingerprint,
                dispatch_state, dispatch_deadline_at, lease_generation, lease_id, claim_request_id, lease_expires_at)
            VALUES
                (@run1, @teamId, 'client', @instanceId, 'BoardCard', @card1,
                 @boardId, @req1, 1, '\x01'::bytea,
                 'Leased', NOW() + interval '1 hour', 1, gen_random_uuid(), gen_random_uuid(), NOW() + interval '5 minutes'),
                (@run2, @teamId, 'client', @instanceId, 'BoardCard', @card2,
                 @boardId, @req2, 1, '\x02'::bytea,
                 'Leased', NOW() + interval '1 hour', 1, gen_random_uuid(), gen_random_uuid(), NOW() + interval '5 minutes');
            """,
            Param("@userId", userId),
            Param("@email", $"multi-slot-{userId:N}@example.test"),
            Param("@teamId", teamId),
            Param("@teamSlug", $"multi-slot-{teamId:N}"),
            Param("@instanceId", instanceId),
            Param("@run1", run1),
            Param("@run2", run2),
            Param("@req1", req1),
            Param("@req2", req2),
            Param("@card1", card1),
            Param("@card2", card2),
            Param("@boardId", boardId));

        await using var countCmd = new NpgsqlCommand("""
            SELECT COUNT(*) FROM agent_run_dispatch
            WHERE team_id = @teamId AND agent_instance_id = @instanceId AND dispatch_state = 'Leased'
            """, conn);
        countCmd.Parameters.AddWithValue("@teamId", teamId);
        countCmd.Parameters.AddWithValue("@instanceId", instanceId);
        ((long)(await countCmd.ExecuteScalarAsync())!).ShouldBe(2);

        // Same BoardCard still cannot have two unsettled dispatches.
        var dupReq = Guid.NewGuid();
        var dupRun = Guid.NewGuid();
        await ExecuteAsync(conn, """
            INSERT INTO agent_dispatch_request (execution_request_id, team_id, source_kind, source_id, board_id)
            VALUES (@dupReq, @teamId, 'BoardCard', @card1, @boardId);
            INSERT INTO agent_run (id, team_id, harness, status, agent_host_type, agent_instance_id,
                                   agent_instance_snapshot_jsonb, created_by, last_modified_by)
            VALUES (@dupRun, @teamId, 'codex-cli', 'Running', 'client', @instanceId, '{}'::jsonb, @userId, @userId);
            """,
            Param("@dupReq", dupReq),
            Param("@dupRun", dupRun),
            Param("@teamId", teamId),
            Param("@card1", card1),
            Param("@boardId", boardId),
            Param("@instanceId", instanceId),
            Param("@userId", userId));

        var dupCardEx = await Should.ThrowAsync<PostgresException>(() =>
            ExecuteAsync(conn, """
                INSERT INTO agent_run_dispatch (
                    agent_run_id, team_id, agent_host_type, agent_instance_id, source_kind, source_id,
                    board_id, execution_request_id, assignment_revision, request_fingerprint,
                    dispatch_state, dispatch_deadline_at, lease_generation, lease_id, claim_request_id, lease_expires_at)
                VALUES (
                    @dupRun, @teamId, 'client', @instanceId, 'BoardCard', @card1,
                    @boardId, @dupReq, 2, '\x03'::bytea,
                    'Leased', NOW() + interval '1 hour', 1, gen_random_uuid(), gen_random_uuid(), NOW() + interval '5 minutes');
                """,
                Param("@dupRun", dupRun),
                Param("@teamId", teamId),
                Param("@instanceId", instanceId),
                Param("@card1", card1),
                Param("@boardId", boardId),
                Param("@dupReq", dupReq)));
        dupCardEx.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        dupCardEx.ConstraintName.ShouldBe("ux_agent_run_dispatch_active_board_card");
    }

    private static string GetProductionScriptDirectory()
    {
        var path = Path.Combine(
            Path.GetDirectoryName(typeof(DbUpRunner).Assembly.Location)!,
            DbUpRunner.ScriptFolder);
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"Missing migration directory: {path}");
        return path;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params NpgsqlParameter[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.AddRange(parameters);
        await cmd.ExecuteNonQueryAsync();
    }

    private static NpgsqlParameter Param(string name, object value) => new(name, value);

    private sealed class IsolatedDatabase : IAsyncDisposable
    {
        private readonly string _adminConnectionString;
        private bool _disposed;

        private IsolatedDatabase(string name, string adminConnectionString, string connectionString)
        {
            Name = name;
            _adminConnectionString = adminConnectionString;
            ConnectionString = connectionString;
        }

        public string Name { get; }
        public string ConnectionString { get; }

        public static async Task<IsolatedDatabase> CreateAsync(PostgresFixture fixture)
        {
            var adminConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                Database = "postgres",
                Pooling = false,
            }.ConnectionString;

            var name = $"codespace_0270_{Guid.NewGuid():N}";
            await using var admin = new NpgsqlConnection(adminConnectionString);
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await create.ExecuteNonQueryAsync();

            var connectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
            {
                Database = name,
            }.ConnectionString;
            return new IsolatedDatabase(name, adminConnectionString, connectionString);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await using var admin = new NpgsqlConnection(_adminConnectionString);
            await admin.OpenAsync();
            await using (var terminate = new NpgsqlCommand("""
                SELECT pg_terminate_backend(pid)
                FROM pg_stat_activity
                WHERE datname = @name AND pid <> pg_backend_pid()
                """, admin))
            {
                terminate.Parameters.AddWithValue("@name", Name);
                await terminate.ExecuteNonQueryAsync();
            }
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
