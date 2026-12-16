using System.Text.Json;
using Autofac;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Core.Services.Workflows.Reconciliation;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.IntegrationTests.Infrastructure.Jobs;
using CodeSpace.IntegrationTests.Workflows.Infrastructure;
using CodeSpace.Messages.Commands.Workflows;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Dtos.Workflows;
using CodeSpace.Messages.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;

namespace CodeSpace.IntegrationTests.Boards;

/// <summary>
/// Real PostgreSQL integration tests covering board persistence, concurrency, pagination, search, and recovery:
/// - Reconciler PostgreSQL raw SQL excludes child runs whose parent is already terminal.
/// - Migration 0259 hashed ux_board_card_source_labels handles 32 long Unicode labels without SQLSTATE 54000 while still enforcing uniqueness.
/// - Concurrent CreateGroupAsync and CreateBoardAsync with identical names allocate distinct slugs without 500s.
/// - ListCardsAsync pushes label filtering down to PostgreSQL JSONB @> (utilizing idx_board_card_labels_gin).
/// - Direct concurrent ClaimLeaseAsync holds an explicit ScopedTransaction over FOR UPDATE SKIP LOCKED with zero 409s.
/// - Engine: board.create_card(by_label) -> flow.map parallel board.wait_card -> resume to Success AND CancelRunAsync teardown.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public class BoardPostgresHardeningTests
{
    private readonly PostgresFixture _fixture;

    public BoardPostgresHardeningTests(PostgresFixture fixture) { _fixture = fixture; }

    [Fact]
    public async Task Postgres_reconciler_skips_child_run_with_finished_parent_and_recovers_healthy_run()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();

        Guid cardId;
        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var dispatch = scope.Resolve<IBoardDispatchService>();
            var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Child parent test card",
                Labels = ["backend"],
                AssigneeUserId = userId,
            }, BoardActor.Workflow(), CancellationToken.None);
            cardId = created.Card.Id;

            var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "worker-reconciler-test",
                Labels = ["backend"],
                Scope = BoardDispatchScope.OwnerAssignedOnly,
            }, CancellationToken.None);
            await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
            {
                LeaseToken = claim.LeaseToken,
                Summary = "Delivered for reconciler test",
            }, CancellationToken.None);
        }

        // Seed: (1) a Cancelled parent + Suspended child waiting on the delivered card -> MUST BE SKIPPED;
        //       (2) a healthy top-level Suspended run waiting on the delivered card -> MUST BE RECOVERED.
        var workflowId = await SeedMinimalWorkflowAsync(teamId, userId);
        var cancelledParentId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var orphanChildId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var healthyRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var orphanWaitId = Guid.NewGuid();
        var healthyWaitId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            await db.WorkflowRun.Where(r => r.Id == cancelledParentId).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, WorkflowRunStatus.Cancelled)
                .SetProperty(r => r.CompletedAt, (DateTimeOffset?)now.AddMinutes(-2)));
            await db.WorkflowRun.Where(r => r.Id == orphanChildId).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.SourceType, WorkflowRunSourceTypes.ChildWorkflow)
                .SetProperty(r => r.ParentRunId, (Guid?)cancelledParentId)
                .SetProperty(r => r.Status, WorkflowRunStatus.Suspended));
            await db.WorkflowRun.Where(r => r.Id == healthyRunId).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, WorkflowRunStatus.Suspended));

            db.WorkflowRunWait.AddRange(
                new WorkflowRunWait
                {
                    Id = orphanWaitId,
                    RunId = orphanChildId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = cardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    PayloadJson = """{"waitFor":"Delivered"}""",
                    CreatedAt = now.AddMinutes(-3),
                },
                new WorkflowRunWait
                {
                    Id = healthyWaitId,
                    RunId = healthyRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = cardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    PayloadJson = """{"waitFor":"Delivered"}""",
                    CreatedAt = now.AddMinutes(-3),
                });
            await db.SaveChangesAsync();
        }

        // Disable AutoExecute so ResumeWaitAsync transitions the wait & run in Postgres cleanly without running external jobs.
        var jobClient = ResolveJobClient();
        jobClient.Clear();
        var prevAuto = jobClient.AutoExecute;
        jobClient.AutoExecute = false;
        try
        {
            using (var scope = _fixture.BeginScope())
            {
                var reconciler = scope.Resolve<StuckRunReconcilerService>();
                var recovered = await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
                recovered.ShouldBeGreaterThanOrEqualTo(1);
            }

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                var orphanWait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == orphanWaitId);
                var healthyWait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == healthyWaitId);

                orphanWait.Status.ShouldBe(WorkflowWaitStatuses.Pending, "child wait under a Cancelled parent must NOT be woken by the Postgres reconciler SQL");
                healthyWait.Status.ShouldBe(WorkflowWaitStatuses.Resolved, "healthy suspended run wait MUST be woken");
            }
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    [Fact]
    public async Task Hashed_source_labels_index_handles_32_long_unicode_labels_without_54000_and_still_dedupes()
    {
        var (teamId, _, boardId) = await SeedTeamAndBoardAsync();

        // 32 labels * 64 CJK runes (~192 UTF-8 bytes each) => >6,100 bytes JSONB, far beyond Postgres's 2,704-byte B-tree key limit.
        var hugeLabels = Enumerable.Range(1, BoardInputRules.MaxLabelsPerCard)
            .Select(i => $"标{i:D2}-" + new string('汉', 59))
            .ToArray();
        const string sourceId = "ISSUE-HUGE-LABELS";

        Guid firstId;
        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var first = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Huge labels card",
                Labels = hugeLabels,
                SplitMode = "single",
                SourceType = "tracker",
                SourceId = sourceId,
            }, BoardActor.Workflow(), CancellationToken.None);

            first.Deduplicated.ShouldBeFalse();
            first.Card.Labels.Count.ShouldBe(BoardInputRules.MaxLabelsPerCard);
            firstId = first.Card.Id;

            // Retrying with reversed order must deduplicate cleanly.
            var dup = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Huge labels retry",
                Labels = hugeLabels.Reverse().ToArray(),
                SplitMode = "single",
                SourceType = "tracker",
                SourceId = sourceId,
            }, BoardActor.Workflow(), CancellationToken.None);
            dup.Deduplicated.ShouldBeTrue();
            dup.Card.Id.ShouldBe(firstId);

            // Updating a second card from the same source to the identical 32 huge labels must still hit the unique index -> Conflict.
            var second = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Second card",
                Labels = ["distinct"],
                SplitMode = "single",
                SourceType = "tracker",
                SourceId = sourceId,
            }, BoardActor.Workflow(), CancellationToken.None);
            var secondCard = second.Cards.Single(c => c.Id != firstId);

            var conflict = await Should.ThrowAsync<BoardException>(() => boards.UpdateCardAsync(teamId, secondCard.Id, new UpdateBoardCardInput
            {
                Labels = hugeLabels,
            }, BoardActor.Workflow(), CancellationToken.None));
            conflict.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);
        }
    }

    [Fact]
    public async Task Concurrent_group_and_board_creation_with_identical_names_succeed_with_unique_slugs()
    {
        var (teamId, userId, _) = await SeedTeamAndBoardAsync();
        var groupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<BoardGroupSummary> CreateGroupAsync()
        {
            using var scope = _fixture.BeginScope();
            var boards = scope.Resolve<IBoardService>();
            await groupGate.Task;
            return await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Platform" }, userId, CancellationToken.None);
        }

        var groupTasks = Enumerable.Range(0, 5).Select(_ => CreateGroupAsync()).ToArray();
        groupGate.SetResult();
        var groups = await Task.WhenAll(groupTasks);

        groups.Select(g => g.Slug).Distinct(StringComparer.Ordinal).Count().ShouldBe(5);
        groups.Select(g => g.Slug).ShouldContain("platform");

        var targetGroupId = groups[0].Id;
        var boardGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<BoardSummary> CreateBoardAsync()
        {
            using var scope = _fixture.BeginScope();
            var boards = scope.Resolve<IBoardService>();
            await boardGate.Task;
            return await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = targetGroupId, Name = "Sprint" }, userId, CancellationToken.None);
        }

        var boardTasks = Enumerable.Range(0, 5).Select(_ => CreateBoardAsync()).ToArray();
        boardGate.SetResult();
        var boardsCreated = await Task.WhenAll(boardTasks);

        boardsCreated.Select(b => b.Slug).Distinct(StringComparer.Ordinal).Count().ShouldBe(5);
        boardsCreated.Select(b => b.Slug).ShouldContain("sprint");
    }

    [Fact]
    public async Task Postgres_list_cards_pushes_down_jsonb_contains_label_filter()
    {
        var (teamId, _, boardId) = await SeedTeamAndBoardAsync();

        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "FE+React", Labels = ["frontend", "react"], SplitMode = "single" }, BoardActor.Workflow(), CancellationToken.None);
            await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "FE only", Labels = ["frontend"], SplitMode = "single" }, BoardActor.Workflow(), CancellationToken.None);
            await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "BE only", Labels = ["backend"], SplitMode = "single" }, BoardActor.Workflow(), CancellationToken.None);

            var both = await boards.ListCardsAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Labels = ["REACT", " frontend "] }, CancellationToken.None);
            both.Select(c => c.Title).ShouldBe(["FE+React"]);

            var fe = await boards.ListCardsAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Labels = ["frontend"] }, CancellationToken.None);
            fe.Select(c => c.Title).OrderBy(t => t).ShouldBe(["FE only", "FE+React"]);
        }
    }

    [Fact]
    public async Task Direct_concurrent_claim_lease_uses_skip_locked_transaction_and_assigns_distinct_cards_without_conflicts()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();

        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            for (var i = 1; i <= 4; i++)
            {
                await boards.CreateCardAsync(teamId, new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = $"Concurrent task {i}",
                    Labels = ["backend"],
                }, BoardActor.Workflow(), CancellationToken.None);
            }
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Call IBoardDispatchService.ClaimLeaseAsync DIRECTLY (no MediatR TransactionalBehavior) across 6 concurrent scopes.
        // Without ScopedTransaction.OwnOrJoinAsync, FOR UPDATE SKIP LOCKED would release its lock immediately and racers would collide!
        async Task<ClaimBoardCardLeaseResult?> ClaimDirectAsync(int workerIndex)
        {
            using var scope = _fixture.BeginScope();
            var dispatch = scope.Resolve<IBoardDispatchService>();
            await gate.Task;
            return await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = $"direct-worker-{workerIndex}",
                AgentName = $"Worker {workerIndex}",
                Labels = ["backend"],
                Scope = BoardDispatchScope.TeamPool,
            }, CancellationToken.None);
        }

        var tasks = Enumerable.Range(1, 6).Select(ClaimDirectAsync).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        var claimed = results.Where(r => r != null).ToList();
        claimed.Count.ShouldBe(4, "all 4 queued cards must be claimed cleanly without any 409 concurrency conflict");
        claimed.Select(r => r!.Card.Id).Distinct().Count().ShouldBe(4, "each card must be claimed by at most one worker");
        results.Count(r => r == null).ShouldBe(2, "remaining 2 workers see empty queue");
    }

    [Fact]
    public async Task Engine_create_card_split_with_flow_map_parallel_wait_card_resumes_to_success_and_cancel_tears_down_waits()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();
        var workflowId = await CreateWorkflowAsync(teamId, userId, SplitAndMapWaitBoardDefinition(boardId));

        // ── Part 1: Full parallel delivery -> WorkflowRunStatus.Success ──
        var run1Id = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId, payloadJson: """{"sourceId":"ISSUE-ENGINE-1"}""");

        var jobClient = ResolveJobClient();
        var prevAuto = jobClient.AutoExecute;
        jobClient.Clear();
        jobClient.AutoExecute = false;

        try
        {
            await RunEngineAsync(run1Id);

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                (await db.WorkflowRun.AsNoTracking().SingleAsync(r => r.Id == run1Id)).Status.ShouldBe(WorkflowRunStatus.Suspended);
                var waits = await db.WorkflowRunWait.AsNoTracking()
                    .Where(w => w.RunId == run1Id && w.WaitKind == WorkflowWaitKinds.BoardCard && w.Status == WorkflowWaitStatuses.Pending)
                    .ToListAsync();
                waits.Count.ShouldBe(2, "flow.map must park one BoardCard wait per split card");
            }

            // Deliver both split cards via local-agent dispatch -> post-commit notifier resolves both waits and re-enqueues the run!
            for (var i = 0; i < 2; i++)
            {
                using var scope = _fixture.BeginScope();
                var dispatch = scope.Resolve<IBoardDispatchService>();
                var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
                {
                    ClientInstanceId = $"map-agent-{i}",
                    Labels = ["frontend", "backend"],
                    Scope = BoardDispatchScope.TeamPool,
                    BoardIds = [boardId],
                }, CancellationToken.None);
                claim.ShouldNotBeNull();

                await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
                {
                    LeaseToken = claim.LeaseToken,
                    Summary = $"Delivered branch {i}",
                    PrUrl = $"https://github.com/acme/repo/pull/{300 + i}",
                }, CancellationToken.None);
            }

            // Both parallel branch waits are now resolved and run1 is Enqueued; execute the resumed pass.
            await RunEngineAsync(run1Id);

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                var run1 = await db.WorkflowRun.AsNoTracking().SingleAsync(r => r.Id == run1Id);
                run1.Status.ShouldBe(WorkflowRunStatus.Success);
                var outputs = JsonDocument.Parse(run1.OutputsJson).RootElement;
                outputs.GetProperty("count").GetInt32().ShouldBe(2);
            }

            // ── Part 2: CancelRunAsync while parked on parallel BoardCard waits -> Discarded & never resurrected ──
            var run2Id = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId, payloadJson: """{"sourceId":"ISSUE-ENGINE-CANCEL"}""");
            await RunEngineAsync(run2Id);

            using (var scope = _fixture.BeginScope())
            {
                var cancel = await scope.Resolve<IWorkflowService>().CancelRunAsync(run2Id, teamId, CancellationToken.None);
                cancel.ShouldNotBeNull();
                cancel!.Cancelled.ShouldBeTrue();
                cancel.Status.ShouldBe(WorkflowRunStatus.Cancelled);
            }

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                var pending = await db.WorkflowRunWait.AsNoTracking()
                    .CountAsync(w => w.RunId == run2Id && w.Status == WorkflowWaitStatuses.Pending);
                pending.ShouldBe(0, "cancelling a run parked on board.wait_card must discard all pending BoardCard waits");
            }

            // Even if agents later deliver the cards and reconciler sweeps, the cancelled run stays Cancelled.
            for (var i = 0; i < 2; i++)
            {
                using var scope = _fixture.BeginScope();
                var dispatch = scope.Resolve<IBoardDispatchService>();
                var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
                {
                    ClientInstanceId = $"late-agent-{i}",
                    Labels = ["frontend", "backend"],
                    Scope = BoardDispatchScope.TeamPool,
                    BoardIds = [boardId],
                }, CancellationToken.None);
                claim.ShouldNotBeNull();
                await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
                {
                    LeaseToken = claim.LeaseToken,
                    Summary = "Late delivery after cancel",
                }, CancellationToken.None);
            }

            using (var scope = _fixture.BeginScope())
                await scope.Resolve<StuckRunReconcilerService>().RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                (await db.WorkflowRun.AsNoTracking().SingleAsync(r => r.Id == run2Id)).Status.ShouldBe(WorkflowRunStatus.Cancelled);
            }
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private async Task<(Guid TeamId, Guid UserId, Guid BoardId)> SeedTeamAndBoardAsync()
    {
        var (teamId, userId) = await WorkflowsTestSeed.SeedTeamAsync(_fixture);
        using var scope = _fixture.BeginScope();
        var boards = scope.Resolve<IBoardService>();
        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Hardening Group" }, userId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Hardening Board" }, userId, CancellationToken.None);
        return (teamId, userId, board.Id);
    }

    private async Task<Guid> SeedMinimalWorkflowAsync(Guid teamId, Guid userId)
    {
        var def = new WorkflowDefinition
        {
            SchemaVersion = 1,
            Nodes =
            [
                new NodeDefinition { Id = "start", TypeKey = "trigger.manual", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.EmptyJson() },
                new NodeDefinition { Id = "end", TypeKey = "builtin.terminal", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.EmptyJson() },
            ],
            Edges = [new EdgeDefinition { From = "start", To = "end" }],
        };
        return await CreateWorkflowAsync(teamId, userId, def);
    }

    private async Task<Guid> CreateWorkflowAsync(Guid teamId, Guid userId, WorkflowDefinition definition)
    {
        using var scope = _fixture.BeginScopeAs(userId, teamId, Roles.Admin);
        return await scope.Resolve<IMediator>().Send(new CreateWorkflowCommand
        {
            Name = "board-hardening-" + Guid.NewGuid().ToString("N")[..6],
            Description = null,
            Definition = definition,
            Activations = new List<WorkflowActivationInput>(),
            Enabled = true,
        });
    }

    private async Task RunEngineAsync(Guid runId)
    {
        using var scope = _fixture.BeginScope();
        await scope.Resolve<IWorkflowEngine>().ExecuteRunAsync(runId, CancellationToken.None);
    }

    private InMemoryBackgroundJobClient ResolveJobClient()
    {
        using var scope = _fixture.BeginScope();
        return scope.Resolve<InMemoryBackgroundJobClient>();
    }

    private static WorkflowDefinition SplitAndMapWaitBoardDefinition(Guid boardId) => new()
    {
        SchemaVersion = 1,
        Nodes =
        [
            new NodeDefinition { Id = "start", TypeKey = "trigger.manual", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.EmptyJson() },
            new NodeDefinition
            {
                Id = "create",
                TypeKey = "board.create_card",
                Config = WorkflowsTestSeed.EmptyJson(),
                Inputs = WorkflowsTestSeed.Json($$$"""
                    {
                      "boardId": "{{{boardId}}}",
                      "title": "Split feature",
                      "labels": ["frontend", "backend"],
                      "splitMode": "by_label",
                      "sourceType": "tracker",
                      "sourceId": "{{trigger.sourceId}}"
                    }
                    """),
            },
            new NodeDefinition
            {
                Id = "map",
                TypeKey = "flow.map",
                Config = WorkflowsTestSeed.EmptyJson(),
                Inputs = WorkflowsTestSeed.Json("""{ "items": "{{nodes.create.outputs.cards}}" }"""),
            },
            new NodeDefinition { Id = "ms", TypeKey = "flow.map_start", ParentId = "map", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.EmptyJson() },
            new NodeDefinition
            {
                Id = "wait",
                TypeKey = "board.wait_card",
                ParentId = "map",
                Config = WorkflowsTestSeed.EmptyJson(),
                Inputs = WorkflowsTestSeed.Json("""{ "cardId": "{{item.id}}", "waitFor": "Delivered" }"""),
            },
            new NodeDefinition
            {
                Id = "end",
                TypeKey = "builtin.terminal",
                Config = WorkflowsTestSeed.EmptyJson(),
                Inputs = WorkflowsTestSeed.Json("""{ "count": "{{nodes.map.outputs.count}}" }"""),
            },
        ],
        Edges =
        [
            new EdgeDefinition { From = "start", To = "create" },
            new EdgeDefinition { From = "create", To = "map" },
            new EdgeDefinition { From = "map", To = "end" },
            new EdgeDefinition { From = "ms", To = "wait" },
        ],
    };

    // ── Wait termination, delete serialization, pagination, search & validation ──

    [Fact]
    public async Task Engine_flow_try_recovers_archived_board_deleted_and_group_deleted_unbounded_waits()
    {
        var jobClient = ResolveJobClient();
        var prevAuto = jobClient.AutoExecute;
        jobClient.Clear();
        jobClient.AutoExecute = false;

        try
        {
            foreach (var scenario in new[] { "archive", "delete_board", "delete_group" })
            {
                var (teamId, userId, groupId, boardId) = await SeedTeamGroupAndBoardAsync();
                Guid cardId;
                using (var scope = _fixture.BeginScope())
                {
                    var created = await scope.Resolve<IBoardService>().CreateCardAsync(teamId, new CreateBoardCardInput
                    {
                        BoardId = boardId,
                        Title = $"Wait recovery {scenario} card",
                        Labels = ["backend"],
                    }, BoardActor.Workflow(), CancellationToken.None);
                    cardId = created.Card.Id;
                }

                var workflowId = await CreateWorkflowAsync(teamId, userId, TryWaitCardDefinition(cardId));
                var runId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);

                // 1. Park the run on an UNBOUNDED (no timeoutMinutes) board.wait_card inside flow.try.
                await RunEngineAsync(runId);

                using (var verify = _fixture.BeginScope())
                {
                    var db = verify.Resolve<CodeSpaceDbContext>();
                    (await db.WorkflowRun.AsNoTracking().SingleAsync(r => r.Id == runId)).Status.ShouldBe(WorkflowRunStatus.Suspended);
                    var wait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.RunId == runId && w.WaitKind == WorkflowWaitKinds.BoardCard);
                    wait.Status.ShouldBe(WorkflowWaitStatuses.Pending);
                    wait.WakeAt.ShouldBeNull();
                }

                // 2. Trigger archive / board delete / group delete -> live post-commit notifier resolves wait & re-enqueues run.
                using (var scope = _fixture.BeginScope())
                {
                    var boards = scope.Resolve<IBoardService>();
                    if (scenario == "archive")
                        await boards.ArchiveCardAsync(teamId, cardId, "No longer needed", BoardActor.User(userId), CancellationToken.None);
                    else if (scenario == "delete_board")
                        await boards.DeleteBoardAsync(teamId, boardId, userId, CancellationToken.None);
                    else
                        await boards.DeleteGroupAsync(teamId, groupId, userId, CancellationToken.None);
                }

                // 3. Re-execute resumed run -> board.wait_card fails -> flow.try catch branch runs to Success!
                await RunEngineAsync(runId);

                using (var verify = _fixture.BeginScope())
                {
                    var db = verify.Resolve<CodeSpaceDbContext>();
                    var run = await db.WorkflowRun.AsNoTracking().SingleAsync(r => r.Id == runId);
                    run.Status.ShouldBe(WorkflowRunStatus.Success, $"scenario={scenario} must resume and execute catch branch instead of staying Suspended");
                    var outputs = JsonDocument.Parse(run.OutputsJson).RootElement;
                    outputs.GetProperty("caught").GetString().ShouldBe("A node in the try body failed.");

                    var failedRecord = await db.WorkflowRunRecord.AsNoTracking()
                        .SingleAsync(rec => rec.RunId == runId && rec.NodeId == "wait" && rec.RecordType == WorkflowRunRecordTypes.NodeFailed);
                    var expectedPhrase = scenario switch
                    {
                        "archive" => "archived",
                        "delete_board" => "board was deleted",
                        _ => "board group was deleted",
                    };
                    (failedRecord.PayloadJson ?? string.Empty).ShouldContain(expectedPhrase);

                    var pendingWaits = await db.WorkflowRunWait.AsNoTracking()
                        .CountAsync(w => w.RunId == runId && w.Status == WorkflowWaitStatuses.Pending);
                    pendingWaits.ShouldBe(0);
                }
            }
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    [Fact]
    public async Task Postgres_reconciler_recovers_missed_archive_and_delete_waits_and_preserves_satisfied_and_cancelled()
    {
        var (teamId, userId, groupId, boardId) = await SeedTeamGroupAndBoardAsync();
        Guid board2Id;
        Guid cardArchivedId;
        Guid cardBoundedArchivedId;
        Guid cardBoardDelId;
        Guid cardSatisfiedThenArchId;
        Guid cardGroupDelId;

        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var board2 = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = groupId, Name = "Board 2" }, userId, CancellationToken.None);
            board2Id = board2.Id;

            cardArchivedId = (await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Arch unbounded" }, BoardActor.Workflow(), CancellationToken.None)).Card.Id;
            cardBoundedArchivedId = (await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Arch bounded" }, BoardActor.Workflow(), CancellationToken.None)).Card.Id;
            cardSatisfiedThenArchId = (await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Done then arch" }, BoardActor.Workflow(), CancellationToken.None)).Card.Id;
            await boards.SetCardStatusAsync(teamId, cardSatisfiedThenArchId, BoardCardStatus.Done, null, BoardActor.Workflow(), CancellationToken.None);

            cardBoardDelId = (await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board2Id, Title = "Board deleted" }, BoardActor.Workflow(), CancellationToken.None)).Card.Id;
            cardGroupDelId = (await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Group deleted" }, BoardActor.Workflow(), CancellationToken.None)).Card.Id;

            // Archive / delete BEFORE wait rows exist (simulating lost notification or race between read and wait persist).
            await boards.ArchiveCardAsync(teamId, cardArchivedId, "drop", BoardActor.User(userId), CancellationToken.None);
            await boards.ArchiveCardAsync(teamId, cardBoundedArchivedId, "drop", BoardActor.User(userId), CancellationToken.None);
            await boards.ArchiveCardAsync(teamId, cardSatisfiedThenArchId, "cleanup", BoardActor.User(userId), CancellationToken.None);
            await boards.DeleteBoardAsync(teamId, board2Id, userId, CancellationToken.None);
        }

        // Seed a separate group that we soft-delete for group_deleted reconciler recovery.
        Guid deletedGroupCardId;
        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var g2 = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G2 To Delete" }, userId, CancellationToken.None);
            var b2 = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = g2.Id, Name = "B2" }, userId, CancellationToken.None);
            deletedGroupCardId = (await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = b2.Id, Title = "Group del card" }, BoardActor.Workflow(), CancellationToken.None)).Card.Id;
            await boards.DeleteGroupAsync(teamId, g2.Id, userId, CancellationToken.None);
        }

        var workflowId = await SeedMinimalWorkflowAsync(teamId, userId);
        var now = DateTimeOffset.UtcNow;

        async Task<(Guid RunId, Guid WaitId)> SeedWaitAsync(Guid cardId, string waitFor, DateTimeOffset? wakeAt, WorkflowRunStatus status = WorkflowRunStatus.Suspended)
        {
            var rId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
            var wId = Guid.NewGuid();
            using var s = _fixture.BeginScope();
            var db = s.Resolve<CodeSpaceDbContext>();
            await db.WorkflowRun.Where(r => r.Id == rId).ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, status));
            db.WorkflowRunWait.Add(new WorkflowRunWait
            {
                Id = wId,
                RunId = rId,
                NodeId = "wait",
                IterationKey = "",
                WaitKind = WorkflowWaitKinds.BoardCard,
                Token = cardId.ToString(),
                Status = WorkflowWaitStatuses.Pending,
                WakeAt = wakeAt,
                PayloadJson = JsonSerializer.Serialize(new { waitFor }),
                CreatedAt = now.AddMinutes(-5),
            });
            await db.SaveChangesAsync();
            return (rId, wId);
        }

        var (_, wArchUnbounded) = await SeedWaitAsync(cardArchivedId, "Delivered", null);
        var (_, wArchBounded) = await SeedWaitAsync(cardBoundedArchivedId, "Delivered", now.AddHours(2));
        var (_, wSatisfied) = await SeedWaitAsync(cardSatisfiedThenArchId, "Done", null);
        var (_, wBoardDel) = await SeedWaitAsync(cardBoardDelId, "Delivered", null);
        var (_, wGroupDel) = await SeedWaitAsync(deletedGroupCardId, "Delivered", null);
        var (_, wCancelled) = await SeedWaitAsync(cardArchivedId, "Delivered", null, WorkflowRunStatus.Cancelled);

        var jobClient = ResolveJobClient();
        var prevAuto = jobClient.AutoExecute;
        jobClient.Clear();
        jobClient.AutoExecute = false;
        try
        {
            using (var scope = _fixture.BeginScope())
            {
                var recovered = await scope.Resolve<StuckRunReconcilerService>().RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
                recovered.ShouldBeGreaterThanOrEqualTo(5);
            }

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                var waits = await db.WorkflowRunWait.AsNoTracking()
                    .Where(w => new[] { wArchUnbounded, wArchBounded, wSatisfied, wBoardDel, wGroupDel, wCancelled }.Contains(w.Id))
                    .ToDictionaryAsync(w => w.Id);

                waits[wArchUnbounded].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                waits[wArchBounded].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                waits[wSatisfied].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                waits[wBoardDel].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                waits[wGroupDel].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                waits[wCancelled].Status.ShouldBe(WorkflowWaitStatuses.Pending, "Cancelled run must never be woken");

                // Inspect resume payloads stored in WorkflowRunRecord or wait PayloadJson? ResumeWaitAsync writes resume payload to wait? Check wait payloads via WorkflowRunWait/WorkflowRunRecord:
                // Actually ResumeWaitAsync stores resume payload in WorkflowRunWait.PayloadJson! Let's assert exact outcomes!
                var satisfiedDoc = JsonDocument.Parse(waits[wSatisfied].PayloadJson!).RootElement;
                BoardCardWaitPayload.TryReadTerminalError(satisfiedDoc, out _).ShouldBeFalse();
                satisfiedDoc.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
                satisfiedDoc.GetProperty("status").GetString().ShouldBe("Done");

                BoardCardWaitPayload.TryReadTerminalError(JsonDocument.Parse(waits[wArchUnbounded].PayloadJson!).RootElement, out var archErr).ShouldBeTrue();
                archErr.ShouldContain("archived");

                BoardCardWaitPayload.TryReadTerminalError(JsonDocument.Parse(waits[wArchBounded].PayloadJson!).RootElement, out var archBoundedErr).ShouldBeTrue();
                archBoundedErr.ShouldContain("archived");

                BoardCardWaitPayload.TryReadTerminalError(JsonDocument.Parse(waits[wBoardDel].PayloadJson!).RootElement, out var boardDelErr).ShouldBeTrue();
                boardDelErr.ShouldContain("board was deleted");

                BoardCardWaitPayload.TryReadTerminalError(JsonDocument.Parse(waits[wGroupDel].PayloadJson!).RootElement, out var groupDelErr).ShouldBeTrue();
                groupDelErr.ShouldContain("board group was deleted");
            }

            // Second sweep must be completely idempotent (0 recovered for these waits).
            using (var scope = _fixture.BeginScope())
            {
                var recoveredAgain = await scope.Resolve<StuckRunReconcilerService>().RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
                recoveredAgain.ShouldBe(0);
            }
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    [Fact]
    public async Task Postgres_create_card_and_delete_board_serialize_deterministically_without_orphan_cards()
    {
        // ── Case 1: CreateCardAsync (NO SourceId, direct call) paused before SaveChanges while DeleteBoardAsync runs ──
        {
            var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();
            var createPause = new PauseOnSaveChangesInterceptor(ctx => ctx.ChangeTracker.Entries<BoardCard>().Any(e => e.State == EntityState.Added));

            await using var createDb = CreateInterceptedDb(createPause);
            var createService = CreateDirectBoardService(createDb);

            var createTask = Task.Run(() => createService.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "No-sourceId direct race card",
            }, BoardActor.Workflow(), CancellationToken.None));

            await createPause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Start DeleteBoardAsync on a second independent context -> MUST block deterministically on Postgres board row lock!
            var deleteTask = Task.Run(async () =>
            {
                using var scope = _fixture.BeginScope();
                await scope.Resolve<IBoardService>().DeleteBoardAsync(teamId, boardId, userId, CancellationToken.None);
            });

            await WaitUntilPostgresRowLockWaiterAsync(_fixture.ConnectionString, CancellationToken.None);
            deleteTask.IsCompleted.ShouldBeFalse("DeleteBoardAsync must wait on board lock while CreateCardAsync is mid-transaction");

            // Release CreateCardAsync -> commits first -> DeleteBoardAsync unblocks and MUST see & archive the newly created card!
            createPause.Release.SetResult();
            var created = await createTask.WaitAsync(TimeSpan.FromSeconds(10));
            await deleteTask.WaitAsync(TimeSpan.FromSeconds(10));

            using var verify = _fixture.BeginScope();
            var db = verify.Resolve<CodeSpaceDbContext>();
            var board = await db.Board.AsNoTracking().SingleAsync(b => b.Id == boardId);
            var card = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == created.Card.Id);
            board.DeletedDate.ShouldNotBeNull();
            card.ArchivedAt.ShouldNotBeNull("card committed before DeleteBoardAsync must be retired/archived by DeleteBoardAsync");
            (await verify.Resolve<IBoardService>().GetCardAsync(teamId, created.Card.Id, CancellationToken.None)).ShouldBeNull();
        }

        // ── Case 2: DeleteBoardAsync paused before SaveChanges while CreateCardAsync (NO SourceId) runs ──
        {
            var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();
            var deletePause = new PauseOnSaveChangesInterceptor(ctx => ctx.ChangeTracker.Entries<Board>().Any(e => e.State == EntityState.Modified && e.Entity.DeletedDate != null));

            await using var deleteDb = CreateInterceptedDb(deletePause);
            var deleteService = CreateDirectBoardService(deleteDb);

            var deleteTask = Task.Run(() => deleteService.DeleteBoardAsync(teamId, boardId, userId, CancellationToken.None));
            await deletePause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var createTask = Task.Run(async () =>
            {
                using var scope = _fixture.BeginScope();
                return await scope.Resolve<IBoardService>().CreateCardAsync(teamId, new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = "Late create after delete started",
                }, BoardActor.Workflow(), CancellationToken.None);
            });

            await WaitUntilPostgresRowLockWaiterAsync(_fixture.ConnectionString, CancellationToken.None);
            createTask.IsCompleted.ShouldBeFalse("CreateCardAsync must wait on board lock while DeleteBoardAsync is mid-transaction");

            deletePause.Release.SetResult();
            await deleteTask.WaitAsync(TimeSpan.FromSeconds(10));

            var ex = await Should.ThrowAsync<BoardException>(async () => await createTask.WaitAsync(TimeSpan.FromSeconds(10)));
            ex.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.NotFound);

            using var verify = _fixture.BeginScope();
            var db = verify.Resolve<CodeSpaceDbContext>();
            (await db.BoardCard.AsNoTracking().CountAsync(c => c.BoardId == boardId)).ShouldBe(0);
        }

        // ── Case 3: CreateCardAsync (NO SourceId) inside an AMBIENT transaction vs DeleteBoardAsync ──
        {
            var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();
            var createPause = new PauseOnSaveChangesInterceptor(ctx => ctx.ChangeTracker.Entries<BoardCard>().Any(e => e.State == EntityState.Added));

            await using var ambientDb = CreateInterceptedDb(createPause);
            var ambientService = CreateDirectBoardService(ambientDb);

            var ambientTask = Task.Run(async () =>
            {
                await using var outerTx = await ambientDb.Database.BeginTransactionAsync(CancellationToken.None);
                var result = await ambientService.CreateCardAsync(teamId, new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = "Ambient tx card",
                }, BoardActor.Workflow(), CancellationToken.None);
                await outerTx.CommitAsync(CancellationToken.None);
                return result;
            });

            await createPause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var deleteTask = Task.Run(async () =>
            {
                using var scope = _fixture.BeginScope();
                await scope.Resolve<IBoardService>().DeleteBoardAsync(teamId, boardId, userId, CancellationToken.None);
            });

            await WaitUntilPostgresRowLockWaiterAsync(_fixture.ConnectionString, CancellationToken.None);
            deleteTask.IsCompleted.ShouldBeFalse();

            createPause.Release.SetResult();
            var created = await ambientTask.WaitAsync(TimeSpan.FromSeconds(10));
            await deleteTask.WaitAsync(TimeSpan.FromSeconds(10));

            using var verify = _fixture.BeginScope();
            var card = await verify.Resolve<CodeSpaceDbContext>().BoardCard.AsNoTracking().SingleAsync(c => c.Id == created.Card.Id);
            card.ArchivedAt.ShouldNotBeNull("ambient-tx card committed before DeleteBoardAsync must be retired cleanly");
        }

        // ── Case 4: CreateCardAsync WITH SourceId vs DeleteBoardAsync ──
        {
            var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();
            var createPause = new PauseOnSaveChangesInterceptor(ctx => ctx.ChangeTracker.Entries<BoardCard>().Any(e => e.State == EntityState.Added));

            await using var createDb = CreateInterceptedDb(createPause);
            var createService = CreateDirectBoardService(createDb);

            var createTask = Task.Run(() => createService.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "SourceId race card",
                SourceType = "tracker",
                SourceId = "ISSUE-RACE-1",
                Labels = ["frontend", "backend"],
            }, BoardActor.Workflow(), CancellationToken.None));

            await createPause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var deleteTask = Task.Run(async () =>
            {
                using var scope = _fixture.BeginScope();
                await scope.Resolve<IBoardService>().DeleteBoardAsync(teamId, boardId, userId, CancellationToken.None);
            });

            await WaitUntilPostgresRowLockWaiterAsync(_fixture.ConnectionString, CancellationToken.None);
            createPause.Release.SetResult();

            var created = await createTask.WaitAsync(TimeSpan.FromSeconds(10));
            await deleteTask.WaitAsync(TimeSpan.FromSeconds(10));

            using var verify = _fixture.BeginScope();
            var cards = await verify.Resolve<CodeSpaceDbContext>().BoardCard.AsNoTracking()
                .Where(c => c.BoardId == boardId)
                .ToListAsync();
            cards.Count.ShouldBe(2);
            cards.ShouldAllBe(c => c.ArchivedAt != null);
        }

        // ── Case 5: Adjacent checks — CreateCard vs DeleteGroup AND CreateBoard vs DeleteGroup ──
        {
            var (teamId, userId, groupId, boardId) = await SeedTeamGroupAndBoardAsync();
            var cardPause = new PauseOnSaveChangesInterceptor(ctx => ctx.ChangeTracker.Entries<BoardCard>().Any(e => e.State == EntityState.Added));
            await using var createDb = CreateInterceptedDb(cardPause);
            var createService = CreateDirectBoardService(createDb);

            var createCardTask = Task.Run(() => createService.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Card vs DeleteGroup",
            }, BoardActor.Workflow(), CancellationToken.None));
            await cardPause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var deleteGroupTask = Task.Run(async () =>
            {
                using var scope = _fixture.BeginScope();
                await scope.Resolve<IBoardService>().DeleteGroupAsync(teamId, groupId, userId, CancellationToken.None);
            });

            await WaitUntilPostgresRowLockWaiterAsync(_fixture.ConnectionString, CancellationToken.None);
            deleteGroupTask.IsCompleted.ShouldBeFalse();

            cardPause.Release.SetResult();
            var created = await createCardTask.WaitAsync(TimeSpan.FromSeconds(10));
            await deleteGroupTask.WaitAsync(TimeSpan.FromSeconds(10));

            using var verify = _fixture.BeginScope();
            var card = await verify.Resolve<CodeSpaceDbContext>().BoardCard.AsNoTracking().SingleAsync(c => c.Id == created.Card.Id);
            card.ArchivedAt.ShouldNotBeNull("card committed before DeleteGroupAsync must be archived when group deletes");
        }
        {
            var (teamId, userId, groupId, _) = await SeedTeamGroupAndBoardAsync();
            var boardPause = new PauseOnSaveChangesInterceptor(ctx => ctx.ChangeTracker.Entries<Board>().Any(e => e.State == EntityState.Added));
            await using var createDb = CreateInterceptedDb(boardPause);
            var createService = CreateDirectBoardService(createDb);

            var createBoardTask = Task.Run(() => createService.CreateBoardAsync(teamId, new CreateBoardInput
            {
                GroupId = groupId,
                Name = "Board vs DeleteGroup",
            }, userId, CancellationToken.None));
            await boardPause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var deleteGroupTask = Task.Run(async () =>
            {
                using var scope = _fixture.BeginScope();
                await scope.Resolve<IBoardService>().DeleteGroupAsync(teamId, groupId, userId, CancellationToken.None);
            });

            await WaitUntilPostgresRowLockWaiterAsync(_fixture.ConnectionString, CancellationToken.None);
            deleteGroupTask.IsCompleted.ShouldBeFalse();

            boardPause.Release.SetResult();
            var createdBoard = await createBoardTask.WaitAsync(TimeSpan.FromSeconds(10));
            await deleteGroupTask.WaitAsync(TimeSpan.FromSeconds(10));

            using var verify = _fixture.BeginScope();
            var db = verify.Resolve<CodeSpaceDbContext>();
            var boardRow = await db.Board.AsNoTracking().SingleAsync(b => b.Id == createdBoard.Id);
            boardRow.DeletedDate.ShouldNotBeNull("board committed before DeleteGroupAsync must also be soft-deleted");
        }
    }

    [Fact]
    public async Task Postgres_501_cards_pagination_stable_ties_filters_and_team_isolation()
    {
        var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();
        var (otherTeamId, _, _, otherBoardId) = await SeedTeamGroupAndBoardAsync();

        var baseTime = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
        var oldestPendingId = Guid.NewGuid();
        var tieTime = baseTime.AddMinutes(300);
        var tieIds = new HashSet<Guid>();
        var archivedId = Guid.NewGuid();

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();

            // 1 oldest PendingDispatch card (#1)
            db.BoardCard.Add(new BoardCard
            {
                Id = oldestPendingId,
                TeamId = teamId,
                BoardId = boardId,
                CardNumber = 1,
                Title = "Sole oldest pending needle",
                DescriptionMd = "",
                Status = BoardCardStatus.PendingDispatch,
                CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                LabelsJson = """["frontend","urgent"]""",
                SourceId = "NEEDLE-001",
                PrUrl = "https://github.com/acme/repo/pull/1",
                CreatedDate = baseTime,
                CreatedBy = userId,
                LastModifiedDate = baseTime,
                LastModifiedBy = userId,
            });

            // 500 newer Done cards (#2..#501), including 10 cards with IDENTICAL CreatedDate to verify (created_date DESC, id DESC) stability.
            for (var i = 2; i <= 501; i++)
            {
                var id = Guid.NewGuid();
                var created = i is >= 250 and < 260 ? tieTime : baseTime.AddSeconds(i);
                if (i is >= 250 and < 260) tieIds.Add(id);

                db.BoardCard.Add(new BoardCard
                {
                    Id = id,
                    TeamId = teamId,
                    BoardId = boardId,
                    CardNumber = i,
                    Title = $"Done bulk card {i}",
                    DescriptionMd = "",
                    Status = BoardCardStatus.Done,
                    CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                    LabelsJson = i % 2 == 0 ? """["backend"]""" : """["qa"]""",
                    SourceId = $"BULK-{i}",
                    CreatedDate = created,
                    CreatedBy = userId,
                    LastModifiedDate = created,
                    LastModifiedBy = userId,
                });
            }

            // 1 archived card on same board (excluded unless IncludeArchived=true)
            db.BoardCard.Add(new BoardCard
            {
                Id = archivedId,
                TeamId = teamId,
                BoardId = boardId,
                CardNumber = 502,
                Title = "Archived card",
                DescriptionMd = "",
                Status = BoardCardStatus.PendingDispatch,
                CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                LabelsJson = """["frontend"]""",
                ArchivedAt = baseTime.AddHours(1),
                CreatedDate = baseTime.AddHours(1),
                CreatedBy = userId,
                LastModifiedDate = baseTime.AddHours(1),
                LastModifiedBy = userId,
            });

            // 1 cross-team card that must NEVER leak into teamId queries.
            db.BoardCard.Add(new BoardCard
            {
                Id = Guid.NewGuid(),
                TeamId = otherTeamId,
                BoardId = otherBoardId,
                CardNumber = 1,
                Title = "Sole oldest pending needle",
                DescriptionMd = "",
                Status = BoardCardStatus.PendingDispatch,
                CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                LabelsJson = """["frontend"]""",
                SourceId = "NEEDLE-001",
                CreatedDate = baseTime.AddHours(2),
                CreatedBy = userId,
                LastModifiedDate = baseTime.AddHours(2),
                LastModifiedBy = userId,
            });

            await db.SaveChangesAsync();
        }

        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();

            // 1. Page through all 501 live cards with limit=500 -> page 1 (500, hasMore=true) + page 2 (1 = oldestPendingId, hasMore=false).
            var page1 = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Limit = 500 }, CancellationToken.None);
            page1.Items.Count.ShouldBe(500);
            page1.HasMore.ShouldBeTrue();
            page1.NextCursor.ShouldNotBeNullOrWhiteSpace();
            page1.Items.Any(c => c.Id == oldestPendingId).ShouldBeFalse();

            var page2 = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Cursor = page1.NextCursor, Limit = 500 }, CancellationToken.None);
            page2.Items.Count.ShouldBe(1);
            page2.HasMore.ShouldBeFalse();
            page2.NextCursor.ShouldBeNull();
            page2.Items[0].Id.ShouldBe(oldestPendingId);
            page2.Items[0].Status.ShouldBe(BoardCardStatus.PendingDispatch);

            var all501 = page1.Items.Concat(page2.Items).Select(c => c.Id).ToList();
            all501.Distinct().Count().ShouldBe(501);
            all501.ShouldNotContain(archivedId);

            // 2. Small page size across identical CreatedDate ties -> zero duplicates or skips!
            var walked = new List<Guid>();
            string? cur = null;
            do
            {
                var p = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Cursor = cur, Limit = 120 }, CancellationToken.None);
                walked.AddRange(p.Items.Select(c => c.Id));
                cur = p.NextCursor;
            } while (cur != null);
            walked.Count.ShouldBe(501);
            walked.Distinct().Count().ShouldBe(501);
            tieIds.All(walked.Contains).ShouldBeTrue();

            // 3. Direct status / search / sourceId / prUrl / label / includeArchived / team filters surface the sole pending card on page 1!
            (await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Status = BoardCardStatus.PendingDispatch }, CancellationToken.None))
                .Items.Select(c => c.Id).ShouldBe([oldestPendingId]);

            (await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Search = "needle" }, CancellationToken.None))
                .Items.Select(c => c.Id).ShouldBe([oldestPendingId]);

            (await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Search = "#1" }, CancellationToken.None))
                .Items.ShouldContain(c => c.Id == oldestPendingId);

            (await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, SourceId = "NEEDLE-001" }, CancellationToken.None))
                .Items.Select(c => c.Id).ShouldBe([oldestPendingId]);

            (await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, PrUrl = "https://github.com/acme/repo/pull/1" }, CancellationToken.None))
                .Items.Select(c => c.Id).ShouldBe([oldestPendingId]);

            // Labels AND vs MatchAnyLabel OR on Postgres JSONB:
            (await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Labels = ["frontend", "urgent"] }, CancellationToken.None))
                .Items.Select(c => c.Id).ShouldBe([oldestPendingId]);
            var anyPage = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Labels = ["frontend", "backend"], MatchAnyLabel = true, Limit = 500 }, CancellationToken.None);
            anyPage.Items.ShouldContain(c => c.Id == oldestPendingId);
            anyPage.Items.ShouldContain(c => c.Labels.Contains("backend"));

            // IncludeArchived=true surfaces archivedId too:
            var withArchived = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Status = BoardCardStatus.PendingDispatch, IncludeArchived = true }, CancellationToken.None);
            withArchived.Items.Select(c => c.Id).OrderBy(x => x).ShouldBe(new[] { oldestPendingId, archivedId }.OrderBy(x => x));

            // Team isolation: teamId search across all boards never sees otherTeamId's identical card.
            var teamWide = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { SourceId = "NEEDLE-001" }, CancellationToken.None);
            teamWide.Items.Select(c => c.Id).ShouldBe([oldestPendingId]);
        }
    }

    [Fact]
    public async Task Postgres_search_matches_label_substrings_unicode_special_chars_and_card_number_substrings_across_pages()
    {
        var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();
        var (otherTeamId, _, _, otherBoardId) = await SeedTeamGroupAndBoardAsync();

        var baseTime = new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero);
        var oldestFrontendId = Guid.NewGuid();
        var specialLabelId = Guid.NewGuid();
        var archivedBackendId = Guid.NewGuid();
        var olderMatchIds = new List<Guid> { oldestFrontendId };

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();

            // Oldest card #1 has Title="A task", Labels=["frontend"], no SourceId, buried behind >1 page of newer cards.
            db.BoardCard.Add(new BoardCard
            {
                Id = oldestFrontendId,
                TeamId = teamId,
                BoardId = boardId,
                CardNumber = 1,
                Title = "A task",
                DescriptionMd = "",
                Status = BoardCardStatus.PendingDispatch,
                CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                LabelsJson = """["frontend"]""",
                CreatedDate = baseTime,
                CreatedBy = userId,
                LastModifiedDate = baseTime,
                LastModifiedBy = userId,
            });

            // Card #12: Chinese + literal %, _, \ in labels.
            db.BoardCard.Add(new BoardCard
            {
                Id = specialLabelId,
                TeamId = teamId,
                BoardId = boardId,
                CardNumber = 12,
                Title = "Plain alpha",
                DescriptionMd = "",
                Status = BoardCardStatus.Done,
                CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                LabelsJson = JsonSerializer.Serialize(new[] { "100%_a\\b", "前端核心" }),
                CreatedDate = baseTime.AddSeconds(12),
                CreatedBy = userId,
                LastModifiedDate = baseTime.AddSeconds(12),
                LastModifiedBy = userId,
            });

            // Card #13: Archived card with label "backend" (matches "end" only when IncludeArchived=true).
            db.BoardCard.Add(new BoardCard
            {
                Id = archivedBackendId,
                TeamId = teamId,
                BoardId = boardId,
                CardNumber = 13,
                Title = "Archived item",
                DescriptionMd = "",
                Status = BoardCardStatus.Done,
                CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                LabelsJson = """["backend"]""",
                ArchivedAt = baseTime.AddSeconds(13),
                CreatedDate = baseTime.AddSeconds(13),
                CreatedBy = userId,
                LastModifiedDate = baseTime.AddSeconds(13),
                LastModifiedBy = userId,
            });

            // 15 newer filler cards (#14..#28), some also carrying "frontend-v2" to test multi-page search continuation.
            for (var i = 14; i <= 28; i++)
            {
                var id = Guid.NewGuid();
                var isFront = i is 14 or 15 or 16 or 17;
                if (isFront) olderMatchIds.Add(id);

                db.BoardCard.Add(new BoardCard
                {
                    Id = id,
                    TeamId = teamId,
                    BoardId = boardId,
                    CardNumber = i,
                    Title = $"Filler item {i}",
                    DescriptionMd = "",
                    Status = BoardCardStatus.Done,
                    CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                    LabelsJson = isFront ? """["frontend-v2"]""" : """["ops"]""",
                    CreatedDate = baseTime.AddSeconds(i),
                    CreatedBy = userId,
                    LastModifiedDate = baseTime.AddSeconds(i),
                    LastModifiedBy = userId,
                });
            }

            // Cross-team card with label "frontend" (must never leak into teamId search).
            db.BoardCard.Add(new BoardCard
            {
                Id = Guid.NewGuid(),
                TeamId = otherTeamId,
                BoardId = otherBoardId,
                CardNumber = 1,
                Title = "A task",
                DescriptionMd = "",
                Status = BoardCardStatus.PendingDispatch,
                CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                LabelsJson = """["frontend"]""",
                CreatedDate = baseTime.AddHours(1),
                CreatedBy = userId,
                LastModifiedDate = baseTime.AddHours(1),
                LastModifiedBy = userId,
            });

            await db.SaveChangesAsync();
        }

        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();

            // 1. Substring label search ("front", "FRONT", "end", "frontend") matches before pagination across pages!
            var walkedFront = new List<Guid>();
            string? cur = null;
            do
            {
                var page = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter
                {
                    BoardId = boardId,
                    Search = "front",
                    Cursor = cur,
                    Limit = 2,
                }, CancellationToken.None);
                walkedFront.AddRange(page.Items.Select(c => c.Id));
                cur = page.NextCursor;
            } while (cur != null);
            walkedFront.Count.ShouldBe(olderMatchIds.Count);
            walkedFront.Distinct().Count().ShouldBe(olderMatchIds.Count);
            walkedFront.ShouldContain(oldestFrontendId);

            // Case-insensitive + suffix + full label match on oldest #1 (status PendingDispatch filters out #14..#17 Done).
            foreach (var q in new[] { "front", "FRONT", "end", "frontend" })
            {
                var p = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter
                {
                    BoardId = boardId,
                    Status = BoardCardStatus.PendingDispatch,
                    Search = q,
                    Limit = 5,
                }, CancellationToken.None);
                p.Items.Select(c => c.Id).ShouldBe([oldestFrontendId], $"Postgres search '{q}' must hit oldest card with label 'frontend'");
            }

            // 2. IncludeArchived=true surfaces archived #13 ("backend") when searching "end".
            var endWithArchived = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter
            {
                BoardId = boardId,
                Search = "end",
                IncludeArchived = true,
                Limit = 50,
            }, CancellationToken.None);
            endWithArchived.Items.ShouldContain(c => c.Id == archivedBackendId);
            endWithArchived.Items.ShouldContain(c => c.Id == oldestFrontendId);

            // 3. Chinese + literal %, _, \ in labels (wildcard characters MUST be escaped, never matching unrelated cards).
            foreach (var q in new[] { "前端", "核心", "%", "_", "\\", "a\\b" })
            {
                var p = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter
                {
                    BoardId = boardId,
                    Search = q,
                    Limit = 50,
                }, CancellationToken.None);
                p.Items.Select(c => c.Id).ShouldBe([specialLabelId], $"Postgres search '{q}' must match only the card with literal special/Unicode label");
            }

            // 4. JSON array punctuation must NOT falsely match labels_jsonb syntax.
            foreach (var q in new[] { "\"", "[", "]", "," })
            {
                var p = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter
                {
                    BoardId = boardId,
                    Search = q,
                    Limit = 50,
                }, CancellationToken.None);
                p.Items.ShouldBeEmpty($"Postgres search '{q}' must not match JSON array formatting");
            }

            // 5. Explicit Labels filter retains exact label match semantics ("front" must NOT match "frontend").
            (await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Labels = ["front"] }, CancellationToken.None))
                .Items.ShouldBeEmpty();
            (await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Labels = ["frontend"] }, CancellationToken.None))
                .Items.Select(c => c.Id).ShouldBe([oldestFrontendId]);

            // 6. Card-number substring search matches "#1" -> #1, #12, #14..#19 across pages (same as client `#${cardNumber}.includes(q)`).
            var hashOne = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, Search = "#1", Limit = 50 }, CancellationToken.None);
            hashOne.Items.Select(c => c.CardNumber).ShouldContain(1);
            hashOne.Items.Select(c => c.CardNumber).ShouldContain(12);
            hashOne.Items.Select(c => c.CardNumber).ShouldContain(19);
            hashOne.Items.Select(c => c.CardNumber).ShouldNotContain(20);

            // 7. Team-wide search (no BoardId) respects Team isolation.
            var teamWide = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { Search = "front", Limit = 50 }, CancellationToken.None);
            teamWide.Items.ShouldAllBe(c => c.TeamId == teamId);
            teamWide.Items.Count.ShouldBe(olderMatchIds.Count);
        }
    }

    [Fact]
    public async Task Postgres_identical_created_date_crosses_real_page_boundaries_without_duplicates_or_skips()
    {
        var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();
        var exactTimestamp = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        // Include explicit UUID boundary values alongside random UUIDs all sharing the exact same CreatedDate.
        var ids = new List<Guid>
        {
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"),
            Guid.Parse("7fffffff-ffff-ffff-ffff-ffffffffffff"),
            Guid.Parse("80000000-0000-0000-0000-000000000000"),
        };
        while (ids.Count < 17) ids.Add(Guid.NewGuid());

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            for (var i = 0; i < ids.Count; i++)
            {
                db.BoardCard.Add(new BoardCard
                {
                    Id = ids[i],
                    TeamId = teamId,
                    BoardId = boardId,
                    CardNumber = i + 1,
                    Title = $"Tie card {i + 1}",
                    DescriptionMd = "",
                    Status = BoardCardStatus.PendingDispatch,
                    CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                    LabelsJson = "[]",
                    CreatedDate = exactTimestamp,
                    CreatedBy = userId,
                    LastModifiedDate = exactTimestamp,
                    LastModifiedBy = userId,
                });
            }
            await db.SaveChangesAsync();
        }

        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            IReadOnlyList<Guid>? baselineOrder = null;

            foreach (var pageSize in new[] { 1, 2, 3, 5 })
            {
                var walked = new List<Guid>();
                string? cur = null;
                do
                {
                    var page = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter
                    {
                        BoardId = boardId,
                        Cursor = cur,
                        Limit = pageSize,
                    }, CancellationToken.None);
                    walked.AddRange(page.Items.Select(c => c.Id));
                    cur = page.NextCursor;
                    page.HasMore.ShouldBe(cur != null);
                } while (cur != null);

                walked.Count.ShouldBe(17, $"pageSize={pageSize} must walk all 17 tied cards");
                walked.Distinct().Count().ShouldBe(17, $"pageSize={pageSize} must produce zero duplicates");
                baselineOrder ??= walked;
                walked.ShouldBe(baselineOrder, $"pageSize={pageSize} must preserve identical deterministic order across real page boundaries");
            }
        }
    }

    [Fact]
    public async Task Postgres_reconciler_terminates_invalid_wait_condition_without_starving_healthy_waits()
    {
        var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();
        Guid cardId;
        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            cardId = (await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Invalid wait condition card" }, BoardActor.Workflow(), CancellationToken.None)).Card.Id;
            await boards.SetCardStatusAsync(teamId, cardId, BoardCardStatus.Done, null, BoardActor.Workflow(), CancellationToken.None);
        }

        var workflowId = await SeedMinimalWorkflowAsync(teamId, userId);
        var invalidRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var healthyRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var invalidWaitId = Guid.NewGuid();
        var healthyWaitId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            await db.WorkflowRun.Where(r => r.Id == invalidRunId || r.Id == healthyRunId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, WorkflowRunStatus.Suspended));

            db.WorkflowRunWait.AddRange(
                new WorkflowRunWait
                {
                    Id = invalidWaitId,
                    RunId = invalidRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = cardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    PayloadJson = """{"waitFor":"999"}""",
                    CreatedAt = now.AddMinutes(-10), // Older than healthy wait!
                },
                new WorkflowRunWait
                {
                    Id = healthyWaitId,
                    RunId = healthyRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = cardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    PayloadJson = """{"waitFor":"Done"}""",
                    CreatedAt = now.AddMinutes(-5),
                });
            await db.SaveChangesAsync();
        }

        var jobClient = ResolveJobClient();
        var prevAuto = jobClient.AutoExecute;
        jobClient.Clear();
        jobClient.AutoExecute = false;
        try
        {
            using (var scope = _fixture.BeginScope())
            {
                var recovered = await scope.Resolve<StuckRunReconcilerService>().RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
                recovered.ShouldBeGreaterThanOrEqualTo(2);
            }

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                var invalidWait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == invalidWaitId);
                var healthyWait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == healthyWaitId);

                invalidWait.Status.ShouldBe(WorkflowWaitStatuses.Resolved, "invalid waitFor='999' wait must be resolved terminally so it never clogs reconciler batches");
                BoardCardWaitPayload.TryReadTerminalError(JsonDocument.Parse(invalidWait.PayloadJson!).RootElement, out var errMsg).ShouldBeTrue();
                errMsg.ShouldContain("999");

                healthyWait.Status.ShouldBe(WorkflowWaitStatuses.Resolved, "healthy wait must still be recovered cleanly");
                BoardCardWaitPayload.TryReadTerminalError(JsonDocument.Parse(healthyWait.PayloadJson!).RootElement, out _).ShouldBeFalse();
            }

            using (var scope = _fixture.BeginScope())
                (await scope.Resolve<StuckRunReconcilerService>().RecoverStrandedBoardCardWaitsAsync(CancellationToken.None)).ShouldBe(0);
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    // ── Test helpers ───────────────────────────────────────────────────────────

    private async Task<(Guid TeamId, Guid UserId, Guid GroupId, Guid BoardId)> SeedTeamGroupAndBoardAsync()
    {
        var (teamId, userId) = await WorkflowsTestSeed.SeedTeamAsync(_fixture);
        using var scope = _fixture.BeginScope();
        var boards = scope.Resolve<IBoardService>();
        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Hardening Group" }, userId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Hardening Board" }, userId, CancellationToken.None);
        return (teamId, userId, group.Id, board.Id);
    }

    private CodeSpaceDbContext CreateInterceptedDb(IInterceptor interceptor)
    {
        var options = new DbContextOptionsBuilder<CodeSpaceDbContext>()
            .UseNpgsql(_fixture.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(interceptor)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning))
            .Options;
        return new CodeSpaceDbContext(options);
    }

    private static BoardService CreateDirectBoardService(CodeSpaceDbContext db) =>
        new(db, new NoopBoardCardWaitNotifier(), new PostCommitActions(db, NullLogger<PostCommitActions>.Instance), NullLogger<BoardService>.Instance);

    private static async Task WaitUntilPostgresRowLockWaiterAsync(string connectionString, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(deadline.Token);

        while (!deadline.IsCancellationRequested)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*)
                FROM pg_stat_activity
                WHERE datname = current_database()
                  AND pid <> pg_backend_pid()
                  AND wait_event_type = 'Lock'
                  AND wait_event IN ('transactionid', 'tuple')
                """;
            var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(deadline.Token));
            if (count > 0) return;

            await Task.Yield();
        }

        throw new TimeoutException("Timed out waiting for a concurrent PostgreSQL session to block on a row lock.");
    }

    private sealed class PauseOnSaveChangesInterceptor : SaveChangesInterceptor
    {
        private readonly Func<DbContext, bool> _shouldPause;
        private int _tripped;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PauseOnSaveChangesInterceptor(Func<DbContext, bool> shouldPause) { _shouldPause = shouldPause; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context != null && _shouldPause(eventData.Context) && Interlocked.Exchange(ref _tripped, 1) == 0)
            {
                Reached.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class NoopBoardCardWaitNotifier : IBoardCardWaitNotifier
    {
        public Task NotifyCardChangedAsync(BoardCardDto card, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyCardArchivedAsync(BoardCardDto card, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyBoardsDeletedAsync(Guid teamId, IReadOnlyList<Guid> boardIds, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static WorkflowDefinition TryWaitCardDefinition(Guid cardId) => new()
    {
        SchemaVersion = 1,
        Nodes =
        [
            new NodeDefinition { Id = "start", TypeKey = "trigger.manual", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.EmptyJson() },
            new NodeDefinition { Id = "try", TypeKey = "flow.try", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.EmptyJson() },
            new NodeDefinition { Id = "ts", TypeKey = "flow.try_start", ParentId = "try", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.EmptyJson() },
            new NodeDefinition
            {
                Id = "wait",
                TypeKey = "board.wait_card",
                ParentId = "try",
                Config = WorkflowsTestSeed.EmptyJson(),
                Inputs = WorkflowsTestSeed.Json($$"""{ "cardId": "{{cardId}}", "waitFor": "Delivered" }"""),
            },
            new NodeDefinition { Id = "done", TypeKey = "builtin.terminal", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.Json("""{ "outcome": "delivered" }""") },
            new NodeDefinition { Id = "caught", TypeKey = "builtin.terminal", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.Json("""{ "caught": "{{nodes.try.outputs.error.message}}" }""") },
        ],
        Edges =
        [
            new EdgeDefinition { From = "start", To = "try" },
            new EdgeDefinition { From = "ts", To = "wait" },
            new EdgeDefinition { From = "try", To = "done" },
            new EdgeDefinition { From = "try", To = "caught", SourceHandle = WorkflowHandles.Catch },
        ],
    };
}
