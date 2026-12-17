using System.Security.Cryptography;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.IntegrationTests.Workflows;
using CodeSpace.Messages.Agents;
using DbUp;
using DbUp.ScriptProviders;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;

namespace CodeSpace.IntegrationTests.Persistence;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentDispatchBoardReceiptTests(PostgresFixture fixture)
{
    private const string ReceiptMigration = "0265_agent_dispatch_board_receipt.sql";

    [Fact]
    public async Task Schema_enforces_composite_key_positive_sequence_outcome_and_parent_only_reference()
    {
        var runId = await CreateStartedRunAsync();
        await using var connection = await OpenIndependentConnectionAsync();

        await AssertReceiptSchemaAsync(connection);

        var receivedAt = await ReadScalarAsync<DateTime>(connection, """
            INSERT INTO agent_dispatch_board_receipt (agent_run_id, event_seq, outcome)
            VALUES (@runId, 1, 'Applied')
            RETURNING received_at
            """, Param("@runId", runId));
        receivedAt.Kind.ShouldBe(DateTimeKind.Utc);
        receivedAt.ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(-5));
        receivedAt.ShouldBeLessThan(DateTime.UtcNow.AddMinutes(5));

        var invalidSequence = await RejectAsync(connection, """
            INSERT INTO agent_dispatch_board_receipt (agent_run_id, event_seq, outcome)
            VALUES (@runId, 0, 'Applied')
            """, Param("@runId", runId));
        invalidSequence.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
        invalidSequence.ConstraintName.ShouldBe("ck_agent_dispatch_board_receipt_event_seq");

        var blankOutcome = await RejectAsync(connection, """
            INSERT INTO agent_dispatch_board_receipt (agent_run_id, event_seq, outcome)
            VALUES (@runId, 2, '   ')
            """, Param("@runId", runId));
        blankOutcome.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
        blankOutcome.ConstraintName.ShouldBe("ck_agent_dispatch_board_receipt_outcome");

        var missingOutcome = await RejectAsync(connection, """
            INSERT INTO agent_dispatch_board_receipt (agent_run_id, event_seq, outcome)
            VALUES (@runId, 3, NULL)
            """, Param("@runId", runId));
        missingOutcome.SqlState.ShouldBe(PostgresErrorCodes.NotNullViolation);

        var missingDispatch = await RejectAsync(connection, """
            INSERT INTO agent_dispatch_board_receipt (agent_run_id, event_seq, outcome)
            VALUES (@runId, 1, 'Applied')
            """, Param("@runId", Guid.NewGuid()));
        missingDispatch.SqlState.ShouldBe(PostgresErrorCodes.ForeignKeyViolation);
        missingDispatch.ConstraintName.ShouldBe("fk_agent_dispatch_board_receipt_dispatch");

        await AssertOuterEventsRemainUndeliveredAsync(connection, runId);
    }

    [Fact]
    public async Task Concurrent_duplicate_receipt_writes_commit_exactly_one_row()
    {
        var runId = await CreateStartedRunAsync();
        await using var first = await OpenIndependentConnectionAsync();
        await using var second = await OpenIndependentConnectionAsync();

        var arrived = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(bool Committed, PostgresException? Error)> AttemptAsync(NpgsqlConnection connection)
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await ExecuteAsync(connection, transaction, "SET LOCAL lock_timeout = '5s'");
            if (Interlocked.Increment(ref arrived) == 2) ready.TrySetResult();
            await start.Task;
            try
            {
                await InsertReceiptAsync(connection, transaction, runId, 1, "Applied");
                await transaction.CommitAsync();
                return (true, null);
            }
            catch (PostgresException error)
            {
                await transaction.RollbackAsync();
                return (false, error);
            }
        }

        var firstAttempt = AttemptAsync(first);
        var secondAttempt = AttemptAsync(second);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        start.SetResult();
        var outcomes = await Task.WhenAll(firstAttempt, secondAttempt).WaitAsync(TimeSpan.FromSeconds(10));

        outcomes.Count(outcome => outcome.Committed).ShouldBe(1);
        var failure = outcomes.Single(outcome => !outcome.Committed).Error.ShouldNotBeNull();
        failure.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        failure.ConstraintName.ShouldBe("agent_dispatch_board_receipt_pkey");
        (await CountReceiptsAsync(first, runId)).ShouldBe(1);
        await AssertOuterEventsRemainUndeliveredAsync(first, runId);
    }

    [Fact]
    public async Task Different_sequences_and_runs_can_each_receive_a_receipt()
    {
        var (firstRunId, secondRunId) = await CreateTwoRunsAsync();
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        db.AgentDispatchBoardReceipt.AddRange(
            new AgentDispatchBoardReceipt { AgentRunId = firstRunId, EventSeq = 1, Outcome = "Applied" },
            new AgentDispatchBoardReceipt { AgentRunId = firstRunId, EventSeq = 2, Outcome = "Applied" },
            new AgentDispatchBoardReceipt { AgentRunId = secondRunId, EventSeq = 1, Outcome = "Applied" });
        await db.SaveChangesAsync();

        var receipts = await db.AgentDispatchBoardReceipt.AsNoTracking()
            .Where(row => row.AgentRunId == firstRunId || row.AgentRunId == secondRunId)
            .ToListAsync();
        receipts.Count.ShouldBe(3);
        receipts.Count(row => row.AgentRunId == firstRunId).ShouldBe(2);
        receipts.Count(row => row.AgentRunId == secondRunId).ShouldBe(1);
        receipts.ShouldAllBe(row => row.ReceivedAt > DateTimeOffset.UtcNow.AddMinutes(-5));

        await using var connection = await OpenIndependentConnectionAsync();
        await AssertOuterEventsRemainUndeliveredAsync(connection, firstRunId, secondRunId);
    }

    [Fact]
    public async Task Rolled_back_receipt_can_be_retried()
    {
        var runId = await CreateStartedRunAsync();
        await using var connection = await OpenIndependentConnectionAsync();

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertReceiptAsync(connection, transaction, runId, 1, "Applied");
            await transaction.RollbackAsync();
        }

        (await CountReceiptsAsync(connection, runId)).ShouldBe(0);

        await InsertReceiptAsync(connection, null, runId, 1, "Applied");
        (await CountReceiptsAsync(connection, runId)).ShouldBe(1);
        (await ReadOutcomeAsync(connection, runId, 1)).ShouldBe("Applied");
        await AssertOuterEventsRemainUndeliveredAsync(connection, runId);
    }

    [Fact]
    public async Task Existing_wp3_events_do_not_gain_receipts_when_receipt_migration_is_applied()
    {
        await using var database = await IsolatedDatabase.CreateAsync(fixture);
        await ApplyProductionScriptsExceptAsync(database.ConnectionString, ReceiptMigration);
        var runId = await SeedLegacyWp3EventAsync(database.ConnectionString);

        new DbUpRunner(database.ConnectionString).Run();

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        (await CountAllReceiptsAsync(connection)).ShouldBe(0);
        (await ReadScalarAsync<long>(connection, """
            SELECT count(*)::bigint
            FROM agent_run_dispatch_event
            WHERE agent_run_id = @runId AND delivered_at IS NULL
            """, Param("@runId", runId))).ShouldBe(1);
        (await ReadScalarAsync<long>(connection, """
            SELECT count(*)::bigint
            FROM schemaversions
            WHERE scriptname = @script
            """, Param("@script", ReceiptMigration))).ShouldBe(1);

        new DbUpRunner(database.ConnectionString).Run();

        (await CountAllReceiptsAsync(connection)).ShouldBe(0);
        (await ReadScalarAsync<long>(connection, """
            SELECT count(*)::bigint
            FROM agent_run_dispatch_event
            WHERE agent_run_id = @runId AND delivered_at IS NULL
            """, Param("@runId", runId))).ShouldBe(1);
    }

    [Fact]
    public async Task Locking_outer_event_row_does_not_block_independent_receipt_commit()
    {
        var runId = await CreateStartedRunAsync();
        await using var holder = await OpenIndependentConnectionAsync();
        await using var probe = await OpenIndependentConnectionAsync();
        await using var writer = await OpenIndependentConnectionAsync();

        await using var holderTransaction = await holder.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand("""
            SELECT 1
            FROM agent_run_dispatch_event
            WHERE agent_run_id = @runId AND event_seq = 1
            FOR UPDATE
            """, holder, holderTransaction))
        {
            lockCommand.Parameters.AddWithValue("@runId", runId);
            (await lockCommand.ExecuteScalarAsync()).ShouldNotBeNull();
        }

        var probeError = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(probe, """
            SELECT 1
            FROM agent_run_dispatch_event
            WHERE agent_run_id = @runId AND event_seq = 1
            FOR UPDATE NOWAIT
            """, Param("@runId", runId)));
        probeError.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);

        await using (var writerTransaction = await writer.BeginTransactionAsync())
        {
            await ExecuteAsync(writer, writerTransaction, "SET LOCAL lock_timeout = '750ms'");
            await InsertReceiptAsync(writer, writerTransaction, runId, 1, "Applied");
            await writerTransaction.CommitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        (await ReadOutcomeAsync(holder, holderTransaction, runId, 1)).ShouldBe("Applied");
        (await ReadScalarAsync<bool>(holder, holderTransaction, """
            SELECT delivered_at IS NULL
            FROM agent_run_dispatch_event
            WHERE agent_run_id = @runId AND event_seq = 1
            """, Param("@runId", runId))).ShouldBeTrue();
        await holderTransaction.RollbackAsync();
    }

    private async Task<Guid> CreateStartedRunAsync()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var lease = await seed.StartAsync(scope.Resolve<IAgentDispatchService>());
        return lease.AgentRunId;
    }

    private async Task<(Guid FirstRunId, Guid SecondRunId)> CreateTwoRunsAsync()
    {
        var seed = await DispatchFixture.CreateAsync(fixture);
        using var scope = seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var first = await seed.StartAsync(service);
        seed.CardId = Guid.NewGuid();
        var other = await seed.AnotherClientAsync(fixture);
        var second = (await service.ClaimAsync(other,
            new ClaimDispatchCommand(Guid.NewGuid(), Guid.NewGuid(), "Manual"))).Lease.ShouldNotBeNull();
        return (first.AgentRunId, second.AgentRunId);
    }

    private async Task<NpgsqlConnection> OpenIndependentConnectionAsync()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task AssertReceiptSchemaAsync(NpgsqlConnection connection)
    {
        var primaryKeyColumns = await ReadStringsAsync(connection, """
            SELECT attribute.attname
            FROM pg_constraint AS constraint_row
            CROSS JOIN LATERAL unnest(constraint_row.conkey) WITH ORDINALITY AS key_column(attnum, ordinal)
            JOIN pg_attribute AS attribute
              ON attribute.attrelid = constraint_row.conrelid
             AND attribute.attnum = key_column.attnum
            WHERE constraint_row.conrelid = 'public.agent_dispatch_board_receipt'::regclass
              AND constraint_row.contype = 'p'
            ORDER BY key_column.ordinal
            """);
        primaryKeyColumns.ShouldBe(new[] { "agent_run_id", "event_seq" });

        var parentForeignKeyCount = await ReadScalarAsync<int>(connection, """
            SELECT count(*)::int
            FROM pg_constraint
            WHERE conrelid = 'public.agent_dispatch_board_receipt'::regclass
              AND contype = 'f'
              AND confrelid = 'public.agent_run_dispatch'::regclass
            """);
        parentForeignKeyCount.ShouldBe(1);

        var eventForeignKeyCount = await ReadScalarAsync<int>(connection, """
            SELECT count(*)::int
            FROM pg_constraint
            WHERE conrelid = 'public.agent_dispatch_board_receipt'::regclass
              AND contype = 'f'
              AND confrelid = 'public.agent_run_dispatch_event'::regclass
            """);
        eventForeignKeyCount.ShouldBe(0);
    }

    private static async Task AssertOuterEventsRemainUndeliveredAsync(
        NpgsqlConnection connection,
        params Guid[] runIds)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*)::bigint
            FROM agent_run_dispatch_event
            WHERE agent_run_id = ANY(@runIds) AND delivered_at IS NOT NULL
            """, connection);
        command.Parameters.AddWithValue("@runIds", runIds);
        var delivered = (long)(await command.ExecuteScalarAsync())!;
        delivered.ShouldBe(0);
    }

    private static Task InsertReceiptAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid runId,
        long eventSeq,
        string outcome) =>
        ExecuteAsync(connection, transaction, """
            INSERT INTO agent_dispatch_board_receipt (agent_run_id, event_seq, outcome)
            VALUES (@runId, @eventSeq, @outcome)
            """,
            Param("@runId", runId),
            Param("@eventSeq", eventSeq),
            Param("@outcome", outcome));

    private static async Task<long> CountReceiptsAsync(NpgsqlConnection connection, Guid runId) =>
        await ReadScalarAsync<long>(connection, """
            SELECT count(*)::bigint
            FROM agent_dispatch_board_receipt
            WHERE agent_run_id = @runId
            """, Param("@runId", runId));

    private static async Task<long> CountAllReceiptsAsync(NpgsqlConnection connection) =>
        await ReadScalarAsync<long>(connection, """
            SELECT count(*)::bigint
            FROM agent_dispatch_board_receipt
            """);

    private static async Task<string> ReadOutcomeAsync(
        NpgsqlConnection connection,
        Guid runId,
        long eventSeq) =>
        await ReadOutcomeAsync(connection, null, runId, eventSeq);

    private static async Task<string> ReadOutcomeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid runId,
        long eventSeq) =>
        await ReadScalarAsync<string>(connection, transaction, """
            SELECT outcome
            FROM agent_dispatch_board_receipt
            WHERE agent_run_id = @runId AND event_seq = @eventSeq
            """,
            Param("@runId", runId),
            Param("@eventSeq", eventSeq));

    private static async Task<PostgresException> RejectAsync(
        NpgsqlConnection connection,
        string sql,
        params NpgsqlParameter[] parameters) =>
        await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(connection, null, sql, parameters));

    private static async Task<IReadOnlyList<string>> ReadStringsAsync(
        NpgsqlConnection connection,
        string sql,
        params NpgsqlParameter[] parameters)
    {
        var values = new List<string>();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }
        return values;
    }

    private static Task<T> ReadScalarAsync<T>(
        NpgsqlConnection connection,
        string sql,
        params NpgsqlParameter[] parameters) =>
        ReadScalarAsync<T>(connection, null, sql, parameters);

    private static async Task<T> ReadScalarAsync<T>(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        params NpgsqlParameter[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static Task ExecuteAsync(
        NpgsqlConnection connection,
        string sql,
        params NpgsqlParameter[] parameters) =>
        ExecuteAsync(connection, null, sql, parameters);

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        params NpgsqlParameter[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static NpgsqlParameter Param(string name, object? value) => new(name, value ?? DBNull.Value);

    private static async Task ApplyProductionScriptsExceptAsync(string connectionString, string excluded)
    {
        var productionDirectory = Path.Combine(
            Path.GetDirectoryName(typeof(DbUpRunner).Assembly.Location)!,
            DbUpRunner.ScriptFolder);
        var temporaryDirectory = Directory.CreateTempSubdirectory("codespace-wp5-1a02-");
        try
        {
            foreach (var source in Directory.EnumerateFiles(productionDirectory, "*.sql", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(source);
                if (string.Equals(name, excluded, StringComparison.Ordinal))
                {
                    continue;
                }
                File.Copy(source, Path.Combine(temporaryDirectory.FullName, name));
            }

            var result = DeployChanges.To.PostgresqlDatabase(connectionString)
                .WithScriptsFromFileSystem(temporaryDirectory.FullName,
                    new FileSystemScriptOptions { IncludeSubDirectories = true })
                .WithVariablesDisabled()
                .WithTransaction()
                .Build()
                .PerformUpgrade();
            result.Successful.ShouldBeTrue(result.Error?.Message);
        }
        finally
        {
            if (Directory.Exists(temporaryDirectory.FullName))
            {
                Directory.Delete(temporaryDirectory.FullName, recursive: true);
            }
        }
    }

    private static async Task<Guid> SeedLegacyWp3EventAsync(string connectionString)
    {
        var now = DateTimeOffset.UtcNow;
        var userId = Guid.NewGuid();
        var teamId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var claimRequestId = Guid.NewGuid();

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, """
            INSERT INTO app_user (id, email, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES (@userId, @email, 'WP5 Receipt User', @now, @userId, @now, @userId);

            INSERT INTO team (id, slug, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES (@teamId, @slug, 'WP5 Receipt Team', @now, @userId, @now, @userId);

            INSERT INTO agent_instance (
                id, team_id, owner_user_id, agent_host_type, os, harness, driver_key,
                host_app_id, host_app_name, binding_key, created_date, created_by, last_modified_by)
            VALUES (
                @instanceId, @teamId, @userId, 'client', 'macos', 'metis-work', 'metis-host',
                'wp5-host-app', 'WP5 Host App', @bindingKey, @now, @userId, @userId);

            INSERT INTO agent_run (
                id, team_id, harness, status, agent_host_type, agent_instance_id,
                agent_instance_snapshot_jsonb, created_by, last_modified_by, created_date)
            VALUES (
                @runId, @teamId, 'metis-work', 'Queued', 'client', @instanceId,
                '{"schemaVersion":1}', @userId, @userId, @now);

            INSERT INTO agent_dispatch_request (
                execution_request_id, team_id, source_kind, source_id, board_id, request_fingerprint, created_at)
            VALUES (
                @requestId, @teamId, 'BoardCard', @cardId, @boardId, @fingerprint, @now);

            INSERT INTO agent_run_dispatch (
                agent_run_id, team_id, agent_host_type, agent_instance_id, source_kind, source_id,
                board_id, execution_request_id, assignment_revision, request_fingerprint,
                dispatch_state, created_at, dispatch_deadline_at, lease_generation, lease_id,
                claim_request_id, lease_expires_at)
            VALUES (
                @runId, @teamId, 'client', @instanceId, 'BoardCard', @cardId,
                @boardId, @requestId, 1, @fingerprint,
                'Leased', @now, @deadline, 1, @leaseId,
                @claimRequestId, @leaseExpiresAt);

            INSERT INTO agent_run_dispatch_event (
                agent_run_id, event_seq, event_kind, payload_jsonb,
                created_at, requires_delivery, delivered_at)
            VALUES (
                @runId, 1, 'Claimed', '{"dispatchState":"Leased","runStatus":"Queued"}',
                @now, TRUE, NULL);
            """,
            Param("@userId", userId),
            Param("@email", $"wp5-receipt-{userId:N}@example.test"),
            Param("@teamId", teamId),
            Param("@slug", $"wp5-receipt-{teamId:N}"),
            Param("@instanceId", instanceId),
            Param("@bindingKey", $"wp5-receipt-{instanceId:N}"),
            Param("@runId", runId),
            Param("@boardId", boardId),
            Param("@cardId", cardId),
            Param("@requestId", requestId),
            Param("@fingerprint", RandomNumberGenerator.GetBytes(32)),
            Param("@now", now),
            Param("@deadline", now.AddHours(1)),
            Param("@leaseId", leaseId),
            Param("@claimRequestId", claimRequestId),
            Param("@leaseExpiresAt", now.AddMinutes(5)));

        return runId;
    }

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
            var name = $"codespace_wp5_1a02_{Guid.NewGuid():N}";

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
            if (_disposed)
            {
                return;
            }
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
            await using (var drop = new NpgsqlCommand(
                $"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)", admin))
            {
                await drop.ExecuteNonQueryAsync();
            }
            await using var verify = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)", admin);
            verify.Parameters.AddWithValue("@name", Name);
            var exists = (bool)(await verify.ExecuteScalarAsync())!;
            exists.ShouldBeFalse($"随机测试库未清理：{Name}");
        }
    }
}
