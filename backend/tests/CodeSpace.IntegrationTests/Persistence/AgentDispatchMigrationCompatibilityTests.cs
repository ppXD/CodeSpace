using System.Security.Cryptography;
using System.Text;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.IntegrationTests.Infrastructure;
using DbUp;
using DbUp.ScriptProviders;
using Npgsql;
using Shouldly;
using Xunit.Abstractions;

namespace CodeSpace.IntegrationTests.Persistence;

/// <summary>
/// 验证 A 组看板迁移与 B 组执行端派发迁移在真实 PostgreSQL 上的共存兼容性：
/// 保留原脚本名，按 DbUp 真实发现与记账执行，直接从当前程序集 <c>DbUpFiles</c> 拆分并验证五条升级路径、
/// 跨链历史兼容、旧数据留存、事件顺序、关键唯一索引及最终 Schema 元数据 100% 一致性。
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentDispatchMigrationCompatibilityTests
{
    private const int CommonScriptCount = 254;
    private const int FixedUnionScriptCount = 266;
    private const string IntegrationEnsureScript = "0267_ensure_board_dispatch_integration.sql";

    private static readonly string[] Wp5PostBaselineScripts =
    [
        "0265_agent_dispatch_board_receipt.sql",
        "0266_agent_dispatch_request.sql",
    ];

    private static readonly string[] SchemaComparisonTables =
    [
        "board_card",
        "board_card_lease",
        "board_card_event",
        "agent_run",
        "agent_instance",
        "agent_pool",
        "agent_pool_member",
        "agent_instance_trial",
        "agent_run_dispatch",
        "agent_run_dispatch_event",
        "agent_dispatch_board_receipt",
        "agent_dispatch_request",
        "agent_dispatch_board_assignment",
    ];

    private static readonly string[] SchemaComparisonFunctions =
    [
        "wp5_install_board_dispatch",
        "board_card_dispatch_guard",
        "board_card_dispatch_sync",
        "agent_dispatch_request_guard",
        "agent_dispatch_board_assignment_guard",
        "agent_instance_trial_request_guard",
    ];

    private static readonly string[] BaselineBScripts =
    [
        "0253_agent_run_agent_host_type.sql",
        "0254_agent_instance.sql",
        "0255_agent_run_dispatch.sql",
        "0255_agent_run_dispatch_indexes.sql",
        "0256_agent_instance_trial.sql",
    ];

    private static readonly IReadOnlyDictionary<string, string> ExpectedAScripts =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["0253_ai_board_core.sql"] =
                "de585e4d868e706b79082c129de9fd101d45a59260e940507b87053f9b85f14f",
            ["0254_agent_labels_and_board_card_wait_kind.sql"] =
                "f3c1f40eaf702c984cb4bfeeebafafcae025afc7c3ecdf99f10f8e116d8a9fdb",
            ["0255_board_card_lease_token_digest.sql"] =
                "1af9a12c68512e662810645c24917c2316f9aa4ee4ee72c89e6dc73a500e9813",
            ["0256_board_card_source_dedupe.sql"] =
                "d8831e82832ad1736a91fa947dd65d6db5d40220b6a94a56b39f2225d4466634",
            ["0257_decouple_board_dispatch_from_agents.sql"] =
                "a3a4f547179379d5c1e28a8b09947d9e722af23e254e1a6734d90a7bdfd74666",
            ["0258_canonical_board_card_labels.sql"] =
                "9d9dccdaaeb7b84e4e451a54956c191609414dcc06eb4ae2a2277929af2be1f8",
            ["0259_board_hardening.sql"] =
                "d1f43d0acc6280083d18e523e928f1b92d401108220ae5826224f26cdf8a659d",
        };

    private readonly PostgresFixture _fixture;
    private readonly ITestOutputHelper _output;

    public AgentDispatchMigrationCompatibilityTests(PostgresFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    /// <summary>
    /// 默认 B 路径必须通过生产 <see cref="DbUpRunner"/> 原样升级并重跑。
    /// 脚本数量从当前程序集动态发现，确保后续新增 0265 后仍可验证首次应用与二次零新增。
    /// </summary>
    [Fact]
    public async Task Native_B_upgrade_applies_current_scripts_and_second_run_adds_nothing()
    {
        var expectedScripts = DbUpRunner.DiscoverScriptNames();
        BaselineBScripts.ShouldAllBe(name => expectedScripts.Contains(name, StringComparer.Ordinal));

        await using var database = await IsolatedDatabase.CreateAsync(_fixture);

        new DbUpRunner(database.ConnectionString).Run();

        var firstJournal = await ReadJournalAsync(database.ConnectionString);
        firstJournal.Count.ShouldBe(expectedScripts.Count, "首次运行必须为当前程序集发现的每个脚本各记一条账");
        firstJournal.ShouldBe(expectedScripts, ignoreOrder: true, customMessage: "真实记账的脚本集合必须与生产 DbUp 发现结果一致");
        firstJournal.Distinct(StringComparer.Ordinal).Count().ShouldBe(firstJournal.Count, "同一脚本不得重复记账");
        AssertDispatchIndexOrder(firstJournal);

        await AssertDispatchIndexesAsync(database.ConnectionString, postConcurrencyMigration: true);

        new DbUpRunner(database.ConnectionString).Run();

        var secondJournal = await ReadJournalAsync(database.ConnectionString);
        secondJournal.ShouldBe(firstJournal, ignoreOrder: false, customMessage: "第二次运行必须零新增且保持原记账顺序");

        _output.WriteLine(
            $"path=native-b; scripts={firstJournal.Count}; rerun_added=0; database={database.Name}");
    }

    /// <summary>
    /// 五条跨链路径先按旧链原文件名执行到初始状态，再一次性执行固定 266 个脚本的并集，最后重跑并集。
    /// 并集固定包含主线 254 个、B 组 0253–0256 五个和 A 组七个脚本，再增量升级 0265–0267。
    /// </summary>
    [Theory]
    [InlineData("empty", 0, 266)]
    [InlineData("full-a", 261, 5)]
    [InlineData("full-b", 259, 7)]
    [InlineData("b-through-both-0255", 258, 8)]
    [InlineData("b-through-0253", 255, 11)]
    public async Task Cross_chain_upgrade_preserves_seeded_data_and_records_each_script_once(
        string path,
        int expectedInitialCount,
        int expectedNewCount)
    {
        var unionScripts = BuildFixedUnionScripts();
        var initialScripts = SelectInitialScripts(path, unionScripts);

        unionScripts.Count.ShouldBe(FixedUnionScriptCount);
        initialScripts.Count.ShouldBe(expectedInitialCount);

        var expectedUnionNames = unionScripts
            .Select(script => script.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var expectedInitialNames = initialScripts
            .Select(script => script.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var initialNameSet = expectedInitialNames.ToHashSet(StringComparer.Ordinal);
        var expectedNewNames = unionScripts
            .Where(script => !initialNameSet.Contains(script.Name))
            .Select(script => script.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var expectedUpgradedNames = expectedInitialNames.Concat(expectedNewNames).ToArray();

        expectedNewNames.Length.ShouldBe(expectedNewCount);

        var tempRoot = Directory.CreateTempSubdirectory("codespace-wp5-1a01-");

        try
        {
            var initialDirectory = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "initial")).FullName;
            var unionDirectory = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "union")).FullName;

            CopyFlat(initialScripts, initialDirectory);
            CopyFlat(unionScripts, unionDirectory);

            await using var database = await IsolatedDatabase.CreateAsync(_fixture);

            if (initialScripts.Count > 0)
            {
                var initialApplied = ApplyScripts(
                    database.ConnectionString,
                    initialDirectory,
                    expectedInitialNames);
                initialApplied.ShouldBe(expectedInitialCount, "旧链必须按原文件名完整记账");
            }

            var initialJournal = await ReadJournalAsync(database.ConnectionString);
            initialJournal.Count.ShouldBe(expectedInitialCount);
            initialJournal.ShouldBe(expectedInitialNames, ignoreOrder: false);

            var marker = await SeedPathStateAsync(database.ConnectionString, path);

            var newlyApplied = ApplyScripts(database.ConnectionString, unionDirectory, expectedUnionNames);
            newlyApplied.ShouldBe(expectedNewCount, "并集升级只能补记初始链缺少的脚本");

            var upgradedJournal = await ReadJournalAsync(database.ConnectionString);
            upgradedJournal.Count.ShouldBe(FixedUnionScriptCount);
            upgradedJournal.ShouldBe(
                expectedUpgradedNames,
                ignoreOrder: false,
                customMessage: "逐名核对旧链加新增脚本后的 schemaversions 历史顺序");
            AssertDispatchIndexOrder(upgradedJournal);

            await VerifyPathStateAsync(database.ConnectionString, path, marker);
            await AssertKeyIndexesAsync(database.ConnectionString);

            var rerunApplied = ApplyScripts(database.ConnectionString, unionDirectory, expectedUnionNames);
            rerunApplied.ShouldBe(0, "并集第二次运行必须零新增");
            await VerifyPathStateAsync(database.ConnectionString, path, marker);

            var rerunJournal = await ReadJournalAsync(database.ConnectionString);
            rerunJournal.ShouldBe(upgradedJournal, ignoreOrder: false, customMessage: "重跑不得改写 schemaversions");

            // 保留 266 个脚本的基线验证，再用同一份历史数据升级到 WP5 完整集成版本（0265–0267）。
            string[] wp5 = [.. Wp5PostBaselineScripts, IntegrationEnsureScript];
            var production = GetProductionScriptDirectory();
            foreach (var name in wp5) File.Copy(Path.Combine(production, name), Path.Combine(unionDirectory, name));
            var allNames = expectedUnionNames.Concat(wp5).ToArray();
            ApplyScripts(database.ConnectionString, unionDirectory, allNames).ShouldBe(wp5.Length);
            await VerifyPathStateAsync(database.ConnectionString, path, marker);
            await VerifyWp5BackfillAsync(database.ConnectionString);
            await VerifyBoardDispatchIntegrationSchemaAsync(database.ConnectionString);
            ApplyScripts(database.ConnectionString, unionDirectory, allNames).ShouldBe(0);
            var finalJournal = await ReadJournalAsync(database.ConnectionString);
            finalJournal.ShouldBe(upgradedJournal.Concat(wp5).ToArray(), ignoreOrder: false);

            _output.WriteLine(
                $"path={path}; initial={initialJournal.Count}; added={newlyApplied + wp5.Length}; " +
                $"final={finalJournal.Count}; rerun_added=0; database={database.Name}");
        }
        finally
        {
            if (Directory.Exists(tempRoot.FullName))
            {
                Directory.Delete(tempRoot.FullName, recursive: true);
            }
        }
    }

    /// <summary>
    /// 在本地 PostgreSQL 独立临时库验证全部 5 条正式集成升级路径：
    /// 1) 全新安装；
    /// 2) 仅看板已有数据升级（0001–0252 + Board 0253–0259 → 全量至 0268+（最新））；
    /// 3) 仅执行端已有数据升级（0001–0252 + WP5 0253–0266，模拟 0266 提前返回并已记账 → 全量含 Board + 0267–0268+（最新））；
    /// 4) 双向旧版本升级（旧版 Board 0253–0259 + 旧版 WP5 0253–0266 含存量数据 → 补装 0267–0268+（最新））；
    /// 5) 最终版本重复执行 DbUpRunner（零新增、零报错、数据无损）+ 跨路径 Schema 元数据 100% 一致性校验。
    /// </summary>
    [Fact]
    public async Task All_five_upgrade_paths_converge_to_identical_schema_and_preserve_data()
    {
        var allProductionScripts = LoadAllProductionScripts();
        var postIntegrationScripts = allProductionScripts
            .Where(s => s.Origin == ScriptOrigin.PostIntegration)
            .Select(s => s.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        postIntegrationScripts.ShouldNotBeEmpty();

        var expectedFinalScripts = DbUpRunner.DiscoverScriptNames();
        expectedFinalScripts.ShouldContain(IntegrationEnsureScript);
        foreach (var script in postIntegrationScripts)
            expectedFinalScripts.ShouldContain(script);

        var snapshots = new Dictionary<string, SchemaSnapshot>(StringComparer.Ordinal);

        // 路径 1：全新安装 + 路径 5：重跑幂等
        await using (var freshDb = await IsolatedDatabase.CreateAsync(_fixture))
        {
            new DbUpRunner(freshDb.ConnectionString).Run();
            var journal1 = await ReadJournalAsync(freshDb.ConnectionString);
            journal1.Count.ShouldBe(expectedFinalScripts.Count);
            journal1.ShouldBe(expectedFinalScripts, ignoreOrder: true);
            AssertDispatchIndexOrder(journal1);
            await AssertKeyIndexesAsync(freshDb.ConnectionString, postConcurrencyMigration: true);
            await VerifyBoardDispatchIntegrationSchemaAsync(freshDb.ConnectionString);
            await AssertLeaseDispatchExclusivityConstraintEnforcedAsync(freshDb.ConnectionString);

            new DbUpRunner(freshDb.ConnectionString).Run();
            var journal2 = await ReadJournalAsync(freshDb.ConnectionString);
            journal2.ShouldBe(journal1, ignoreOrder: false);

            snapshots["fresh-install"] = await CaptureSchemaSnapshotAsync(freshDb.ConnectionString);
            _output.WriteLine($"path=fresh-install; final={journal1.Count}; rerun_added=0; db={freshDb.Name}");
        }

        // 路径 2：仅看板已有数据升级（0001–0252 + Board 0253–0259 → DbUpRunner 升至 0268+（最新））+ 路径 5
        await using (var boardOnlyDb = await IsolatedDatabase.CreateAsync(_fixture))
        {
            var initialScripts = allProductionScripts
                .Where(s => s.Origin is ScriptOrigin.Common or ScriptOrigin.Board)
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .ToArray();
            await ApplyInitialSubsetAsync(boardOnlyDb.ConnectionString, initialScripts);

            var identity = await SeedIdentityAsync(boardOnlyDb.ConnectionString);
            var boardMarker = await SeedBoardStateAsync(boardOnlyDb.ConnectionString, identity.TeamId, identity.UserId);

            new DbUpRunner(boardOnlyDb.ConnectionString).Run();
            var journalAfterUpgrade = await ReadJournalAsync(boardOnlyDb.ConnectionString);
            journalAfterUpgrade.Count.ShouldBe(expectedFinalScripts.Count);
            journalAfterUpgrade.ShouldBe(expectedFinalScripts, ignoreOrder: true);
            await VerifyBoardStateAsync(boardOnlyDb.ConnectionString, identity, boardMarker);
            await AssertKeyIndexesAsync(boardOnlyDb.ConnectionString, postConcurrencyMigration: true);
            await VerifyWp5BackfillAsync(boardOnlyDb.ConnectionString);
            await VerifyBoardDispatchIntegrationSchemaAsync(boardOnlyDb.ConnectionString);
            await AssertLeaseDispatchExclusivityConstraintEnforcedAsync(boardOnlyDb.ConnectionString);

            new DbUpRunner(boardOnlyDb.ConnectionString).Run();
            (await ReadJournalAsync(boardOnlyDb.ConnectionString)).ShouldBe(journalAfterUpgrade, ignoreOrder: false);
            await VerifyBoardStateAsync(boardOnlyDb.ConnectionString, identity, boardMarker);

            snapshots["board-only-upgrade"] = await CaptureSchemaSnapshotAsync(boardOnlyDb.ConnectionString);
            _output.WriteLine($"path=board-only-upgrade; initial={initialScripts.Length}; final={journalAfterUpgrade.Count}; rerun_added=0; db={boardOnlyDb.Name}");
        }

        // 路径 3：仅执行端已有数据升级（0001–0252 + WP5 0253–0266，模拟 0266 已记账但当时 board_card 尚不存在 → DbUpRunner 补装 Board + 0267–0268+（最新））+ 路径 5
        await using (var dispatchOnlyDb = await IsolatedDatabase.CreateAsync(_fixture))
        {
            var initialScripts = allProductionScripts
                .Where(s => s.Origin is ScriptOrigin.Common or ScriptOrigin.Dispatch)
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .ToArray();
            initialScripts.Select(s => s.Name).ShouldContain("0266_agent_dispatch_request.sql");
            initialScripts.Select(s => s.Name).ShouldNotContain("0253_ai_board_core.sql");
            await ApplyInitialSubsetAsync(dispatchOnlyDb.ConnectionString, initialScripts);

            // 确认此时 0266 已记账且 board_card 尚不存在（模拟早期返回分支）。
            await using (var conn = new NpgsqlConnection(dispatchOnlyDb.ConnectionString))
            {
                await conn.OpenAsync();
                await using var check = new NpgsqlCommand("SELECT to_regclass('board_card') IS NULL", conn);
                ((bool)(await check.ExecuteScalarAsync())!).ShouldBeTrue("纯执行端旧库升级前不应存在 board_card 表");
            }

            var identity = await SeedIdentityAsync(dispatchOnlyDb.ConnectionString);
            var dispatchMarker = await SeedDispatchStateAsync(
                dispatchOnlyDb.ConnectionString,
                identity.TeamId,
                identity.UserId,
                includeTrial: true,
                includeRequestRegistry: true);

            new DbUpRunner(dispatchOnlyDb.ConnectionString).Run();
            var journalAfterUpgrade = await ReadJournalAsync(dispatchOnlyDb.ConnectionString);
            journalAfterUpgrade.Count.ShouldBe(expectedFinalScripts.Count);
            journalAfterUpgrade.ShouldBe(expectedFinalScripts, ignoreOrder: true);
            journalAfterUpgrade.ShouldContain(IntegrationEnsureScript);
            journalAfterUpgrade.Last().ShouldBe(postIntegrationScripts[^1]);

            await VerifyDispatchStateAsync(dispatchOnlyDb.ConnectionString, identity, dispatchMarker);
            await AssertKeyIndexesAsync(dispatchOnlyDb.ConnectionString, postConcurrencyMigration: true);
            await VerifyWp5BackfillAsync(dispatchOnlyDb.ConnectionString);
            await VerifyBoardDispatchIntegrationSchemaAsync(dispatchOnlyDb.ConnectionString);
            await AssertLeaseDispatchExclusivityConstraintEnforcedAsync(dispatchOnlyDb.ConnectionString);

            new DbUpRunner(dispatchOnlyDb.ConnectionString).Run();
            (await ReadJournalAsync(dispatchOnlyDb.ConnectionString)).ShouldBe(journalAfterUpgrade, ignoreOrder: false);
            await VerifyDispatchStateAsync(dispatchOnlyDb.ConnectionString, identity, dispatchMarker);

            snapshots["dispatch-only-upgrade"] = await CaptureSchemaSnapshotAsync(dispatchOnlyDb.ConnectionString);
            _output.WriteLine($"path=dispatch-only-upgrade; initial={initialScripts.Length}; final={journalAfterUpgrade.Count}; rerun_added=0; db={dispatchOnlyDb.Name}");
        }

        // 路径 4：双向旧版本升级（旧版 Board 0253–0259 + 旧版 WP5 0253–0266 交叉并存且有存量数据 → 补装 0267–0268+（最新））+ 路径 5
        await using (var dualLegacyDb = await IsolatedDatabase.CreateAsync(_fixture))
        {
            var initialScripts = allProductionScripts
                .Where(s => s.Origin is ScriptOrigin.Common or ScriptOrigin.Board or ScriptOrigin.Dispatch)
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .ToArray();
            initialScripts.Select(s => s.Name).ShouldNotContain(IntegrationEnsureScript);
            foreach (var script in postIntegrationScripts)
                initialScripts.Select(s => s.Name).ShouldNotContain(script);
            await ApplyInitialSubsetAsync(dualLegacyDb.ConnectionString, initialScripts);

            var identity = await SeedIdentityAsync(dualLegacyDb.ConnectionString);
            var boardMarker = await SeedBoardStateAsync(dualLegacyDb.ConnectionString, identity.TeamId, identity.UserId);
            var dispatchMarker = await SeedDispatchStateAsync(
                dualLegacyDb.ConnectionString,
                identity.TeamId,
                identity.UserId,
                includeTrial: true,
                includeRequestRegistry: true);
            var wp5CardId = await SeedLegacyWp5DispatchedCardAsync(
                dualLegacyDb.ConnectionString,
                identity.TeamId,
                identity.UserId,
                boardMarker.BoardId);

            new DbUpRunner(dualLegacyDb.ConnectionString).Run();
            var journalAfterUpgrade = await ReadJournalAsync(dualLegacyDb.ConnectionString);
            journalAfterUpgrade.Count.ShouldBe(expectedFinalScripts.Count);
            journalAfterUpgrade.ShouldContain(IntegrationEnsureScript);
            journalAfterUpgrade.Last().ShouldBe(postIntegrationScripts[^1]);
            journalAfterUpgrade.Take(initialScripts.Length)
                .ShouldBe(initialScripts.Select(s => s.Name).ToArray(), ignoreOrder: false);

            await VerifyBoardStateAsync(dualLegacyDb.ConnectionString, identity, boardMarker);
            await VerifyDispatchStateAsync(dualLegacyDb.ConnectionString, identity, dispatchMarker);
            await VerifyLegacyWp5DispatchedCardAsync(dualLegacyDb.ConnectionString, wp5CardId);
            await AssertKeyIndexesAsync(dualLegacyDb.ConnectionString, postConcurrencyMigration: true);
            await VerifyWp5BackfillAsync(dualLegacyDb.ConnectionString);
            await VerifyBoardDispatchIntegrationSchemaAsync(dualLegacyDb.ConnectionString);
            await AssertLeaseDispatchExclusivityConstraintEnforcedAsync(dualLegacyDb.ConnectionString);

            new DbUpRunner(dualLegacyDb.ConnectionString).Run();
            (await ReadJournalAsync(dualLegacyDb.ConnectionString)).ShouldBe(journalAfterUpgrade, ignoreOrder: false);
            await VerifyBoardStateAsync(dualLegacyDb.ConnectionString, identity, boardMarker);
            await VerifyDispatchStateAsync(dualLegacyDb.ConnectionString, identity, dispatchMarker);
            await VerifyLegacyWp5DispatchedCardAsync(dualLegacyDb.ConnectionString, wp5CardId);

            snapshots["dual-legacy-upgrade"] = await CaptureSchemaSnapshotAsync(dualLegacyDb.ConnectionString);
            _output.WriteLine($"path=dual-legacy-upgrade; initial={initialScripts.Length}; final={journalAfterUpgrade.Count}; rerun_added=0; db={dualLegacyDb.Name}");
        }

        // 跨路径 Schema 元数据一致性断言：列、约束、索引、触发器、函数体必须 100% 一致。
        var baseline = snapshots["fresh-install"];
        foreach (var pathName in new[] { "board-only-upgrade", "dispatch-only-upgrade", "dual-legacy-upgrade" })
        {
            var actual = snapshots[pathName];
            actual.Columns.ShouldBe(baseline.Columns, ignoreOrder: false, customMessage: $"{pathName} 与 fresh-install 的 information_schema.columns 不一致");
            actual.Constraints.ShouldBe(baseline.Constraints, ignoreOrder: false, customMessage: $"{pathName} 与 fresh-install 的 pg_constraint 不一致");
            actual.Indexes.ShouldBe(baseline.Indexes, ignoreOrder: false, customMessage: $"{pathName} 与 fresh-install 的 pg_indexes 不一致");
            actual.Triggers.ShouldBe(baseline.Triggers, ignoreOrder: false, customMessage: $"{pathName} 与 fresh-install 的 pg_trigger 不一致");
            actual.Functions.ShouldBe(baseline.Functions, ignoreOrder: false, customMessage: $"{pathName} 与 fresh-install 的 pg_get_functiondef 不一致");
        }
    }

    private static async Task VerifyWp5BackfillAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT NOT EXISTS (
                SELECT execution_request_id, team_id, 'Trial', execution_request_id, NULL::uuid FROM agent_instance_trial
                UNION ALL
                SELECT execution_request_id, team_id, source_kind, source_id, board_id FROM agent_run_dispatch
                EXCEPT
                SELECT execution_request_id, team_id, source_kind, source_id, board_id FROM agent_dispatch_request
            ), NOT EXISTS (
                SELECT execution_request_id, team_id, board_id, source_id, assignment_revision,
                       CASE WHEN dispatch_state <> 'Settled' THEN agent_run_id END, dispatch_state = 'Settled'
                FROM agent_run_dispatch WHERE source_kind = 'BoardCard'
                EXCEPT
                SELECT execution_request_id, team_id, board_id, card_id, assignment_revision,
                       current_agent_run_id, closed_at IS NOT NULL FROM agent_dispatch_board_assignment
            ), NOT EXISTS (SELECT FROM agent_dispatch_board_receipt),
            EXISTS (SELECT FROM pg_trigger WHERE tgrelid = 'board_card'::regclass
                    AND tgname = 'trg_board_card_dispatch_sync' AND tgenabled = 'O')
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        reader.GetBoolean(0).ShouldBeTrue("待领试运行和历史派发应全部登记原始请求身份");
        reader.GetBoolean(1).ShouldBeTrue("历史看板派发应保留版本、运行绑定和关闭状态");
        reader.GetBoolean(2).ShouldBeTrue("升级不得提前生成投递回执");
        reader.GetBoolean(3).ShouldBeTrue("看板分派同步触发器应已安装并启用");
    }

    private static async Task VerifyBoardDispatchIntegrationSchemaAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT
                EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'board_card' AND column_name = 'dispatch_managed'),
                EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'board_card' AND column_name = 'current_execution_request_id'),
                EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'board_card' AND column_name = 'current_agent_run_id'),
                EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'board_card'::regclass AND conname = 'ck_board_card_dispatch_revision'),
                EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'board_card'::regclass AND conname = 'ck_board_card_dispatch_mode'),
                EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'board_card'::regclass AND conname = 'ck_board_card_dispatch_lease_exclusive'),
                EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = 'board_card'::regclass AND tgname = 'trg_board_card_dispatch_guard' AND tgenabled = 'O'),
                EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = 'board_card'::regclass AND tgname = 'trg_board_card_dispatch_sync' AND tgenabled = 'O')
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        for (var i = 0; i < 8; i++)
            reader.GetBoolean(i).ShouldBeTrue($"board_card 集成元数据检查第 {i} 项未就绪");
        await reader.CloseAsync();
        await AssertIndexAsync(
            connection,
            "ux_board_card_current_dispatch_request",
            unique: true,
            "current_execution_request_id");
    }

    private static async Task AssertLeaseDispatchExclusivityConstraintEnforcedAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();

        var userId = Guid.NewGuid();
        var teamId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO app_user (id, email, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES (@userId, @email, 'Exclusivity Check', NOW(), @userId, NOW(), @userId);
            INSERT INTO team (id, slug, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES (@teamId, @teamSlug, 'Exclusivity Team', NOW(), @userId, NOW(), @userId);
            INSERT INTO board_group (id, team_id, slug, name, created_date, created_by, last_modified_by)
            VALUES (@groupId, @teamId, @groupSlug, 'Exclusivity Group', NOW(), @userId, @userId);
            INSERT INTO board (id, team_id, group_id, slug, name, created_date, created_by, last_modified_by)
            VALUES (@boardId, @teamId, @groupId, @boardSlug, 'Exclusivity Board', NOW(), @userId, @userId);
            """, connection, tx))
        {
            cmd.Parameters.AddWithValue("@userId", userId);
            cmd.Parameters.AddWithValue("@email", $"excl-{userId:N}@example.test");
            cmd.Parameters.AddWithValue("@teamId", teamId);
            cmd.Parameters.AddWithValue("@teamSlug", $"excl-team-{teamId:N}");
            cmd.Parameters.AddWithValue("@groupId", groupId);
            cmd.Parameters.AddWithValue("@groupSlug", $"excl-grp-{groupId:N}");
            cmd.Parameters.AddWithValue("@boardId", boardId);
            cmd.Parameters.AddWithValue("@boardSlug", $"excl-brd-{boardId:N}");
            await cmd.ExecuteNonQueryAsync();
        }

        var ex = await Should.ThrowAsync<PostgresException>(async () =>
        {
            await using var bad = new NpgsqlCommand("""
                INSERT INTO board_card (
                    id, team_id, board_id, card_number, title, status,
                    active_lease_id, dispatch_managed, created_by, last_modified_by
                )
                VALUES (
                    @cardId, @teamId, @boardId, 1, 'Conflict Card', 'PendingDispatch',
                    @leaseId, TRUE, @userId, @userId
                )
                """, connection, tx);
            bad.Parameters.AddWithValue("@cardId", cardId);
            bad.Parameters.AddWithValue("@teamId", teamId);
            bad.Parameters.AddWithValue("@boardId", boardId);
            bad.Parameters.AddWithValue("@leaseId", leaseId);
            bad.Parameters.AddWithValue("@userId", userId);
            await bad.ExecuteNonQueryAsync();
        });
        ex.SqlState.ShouldBe("23514", "active_lease_id 与 dispatch_managed=TRUE 同时写入必须被数据库检查拒绝");
        await tx.RollbackAsync();
    }

    private static string GetProductionScriptDirectory()
    {
        var productionDirectory = Path.Combine(
            Path.GetDirectoryName(typeof(DbUpRunner).Assembly.Location)!,
            DbUpRunner.ScriptFolder);

        if (!Directory.Exists(productionDirectory))
        {
            throw new DirectoryNotFoundException($"未找到生产迁移脚本目录：{productionDirectory}");
        }

        return productionDirectory;
    }

    private static bool IsPostIntegrationScript(string name) =>
        name.Length >= 5
        && name[4] == '_'
        && char.IsAsciiDigit(name[0])
        && char.IsAsciiDigit(name[1])
        && char.IsAsciiDigit(name[2])
        && char.IsAsciiDigit(name[3])
        && string.CompareOrdinal(name[..4], "0267") > 0;

    private static IReadOnlyList<ScriptFile> LoadAllProductionScripts()
    {
        var productionDirectory = GetProductionScriptDirectory();
        var productionFiles = Directory
            .EnumerateFiles(productionDirectory, "*.sql", SearchOption.TopDirectoryOnly)
            .ToDictionary(path => Path.GetFileName(path)!, path => path, StringComparer.Ordinal);

        var validatedBoard = ValidateAScriptInputs(productionFiles);
        var dispatchNames = BaselineBScripts.Concat(Wp5PostBaselineScripts).ToHashSet(StringComparer.Ordinal);
        var scripts = new List<ScriptFile>(productionFiles.Count);

        foreach (var (name, fullPath) in productionFiles.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            ScriptOrigin origin;
            byte[] contents;
            if (name.Length >= 4 && string.CompareOrdinal(name[..4], "0252") <= 0)
            {
                origin = ScriptOrigin.Common;
                contents = File.ReadAllBytes(fullPath);
            }
            else if (validatedBoard.TryGetValue(name, out var boardBytes))
            {
                origin = ScriptOrigin.Board;
                contents = boardBytes;
            }
            else if (dispatchNames.Contains(name))
            {
                origin = ScriptOrigin.Dispatch;
                contents = File.ReadAllBytes(fullPath);
            }
            else if (name == IntegrationEnsureScript)
            {
                origin = ScriptOrigin.Integration;
                contents = File.ReadAllBytes(fullPath);
            }
            else if (IsPostIntegrationScript(name))
            {
                origin = ScriptOrigin.PostIntegration;
                contents = File.ReadAllBytes(fullPath);
            }
            else
            {
                throw new InvalidOperationException($"发现未分类的迁移脚本：{name}，请补充到迁移兼容性测试分组中。");
            }

            scripts.Add(new ScriptFile(name, contents, origin));
        }

        return scripts;
    }

    private static async Task ApplyInitialSubsetAsync(string connectionString, IReadOnlyList<ScriptFile> scripts)
    {
        var tempRoot = Directory.CreateTempSubdirectory("codespace-wp5-subset-");
        try
        {
            CopyFlat(scripts, tempRoot.FullName);
            var expectedNames = scripts.Select(s => s.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            var applied = ApplyScripts(connectionString, tempRoot.FullName, expectedNames);
            applied.ShouldBe(scripts.Count);
            var journal = await ReadJournalAsync(connectionString);
            journal.ShouldBe(expectedNames, ignoreOrder: false);
        }
        finally
        {
            if (Directory.Exists(tempRoot.FullName))
                Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }

    private static IReadOnlyList<ScriptFile> BuildFixedUnionScripts()
    {
        var productionDirectory = GetProductionScriptDirectory();

        var productionFiles = Directory
            .EnumerateFiles(productionDirectory, "*.sql", SearchOption.TopDirectoryOnly)
            .ToDictionary(path => Path.GetFileName(path)!, path => path, StringComparer.Ordinal);

        var common = productionFiles
            .Where(pair => pair.Key.Length >= 4
                && string.CompareOrdinal(pair.Key[..4], "0252") <= 0)
            .Select(pair => new ScriptFile(pair.Key, File.ReadAllBytes(pair.Value), ScriptOrigin.Common))
            .OrderBy(script => script.Name, StringComparer.Ordinal)
            .ToArray();

        common.Length.ShouldBe(CommonScriptCount, "固定并集必须包含主线 0252 及之前的全部脚本");

        var baselineB = BaselineBScripts.Select(name =>
        {
            productionFiles.ShouldContainKey(name, $"生产迁移目录缺少 B 组基线脚本：{name}");
            return new ScriptFile(name, File.ReadAllBytes(productionFiles[name]), ScriptOrigin.Dispatch);
        }).ToArray();

        var validatedA = ValidateAScriptInputs(productionFiles)
            .Select(pair => new ScriptFile(pair.Key, pair.Value, ScriptOrigin.Board))
            .OrderBy(script => script.Name, StringComparer.Ordinal)
            .ToArray();

        var union = common
            .Concat(baselineB)
            .Concat(validatedA)
            .OrderBy(script => script.Name, StringComparer.Ordinal)
            .ToArray();

        union.Select(script => script.Name).Distinct(StringComparer.Ordinal).Count().ShouldBe(union.Length);
        union.Length.ShouldBe(FixedUnionScriptCount, "固定并集数量必须独立于后续 WP5 新增脚本");

        return union;
    }

    private static IReadOnlyDictionary<string, byte[]> ValidateAScriptInputs(
        IReadOnlyDictionary<string, string> productionFiles)
    {
        var missing = ExpectedAScripts.Keys
            .Where(name => !productionFiles.ContainsKey(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"生产迁移目录缺少 A 组迁移脚本：{string.Join(", ", missing)}");
        }

        var validated = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        foreach (var (name, expectedHash) in ExpectedAScripts)
        {
            var contents = File.ReadAllBytes(productionFiles[name]);
            var actualHash = Convert.ToHexStringLower(SHA256.HashData(contents));

            if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"A 组脚本指纹不匹配：{name}，期望 {expectedHash}，实际 {actualHash}");
            }

            validated[name] = contents;
        }

        return validated;
    }

    private static IReadOnlyList<ScriptFile> SelectInitialScripts(
        string path,
        IReadOnlyList<ScriptFile> unionScripts)
    {
        var common = unionScripts.Where(script => script.Origin == ScriptOrigin.Common).ToArray();
        var board = unionScripts.Where(script => script.Origin == ScriptOrigin.Board).ToArray();
        var dispatch = unionScripts
            .Where(script => script.Origin == ScriptOrigin.Dispatch)
            .OrderBy(script => script.Name, StringComparer.Ordinal)
            .ToArray();

        return path switch
        {
            "empty" => [],
            "full-a" => common.Concat(board).OrderBy(script => script.Name, StringComparer.Ordinal).ToArray(),
            "full-b" => common.Concat(dispatch).OrderBy(script => script.Name, StringComparer.Ordinal).ToArray(),
            "b-through-both-0255" => common
                .Concat(dispatch.Where(script => script.Name != "0256_agent_instance_trial.sql"))
                .OrderBy(script => script.Name, StringComparer.Ordinal)
                .ToArray(),
            "b-through-0253" => common
                .Concat(dispatch.Where(script => script.Name == "0253_agent_run_agent_host_type.sql"))
                .OrderBy(script => script.Name, StringComparer.Ordinal)
                .ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(path), path, "未知的迁移组合路径。"),
        };
    }

    private static void CopyFlat(IReadOnlyList<ScriptFile> scripts, string destination)
    {
        foreach (var script in scripts)
        {
            // 旧链和并集共用校验时的字节，避免校验完成后再次打开外部文件。
            File.WriteAllBytes(Path.Combine(destination, script.Name), script.Contents);
        }
    }

    private static int ApplyScripts(
        string connectionString,
        string scriptDirectory,
        IReadOnlyList<string> expectedNames)
    {
        var engine = DeployChanges.To.PostgresqlDatabase(connectionString)
            .WithScriptsFromFileSystem(
                scriptDirectory,
                new FileSystemScriptOptions { IncludeSubDirectories = true })
            .WithVariablesDisabled()
            .WithTransaction()
            .LogToNowhere()
            .Build();

        var discovered = engine
            .GetDiscoveredScripts()
            .Select(script => script.Name)
            .ToArray();

        discovered.ShouldBe(
            expectedNames,
            ignoreOrder: true,
            customMessage: "DbUp 发现的脚本集合必须与平铺目录的固定文件清单一致");

        var result = engine.PerformUpgrade();

        if (!result.Successful)
        {
            throw result.Error;
        }

        return result.Scripts.Count();
    }

    private static async Task<IReadOnlyList<string>> ReadJournalAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await using (var exists = new NpgsqlCommand(
            "SELECT to_regclass('schemaversions') IS NOT NULL",
            connection))
        {
            if (!(bool)(await exists.ExecuteScalarAsync())!)
            {
                return [];
            }
        }

        await using var command = new NpgsqlCommand(
            "SELECT scriptname FROM schemaversions ORDER BY schemaversionsid",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();

        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static void AssertDispatchIndexOrder(IReadOnlyList<string> journal)
    {
        var main = journal.ToList().IndexOf("0255_agent_run_dispatch.sql");
        var indexes = journal.ToList().IndexOf("0255_agent_run_dispatch_indexes.sql");

        main.ShouldBeGreaterThanOrEqualTo(0, "0255 派发主脚本必须已记账");
        indexes.ShouldBeGreaterThanOrEqualTo(0, "0255 派发补充索引脚本必须已记账");
        main.ShouldBeLessThan(indexes, "0255 主脚本必须先于补充索引执行");
    }

    private static async Task<PathMarker> SeedPathStateAsync(string connectionString, string path)
    {
        if (path == "empty")
        {
            return PathMarker.Empty;
        }

        var identity = await SeedIdentityAsync(connectionString);

        return path switch
        {
            "full-a" => new PathMarker(
                identity,
                Board: await SeedBoardStateAsync(connectionString, identity.TeamId, identity.UserId)),
            "full-b" => new PathMarker(
                identity,
                Dispatch: await SeedDispatchStateAsync(
                    connectionString,
                    identity.TeamId,
                    identity.UserId,
                    includeTrial: true)),
            "b-through-both-0255" => new PathMarker(
                identity,
                Dispatch: await SeedDispatchStateAsync(
                    connectionString,
                    identity.TeamId,
                    identity.UserId,
                    includeTrial: false)),
            "b-through-0253" => new PathMarker(
                identity,
                HostTypeRunId: await SeedHostTypeRunAsync(
                    connectionString,
                    identity.TeamId,
                    identity.UserId)),
            _ => throw new ArgumentOutOfRangeException(nameof(path), path, "未知的迁移组合路径。"),
        };
    }

    private static async Task VerifyPathStateAsync(
        string connectionString,
        string path,
        PathMarker marker)
    {
        switch (path)
        {
            case "empty":
                break;
            case "full-a":
                await VerifyBoardStateAsync(connectionString, marker.Identity!, marker.Board!);
                break;
            case "full-b":
                await VerifyDispatchStateAsync(connectionString, marker.Identity!, marker.Dispatch!);
                break;
            case "b-through-both-0255":
                await VerifyDispatchStateAsync(connectionString, marker.Identity!, marker.Dispatch!);
                await VerifyTrialTableCreatedAsync(connectionString);
                break;
            case "b-through-0253":
                await VerifyHostTypeRunAsync(
                    connectionString,
                    marker.Identity!,
                    marker.HostTypeRunId!.Value);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(path), path, "未知的迁移组合路径。");
        }
    }

    private static async Task<IdentityMarker> SeedIdentityAsync(string connectionString)
    {
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await ExecuteAsync(
            connection,
            """
            INSERT INTO app_user (id, email, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES (@id, @email, 'WP5 Migration User', now() - interval '1 hour', @id, now() - interval '1 hour', @id)
            """,
            Param("@id", userId),
            Param("@email", $"wp5-{userId:N}@example.test"));

        await ExecuteAsync(
            connection,
            """
            INSERT INTO team (id, slug, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES (@id, @slug, 'WP5 Migration Team', now() - interval '1 hour', @userId, now() - interval '1 hour', @userId)
            """,
            Param("@id", teamId),
            Param("@slug", $"wp5-team-{teamId:N}"),
            Param("@userId", userId));

        return new IdentityMarker(teamId, userId);
    }

    private static async Task<BoardMarker> SeedBoardStateAsync(
        string connectionString,
        Guid teamId,
        Guid userId)
    {
        var anchor = WholeSecondNow();
        var leasedAt = anchor.AddMinutes(-8);
        var heartbeatAt = anchor;
        var expiresAt = heartbeatAt.AddMinutes(30);
        var deliveredLeaseStart = anchor.AddMinutes(-6);
        var deliveredHeartbeat = anchor.AddMinutes(-4);
        var deliveredExpiry = deliveredHeartbeat.AddMinutes(30);
        var deliveredAt = anchor.AddMinutes(-2);

        var groupId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var activeCardId = Guid.NewGuid();
        var deliveredCardId = Guid.NewGuid();
        var activeLeaseId = Guid.NewGuid();
        var deliveredLeaseId = Guid.NewGuid();
        var activeTokenDigest = Sha256Hex("wp5-active-lease-token");
        var deliveredTokenDigest = Sha256Hex("wp5-delivered-lease-token");
        const string deliveredSummary = "WP5 已交付卡片摘要";

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await ExecuteAsync(
            connection,
            """
            INSERT INTO board_group (id, team_id, slug, name, created_date, created_by, last_modified_by)
            VALUES (@id, @teamId, @slug, 'WP5 Migration Group', now() - interval '15 minutes', @userId, @userId)
            """,
            Param("@id", groupId),
            Param("@teamId", teamId),
            Param("@slug", $"wp5-group-{groupId:N}"),
            Param("@userId", userId));

        await ExecuteAsync(
            connection,
            """
            INSERT INTO board (id, team_id, group_id, slug, name, created_date, created_by, last_modified_by)
            VALUES (@id, @teamId, @groupId, @slug, 'WP5 Migration Board', now() - interval '14 minutes', @userId, @userId)
            """,
            Param("@id", boardId),
            Param("@teamId", teamId),
            Param("@groupId", groupId),
            Param("@slug", $"wp5-board-{boardId:N}"),
            Param("@userId", userId));

        await ExecuteAsync(
            connection,
            """
            INSERT INTO board_card (
                id, team_id, board_id, card_number, title, status, completion_policy, labels_jsonb,
                source_type, source_id, active_lease_id, created_date, created_by, last_modified_by)
            VALUES (
                @id, @teamId, @boardId, 1, 'WP5 active card', 'InProgress', 'ExternalConfirm', '[]'::jsonb,
                'wp5-migration', @sourceId, @leaseId, now() - interval '10 minutes', @userId, @userId)
            """,
            Param("@id", activeCardId),
            Param("@teamId", teamId),
            Param("@boardId", boardId),
            Param("@sourceId", $"wp5-active-{activeCardId:N}"),
            Param("@leaseId", activeLeaseId),
            Param("@userId", userId));

        await ExecuteAsync(
            connection,
            """
            INSERT INTO board_card (
                id, team_id, board_id, card_number, title, status, completion_policy, labels_jsonb,
                source_type, source_id, delivery_summary, delivered_at, completed_at,
                created_date, last_modified_date, created_by, last_modified_by)
            VALUES (
                @id, @teamId, @boardId, 2, 'WP5 delivered card', 'Done', 'OnDelivery', '["done"]'::jsonb,
                'wp5-migration', @sourceId, @summary, @deliveredAt, @deliveredAt,
                now() - interval '10 minutes', @deliveredAt, @userId, @userId)
            """,
            Param("@id", deliveredCardId),
            Param("@teamId", teamId),
            Param("@boardId", boardId),
            Param("@sourceId", $"wp5-delivered-{deliveredCardId:N}"),
            Param("@summary", deliveredSummary),
            Param("@deliveredAt", deliveredAt),
            Param("@userId", userId));

        await ExecuteAsync(
            connection,
            """
            INSERT INTO board_card_lease (
                id, team_id, card_id, owner_user_id, client_instance_id, lease_token_digest,
                status, leased_at, heartbeat_at, expires_at, agent_name)
            VALUES (
                @id, @teamId, @cardId, @userId, 'wp5-active-client', @digest,
                'Active', @leasedAt, @heartbeatAt, @expiresAt, 'wp5-active-agent')
            """,
            Param("@id", activeLeaseId),
            Param("@teamId", teamId),
            Param("@cardId", activeCardId),
            Param("@userId", userId),
            Param("@digest", activeTokenDigest),
            Param("@leasedAt", leasedAt),
            Param("@heartbeatAt", heartbeatAt),
            Param("@expiresAt", expiresAt));

        await ExecuteAsync(
            connection,
            """
            INSERT INTO board_card_lease (
                id, team_id, card_id, owner_user_id, client_instance_id, lease_token_digest,
                status, leased_at, heartbeat_at, expires_at, closed_at, close_reason, agent_name)
            VALUES (
                @id, @teamId, @cardId, @userId, 'wp5-delivered-client', @digest,
                'Delivered', @leasedAt, @heartbeatAt, @expiresAt, @deliveredAt, 'Delivered by agent',
                'wp5-delivered-agent')
            """,
            Param("@id", deliveredLeaseId),
            Param("@teamId", teamId),
            Param("@cardId", deliveredCardId),
            Param("@userId", userId),
            Param("@digest", deliveredTokenDigest),
            Param("@leasedAt", deliveredLeaseStart),
            Param("@heartbeatAt", deliveredHeartbeat),
            Param("@expiresAt", deliveredExpiry),
            Param("@deliveredAt", deliveredAt));

        await ExecuteAsync(
            connection,
            """
            INSERT INTO board_card_event (
                id, team_id, card_id, event_type, actor_type, actor_id, actor_name_snapshot,
                body_md, payload_jsonb, created_date)
            VALUES
                (gen_random_uuid(), @teamId, @activeCardId, 'Leased', 'Agent', @userId, 'wp5-active-agent',
                 NULL, jsonb_build_object('leaseId', @activeLeaseId), @leasedAt),
                (gen_random_uuid(), @teamId, @deliveredCardId, 'Leased', 'Agent', @userId, 'wp5-delivered-agent',
                 NULL, jsonb_build_object('leaseId', @deliveredLeaseId), @deliveredLeaseStart),
                (gen_random_uuid(), @teamId, @deliveredCardId, 'Delivered', 'Agent', @userId, 'wp5-delivered-agent',
                 @summary, jsonb_build_object('leaseId', @deliveredLeaseId, 'completionPolicy', 'OnDelivery',
                                             'resultingStatus', 'Done'), @deliveredAt),
                (gen_random_uuid(), @teamId, @deliveredCardId, 'Completed', 'System', NULL, 'BoardService',
                 'Auto-completed on delivery (CompletionPolicy = OnDelivery).',
                 jsonb_build_object('leaseId', @deliveredLeaseId, 'policy', 'OnDelivery'), @deliveredAt)
            """,
            Param("@teamId", teamId),
            Param("@userId", userId),
            Param("@activeCardId", activeCardId),
            Param("@activeLeaseId", activeLeaseId),
            Param("@deliveredCardId", deliveredCardId),
            Param("@deliveredLeaseId", deliveredLeaseId),
            Param("@leasedAt", leasedAt),
            Param("@deliveredLeaseStart", deliveredLeaseStart),
            Param("@deliveredAt", deliveredAt),
            Param("@summary", deliveredSummary));

        return new BoardMarker(
            teamId,
            groupId,
            boardId,
            activeCardId,
            deliveredCardId,
            activeLeaseId,
            deliveredLeaseId,
            activeTokenDigest,
            deliveredTokenDigest,
            deliveredSummary,
            leasedAt,
            heartbeatAt,
            expiresAt,
            deliveredLeaseStart,
            deliveredHeartbeat,
            deliveredExpiry,
            deliveredAt);
    }

    private static async Task VerifyBoardStateAsync(
        string connectionString,
        IdentityMarker identity,
        BoardMarker marker)
    {
        marker.TeamId.ShouldBe(identity.TeamId);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await using (var board = new NpgsqlCommand(
            """
            SELECT group_id
            FROM board
            WHERE id = @id AND team_id = @teamId
            """,
            connection))
        {
            board.Parameters.AddWithValue("@id", marker.BoardId);
            board.Parameters.AddWithValue("@teamId", marker.TeamId);
            await using var reader = await board.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("看板升级后必须仍存在");
            reader.GetGuid(0).ShouldBe(marker.GroupId);
        }

        await using (var activeCard = new NpgsqlCommand(
            """
            SELECT status, active_lease_id, delivery_summary, delivered_at, board_id
            FROM board_card
            WHERE id = @id
            """,
            connection))
        {
            activeCard.Parameters.AddWithValue("@id", marker.ActiveCardId);
            await using var reader = await activeCard.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("活动租约卡片升级后必须仍存在");
            reader.GetString(0).ShouldBe("InProgress");
            reader.GetGuid(1).ShouldBe(marker.ActiveLeaseId);
            reader.IsDBNull(2).ShouldBeTrue();
            reader.IsDBNull(3).ShouldBeTrue();
            reader.GetGuid(4).ShouldBe(marker.BoardId);
        }

        await using (var deliveredCard = new NpgsqlCommand(
            """
            SELECT status, active_lease_id, delivery_summary, delivered_at, completed_at
            FROM board_card
            WHERE id = @id
            """,
            connection))
        {
            deliveredCard.Parameters.AddWithValue("@id", marker.DeliveredCardId);
            await using var reader = await deliveredCard.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("已交付卡片升级后必须仍存在");
            reader.GetString(0).ShouldBe("Done");
            reader.IsDBNull(1).ShouldBeTrue();
            reader.GetString(2).ShouldBe(marker.DeliveredSummary);
            reader.GetFieldValue<DateTimeOffset>(3).ShouldBe(marker.DeliveredAt);
            reader.GetFieldValue<DateTimeOffset>(4).ShouldBe(marker.DeliveredAt);
        }

        await using (var activeLease = new NpgsqlCommand(
            """
            SELECT lease_token_digest, status, closed_at, leased_at, heartbeat_at, expires_at
            FROM board_card_lease
            WHERE id = @id
            """,
            connection))
        {
            activeLease.Parameters.AddWithValue("@id", marker.ActiveLeaseId);
            await using var reader = await activeLease.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("活动租约升级后必须仍存在");
            reader.GetString(0).ShouldBe(marker.ActiveTokenDigest);
            reader.GetString(1).ShouldBe("Active");
            reader.IsDBNull(2).ShouldBeTrue();
            reader.GetFieldValue<DateTimeOffset>(3).ShouldBe(marker.LeasedAt);
            reader.GetFieldValue<DateTimeOffset>(4).ShouldBe(marker.HeartbeatAt);
            reader.GetFieldValue<DateTimeOffset>(5).ShouldBe(marker.ExpiresAt);
        }

        await using (var deliveredLease = new NpgsqlCommand(
            """
            SELECT lease_token_digest, status, closed_at, close_reason, leased_at, heartbeat_at, expires_at, card_id
            FROM board_card_lease
            WHERE id = @id
            """,
            connection))
        {
            deliveredLease.Parameters.AddWithValue("@id", marker.DeliveredLeaseId);
            await using var reader = await deliveredLease.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("已交付租约升级后必须仍存在");
            reader.GetString(0).ShouldBe(marker.DeliveredTokenDigest);
            reader.GetString(1).ShouldBe("Delivered");
            reader.GetFieldValue<DateTimeOffset>(2).ShouldBe(marker.DeliveredAt);
            reader.GetString(3).ShouldBe("Delivered by agent");
            reader.GetFieldValue<DateTimeOffset>(4).ShouldBe(marker.DeliveredLeaseStart);
            reader.GetFieldValue<DateTimeOffset>(5).ShouldBe(marker.DeliveredHeartbeat);
            reader.GetFieldValue<DateTimeOffset>(6).ShouldBe(marker.DeliveredExpiry);
            reader.GetGuid(7).ShouldBe(marker.DeliveredCardId);
        }

        marker.LeasedAt.ShouldBeLessThan(marker.HeartbeatAt);
        marker.HeartbeatAt.ShouldBeLessThan(marker.ExpiresAt);
        marker.LeasedAt.ShouldBeLessThan(marker.DeliveredLeaseStart);
        marker.DeliveredLeaseStart.ShouldBeLessThan(marker.DeliveredHeartbeat);
        marker.DeliveredHeartbeat.ShouldBeLessThan(marker.DeliveredAt);
        marker.DeliveredAt.ShouldBeLessThan(marker.DeliveredExpiry);

        var events = new List<(Guid CardId, long Sequence, string Kind, Guid LeaseId, string Actor, DateTimeOffset CreatedAt)>();

        await using (var command = new NpgsqlCommand(
            """
            SELECT card_id, sequence, event_type, (payload_jsonb->>'leaseId')::uuid, actor_type, created_date, body_md
            FROM board_card_event
            WHERE card_id IN (@activeCardId, @deliveredCardId)
            ORDER BY sequence
            """,
            connection))
        {
            command.Parameters.AddWithValue("@activeCardId", marker.ActiveCardId);
            command.Parameters.AddWithValue("@deliveredCardId", marker.DeliveredCardId);
            await using var reader = await command.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                events.Add((reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2), reader.GetGuid(3),
                    reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5)));
                if (reader.GetString(2) == "Delivered") reader.GetString(6).ShouldBe(marker.DeliveredSummary);
            }
        }

        events.ShouldBe(new[]
        {
            (marker.ActiveCardId, 1L, "Leased", marker.ActiveLeaseId, "Agent", marker.LeasedAt),
            (marker.DeliveredCardId, 2L, "Leased", marker.DeliveredLeaseId, "Agent", marker.DeliveredLeaseStart),
            (marker.DeliveredCardId, 3L, "Delivered", marker.DeliveredLeaseId, "Agent", marker.DeliveredAt),
            (marker.DeliveredCardId, 4L, "Completed", marker.DeliveredLeaseId, "System", marker.DeliveredAt),
        }, ignoreOrder: false);
    }

    private static async Task<DispatchMarker> SeedDispatchStateAsync(
        string connectionString,
        Guid teamId,
        Guid userId,
        bool includeTrial,
        bool includeRequestRegistry = false)
    {
        // 同一实例先完成看板任务，再领取 Trial，另有一条独立的待领请求。
        var anchor = WholeSecondNow();
        var credentialIssuedAt = anchor.AddMinutes(-10);
        var credentialExpiresAt = anchor.AddHours(1);
        var boardCreatedAt = anchor.AddMinutes(-4);
        var boardClaimedAt = boardCreatedAt.AddSeconds(5);
        var startGrantedAt = anchor.AddMinutes(-3);
        var startedAt = startGrantedAt.AddSeconds(10);
        var progressAt = anchor.AddMinutes(-2);
        var completedAt = anchor.AddMinutes(-1);
        var boardLeaseExpiry = boardClaimedAt.AddMinutes(5);
        var trialClaimedAt = anchor.AddSeconds(-20);
        var leaseExpiresAt = trialClaimedAt.AddMinutes(5);
        var deadline = anchor.AddMinutes(10);
        var trialExpiresAt = anchor.AddMinutes(15);

        var instanceId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var trialRunId = Guid.NewGuid();
        var boardRunId = Guid.NewGuid();
        var trialRequestId = Guid.NewGuid();
        var boardRequestId = Guid.NewGuid();
        var boardCardId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var trialLeaseId = Guid.NewGuid();
        var trialClaimRequestId = Guid.NewGuid();
        var boardLeaseId = Guid.NewGuid();
        var boardClaimRequestId = Guid.NewGuid();
        var pendingTrialRequestId = Guid.NewGuid();
        var progressReportId = Guid.NewGuid();
        var bindingKey = $"wp5-install-{Guid.NewGuid():N}";
        var instanceTokenDigest = Sha256Bytes("wp5-instance-token");
        var trialFingerprint = Sha256Bytes("wp5-trial-request");
        var boardFingerprint = Sha256Bytes("wp5-board-request");
        const string trialPrompt = "WP5 迁移兼容 Trial";

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await ExecuteAsync(
            connection,
            """
            INSERT INTO agent_instance (
                id, team_id, owner_user_id, agent_host_type, os, harness, driver_key,
                host_app_id, host_app_name, binding_key, created_date, created_by, last_modified_by)
            VALUES (
                @id, @teamId, @userId, 'client', 'macos', 'metis-work', 'metis-host',
                'wp5-host-app', 'WP5 Host App', @bindingKey, @issuedAt, @userId, @userId)
            """,
            Param("@issuedAt", credentialIssuedAt),
            Param("@id", instanceId),
            Param("@teamId", teamId),
            Param("@userId", userId),
            Param("@bindingKey", bindingKey));

        await ExecuteAsync(
            connection,
            """
            INSERT INTO agent_instance_credential (
                id, team_id, agent_instance_id, token_digest, issued_at, expires_at)
            VALUES (@id, @teamId, @instanceId, @digest, @issuedAt, @expiresAt)
            """,
            Param("@id", credentialId),
            Param("@teamId", teamId),
            Param("@instanceId", instanceId),
            Param("@digest", instanceTokenDigest),
            Param("@issuedAt", credentialIssuedAt),
            Param("@expiresAt", credentialExpiresAt));

        await ExecuteAsync(
            connection,
            """
            INSERT INTO agent_run (
                id, team_id, harness, status, agent_host_type, agent_instance_id,
                agent_instance_snapshot_jsonb, created_by, last_modified_by, created_date,
                started_at, completed_at, last_modified_date, result_jsonb)
            VALUES
                (@trialRunId, @teamId, 'metis-work', 'Queued', 'client', @instanceId,
                 '{"schemaVersion":1}', @userId, @userId, @trialClaimedAt, NULL, NULL, @trialClaimedAt, NULL),
                (@boardRunId, @teamId, 'metis-work', 'Succeeded', 'client', @instanceId,
                 '{"schemaVersion":1}', @userId, @userId, @boardCreatedAt, @startedAt, @completedAt, @completedAt,
                 '{"status":"Succeeded","exitReason":"Delivered","summary":"WP5 board delivered"}')
            """,
            Param("@trialClaimedAt", trialClaimedAt),
            Param("@boardCreatedAt", boardCreatedAt),
            Param("@startedAt", startedAt),
            Param("@completedAt", completedAt),
            Param("@trialRunId", trialRunId),
            Param("@boardRunId", boardRunId),
            Param("@teamId", teamId),
            Param("@instanceId", instanceId),
            Param("@userId", userId));

        if (includeRequestRegistry)
        {
            await ExecuteAsync(
                connection,
                """
                INSERT INTO agent_dispatch_request (
                    execution_request_id, team_id, source_kind, source_id, board_id, request_fingerprint, created_at)
                VALUES
                    (@trialRequestId, @teamId, 'Trial', @trialRequestId, NULL, @trialFingerprint, @trialClaimedAt),
                    (@boardRequestId, @teamId, 'BoardCard', @boardCardId, @boardId, @boardFingerprint, @boardCreatedAt)
                """,
                Param("@trialRequestId", trialRequestId),
                Param("@boardRequestId", boardRequestId),
                Param("@teamId", teamId),
                Param("@boardCardId", boardCardId),
                Param("@boardId", boardId),
                Param("@trialFingerprint", trialFingerprint),
                Param("@boardFingerprint", boardFingerprint),
                Param("@trialClaimedAt", trialClaimedAt),
                Param("@boardCreatedAt", boardCreatedAt));
        }

        await ExecuteAsync(
            connection,
            """
            INSERT INTO agent_run_dispatch (
                agent_run_id, team_id, agent_host_type, agent_instance_id, source_kind, source_id,
                board_id, execution_request_id, assignment_revision, request_fingerprint,
                dispatch_state, created_at, dispatch_deadline_at, lease_generation, lease_id,
                claim_request_id, lease_expires_at, start_granted_at, external_session_ref)
            VALUES
                (@trialRunId, @teamId, 'client', @instanceId, 'Trial', @trialRequestId,
                 NULL, @trialRequestId, NULL, @trialFingerprint,
                 'Leased', @trialClaimedAt, @deadline, 1, @trialLeaseId,
                 @trialClaimRequestId, @leaseExpiresAt, NULL, NULL),
                (@boardRunId, @teamId, 'client', @instanceId, 'BoardCard', @boardCardId,
                 @boardId, @boardRequestId, 7, @boardFingerprint,
                 'Settled', @boardCreatedAt, @deadline, 1, @boardLeaseId,
                 @boardClaimRequestId, @boardLeaseExpiry, @startGrantedAt, 'wp5-session')
            """,
            Param("@trialRunId", trialRunId),
            Param("@boardRunId", boardRunId),
            Param("@teamId", teamId),
            Param("@instanceId", instanceId),
            Param("@trialRequestId", trialRequestId),
            Param("@trialFingerprint", trialFingerprint),
            Param("@trialClaimedAt", trialClaimedAt),
            Param("@boardCreatedAt", boardCreatedAt),
            Param("@boardLeaseExpiry", boardLeaseExpiry),
            Param("@deadline", deadline),
            Param("@trialLeaseId", trialLeaseId),
            Param("@trialClaimRequestId", trialClaimRequestId),
            Param("@leaseExpiresAt", leaseExpiresAt),
            Param("@boardCardId", boardCardId),
            Param("@boardId", boardId),
            Param("@boardRequestId", boardRequestId),
            Param("@boardFingerprint", boardFingerprint),
            Param("@boardLeaseId", boardLeaseId),
            Param("@boardClaimRequestId", boardClaimRequestId),
            Param("@startGrantedAt", startGrantedAt));

        if (includeRequestRegistry)
        {
            await ExecuteAsync(
                connection,
                """
                INSERT INTO agent_dispatch_board_assignment (
                    execution_request_id, team_id, board_id, card_id, assignment_revision, dispatch_mode,
                    target_assignee_user_id, target_agent_instance_id, dispatch_deadline_at,
                    current_agent_run_id, closed_at, close_reason, created_at, updated_at)
                VALUES (
                    @boardRequestId, @teamId, @boardId, @boardCardId, 7, 'Instance',
                    @userId, @instanceId, @deadline,
                    NULL, @completedAt, 'Delivered', @boardCreatedAt, @completedAt)
                """,
                Param("@boardRequestId", boardRequestId),
                Param("@teamId", teamId),
                Param("@boardId", boardId),
                Param("@boardCardId", boardCardId),
                Param("@userId", userId),
                Param("@instanceId", instanceId),
                Param("@deadline", deadline),
                Param("@completedAt", completedAt),
                Param("@boardCreatedAt", boardCreatedAt));
        }

        if (includeTrial)
        {
            await ExecuteAsync(
                connection,
                """
                INSERT INTO agent_instance_trial (
                    execution_request_id, team_id, agent_instance_id, prompt, push_count,
                    created_at, expires_at)
                VALUES (@id, @teamId, @instanceId, @prompt, 1, @createdAt, @expiresAt)
                """,
                Param("@id", pendingTrialRequestId),
                Param("@teamId", teamId),
                Param("@instanceId", instanceId),
                Param("@prompt", trialPrompt),
                Param("@createdAt", anchor),
                Param("@expiresAt", trialExpiresAt));
        }

        await ExecuteAsync(
            connection,
            """
            INSERT INTO agent_run_dispatch_event (
                agent_run_id, event_seq, event_kind, report_id, payload_jsonb,
                created_at, requires_delivery, delivered_at)
            VALUES
                (@trialRunId, 1, 'Claimed', NULL, '{"dispatchState":"Leased","runStatus":"Queued"}',
                 @trialClaimedAt, FALSE, NULL),
                (@boardRunId, 1, 'Claimed', NULL, '{"dispatchState":"Leased","runStatus":"Queued"}',
                 @boardClaimedAt, TRUE, @boardClaimedAt + interval '1 second'),
                (@boardRunId, 2, 'StartGranted', NULL, '{"dispatchState":"StartGranted","runStatus":"Queued"}',
                 @startGrantedAt, TRUE, @startGrantedAt + interval '1 second'),
                (@boardRunId, 3, 'RunStarted', NULL, '{"dispatchState":"Started","runStatus":"Running"}',
                 @startedAt, TRUE, @startedAt + interval '1 second'),
                (@boardRunId, 4, 'ProgressReported', @progressReportId,
                 '{"dispatchState":"Started","runStatus":"Running","progress":{"message":"WP5 verification"}}',
                 @progressAt, TRUE, @progressAt + interval '1 second'),
                (@boardRunId, 5, 'Delivered', NULL,
                 '{"dispatchState":"Settled","runStatus":"Succeeded","result":{"summary":"WP5 board delivered"}}',
                 @completedAt, TRUE, @completedAt + interval '1 second')
            """,
            Param("@trialRunId", trialRunId),
            Param("@boardRunId", boardRunId),
            Param("@trialClaimedAt", trialClaimedAt),
            Param("@boardClaimedAt", boardClaimedAt),
            Param("@startGrantedAt", startGrantedAt),
            Param("@startedAt", startedAt),
            Param("@progressReportId", progressReportId),
            Param("@progressAt", progressAt),
            Param("@completedAt", completedAt));

        return new DispatchMarker(
            teamId,
            instanceId,
            credentialId,
            trialRunId,
            boardRunId,
            trialRequestId,
            boardRequestId,
            boardCardId,
            boardId,
            trialLeaseId,
            trialClaimRequestId,
            boardLeaseId,
            boardClaimRequestId,
            pendingTrialRequestId,
            progressReportId,
            bindingKey,
            trialPrompt,
            instanceTokenDigest,
            trialFingerprint,
            boardFingerprint,
            anchor,
            trialClaimedAt,
            leaseExpiresAt,
            boardCreatedAt,
            boardClaimedAt,
            boardLeaseExpiry,
            startGrantedAt,
            startedAt,
            progressAt,
            completedAt,
            trialExpiresAt,
            credentialIssuedAt,
            credentialExpiresAt,
            includeTrial);
    }

    private static async Task VerifyDispatchStateAsync(
        string connectionString,
        IdentityMarker identity,
        DispatchMarker marker)
    {
        marker.TeamId.ShouldBe(identity.TeamId);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await using (var instance = new NpgsqlCommand(
            """
            SELECT team_id, owner_user_id, agent_host_type, os, harness, binding_key, lifecycle_status
            FROM agent_instance
            WHERE id = @id
            """,
            connection))
        {
            instance.Parameters.AddWithValue("@id", marker.InstanceId);
            await using var reader = await instance.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("执行端实例升级后必须仍存在");
            reader.GetGuid(0).ShouldBe(marker.TeamId);
            reader.GetGuid(1).ShouldBe(identity.UserId);
            reader.GetString(2).ShouldBe("client");
            reader.GetString(3).ShouldBe("macos");
            reader.GetString(4).ShouldBe("metis-work");
            reader.GetString(5).ShouldBe(marker.BindingKey);
            reader.GetString(6).ShouldBe("Active");
        }

        await using (var credential = new NpgsqlCommand(
            """
            SELECT token_digest, issued_at, expires_at
            FROM agent_instance_credential
            WHERE id = @id
            """,
            connection))
        {
            credential.Parameters.AddWithValue("@id", marker.CredentialId);
            await using var reader = await credential.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("执行端凭据升级后必须仍存在");
            reader.GetFieldValue<byte[]>(0).SequenceEqual(marker.InstanceTokenDigest).ShouldBeTrue();
            reader.GetFieldValue<DateTimeOffset>(1).ShouldBe(marker.CredentialIssuedAt);
            reader.GetFieldValue<DateTimeOffset>(2).ShouldBe(marker.CredentialExpiresAt);
        }

        await using (var trialDispatch = new NpgsqlCommand(
            """
            SELECT team_id, agent_instance_id, source_kind, source_id, execution_request_id,
                   request_fingerprint, dispatch_state, lease_generation, lease_id,
                   claim_request_id, lease_expires_at, created_at
            FROM agent_run_dispatch
            WHERE agent_run_id = @id
            """,
            connection))
        {
            trialDispatch.Parameters.AddWithValue("@id", marker.TrialRunId);
            await using var reader = await trialDispatch.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("Trial 派发升级后必须仍存在");
            reader.GetGuid(0).ShouldBe(marker.TeamId);
            reader.GetGuid(1).ShouldBe(marker.InstanceId);
            reader.GetString(2).ShouldBe("Trial");
            reader.GetGuid(3).ShouldBe(marker.TrialRequestId);
            reader.GetGuid(4).ShouldBe(marker.TrialRequestId);
            reader.GetFieldValue<byte[]>(5).SequenceEqual(marker.TrialFingerprint).ShouldBeTrue();
            reader.GetString(6).ShouldBe("Leased");
            reader.GetInt64(7).ShouldBe(1);
            reader.GetGuid(8).ShouldBe(marker.TrialLeaseId);
            reader.GetGuid(9).ShouldBe(marker.TrialClaimRequestId);
            reader.GetFieldValue<DateTimeOffset>(10).ShouldBe(marker.LeaseExpiresAt);
            reader.GetFieldValue<DateTimeOffset>(11).ShouldBe(marker.TrialClaimedAt);
        }

        await using (var boardDispatch = new NpgsqlCommand(
            """
            SELECT source_kind, source_id, board_id, execution_request_id, assignment_revision,
                   request_fingerprint, dispatch_state, lease_id, claim_request_id, start_granted_at,
                   created_at, lease_expires_at, external_session_ref, lease_generation
            FROM agent_run_dispatch
            WHERE agent_run_id = @id
            """,
            connection))
        {
            boardDispatch.Parameters.AddWithValue("@id", marker.BoardRunId);
            await using var reader = await boardDispatch.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("看板派发升级后必须仍存在");
            reader.GetString(0).ShouldBe("BoardCard");
            reader.GetGuid(1).ShouldBe(marker.BoardCardId);
            reader.GetGuid(2).ShouldBe(marker.BoardId);
            reader.GetGuid(3).ShouldBe(marker.BoardRequestId);
            reader.GetInt64(4).ShouldBe(7);
            reader.GetFieldValue<byte[]>(5).SequenceEqual(marker.BoardFingerprint).ShouldBeTrue();
            reader.GetString(6).ShouldBe("Settled");
            reader.GetGuid(7).ShouldBe(marker.BoardLeaseId);
            reader.GetGuid(8).ShouldBe(marker.BoardClaimRequestId);
            reader.GetFieldValue<DateTimeOffset>(9).ShouldBe(marker.StartGrantedAt);
            reader.GetFieldValue<DateTimeOffset>(10).ShouldBe(marker.BoardCreatedAt);
            reader.GetFieldValue<DateTimeOffset>(11).ShouldBe(marker.BoardLeaseExpiry);
            reader.GetString(12).ShouldBe("wp5-session");
            reader.GetInt64(13).ShouldBe(1);
        }

        await using (var run = new NpgsqlCommand("""
            SELECT status, created_date, started_at, completed_at, result_jsonb->>'summary'
            FROM agent_run WHERE id = @id AND agent_instance_id = @instanceId
            """, connection))
        {
            run.Parameters.AddWithValue("id", marker.BoardRunId);
            run.Parameters.AddWithValue("instanceId", marker.InstanceId);
            await using var reader = await run.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue();
            reader.GetString(0).ShouldBe("Succeeded");
            reader.GetFieldValue<DateTimeOffset>(1).ShouldBe(marker.BoardCreatedAt);
            reader.GetFieldValue<DateTimeOffset>(2).ShouldBe(marker.StartedAt);
            reader.GetFieldValue<DateTimeOffset>(3).ShouldBe(marker.CompletedAt);
            reader.GetString(4).ShouldBe("WP5 board delivered");
        }

        marker.CredentialIssuedAt.ShouldBeLessThan(marker.BoardCreatedAt);
        marker.BoardCreatedAt.ShouldBeLessThan(marker.BoardClaimedAt);
        marker.CompletedAt.ShouldBeLessThan(marker.BoardLeaseExpiry);
        marker.CompletedAt.ShouldBeLessThan(marker.TrialClaimedAt);
        marker.TrialClaimedAt.ShouldBeLessThan(marker.LeaseExpiresAt);
        await VerifyDispatchEventsAsync(connection, marker.TrialRunId, [
            new(1, "Claimed", null, marker.TrialClaimedAt, false, null),
        ]);
        await VerifyDispatchEventsAsync(connection, marker.BoardRunId, [
            new(1, "Claimed", null, marker.BoardClaimedAt, true, marker.BoardClaimedAt.AddSeconds(1)),
            new(2, "StartGranted", null, marker.StartGrantedAt, true, marker.StartGrantedAt.AddSeconds(1)),
            new(3, "RunStarted", null, marker.StartedAt, true, marker.StartedAt.AddSeconds(1)),
            new(4, "ProgressReported", marker.ProgressReportId, marker.ProgressAt, true, marker.ProgressAt.AddSeconds(1)),
            new(5, "Delivered", null, marker.CompletedAt, true, marker.CompletedAt.AddSeconds(1)),
        ]);

        await using (var requiresDelivery = new NpgsqlCommand(
            """
            SELECT is_nullable, column_default
            FROM information_schema.columns
            WHERE table_schema = 'public'
              AND table_name = 'agent_run_dispatch_event'
              AND column_name = 'requires_delivery'
            """,
            connection))
        {
            await using var reader = await requiresDelivery.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("agent_run_dispatch_event.requires_delivery 必须存在");
            reader.GetString(0).ShouldBe("NO");
            reader.GetString(1).ShouldContain("true", Case.Insensitive);
        }

        if (marker.IncludeTrial)
        {
            marker.PendingTrialRequestId.ShouldNotBe(marker.TrialRequestId);
            await using var trial = new NpgsqlCommand(
                """
                SELECT team_id, agent_instance_id, prompt, push_count, created_at, expires_at,
                       NOT EXISTS (SELECT FROM agent_run_dispatch WHERE execution_request_id = @pending),
                       NOT EXISTS (SELECT FROM agent_instance_trial WHERE execution_request_id = @claimed)
                FROM agent_instance_trial
                WHERE execution_request_id = @pending
                """,
                connection);
            trial.Parameters.AddWithValue("pending", marker.PendingTrialRequestId);
            trial.Parameters.AddWithValue("claimed", marker.TrialRequestId);
            await using var reader = await trial.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("Trial 记录升级后必须仍存在");
            reader.GetGuid(0).ShouldBe(marker.TeamId);
            reader.GetGuid(1).ShouldBe(marker.InstanceId);
            reader.GetString(2).ShouldBe(marker.TrialPrompt);
            reader.GetInt32(3).ShouldBe(1);
            reader.GetFieldValue<DateTimeOffset>(4).ShouldBe(marker.Anchor);
            reader.GetFieldValue<DateTimeOffset>(5).ShouldBe(marker.TrialExpiresAt);
            reader.GetBoolean(6).ShouldBeTrue("待领 Trial 尚无派发");
            reader.GetBoolean(7).ShouldBeTrue("已领取请求应已移出待领表");
        }
    }

    private static async Task VerifyDispatchEventsAsync(
        NpgsqlConnection connection,
        Guid runId,
        IReadOnlyList<DispatchEvent> expected)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT event_seq, event_kind, report_id, created_at, requires_delivery, delivered_at
            FROM agent_run_dispatch_event
            WHERE agent_run_id = @runId
            ORDER BY event_seq
            """,
            connection);
        command.Parameters.AddWithValue("@runId", runId);
        await using var reader = await command.ExecuteReaderAsync();
        var actual = new List<DispatchEvent>();
        while (await reader.ReadAsync())
        {
            actual.Add(new DispatchEvent(
                reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetFieldValue<DateTimeOffset>(3), reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
        }

        actual.ShouldBe(expected, ignoreOrder: false);
        for (var index = 0; index < actual.Count; index++)
        {
            var current = actual[index];
            if (index > 0) current.CreatedAt.ShouldBeGreaterThan(actual[index - 1].CreatedAt);
            if (!current.RequiresDelivery) continue;
            var deliveredAt = current.DeliveredAt.ShouldNotBeNull();
            deliveredAt.ShouldBeGreaterThanOrEqualTo(current.CreatedAt);
            if (index > 0) deliveredAt.ShouldBeGreaterThan(actual[index - 1].DeliveredAt.ShouldNotBeNull());
        }
    }

    private static async Task VerifyTrialTableCreatedAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT to_regclass('agent_instance_trial') IS NOT NULL",
            connection);
        var created = (bool)(await command.ExecuteScalarAsync())!;
        created.ShouldBeTrue("B 至两个 0255 的库升级后必须新增 agent_instance_trial 表");
    }

    private static async Task<Guid> SeedHostTypeRunAsync(
        string connectionString,
        Guid teamId,
        Guid userId)
    {
        var runId = Guid.NewGuid();

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await ExecuteAsync(
            connection,
            """
            INSERT INTO agent_run (id, team_id, harness, status, created_by, last_modified_by)
            VALUES (@id, @teamId, 'codex-cli', 'Queued', @userId, @userId)
            """,
            Param("@id", runId),
            Param("@teamId", teamId),
            Param("@userId", userId));

        return runId;
    }

    private static async Task VerifyHostTypeRunAsync(
        string connectionString,
        IdentityMarker identity,
        Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT team_id, harness, status, agent_host_type, agent_instance_id,
                   agent_instance_snapshot_jsonb
            FROM agent_run
            WHERE id = @id
            """,
            connection);
        command.Parameters.AddWithValue("@id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue("0253 预置运行升级后必须仍存在");
        reader.GetGuid(0).ShouldBe(identity.TeamId);
        reader.GetString(1).ShouldBe("codex-cli");
        reader.GetString(2).ShouldBe("Queued");
        reader.GetString(3).ShouldBe("builtin");
        reader.IsDBNull(4).ShouldBeTrue();
        reader.IsDBNull(5).ShouldBeTrue();
    }

    private static async Task AssertKeyIndexesAsync(string connectionString, bool postConcurrencyMigration = false)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await AssertBoardIndexesAsync(connection);
        await AssertDispatchIndexesAsync(connection, postConcurrencyMigration);
    }

    private static async Task AssertBoardIndexesAsync(NpgsqlConnection connection)
    {
        await AssertIndexAsync(
            connection,
            "ux_board_group_team_slug",
            unique: true,
            "team_id",
            "slug",
            "deleted_date IS NULL");
        await AssertIndexAsync(
            connection,
            "ux_board_group_slug",
            unique: true,
            "group_id",
            "slug",
            "deleted_date IS NULL");
        await AssertIndexAsync(
            connection,
            "ux_board_card_number",
            unique: true,
            "board_id",
            "card_number");
        await AssertIndexAsync(
            connection,
            "ux_board_card_single_active_lease",
            unique: true,
            "card_id",
            "status",
            "'Active'");
        await AssertIndexAsync(
            connection,
            "ux_board_card_source_labels",
            unique: true,
            "team_id",
            "board_id",
            "COALESCE(source_type",
            "source_id",
            "md5",
            "deleted_date IS NULL");
    }

    private static async Task AssertDispatchIndexesAsync(string connectionString, bool postConcurrencyMigration = false)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await AssertDispatchIndexesAsync(connection, postConcurrencyMigration);
    }

    private static async Task AssertDispatchIndexesAsync(NpgsqlConnection connection, bool postConcurrencyMigration = false)
    {
        await AssertIndexAsync(
            connection,
            "ak_agent_run_team_id_agent_instance",
            unique: true,
            "team_id",
            "id",
            "agent_instance_id");
        await AssertIndexAsync(
            connection,
            "ak_agent_instance_team_id",
            unique: true,
            "team_id",
            "id");
        await AssertIndexAsync(
            connection,
            "ux_agent_instance_client_binding",
            unique: true,
            "team_id",
            "owner_user_id",
            "host_app_id",
            "binding_key",
            "'client'",
            "'Revoked'");
        await AssertIndexAsync(
            connection,
            "ux_agent_instance_cloud_target",
            unique: true,
            "team_id",
            "driver_key",
            "binding_key");
        await AssertIndexAsync(
            connection,
            "agent_instance_credential_token_digest_key",
            unique: true,
            "token_digest");
        await AssertIndexAsync(
            connection,
            "ux_repository_team_id_id",
            unique: true,
            "team_id",
            "id");
        await AssertIndexAsync(
            connection,
            "agent_instance_trial_pkey",
            unique: true,
            "execution_request_id");
        await AssertIndexAsync(
            connection,
            "ux_agent_run_dispatch_source_request",
            unique: true,
            "team_id",
            "source_kind",
            "source_id",
            "execution_request_id");
        await AssertActiveDispatchIndexesAsync(connection, postConcurrencyMigration);
        await AssertIndexAsync(
            connection,
            "ux_agent_run_dispatch_claim_request",
            unique: true,
            "team_id",
            "agent_instance_id",
            "claim_request_id");
        await AssertIndexAsync(
            connection,
            "agent_run_dispatch_event_pkey",
            unique: true,
            "agent_run_id",
            "event_seq");
        await AssertIndexAsync(
            connection,
            "ux_agent_run_dispatch_event_report",
            unique: true,
            "agent_run_id",
            "report_id");
        await AssertIndexAsync(
            connection,
            "ux_agent_run_dispatch_event_terminal",
            unique: true,
            "agent_run_id",
            "event_kind",
            "'Delivered'",
            "'ForceReleased'");
        await AssertIndexAsync(
            connection,
            "ix_agent_run_dispatch_event_undelivered",
            unique: false,
            "created_at",
            "agent_run_id",
            "event_seq",
            "requires_delivery",
            "delivered_at IS NULL");
    }

    private static async Task AssertActiveDispatchIndexesAsync(
        NpgsqlConnection connection,
        bool postConcurrencyMigration = false)
    {
        // 由同一 PostgreSQL 实例规范化期望谓词，避免依赖版本特有的类型转换及 IN 展开格式。
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, """
            CREATE TEMP TABLE expected_dispatch (LIKE public.agent_run_dispatch) ON COMMIT DROP;
            CREATE UNIQUE INDEX expected_board_card ON expected_dispatch (team_id, source_id)
                WHERE source_kind = 'BoardCard' AND dispatch_state <> 'Settled';
            CREATE UNIQUE INDEX expected_instance_slot ON expected_dispatch (team_id, agent_instance_id)
                WHERE agent_instance_id IS NOT NULL AND lease_generation > 0
                  AND dispatch_state IN ('Leased', 'StartGranted', 'Started', 'Uncertain');
            CREATE INDEX expected_instance_lookup ON expected_dispatch (team_id, agent_instance_id)
                WHERE agent_instance_id IS NOT NULL AND lease_generation > 0
                  AND dispatch_state IN ('Leased', 'StartGranted', 'Started', 'Uncertain');
            """);

        var checks = postConcurrencyMigration
            ? new[]
            {
                (Name: "ux_agent_run_dispatch_active_board_card", Expected: "pg_temp.expected_board_card", Unique: true),
                (Name: "ix_agent_run_dispatch_active_instance", Expected: "pg_temp.expected_instance_lookup", Unique: false),
            }
            : new[]
            {
                (Name: "ux_agent_run_dispatch_active_board_card", Expected: "pg_temp.expected_board_card", Unique: true),
                (Name: "ux_agent_run_dispatch_active_instance_slot", Expected: "pg_temp.expected_instance_slot", Unique: true),
            };

        if (postConcurrencyMigration)
        {
            await using var dropped = new NpgsqlCommand(
                "SELECT to_regclass('public.ux_agent_run_dispatch_active_instance_slot') IS NULL",
                connection,
                transaction);
            ((bool)(await dropped.ExecuteScalarAsync())!)
                .ShouldBeTrue("0270 升级后必须移除旧单槽唯一索引 ux_agent_run_dispatch_active_instance_slot");
        }

        foreach (var check in checks)
        {
            var name = check.Name;
            await using var command = new NpgsqlCommand("""
                SELECT actual.indisunique, actual.indisvalid, actual.indisready, actual.indislive,
                       ARRAY(SELECT pg_get_indexdef(actual.indexrelid, position, false)
                             FROM generate_series(1, actual.indnkeyatts) AS position ORDER BY position),
                       ARRAY(SELECT pg_get_indexdef(expected.indexrelid, position, false)
                             FROM generate_series(1, expected.indnkeyatts) AS position ORDER BY position),
                       pg_get_expr(actual.indpred, actual.indrelid), pg_get_expr(expected.indpred, expected.indrelid)
                FROM pg_index actual CROSS JOIN pg_index expected
                WHERE actual.indrelid = 'public.agent_run_dispatch'::regclass
                  AND actual.indexrelid = to_regclass(@actual)
                  AND expected.indexrelid = to_regclass(@expected)
                """, connection, transaction);
            command.Parameters.AddWithValue("actual", $"public.{name}");
            command.Parameters.AddWithValue("expected", check.Expected);
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue($"派发表缺少索引 {name}");
            reader.GetBoolean(0).ShouldBe(check.Unique, $"{name} 的唯一性不符合预期");
            reader.GetBoolean(1).ShouldBeTrue($"{name} 必须有效");
            reader.GetBoolean(2).ShouldBeTrue($"{name} 必须可写");
            reader.GetBoolean(3).ShouldBeTrue($"{name} 必须处于存活状态");
            reader.GetFieldValue<string[]>(4).ShouldBe(reader.GetFieldValue<string[]>(5), ignoreOrder: false,
                customMessage: $"{name} 的完整键列及顺序");
            reader.IsDBNull(6).ShouldBeFalse($"{name} 必须限定活动状态");
            reader.GetString(6).ShouldBe(reader.GetString(7), $"{name} 的完整谓词");
        }
    }

    private static async Task AssertIndexAsync(
        NpgsqlConnection connection,
        string name,
        bool unique,
        params string[] fragments)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT i.indisunique, pg_get_indexdef(i.indexrelid)
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indexrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relname = @name
            """,
            connection);
        command.Parameters.AddWithValue("@name", name);
        await using var reader = await command.ExecuteReaderAsync();

        (await reader.ReadAsync()).ShouldBeTrue($"关键索引不存在：{name}");
        reader.GetBoolean(0).ShouldBe(unique, $"索引唯一性不符合预期：{name}");
        var definition = reader.GetString(1);

        foreach (var fragment in fragments)
        {
            definition.ShouldContain(
                fragment,
                Case.Insensitive,
                $"索引 {name} 定义缺少预期片段 {fragment}：{definition}");
        }
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        string sql,
        params NpgsqlParameter[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static NpgsqlParameter Param(string name, object value) => new(name, value);

    private static byte[] Sha256Bytes(string value) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(Sha256Bytes(value)).ToLowerInvariant();

    private static DateTimeOffset WholeSecondNow()
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    private static async Task<Guid> SeedLegacyWp5DispatchedCardAsync(
        string connectionString,
        Guid teamId,
        Guid userId,
        Guid boardId)
    {
        var cardId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await ExecuteAsync(
            connection,
            """
            INSERT INTO board_card (
                id, team_id, board_id, card_number, title, status, assignee_user_id,
                dispatch_managed, current_execution_request_id, assignment_revision,
                dispatch_mode, target_assignee_user_id, dispatch_deadline_at,
                created_by, last_modified_by
            )
            VALUES (
                @cardId, @teamId, @boardId, 99, 'Legacy WP5 Dispatched Card', 'PendingDispatch', @userId,
                TRUE, @requestId, 1,
                'Member', @userId, NOW() + interval '1 hour',
                @userId, @userId
            )
            """,
            Param("@cardId", cardId),
            Param("@teamId", teamId),
            Param("@boardId", boardId),
            Param("@userId", userId),
            Param("@requestId", requestId));
        return cardId;
    }

    private static async Task VerifyLegacyWp5DispatchedCardAsync(string connectionString, Guid cardId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT c.dispatch_managed, c.current_execution_request_id, c.assignment_revision,
                   c.dispatch_mode, a.execution_request_id
            FROM board_card c
            JOIN agent_dispatch_board_assignment a ON a.execution_request_id = c.current_execution_request_id
            WHERE c.id = @cardId
            """,
            connection);
        cmd.Parameters.AddWithValue("@cardId", cardId);
        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue("双向旧版本预置的 WP5 派工卡片在升级 0267 后应完整保留");
        reader.GetBoolean(0).ShouldBeTrue();
        reader.GetInt64(2).ShouldBe(1);
        reader.GetString(3).ShouldBe("Member");
        reader.GetGuid(4).ShouldBe(reader.GetGuid(1));
    }

    private static async Task<SchemaSnapshot> CaptureSchemaSnapshotAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        var columns = new List<string>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT table_name, column_name, data_type, udt_name,
                   COALESCE(character_maximum_length::text, ''), is_nullable,
                   COALESCE(column_default, '')
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = ANY(@tables)
            ORDER BY table_name, column_name
            """, connection))
        {
            cmd.Parameters.AddWithValue("@tables", SchemaComparisonTables);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                columns.Add($"{reader.GetString(0)}.{reader.GetString(1)}|{reader.GetString(2)}|{reader.GetString(3)}|{reader.GetString(4)}|{reader.GetString(5)}|{reader.GetString(6)}");
        }

        var constraints = new List<string>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT rel.relname, con.conname, con.contype::text, pg_get_constraintdef(con.oid)
            FROM pg_constraint con
            JOIN pg_class rel ON rel.oid = con.conrelid
            JOIN pg_namespace ns ON ns.oid = rel.relnamespace
            WHERE ns.nspname = 'public' AND rel.relname = ANY(@tables)
            ORDER BY rel.relname, con.conname
            """, connection))
        {
            cmd.Parameters.AddWithValue("@tables", SchemaComparisonTables);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                constraints.Add($"{reader.GetString(0)}.{reader.GetString(1)}|{reader.GetString(2)}|{reader.GetString(3)}");
        }

        var indexes = new List<string>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT tablename, indexname, indexdef
            FROM pg_indexes
            WHERE schemaname = 'public' AND tablename = ANY(@tables)
            ORDER BY tablename, indexname
            """, connection))
        {
            cmd.Parameters.AddWithValue("@tables", SchemaComparisonTables);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                indexes.Add($"{reader.GetString(0)}.{reader.GetString(1)}|{reader.GetString(2)}");
        }

        var triggers = new List<string>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT rel.relname, trg.tgname, trg.tgenabled::text, pg_get_triggerdef(trg.oid)
            FROM pg_trigger trg
            JOIN pg_class rel ON rel.oid = trg.tgrelid
            JOIN pg_namespace ns ON ns.oid = rel.relnamespace
            WHERE ns.nspname = 'public' AND NOT trg.tgisinternal AND rel.relname = ANY(@tables)
            ORDER BY rel.relname, trg.tgname
            """, connection))
        {
            cmd.Parameters.AddWithValue("@tables", SchemaComparisonTables);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                triggers.Add($"{reader.GetString(0)}.{reader.GetString(1)}|{reader.GetString(2)}|{reader.GetString(3)}");
        }

        var functions = new List<string>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT p.proname, pg_get_functiondef(p.oid)
            FROM pg_proc p
            JOIN pg_namespace ns ON ns.oid = p.pronamespace
            WHERE ns.nspname = 'public' AND p.proname = ANY(@funcs)
            ORDER BY p.proname
            """, connection))
        {
            cmd.Parameters.AddWithValue("@funcs", SchemaComparisonFunctions);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                functions.Add($"{reader.GetString(0)}|{reader.GetString(1)}");
        }

        functions.Count.ShouldBe(SchemaComparisonFunctions.Length, "关键数据库函数必须全部存在");
        return new SchemaSnapshot(columns, constraints, indexes, triggers, functions);
    }

    private sealed record SchemaSnapshot(
        IReadOnlyList<string> Columns,
        IReadOnlyList<string> Constraints,
        IReadOnlyList<string> Indexes,
        IReadOnlyList<string> Triggers,
        IReadOnlyList<string> Functions);

    private enum ScriptOrigin
    {
        Common,
        Board,
        Dispatch,
        Integration,
        PostIntegration,
    }

    private sealed record ScriptFile(string Name, byte[] Contents, ScriptOrigin Origin);

    private sealed record IdentityMarker(Guid TeamId, Guid UserId);

    private sealed record PathMarker(
        IdentityMarker? Identity = null,
        BoardMarker? Board = null,
        DispatchMarker? Dispatch = null,
        Guid? HostTypeRunId = null)
    {
        public static PathMarker Empty { get; } = new();
    }

    private sealed record BoardMarker(
        Guid TeamId,
        Guid GroupId,
        Guid BoardId,
        Guid ActiveCardId,
        Guid DeliveredCardId,
        Guid ActiveLeaseId,
        Guid DeliveredLeaseId,
        string ActiveTokenDigest,
        string DeliveredTokenDigest,
        string DeliveredSummary,
        DateTimeOffset LeasedAt,
        DateTimeOffset HeartbeatAt,
        DateTimeOffset ExpiresAt,
        DateTimeOffset DeliveredLeaseStart,
        DateTimeOffset DeliveredHeartbeat,
        DateTimeOffset DeliveredExpiry,
        DateTimeOffset DeliveredAt);

    private sealed record DispatchEvent(long Sequence, string Kind, Guid? ReportId, DateTimeOffset CreatedAt,
        bool RequiresDelivery, DateTimeOffset? DeliveredAt);

    private sealed record DispatchMarker(
        Guid TeamId,
        Guid InstanceId,
        Guid CredentialId,
        Guid TrialRunId,
        Guid BoardRunId,
        Guid TrialRequestId,
        Guid BoardRequestId,
        Guid BoardCardId,
        Guid BoardId,
        Guid TrialLeaseId,
        Guid TrialClaimRequestId,
        Guid BoardLeaseId,
        Guid BoardClaimRequestId,
        Guid PendingTrialRequestId,
        Guid ProgressReportId,
        string BindingKey,
        string TrialPrompt,
        byte[] InstanceTokenDigest,
        byte[] TrialFingerprint,
        byte[] BoardFingerprint,
        DateTimeOffset Anchor,
        DateTimeOffset TrialClaimedAt,
        DateTimeOffset LeaseExpiresAt,
        DateTimeOffset BoardCreatedAt,
        DateTimeOffset BoardClaimedAt,
        DateTimeOffset BoardLeaseExpiry,
        DateTimeOffset StartGrantedAt,
        DateTimeOffset StartedAt,
        DateTimeOffset ProgressAt,
        DateTimeOffset CompletedAt,
        DateTimeOffset TrialExpiresAt,
        DateTimeOffset CredentialIssuedAt,
        DateTimeOffset CredentialExpiresAt,
        bool IncludeTrial);

    /// <summary>
    /// 每条路径使用独立随机库；释放时强制删除并核对 pg_database 中不存在残留。
    /// </summary>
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

            var name = $"codespace_wp5_1a01_{Guid.NewGuid():N}";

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

            await using (var terminate = new NpgsqlCommand(
                """
                SELECT pg_terminate_backend(pid)
                FROM pg_stat_activity
                WHERE datname = @name AND pid <> pg_backend_pid()
                """,
                admin))
            {
                terminate.Parameters.AddWithValue("@name", Name);
                await terminate.ExecuteNonQueryAsync();
            }

            await using (var drop = new NpgsqlCommand(
                $"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)",
                admin))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using var verify = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)",
                admin);
            verify.Parameters.AddWithValue("@name", Name);
            var exists = (bool)(await verify.ExecuteScalarAsync())!;
            exists.ShouldBeFalse($"随机测试库未清理：{Name}");
        }
    }
}
