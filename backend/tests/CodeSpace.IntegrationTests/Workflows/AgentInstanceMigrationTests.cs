using CodeSpace.IntegrationTests.Infrastructure;
using Npgsql;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentInstanceMigrationTests(PostgresFixture fixture)
{
    private const string InstanceMigration = "0254_agent_instance.sql";

    // 使用独立 schema 隔离夹具已迁移的 public 表，事务结束时整组回滚。
    private static async Task PrepareAsync(NpgsqlConnection db)
    {
        await ExecuteAsync(db, """
            CREATE SCHEMA wp2_migration;
            SET LOCAL search_path TO wp2_migration;
            CREATE TABLE team (id uuid PRIMARY KEY);
            CREATE TABLE app_user (id uuid PRIMARY KEY);
            CREATE TABLE repository (id uuid PRIMARY KEY, team_id uuid NOT NULL REFERENCES team(id));
            CREATE TABLE agent_run (
                id uuid PRIMARY KEY, team_id uuid NOT NULL REFERENCES team(id),
                created_date timestamptz NOT NULL DEFAULT now(), UNIQUE (team_id, id));
            INSERT INTO team VALUES (gen_random_uuid()), (gen_random_uuid());
            INSERT INTO app_user VALUES (gen_random_uuid());
            INSERT INTO repository SELECT gen_random_uuid(), id FROM team;
            INSERT INTO agent_run (id, team_id) SELECT gen_random_uuid(), id FROM team;
            """);
        await ApplyAsync(db, "0253_agent_run_agent_host_type.sql");
    }

    private static async Task ExecuteAsync(NpgsqlConnection db, string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ApplyAsync(NpgsqlConnection db, string file)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Persistence", "DbUpFiles", file);
        File.Exists(path).ShouldBeTrue($"未找到迁移脚本：{file}");
        await ExecuteAsync(db, await File.ReadAllTextAsync(path));
    }

    private static async Task RejectAsync(NpgsqlConnection db, string sql, string state, string? constraint = null)
    {
        await ExecuteAsync(db, "SAVEPOINT invalid_write");
        var error = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(db, sql));
        error.SqlState.ShouldBe(state);
        if (constraint != null) error.ConstraintName.ShouldBe(constraint);
        await ExecuteAsync(db, "ROLLBACK TO SAVEPOINT invalid_write; RELEASE SAVEPOINT invalid_write");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_orders_preserve_dispatch_fk(bool dispatchFirst)
    {
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await PrepareAsync(db);
        if (!dispatchFirst) await ApplyAsync(db, InstanceMigration);
        await ApplyAsync(db, "0255_agent_run_dispatch.sql");
        await ApplyAsync(db, "0255_agent_run_dispatch_indexes.sql");
        if (dispatchFirst) await ApplyAsync(db, InstanceMigration);
        await ApplyAsync(db, InstanceMigration);

        await using var check = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM pg_tables WHERE schemaname = current_schema()
                       AND tablename LIKE 'agent_instance%') = 5
               AND (SELECT count(*) FROM pg_constraint WHERE conrelid = 'agent_run'::regclass
                       AND conname = 'ak_agent_run_team_id_agent_instance' AND contype = 'u') = 1
               AND EXISTS (SELECT FROM pg_constraint WHERE conrelid = 'agent_run_dispatch'::regclass
                       AND conname = 'fk_agent_run_dispatch_run_instance' AND convalidated)
               AND (SELECT count(*) FROM agent_run WHERE agent_host_type = 'builtin'
                       AND agent_instance_id IS NULL AND agent_instance_snapshot_jsonb IS NULL) = 2
               AND EXISTS (SELECT FROM pg_index WHERE indrelid = 'agent_run'::regclass AND indpred IS NOT NULL
                       AND pg_get_indexdef(indexrelid) LIKE '%(team_id, agent_instance_id, created_date DESC, id)%')
            """, db);
        (await check.ExecuteScalarAsync()).ShouldBe(true);

        await ExecuteAsync(db, """
            INSERT INTO agent_instance (id,team_id,owner_user_id,agent_host_type,os,harness,driver_key,
                host_app_id,host_app_name,binding_key,created_by,last_modified_by)
            SELECT gen_random_uuid(),t.id,u.id,'client','macos','metis-work','metis-host',
                'metis','MetisWork','install-1',u.id,u.id FROM team t CROSS JOIN app_user u LIMIT 1;
            INSERT INTO agent_run (id,team_id,agent_host_type,agent_instance_id,agent_instance_snapshot_jsonb)
            SELECT gen_random_uuid(),team_id,'client',id,'{"schemaVersion":1}' FROM agent_instance;
            INSERT INTO agent_instance_repository_grant (team_id,agent_instance_id,repository_id,granted_by_user_id)
            SELECT i.team_id,i.id,r.id,i.owner_user_id FROM agent_instance i JOIN repository r USING (team_id);
            """);
        const string checkViolation = PostgresErrorCodes.CheckViolation;
        await RejectAsync(db, "UPDATE agent_instance SET os='android'", checkViolation);
        await RejectAsync(db, "UPDATE agent_instance SET os=NULL", checkViolation);
        await RejectAsync(db, "UPDATE agent_instance SET owner_user_id=NULL", checkViolation);
        await RejectAsync(db, "UPDATE agent_instance SET agent_host_type='builtin'", checkViolation);
        await RejectAsync(db, "UPDATE agent_run SET agent_host_type='client' WHERE agent_host_type='builtin'", checkViolation);
        await RejectAsync(db, "UPDATE agent_run SET agent_instance_snapshot_jsonb=NULL WHERE agent_host_type='client'", checkViolation);
        await RejectAsync(db, "UPDATE agent_run SET agent_host_type='builtin' WHERE agent_host_type='client'", checkViolation);
        await RejectAsync(db, "UPDATE agent_run SET agent_instance_snapshot_jsonb='{}' WHERE agent_host_type='builtin'", checkViolation);
        await RejectAsync(db, """
            UPDATE agent_run a SET team_id=t.id FROM team t WHERE a.agent_host_type='client' AND t.id<>a.team_id
            """, PostgresErrorCodes.ForeignKeyViolation, "fk_agent_run_agent_instance");
        await RejectAsync(db, """
            UPDATE agent_instance_repository_grant g SET repository_id=r.id FROM repository r WHERE g.team_id<>r.team_id
            """, PostgresErrorCodes.ForeignKeyViolation);
        await RejectAsync(db, """
            INSERT INTO agent_run_dispatch (agent_run_id,team_id,agent_host_type,agent_instance_id,source_kind,
                source_id,execution_request_id,request_fingerprint,dispatch_state,dispatch_deadline_at)
            SELECT id,team_id,'client',gen_random_uuid(),'Trial',gen_random_uuid(),gen_random_uuid(),
                'x','Queued',now() FROM agent_run WHERE agent_host_type='client'
            """, PostgresErrorCodes.ForeignKeyViolation, "fk_agent_run_dispatch_run_instance");
        await ApplyAsync(db, InstanceMigration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trial_migration_0256_enforces_identity_and_tenant_on_fresh_and_existing_databases(bool existing)
    {
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await PrepareAsync(db);
        await ApplyAsync(db, InstanceMigration);
        await ApplyAsync(db, "0255_agent_run_dispatch.sql");
        await ApplyAsync(db, "0255_agent_run_dispatch_indexes.sql");
        const string bind = """
            INSERT INTO agent_instance (id,team_id,owner_user_id,agent_host_type,os,harness,driver_key,
                host_app_id,host_app_name,binding_key,created_by,last_modified_by)
            SELECT gen_random_uuid(),t.id,u.id,'client','linux','custom','driver',
                'host','Host','install',u.id,u.id FROM team t CROSS JOIN app_user u LIMIT 1
            """;
        if (existing) await ExecuteAsync(db, bind);
        await ApplyAsync(db, "0256_agent_instance_trial.sql");
        if (!existing) await ExecuteAsync(db, bind);
        await ExecuteAsync(db, """
            INSERT INTO agent_instance_trial (execution_request_id,team_id,agent_instance_id,prompt,created_at,expires_at)
            SELECT gen_random_uuid(),team_id,id,'ping',now(),now()+interval '5 minutes' FROM agent_instance
            """);
        await RejectAsync(db, "INSERT INTO agent_instance_trial SELECT * FROM agent_instance_trial", PostgresErrorCodes.UniqueViolation);
        await RejectAsync(db, "UPDATE agent_instance_trial SET expires_at=created_at", PostgresErrorCodes.CheckViolation);
        await RejectAsync(db, "UPDATE agent_instance_trial SET prompt=repeat('x',2001)", PostgresErrorCodes.StringDataRightTruncation);
        await RejectAsync(db, "UPDATE agent_instance_trial trial SET team_id=team.id FROM team WHERE team.id<>trial.team_id",
            PostgresErrorCodes.ForeignKeyViolation);
        await using var index = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM pg_index WHERE indrelid = 'agent_instance_trial'::regclass
                AND pg_get_indexdef(indexrelid) LIKE '%(team_id, agent_instance_id, created_at, execution_request_id)%')
            """, db);
        (await index.ExecuteScalarAsync()).ShouldBe(true);
    }

    [Fact]
    public async Task Paused_binding_stays_unique_and_revocation_preserves_history()
    {
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await PrepareAsync(db);
        await ApplyAsync(db, InstanceMigration);
        const string bind = """
            INSERT INTO agent_instance (id,team_id,owner_user_id,agent_host_type,os,harness,driver_key,
                host_app_id,host_app_name,binding_key,created_by,last_modified_by)
            SELECT gen_random_uuid(),t.id,u.id,'client','linux','metis-work','metis-host',
                'metis','MetisWork','install-1',u.id,u.id FROM team t CROSS JOIN app_user u ORDER BY t.id LIMIT 1
            """;
        await ExecuteAsync(db, bind);
        await ExecuteAsync(db, "UPDATE agent_instance SET lifecycle_status='Paused',pause_reason='Logout'");
        await RejectAsync(db, bind, PostgresErrorCodes.UniqueViolation);
        await ExecuteAsync(db, "UPDATE agent_instance SET lifecycle_status='Revoked',pause_reason=NULL");
        await ExecuteAsync(db, bind);
        await using var count = new NpgsqlCommand("SELECT count(*) FROM agent_instance", db);
        (await count.ExecuteScalarAsync()).ShouldBe(2L);
        const string cloud = """
            INSERT INTO agent_instance (id,team_id,agent_host_type,display_name,harness,driver_key,binding_key,created_by,last_modified_by)
            SELECT gen_random_uuid(),t.id,'cloud','Cloud','worker','provider','target',u.id,u.id
            FROM team t CROSS JOIN app_user u ORDER BY t.id LIMIT 1
            """;
        await ExecuteAsync(db, cloud);
        await RejectAsync(db, cloud, PostgresErrorCodes.UniqueViolation);
        const string issue = """
            INSERT INTO agent_instance_credential (id,team_id,agent_instance_id,token_digest,issued_at,expires_at)
            SELECT gen_random_uuid(),team_id,id,'digest',now(),now()+interval '1 hour'
            FROM agent_instance WHERE agent_host_type='cloud'
            """;
        await ExecuteAsync(db, issue);
        await RejectAsync(db, issue, PostgresErrorCodes.UniqueViolation);
        await RejectAsync(db, "UPDATE agent_instance_credential SET expires_at=issued_at", PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task Legacy_external_rows_block_migration_with_count()
    {
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await PrepareAsync(db);
        await ExecuteAsync(db, "UPDATE agent_run SET agent_host_type='client'");
        var error = await Should.ThrowAsync<PostgresException>(() => ApplyAsync(db, InstanceMigration));
        error.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
        error.MessageText.ShouldContain("invalid_agent_runs=2");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Profile_metadata_migration_0268_is_idempotent_and_enforces_checks(bool existing)
    {
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await PrepareAsync(db);
        await ApplyAsync(db, InstanceMigration);
        const string bind = """
            INSERT INTO agent_instance (id,team_id,owner_user_id,agent_host_type,os,harness,driver_key,
                host_app_id,host_app_name,binding_key,created_by,last_modified_by)
            SELECT gen_random_uuid(),t.id,u.id,'client','macos','metis-work','metis-host',
                'metis','MetisWork','install-1',u.id,u.id FROM team t CROSS JOIN app_user u LIMIT 1
            """;
        if (existing) await ExecuteAsync(db, bind);
        await ApplyAsync(db, "0268_agent_instance_profile_metadata.sql");
        await ApplyAsync(db, "0268_agent_instance_profile_metadata.sql");
        if (!existing) await ExecuteAsync(db, bind);

        await ExecuteAsync(db, """
            UPDATE agent_instance
            SET display_name='Frontend Reviewer',
                description='Reviews React & CSS changes',
                host_device_key='device-mac-1',
                require_label_match=true,
                profile_summary_jsonb='{"skillNames":["react"],"mcpServerNames":["figma"]}'::jsonb
            """);

        await RejectAsync(db, "UPDATE agent_instance SET display_name='   '",
            PostgresErrorCodes.CheckViolation, "ck_agent_instance_client_identity");
        await RejectAsync(db, "UPDATE agent_instance SET description='  '",
            PostgresErrorCodes.CheckViolation, "ck_agent_instance_description");
        await RejectAsync(db, "UPDATE agent_instance SET host_device_key='  '",
            PostgresErrorCodes.CheckViolation, "ck_agent_instance_host_device_key");

        await using var check = new NpgsqlCommand("""
            SELECT display_name='Frontend Reviewer'
               AND description='Reviews React & CSS changes'
               AND host_device_key='device-mac-1'
               AND require_label_match=true
               AND EXISTS (SELECT FROM pg_index WHERE indrelid='agent_instance'::regclass
                   AND pg_get_indexdef(indexrelid) LIKE '%(team_id, host_device_key)%')
            FROM agent_instance
            """, db);
        (await check.ExecuteScalarAsync()).ShouldBe(true);
    }
}
