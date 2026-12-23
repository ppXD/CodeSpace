using System.Data.Common;
using System.Text.Json;
using Autofac;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Reconciliation;
using CodeSpace.Core.Services.Workflows.Runtime;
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

    [Fact]
    public async Task Postgres_bounded_wait_deadline_semantics_hold_for_pre_deadline_post_deadline_and_persisted_timeout()
    {
        var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();
        var now = DateTimeOffset.UtcNow;
        var expiredDeadline = now - StuckRunReconcilerService.BoardCardDeadlineLostAfter - TimeSpan.FromMinutes(3);

        Guid preDeadlineCardId, postDeadlineCardId, pendingReviewPreCardId, pendingReviewPostCardId;
        Guid preRunId, preWaitId, postRunId, postWaitId, prPreRunId, prPreWaitId, prPostRunId, prPostWaitId;

        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var db = scope.Resolve<CodeSpaceDbContext>();

            // 1. Delivered BEFORE deadline (notification lost) -> reconciler must wake as timedOut=false.
            var c1 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Pre-deadline done" }, BoardActor.Workflow(), CancellationToken.None);
            await boards.SetCardStatusAsync(teamId, c1.Card.Id, BoardCardStatus.Done, "Done before deadline", BoardActor.Workflow(), CancellationToken.None);
            preDeadlineCardId = c1.Card.Id;
            await db.BoardCard.Where(c => c.Id == preDeadlineCardId).ExecuteUpdateAsync(s => s.SetProperty(c => c.CompletedAt, expiredDeadline.AddMinutes(-1)));
            await db.BoardCardEvent.Where(e => e.CardId == preDeadlineCardId).ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedDate, expiredDeadline.AddMinutes(-1)));

            // 2. Delivered AFTER deadline while timeout job delayed -> reconciler must wake via deadline with timedOut=true!
            var c2 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Post-deadline done" }, BoardActor.Workflow(), CancellationToken.None);
            await boards.SetCardStatusAsync(teamId, c2.Card.Id, BoardCardStatus.Done, "Done after deadline", BoardActor.Workflow(), CancellationToken.None);
            postDeadlineCardId = c2.Card.Id;

            // 3. Manual PendingReview BEFORE deadline -> timedOut=false.
            var c3 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Pre-deadline review" }, BoardActor.Workflow(), CancellationToken.None);
            await boards.SetCardStatusAsync(teamId, c3.Card.Id, BoardCardStatus.PendingReview, "Review before deadline", BoardActor.User(userId), CancellationToken.None);
            pendingReviewPreCardId = c3.Card.Id;
            await db.BoardCardEvent.Where(e => e.CardId == pendingReviewPreCardId && e.EventType == "StatusChanged")
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedDate, expiredDeadline.AddMinutes(-1)));

            // 4. Manual PendingReview AFTER deadline -> timedOut=true.
            var c4 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Post-deadline review" }, BoardActor.Workflow(), CancellationToken.None);
            await boards.SetCardStatusAsync(teamId, c4.Card.Id, BoardCardStatus.PendingReview, "Review after deadline", BoardActor.User(userId), CancellationToken.None);
            pendingReviewPostCardId = c4.Card.Id;

            var workflowId = await SeedMinimalWorkflowAsync(teamId, userId);

            async Task<(Guid RunId, Guid WaitId)> SeedBoundedWaitAsync(Guid cardId, string waitFor)
            {
                var rId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
                await db.WorkflowRun.Where(r => r.Id == rId)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, WorkflowRunStatus.Suspended));
                var wId = Guid.NewGuid();
                db.WorkflowRunWait.Add(new WorkflowRunWait
                {
                    Id = wId,
                    RunId = rId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = cardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    WakeAt = expiredDeadline,
                    PayloadJson = JsonSerializer.Serialize(new { waitFor, deadlineAt = expiredDeadline }),
                    CreatedAt = expiredDeadline.AddMinutes(-5),
                });
                await db.SaveChangesAsync();
                return (rId, wId);
            }

            (preRunId, preWaitId) = await SeedBoundedWaitAsync(preDeadlineCardId, "Done");
            (postRunId, postWaitId) = await SeedBoundedWaitAsync(postDeadlineCardId, "Done");
            (prPreRunId, prPreWaitId) = await SeedBoundedWaitAsync(pendingReviewPreCardId, "PendingReview");
            (prPostRunId, prPostWaitId) = await SeedBoundedWaitAsync(pendingReviewPostCardId, "PendingReview");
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
                recovered.ShouldBeGreaterThanOrEqualTo(4);
            }

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                var waits = await db.WorkflowRunWait.AsNoTracking()
                    .Where(w => new[] { preWaitId, postWaitId, prPreWaitId, prPostWaitId }.Contains(w.Id))
                    .ToDictionaryAsync(w => w.Id);

                JsonDocument.Parse(waits[preWaitId].PayloadJson!).RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse("pre-deadline Done must resolve timedOut=false");
                JsonDocument.Parse(waits[postWaitId].PayloadJson!).RootElement.GetProperty("timedOut").GetBoolean().ShouldBeTrue("post-deadline Done must resolve timedOut=true");
                JsonDocument.Parse(waits[prPreWaitId].PayloadJson!).RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse("pre-deadline PendingReview must resolve timedOut=false");
                JsonDocument.Parse(waits[prPostWaitId].PayloadJson!).RootElement.GetProperty("timedOut").GetBoolean().ShouldBeTrue("post-deadline PendingReview must resolve timedOut=true");

                // Verify BoardWaitCardNode rehydration honors persisted deadlineAt even after timeout already landed before late delivery.
                var waitNode = new CodeSpace.Core.Services.Workflows.Nodes.Builtin.BoardWaitCardNode(verify.Resolve<IBoardService>());
                var persistedTimeout = JsonDocument.Parse(waits[postWaitId].PayloadJson!).RootElement.Clone();
                var nodeResult = await waitNode.RunAsync(new NodeRunContext
                {
                    NodeId = "wait",
                    Config = new Dictionary<string, JsonElement>(),
                    RawConfig = JsonDocument.Parse("{}").RootElement,
                    RawInputs = JsonDocument.Parse("{}").RootElement,
                    Inputs = new Dictionary<string, JsonElement>
                    {
                        ["cardId"] = JsonSerializer.SerializeToElement(postDeadlineCardId.ToString()),
                        ["waitFor"] = JsonSerializer.SerializeToElement("Done"),
                    },
                    Scope = new NodeRunScope
                    {
                        Trigger = new Dictionary<string, JsonElement>(),
                        Sys = new Dictionary<string, JsonElement>
                        {
                            [SystemScopeKeys.TeamId] = JsonSerializer.SerializeToElement(teamId.ToString()),
                            [SystemScopeKeys.WorkflowRunId] = JsonSerializer.SerializeToElement(postRunId.ToString()),
                        },
                    },
                    ResumePayload = persistedTimeout,
                    Logger = NullLogger.Instance,
                    Observability = NodeObservability.NoOp,
                }, CancellationToken.None);
                nodeResult.Status.ShouldBe(NodeStatus.Success);
                nodeResult.Outputs["timedOut"].GetBoolean().ShouldBeTrue();
            }
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    [Fact]
    public async Task Postgres_concurrent_reorder_and_create_board_serialize_so_new_board_always_appends_at_end()
    {
        var (teamId, userId) = await WorkflowsTestSeed.SeedTeamAsync(_fixture);
        Guid groupId, b1Id, b2Id, b3Id;

        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Concurrent Order Group" }, userId, CancellationToken.None);
            groupId = group.Id;
            // All three boards explicitly seeded with SortOrder = 0 so concurrent create and reorder race on the same max order.
            b1Id = (await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = groupId, Name = "B1", SortOrder = 0 }, userId, CancellationToken.None)).Id;
            b2Id = (await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = groupId, Name = "B2", SortOrder = 0 }, userId, CancellationToken.None)).Id;
            b3Id = (await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = groupId, Name = "B3", SortOrder = 0 }, userId, CancellationToken.None)).Id;
        }

        // Conn 1 starts ReorderBoardsAsync [B3, B1, B2] and pauses right before SaveChanges (still holding group FOR NO KEY UPDATE).
        var reorderPause = new PauseOnSaveChangesInterceptor(ctx => ctx.ChangeTracker.Entries<Board>().Any(e => e.State == EntityState.Modified));
        await using var db1 = CreateInterceptedDb(reorderPause);
        await using var db2 = CreateInterceptedDb(new PauseOnSaveChangesInterceptor(_ => false));
        var svc1 = CreateDirectBoardService(db1);
        var svc2 = CreateDirectBoardService(db2);

        var reorderTask = Task.Run(() => svc1.ReorderBoardsAsync(teamId, groupId, [b3Id, b1Id, b2Id], userId, CancellationToken.None));
        await reorderPause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Conn 2 launches CreateBoardAsync concurrently while Conn 1 holds the group lock -> must block on board_group lock.
        var createTask = Task.Run(() => svc2.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = groupId, Name = "B4" }, userId, CancellationToken.None));
        await WaitUntilPostgresRowLockWaiterAsync(_fixture.ConnectionString, CancellationToken.None);
        createTask.IsCompleted.ShouldBeFalse("CreateBoardAsync must serialize behind ReorderBoardsAsync's group lock");

        // Release Conn 1 -> Conn 1 writes 0,1,2 and commits; Conn 2 then reads max=2 and appends B4 at SortOrder=3!
        reorderPause.Release.TrySetResult();
        await reorderTask.WaitAsync(TimeSpan.FromSeconds(10));
        var created = await createTask.WaitAsync(TimeSpan.FromSeconds(10));
        created.SortOrder.ShouldBe(3);

        using (var verify = _fixture.BeginScope())
        {
            var finalBoards = await verify.Resolve<IBoardService>().ListBoardsAsync(teamId, groupId, CancellationToken.None);
            finalBoards.Select(b => b.Name).ShouldBe(["B3", "B1", "B2", "B4"]);
            finalBoards.Select(b => b.SortOrder).ShouldBe([0, 1, 2, 3]);
        }
    }

    [Fact]
    public async Task Postgres_board_reconciler_query_failure_does_not_abort_unwaited_child_cleanup()
    {
        var (teamId, _) = await WorkflowsTestSeed.SeedTeamAsync(_fixture);
        var now = DateTimeOffset.UtcNow;
        var pastGrace = StuckRunReconcilerService.UnwaitedChildStagingGrace + TimeSpan.FromMinutes(2);
        var parentReqId = Guid.NewGuid();
        var childReqId = Guid.NewGuid();
        var parentId = Guid.NewGuid();
        var orphanChildId = Guid.NewGuid();

        using (var seed = _fixture.BeginScope())
        {
            var db = seed.Resolve<CodeSpaceDbContext>();
            db.WorkflowRunRequest.AddRange(
                new WorkflowRunRequest
                {
                    Id = parentReqId, TeamId = teamId, SourceType = WorkflowRunSourceTypes.Manual, ActorType = "user", ActorId = SystemUsers.SeederId,
                    NormalizedPayloadJson = "{}", Status = WorkflowRunRequestStatus.Consumed, ReceivedAt = now - pastGrace, VerifiedAt = now - pastGrace, NormalizedAt = now - pastGrace,
                },
                new WorkflowRunRequest
                {
                    Id = childReqId, TeamId = teamId, SourceType = WorkflowRunSourceTypes.ChildWorkflow, ActorType = "user", ActorId = SystemUsers.SeederId,
                    NormalizedPayloadJson = "{}", Status = WorkflowRunRequestStatus.Consumed, ReceivedAt = now - pastGrace, VerifiedAt = now - pastGrace, NormalizedAt = now - pastGrace,
                });
            db.WorkflowRun.Add(new WorkflowRun
            {
                Id = parentId, TeamId = teamId, RunRequestId = parentReqId, SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Failure,
                CreatedDate = now - pastGrace, LastModifiedDate = now, CompletedAt = now, CreatedBy = SystemUsers.SeederId, LastModifiedBy = SystemUsers.SeederId,
            });
            await db.SaveChangesAsync();

            db.WorkflowRun.Add(new WorkflowRun
            {
                Id = orphanChildId, TeamId = teamId, RunRequestId = childReqId, SourceType = WorkflowRunSourceTypes.ChildWorkflow, ParentRunId = parentId, Status = WorkflowRunStatus.Running,
                CreatedDate = now - pastGrace, LastModifiedDate = now - pastGrace, StartedAt = now - pastGrace, CreatedBy = SystemUsers.SeederId, LastModifiedBy = SystemUsers.SeederId,
            });
            await db.SaveChangesAsync();
        }

        var boardFault = new ThrowOnBoardReconcilerQueryInterceptor();
        var jobClient = ResolveJobClient();
        var prevAuto = jobClient.AutoExecute;
        jobClient.Clear();
        jobClient.AutoExecute = false;
        try
        {
            for (var tick = 0; tick < 10; tick++)
            {
                using var scope = _fixture.BeginScope(builder =>
                {
                    DbContextOptions<CodeSpaceDbContext> prodOpts;
                    using (var probe = _fixture.BeginScope())
                        prodOpts = probe.Resolve<DbContextOptions<CodeSpaceDbContext>>();
                    builder.RegisterInstance(new DbContextOptionsBuilder<CodeSpaceDbContext>(prodOpts).AddInterceptors(boardFault).Options)
                        .As<DbContextOptions<CodeSpaceDbContext>>()
                        .SingleInstance();
                });

                await scope.Resolve<IMediator>().Send(new ReconcileStuckRunsCommand());

                using var check = _fixture.BeginScope();
                var childStatus = await check.Resolve<CodeSpaceDbContext>().WorkflowRun.AsNoTracking()
                    .Where(r => r.Id == orphanChildId).Select(r => r.Status).SingleAsync();
                if (childStatus == WorkflowRunStatus.Cancelled) break;
            }

            boardFault.Fired.ShouldBeTrue("precondition: the board reconciler query threw");

            using var verify = _fixture.BeginScope();
            var finalStatus = await verify.Resolve<CodeSpaceDbContext>().WorkflowRun.AsNoTracking()
                .Where(r => r.Id == orphanChildId).Select(r => r.Status).SingleAsync();
            finalStatus.ShouldBe(WorkflowRunStatus.Cancelled, "CancelUnwaitedChildRunsAsync must still run even when a board reconciler query fails");

            // Cancellation must still propagate (never swallowed as a transient sweep error).
            using var cancelScope = _fixture.BeginScope();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() =>
                cancelScope.Resolve<StuckRunReconcilerService>().RecoverStrandedBoardCardWaitsAsync(cts.Token));
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    [Fact]
    public async Task Postgres_concurrent_deliver_lease_and_card_status_revocation_serialize_without_deadlock()
    {
        var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();

        // Run repeated concurrent rounds of DeliverLeaseAsync vs SetCardStatusAsync(PendingDispatch) / ArchiveCardAsync
        // on two independent Postgres connections: top-down board_card -> board_card_lease locking must serialize cleanly
        // with zero PostgreSQL 40P01 deadlocks and zero post-commit null dereferences.
        for (var round = 0; round < 6; round++)
        {
            Guid cardId;
            Guid leaseId;
            string leaseToken;

            using (var seed = _fixture.BeginScope())
            {
                var boards = seed.Resolve<IBoardService>();
                var dispatch = seed.Resolve<IBoardDispatchService>();
                var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = $"Deadlock race card {round}",
                    Labels = [$"race-{round}"],
                    AssigneeUserId = userId,
                }, BoardActor.Workflow(), CancellationToken.None);
                cardId = created.Card.Id;

                var claimed = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
                {
                    ClientInstanceId = $"worker-{round}",
                    Labels = [$"race-{round}"],
                    Scope = BoardDispatchScope.OwnerAssignedOnly,
                }, CancellationToken.None);
                claimed.ShouldNotBeNull();
                leaseId = claimed!.Lease.Id;
                leaseToken = claimed.LeaseToken;
            }

            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var archiveThisRound = round % 2 == 1;

            var deliverTask = Task.Run(async () =>
            {
                await barrier.Task;
                using var scope = _fixture.BeginScope();
                try
                {
                    var res = await scope.Resolve<IBoardDispatchService>().DeliverLeaseAsync(
                        teamId,
                        userId,
                        leaseId,
                        new DeliverBoardCardLeaseInput { LeaseToken = leaseToken, Summary = "Concurrent delivery" },
                        CancellationToken.None);
                    res.Card.ShouldNotBeNull();
                    return "delivered";
                }
                catch (BoardException ex) when (ex.Kind is CodeSpace.Messages.Failures.FailureKind.Conflict or CodeSpace.Messages.Failures.FailureKind.NotFound)
                {
                    return "conflict";
                }
            });

            var revokeTask = Task.Run(async () =>
            {
                await barrier.Task;
                using var scope = _fixture.BeginScope();
                try
                {
                    if (archiveThisRound)
                    {
                        var archived = await scope.Resolve<IBoardService>().ArchiveCardAsync(teamId, cardId, "Concurrent archive", BoardActor.User(userId), CancellationToken.None);
                        archived.ShouldNotBeNull();
                        return "archived";
                    }
                    else
                    {
                        var changed = await scope.Resolve<IBoardService>().SetCardStatusAsync(teamId, cardId, BoardCardStatus.PendingDispatch, "Concurrent rework", BoardActor.User(userId), CancellationToken.None);
                        changed.Card.ShouldNotBeNull();
                        return "reworked";
                    }
                }
                catch (BoardException ex) when (ex.Kind is CodeSpace.Messages.Failures.FailureKind.Conflict or CodeSpace.Messages.Failures.FailureKind.NotFound)
                {
                    return "conflict";
                }
            });

            barrier.SetResult();
            var results = await Task.WhenAll(deliverTask, revokeTask);
            results.ShouldContain(r => r != "conflict", "at least one concurrent writer must succeed cleanly without deadlock");
        }
    }

    [Fact]
    public async Task Postgres_reconciler_handles_rework_without_starvation_classifies_missing_cards_and_rehydrates_deleted_board_pre_deadline()
    {
        var (teamId, userId, _, boardId) = await SeedTeamGroupAndBoardAsync();
        var now = DateTimeOffset.UtcNow;
        var recentDeadline = now.AddSeconds(-30); // Past deadline, but WITHIN 2m BoardCardDeadlineLostAfter grace (so Sweep 3 won't touch it yet).

        Guid reworkedCardId, nullCompletedAtCardId, missingCardId, postDeadlineArchivedCardId, deletedBoardCardId;
        Guid reworkedWaitId, nullCompletedWaitId, missingWaitId, postDeadlineArchivedWaitId;
        Guid deletedBoardId;

        using (var seed = _fixture.BeginScope())
        {
            var db = seed.Resolve<CodeSpaceDbContext>();
            var boards = seed.Resolve<IBoardService>();
            var workflowId = await SeedMinimalWorkflowAsync(teamId, userId);

            async Task<Guid> SeedWaitAsync(Guid cardId, string waitFor, DateTimeOffset wakeAt, DateTimeOffset createdAt)
            {
                var rId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
                await db.WorkflowRun.Where(r => r.Id == rId)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, WorkflowRunStatus.Suspended));
                var wId = Guid.NewGuid();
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
                    PayloadJson = JsonSerializer.Serialize(new { waitFor, deadlineAt = wakeAt }),
                    CreatedAt = createdAt,
                });
                await db.SaveChangesAsync();
                return wId;
            }

            // 1. Card entered PendingReview BEFORE deadline, reworked to PendingDispatch, then re-entered PendingReview AFTER deadline:
            //    Sweep 1 Postgres SQL must NOT match it (so it can never starve newer satisfied waits).
            var c1 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Reworked after deadline" }, BoardActor.Workflow(), CancellationToken.None);
            reworkedCardId = c1.Card.Id;
            await boards.SetCardStatusAsync(teamId, reworkedCardId, BoardCardStatus.PendingReview, "First review", BoardActor.User(userId), CancellationToken.None);
            await boards.SetCardStatusAsync(teamId, reworkedCardId, BoardCardStatus.PendingDispatch, "Rework", BoardActor.User(userId), CancellationToken.None);
            var c1Events = await db.BoardCardEvent.Where(e => e.CardId == reworkedCardId && e.EventType == "StatusChanged").OrderBy(e => e.Sequence).ToListAsync();
            c1Events[0].CreatedDate = recentDeadline.AddMinutes(-3);
            c1Events[1].CreatedDate = recentDeadline.AddMinutes(-2);
            await db.SaveChangesAsync();
            await boards.SetCardStatusAsync(teamId, reworkedCardId, BoardCardStatus.PendingReview, "Late second review", BoardActor.User(userId), CancellationToken.None);
            reworkedWaitId = await SeedWaitAsync(reworkedCardId, "PendingReview", recentDeadline, recentDeadline.AddMinutes(-10));

            // 2. Done card with CompletedAt = NULL, pre-deadline Completed event, and post-deadline LastModifiedDate:
            //    Sweep 1 Postgres SQL must still recover it as timedOut=false!
            var c2 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Null completed_at done" }, BoardActor.Workflow(), CancellationToken.None);
            nullCompletedAtCardId = c2.Card.Id;
            await boards.SetCardStatusAsync(teamId, nullCompletedAtCardId, BoardCardStatus.Done, "Done before deadline", BoardActor.Workflow(), CancellationToken.None);
            await db.BoardCardEvent.Where(e => e.CardId == nullCompletedAtCardId && e.EventType == "Completed")
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedDate, recentDeadline.AddMinutes(-2)));
            await db.BoardCard.Where(c => c.Id == nullCompletedAtCardId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.CompletedAt, (DateTimeOffset?)null).SetProperty(c => c.LastModifiedDate, now));
            nullCompletedWaitId = await SeedWaitAsync(nullCompletedAtCardId, "Done", recentDeadline, recentDeadline.AddMinutes(-5));

            // 3. Missing card whose WakeAt has already passed -> Sweep 2 MUST report card_not_found, NEVER timedOut=true!
            missingCardId = Guid.NewGuid();
            missingWaitId = await SeedWaitAsync(missingCardId, "Delivered", recentDeadline, recentDeadline.AddMinutes(-6));

            // 4. Card reached Done AFTER WakeAt and was then archived AFTER WakeAt -> Sweep 2 on Postgres selects it and resolves timedOut=true!
            var c4 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Late done then archived" }, BoardActor.Workflow(), CancellationToken.None);
            postDeadlineArchivedCardId = c4.Card.Id;
            await boards.SetCardStatusAsync(teamId, postDeadlineArchivedCardId, BoardCardStatus.Done, "Late done", BoardActor.Workflow(), CancellationToken.None);
            await boards.ArchiveCardAsync(teamId, postDeadlineArchivedCardId, "Archived late", BoardActor.User(userId), CancellationToken.None);
            postDeadlineArchivedWaitId = await SeedWaitAsync(postDeadlineArchivedCardId, "Done", recentDeadline, recentDeadline.AddMinutes(-4));

            // 5. Card delivered BEFORE deadline on a board that is later soft-deleted -> BoardWaitCardNode timeout rehydration
            //    must still find the card via GetCardForWaitEvaluationAsync and output timedOut=false!
            var tempGroup = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Temp Group For Delete" }, userId, CancellationToken.None);
            var tempBoard = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = tempGroup.Id, Name = "Temp Board" }, userId, CancellationToken.None);
            deletedBoardId = tempBoard.Id;
            var c5 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = deletedBoardId, Title = "Pre-deadline on deleted board" }, BoardActor.Workflow(), CancellationToken.None);
            deletedBoardCardId = c5.Card.Id;
            await boards.SetCardStatusAsync(teamId, deletedBoardCardId, BoardCardStatus.Done, "Done before deadline", BoardActor.Workflow(), CancellationToken.None);
            await db.BoardCard.Where(c => c.Id == deletedBoardCardId).ExecuteUpdateAsync(s => s.SetProperty(c => c.CompletedAt, recentDeadline.AddMinutes(-2)));
            await db.BoardCardEvent.Where(e => e.CardId == deletedBoardCardId).ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedDate, recentDeadline.AddMinutes(-2)));
            db.ChangeTracker.Clear();
            await boards.DeleteBoardAsync(teamId, deletedBoardId, userId, CancellationToken.None);
        }

        var jobClient = ResolveJobClient();
        var prevAuto = jobClient.AutoExecute;
        jobClient.Clear();
        jobClient.AutoExecute = false;
        try
        {
            using (var scope = _fixture.BeginScope())
            {
                await scope.Resolve<StuckRunReconcilerService>().RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
            }

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                var waits = await db.WorkflowRunWait.AsNoTracking()
                    .Where(w => new[] { reworkedWaitId, nullCompletedWaitId, missingWaitId, postDeadlineArchivedWaitId }.Contains(w.Id))
                    .ToDictionaryAsync(w => w.Id);

                // 1. Reworked post-deadline wait stays Pending (not falsely satisfied in Sweep 1, still within Sweep 3 grace).
                waits[reworkedWaitId].Status.ShouldBe(WorkflowWaitStatuses.Pending);

                // 2. Null completed_at card with pre-deadline Completed event was recovered as timedOut=false.
                waits[nullCompletedWaitId].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                JsonDocument.Parse(waits[nullCompletedWaitId].PayloadJson!).RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();

                // 3. Missing card after WakeAt failed terminally with card_not_found (never silent timedOut=true).
                waits[missingWaitId].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                var missingDoc = JsonDocument.Parse(waits[missingWaitId].PayloadJson!).RootElement;
                BoardCardWaitPayload.TryReadTerminalError(missingDoc, out var missingErr).ShouldBeTrue();
                missingErr.ShouldContain("no longer exists");

                // 4. Late Done + archived card was picked up by Postgres Sweep 2 and resolved timedOut=true.
                waits[postDeadlineArchivedWaitId].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                JsonDocument.Parse(waits[postDeadlineArchivedWaitId].PayloadJson!).RootElement.GetProperty("timedOut").GetBoolean().ShouldBeTrue();

                // 5. BoardWaitCardNode timeout rehydration on soft-deleted board still finds pre-deadline completion -> timedOut=false.
                var waitNode = new CodeSpace.Core.Services.Workflows.Nodes.Builtin.BoardWaitCardNode(verify.Resolve<IBoardService>());
                var timeoutMarker = JsonSerializer.SerializeToElement(new
                {
                    cardId = deletedBoardCardId,
                    waitFor = "Done",
                    timedOut = true,
                    deadlineAt = recentDeadline,
                });
                var nodeRes = await waitNode.RunAsync(new NodeRunContext
                {
                    NodeId = "wait",
                    Config = new Dictionary<string, JsonElement>(),
                    RawConfig = JsonDocument.Parse("{}").RootElement,
                    RawInputs = JsonDocument.Parse("{}").RootElement,
                    Inputs = new Dictionary<string, JsonElement>
                    {
                        ["cardId"] = JsonSerializer.SerializeToElement(deletedBoardCardId.ToString()),
                        ["waitFor"] = JsonSerializer.SerializeToElement("Done"),
                    },
                    Scope = new NodeRunScope
                    {
                        Trigger = new Dictionary<string, JsonElement>(),
                        Sys = new Dictionary<string, JsonElement>
                        {
                            [SystemScopeKeys.TeamId] = JsonSerializer.SerializeToElement(teamId.ToString()),
                            [SystemScopeKeys.WorkflowRunId] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString()),
                        },
                    },
                    ResumePayload = timeoutMarker,
                    Logger = NullLogger.Instance,
                    Observability = NodeObservability.NoOp,
                }, CancellationToken.None);
                nodeRes.Status.ShouldBe(NodeStatus.Success);
                nodeRes.Outputs["timedOut"].GetBoolean().ShouldBeFalse("pre-deadline completion must still win even if the board was soft-deleted later");
            }

            // 6. Parity check: legacy Done card with CompletedAt=NULL, a prior non-Done StatusChanged(to=PendingReview)
            //    event, NO Completed event, and LastModifiedDate <= WakeAt must still match Postgres Sweep 1 (matching C# fallback).
            Guid legacyDoneWaitId;
            // 7. Sweep 3 defense-in-depth: even when Sweep 2 fails transiently, Sweep 3 must fail terminally with
            //    card_not_found / archived (NEVER silent timedOut=true) for missing or pre-deadline-archived cards!
            Guid sweep3MissingWaitId, sweep3PreArchivedWaitId;
            var pastGraceDeadline = now - StuckRunReconcilerService.BoardCardDeadlineLostAfter - TimeSpan.FromMinutes(3);

            using (var seed2 = _fixture.BeginScope())
            {
                var db = seed2.Resolve<CodeSpaceDbContext>();
                var boards = seed2.Resolve<IBoardService>();
                var wfId = await SeedMinimalWorkflowAsync(teamId, userId);

                async Task<Guid> SeedExpiredWaitAsync(Guid cardId, string waitFor, DateTimeOffset wakeAt)
                {
                    var rId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, wfId, teamId);
                    await db.WorkflowRun.Where(r => r.Id == rId)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, WorkflowRunStatus.Suspended));
                    var wId = Guid.NewGuid();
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
                        PayloadJson = JsonSerializer.Serialize(new { waitFor, deadlineAt = wakeAt }),
                        CreatedAt = wakeAt.AddMinutes(-5),
                    });
                    await db.SaveChangesAsync();
                    return wId;
                }

                var legacyCard = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Legacy null completed_at" }, BoardActor.Workflow(), CancellationToken.None);
                await boards.SetCardStatusAsync(teamId, legacyCard.Card.Id, BoardCardStatus.PendingReview, "Reviewed", BoardActor.User(userId), CancellationToken.None);
                await db.BoardCard.Where(c => c.Id == legacyCard.Card.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.Status, BoardCardStatus.Done)
                        .SetProperty(c => c.CompletedAt, (DateTimeOffset?)null)
                        .SetProperty(c => c.LastModifiedDate, recentDeadline.AddMinutes(-1)));
                legacyDoneWaitId = await SeedExpiredWaitAsync(legacyCard.Card.Id, "Done", recentDeadline);

                sweep3MissingWaitId = await SeedExpiredWaitAsync(Guid.NewGuid(), "Delivered", pastGraceDeadline);

                var preArchivedCard = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = boardId, Title = "Archived before deadline" }, BoardActor.Workflow(), CancellationToken.None);
                await boards.ArchiveCardAsync(teamId, preArchivedCard.Card.Id, "Cancelled early", BoardActor.User(userId), CancellationToken.None);
                await db.BoardCard.Where(c => c.Id == preArchivedCard.Card.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.ArchivedAt, pastGraceDeadline.AddMinutes(-2)));
                sweep3PreArchivedWaitId = await SeedExpiredWaitAsync(preArchivedCard.Card.Id, "Delivered", pastGraceDeadline);
            }

            // Inject a fault ONLY into Sweep 2 (LEFT JOIN board_card) so Sweep 1 and Sweep 3 run while Sweep 2 fails!
            var sweep2Fault = new ThrowOnSweep2LeftJoinInterceptor();
            using (var scope2 = _fixture.BeginScope(builder =>
            {
                DbContextOptions<CodeSpaceDbContext> prodOpts;
                using (var probe = _fixture.BeginScope())
                    prodOpts = probe.Resolve<DbContextOptions<CodeSpaceDbContext>>();
                builder.RegisterInstance(new DbContextOptionsBuilder<CodeSpaceDbContext>(prodOpts).AddInterceptors(sweep2Fault).Options)
                    .As<DbContextOptions<CodeSpaceDbContext>>()
                    .SingleInstance();
            }))
            {
                await scope2.Resolve<StuckRunReconcilerService>().RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
            }

            sweep2Fault.Fired.ShouldBeTrue("precondition: Sweep 2 threw so Sweep 3 handled the expired waits directly");

            using (var verify2 = _fixture.BeginScope())
            {
                var db = verify2.Resolve<CodeSpaceDbContext>();
                var waits2 = await db.WorkflowRunWait.AsNoTracking()
                    .Where(w => new[] { legacyDoneWaitId, sweep3MissingWaitId, sweep3PreArchivedWaitId }.Contains(w.Id))
                    .ToDictionaryAsync(w => w.Id);

                waits2[legacyDoneWaitId].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                JsonDocument.Parse(waits2[legacyDoneWaitId].PayloadJson!).RootElement.GetProperty("timedOut").GetBoolean()
                    .ShouldBeFalse("legacy Done card with null completed_at and pre-deadline last_modified_date must match Postgres Sweep 1");

                waits2[sweep3MissingWaitId].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                BoardCardWaitPayload.TryReadTerminalError(JsonDocument.Parse(waits2[sweep3MissingWaitId].PayloadJson!).RootElement, out var s3MissingErr).ShouldBeTrue();
                s3MissingErr.ShouldContain("no longer exists");

                waits2[sweep3PreArchivedWaitId].Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                BoardCardWaitPayload.TryReadTerminalError(JsonDocument.Parse(waits2[sweep3PreArchivedWaitId].PayloadJson!).RootElement, out var s3ArchivedErr).ShouldBeTrue();
                s3ArchivedErr.ShouldContain("archived");
            }
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    private sealed class ThrowOnSweep2LeftJoinInterceptor : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("LEFT JOIN board_card", StringComparison.OrdinalIgnoreCase))
            {
                Fired = true;
                throw new InvalidOperationException("Simulated Sweep 2 query failure");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ThrowOnBoardReconcilerQueryInterceptor : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("board_card", StringComparison.OrdinalIgnoreCase))
            {
                Fired = true;
                throw new InvalidOperationException("Simulated board_card query failure");
            }
            return ValueTask.FromResult(result);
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

    [Fact]
    public async Task Postgres_hydrator_distinct_on_and_lateral_seq_and_serialized_progress_work_cleanly()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();

        Guid cardId;
        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Postgres hydration and progress test",
                Labels = ["backend"],
                SplitMode = "single",
            }, BoardActor.Workflow(), CancellationToken.None);
            cardId = created.Card.Id;
            created.Card.LastAgentName.ShouldBeNull();
            created.Card.LatestEventSequence.ShouldBeGreaterThan(0);
        }

        // First lease by Agent-Alpha, then release -> second lease by Agent-Beta -> report concurrent progress & comments -> deliver.
        Guid lease2Id;
        string lease2Token;
        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IBoardDispatchService>();
            var claim1 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "host-1",
                AgentName = "Agent-Alpha",
                Labels = ["backend"],
                Scope = BoardDispatchScope.TeamPool,
            }, CancellationToken.None);
            claim1.ShouldNotBeNull();
            await dispatch.ReleaseLeaseAsync(teamId, userId, claim1!.Lease.Id, claim1.LeaseToken, "handoff", CancellationToken.None);

            var claim2 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "host-2",
                AgentName = "Agent-Beta",
                Labels = ["backend"],
                Scope = BoardDispatchScope.TeamPool,
            }, CancellationToken.None);
            claim2.ShouldNotBeNull();
            lease2Id = claim2!.Lease.Id;
            lease2Token = claim2.LeaseToken;
        }

        // Run parallel ReportProgressAsync + CommentCardAsync against the same card on Postgres:
        // per-card FOR NO KEY UPDATE locks must serialize cleanly with zero 409/500 and monotonic sequences.
        var tasks = new List<Task<long>>();
        for (var i = 1; i <= 4; i++)
        {
            var idx = i;
            tasks.Add(Task.Run(async () =>
            {
                using var scope = _fixture.BeginScope();
                var dispatch = scope.Resolve<IBoardDispatchService>();
                var res = await dispatch.ReportProgressAsync(teamId, userId, lease2Id, new ReportBoardCardProgressInput
                {
                    LeaseToken = lease2Token,
                    MessageMd = $"Parallel step {idx}",
                    Phase = "coding",
                    Percent = idx * 20,
                }, CancellationToken.None);
                return res.Event.Sequence;
            }));
        }
        tasks.Add(Task.Run(async () =>
        {
            using var scope = _fixture.BeginScope();
            var boards = scope.Resolve<IBoardService>();
            var ev = await boards.CommentCardAsync(teamId, cardId, "Concurrent workflow note", BoardActor.Workflow(), CancellationToken.None);
            return ev.Sequence;
        }));

        var seqs = await Task.WhenAll(tasks);
        seqs.Distinct().Count().ShouldBe(5);

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IBoardDispatchService>();
            var boards = scope.Resolve<IBoardService>();
            var delivered = await dispatch.DeliverLeaseAsync(teamId, userId, lease2Id, new DeliverBoardCardLeaseInput
            {
                LeaseToken = lease2Token,
                Summary = "Done via Agent-Beta",
                PrUrl = "https://github.com/example/repo/pull/77",
            }, CancellationToken.None);

            delivered.Card.Status.ShouldBe(BoardCardStatus.PendingReview);
            delivered.Card.ActiveLease.ShouldBeNull();
            delivered.Card.LastAgentName.ShouldBe("Agent-Beta");
            delivered.Card.LatestEventSequence.ShouldBeGreaterThan(seqs.Max());

            // Verify BoardCardHydrator Postgres DISTINCT ON + LATERAL SQL on ListCardsPageAsync.
            var page = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter { BoardId = boardId }, CancellationToken.None);
            var listed = page.Items.Single(c => c.Id == cardId);
            listed.LastAgentName.ShouldBe("Agent-Beta");
            listed.LatestEventSequence.ShouldBe(delivered.Card.LatestEventSequence);
        }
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

    [Fact]
    public async Task Engine_parallel_top_level_board_wait_cards_preserve_pending_sibling_wait_and_original_deadline_on_partial_resume()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();

        Guid cardAId;
        Guid cardBId;
        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var a = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Parallel A",
                Labels = ["fe"],
            }, BoardActor.Workflow(), CancellationToken.None);
            var b = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Parallel B",
                Labels = ["be"],
            }, BoardActor.Workflow(), CancellationToken.None);
            cardAId = a.Card.Id;
            cardBId = b.Card.Id;
        }

        var workflowId = await CreateWorkflowAsync(teamId, userId, TwoParallelTopLevelWaitCardsDefinition(cardAId, cardBId));
        var runId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);

        var jobClient = ResolveJobClient();
        var prevAuto = jobClient.AutoExecute;
        jobClient.Clear();
        jobClient.AutoExecute = false;

        try
        {
            // 1. First walk parks BOTH top-level waitA and waitB (each with a 10-minute deadline).
            await RunEngineAsync(runId);

            Guid originalWaitBId;
            DateTimeOffset originalWaitBWakeAt;
            string originalWaitBTimeoutPayload;
            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                (await db.WorkflowRun.AsNoTracking().SingleAsync(r => r.Id == runId)).Status.ShouldBe(WorkflowRunStatus.Suspended);

                var waits = await db.WorkflowRunWait
                    .Where(w => w.RunId == runId && w.WaitKind == WorkflowWaitKinds.BoardCard && w.Status == WorkflowWaitStatuses.Pending)
                    .ToListAsync();
                waits.Count.ShouldBe(2);

                var waitB = waits.Single(w => w.NodeId == "waitB");
                waitB.WakeAt.ShouldNotBeNull();

                // Simulate 9 minutes having elapsed before Card A delivers (1 minute left on waitB).
                waitB.WakeAt = DateTimeOffset.UtcNow.AddMinutes(1);
                await db.SaveChangesAsync();

                originalWaitBId = waitB.Id;
                originalWaitBWakeAt = waitB.WakeAt!.Value;
                originalWaitBTimeoutPayload = BoardCardWaitPayload.Serialize(
                    card: null,
                    timedOut: true,
                    deadlineAt: originalWaitBWakeAt,
                    cardId: cardBId,
                    waitFor: BoardCardWaitCondition.Delivered);
            }

            // 2. Deliver ONLY Card A -> notifier resolves waitA and flips run Suspended -> Pending.
            using (var scope = _fixture.BeginScope())
            {
                var dispatch = scope.Resolve<IBoardDispatchService>();
                var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
                {
                    ClientInstanceId = "worker-a",
                    Labels = ["fe"],
                    Scope = BoardDispatchScope.TeamPool,
                    BoardIds = [boardId],
                }, CancellationToken.None);
                claim.ShouldNotBeNull();
                await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
                {
                    LeaseToken = claim.LeaseToken,
                    Summary = "Delivered A at T+9m",
                    PrUrl = "https://github.com/acme/repo/pull/501",
                }, CancellationToken.None);
            }

            // 3. Partial replay consumes waitA and MUST preserve waitB's exact row ID and original WakeAt deadline!
            await RunEngineAsync(runId);

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                (await db.WorkflowRun.AsNoTracking().SingleAsync(r => r.Id == runId)).Status.ShouldBe(WorkflowRunStatus.Suspended);

                var nodeA = await db.WorkflowRunNode.AsNoTracking().SingleAsync(n => n.RunId == runId && n.NodeId == "waitA" && n.IterationKey == "");
                nodeA.Status.ShouldBe(NodeStatus.Success);

                var waitBAfterReplay = await db.WorkflowRunWait.AsNoTracking()
                    .SingleAsync(w => w.RunId == runId && w.NodeId == "waitB" && w.IterationKey == "");
                waitBAfterReplay.Status.ShouldBe(WorkflowWaitStatuses.Pending);
                waitBAfterReplay.Id.ShouldBe(originalWaitBId, "partial top-level replay must NOT replace the still-pending sibling wait row");
                waitBAfterReplay.WakeAt.ShouldNotBeNull();
                (waitBAfterReplay.WakeAt!.Value - originalWaitBWakeAt).Duration().ShouldBeLessThan(TimeSpan.FromMilliseconds(10),
                    "partial top-level replay must preserve the sibling's original WakeAt instead of extending its deadline");
            }

            // 4. Original scheduled timeout job fires using originalWaitBId -> succeeds and completes the workflow!
            using (var scope = _fixture.BeginScope())
            {
                var resumed = await scope.Resolve<IWorkflowResumeService>()
                    .ResumeByDeadlineAsync(originalWaitBId, originalWaitBTimeoutPayload, CancellationToken.None);
                resumed.ShouldBeTrue("original scheduled timeout waitId must still be valid after partial sibling replay");
            }

            await RunEngineAsync(runId);

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                var run = await db.WorkflowRun.AsNoTracking().SingleAsync(r => r.Id == runId);
                run.Status.ShouldBe(WorkflowRunStatus.Success);
                var outputs = JsonDocument.Parse(run.OutputsJson).RootElement;
                outputs.GetProperty("aTimedOut").GetBoolean().ShouldBeFalse();
                outputs.GetProperty("bTimedOut").GetBoolean().ShouldBeTrue();
            }
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    [Fact]
    public async Task Postgres_reconciler_preserves_pre_deadline_satisfaction_when_rework_happens_after_deadline()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();
        var deadline = DateTimeOffset.UtcNow - StuckRunReconcilerService.BoardCardDeadlineLostAfter - TimeSpan.FromMinutes(3);

        Guid postDeadlineReworkCardId;
        Guid preDeadlineReworkCardId;
        Guid postDeadlineSecondDeliveryCardId;
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var postCommit = scope.Resolve<IPostCommitActions>();
            var boards = new BoardService(db, new NoopBoardCardWaitNotifier(), postCommit, NullLogger<BoardService>.Instance);
            var dispatch = new BoardDispatchService(db, boards, new NoopBoardCardWaitNotifier(), postCommit, NullLogger<BoardDispatchService>.Instance);

            // Card 1: Delivered at deadline - 1m (PR 901), reworked AFTER deadline at deadline + 1m -> MUST wake as timedOut=false with Round 1 PR 901 + summary!
            var c1 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Post-deadline rework SQL parity",
                Labels = ["post"],
            }, BoardActor.Workflow(), CancellationToken.None);
            postDeadlineReworkCardId = c1.Card.Id;

            var claim1 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "pg-w1",
                Labels = ["post"],
                Scope = BoardDispatchScope.TeamPool,
                BoardIds = [boardId],
            }, CancellationToken.None);
            await dispatch.DeliverLeaseAsync(teamId, userId, claim1!.Lease.Id, new DeliverBoardCardLeaseInput
            {
                LeaseToken = claim1.LeaseToken,
                Summary = "Delivered at T-1m",
                PrUrl = "https://github.com/acme/repo/pull/901",
            }, CancellationToken.None);
            var c1Delivered = await db.BoardCardEvent.SingleAsync(e => e.CardId == postDeadlineReworkCardId && e.EventType == "Delivered");
            c1Delivered.CreatedDate = deadline.AddMinutes(-1);
            await db.SaveChangesAsync();

            await boards.SetCardStatusAsync(teamId, postDeadlineReworkCardId, BoardCardStatus.PendingDispatch, "Reworked after deadline", BoardActor.User(userId), CancellationToken.None);
            var c1Rework = await db.BoardCardEvent.SingleAsync(e => e.CardId == postDeadlineReworkCardId && e.EventType == "StatusChanged");
            c1Rework.CreatedDate = deadline.AddMinutes(1);
            await db.SaveChangesAsync();

            // Card 2: Delivered at deadline - 2m, reworked BEFORE deadline at deadline - 1m -> MUST wake as timedOut=true!
            var c2 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Pre-deadline rework SQL parity",
                Labels = ["pre"],
            }, BoardActor.Workflow(), CancellationToken.None);
            preDeadlineReworkCardId = c2.Card.Id;

            var claim2 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "pg-w2",
                Labels = ["pre"],
                Scope = BoardDispatchScope.TeamPool,
                BoardIds = [boardId],
            }, CancellationToken.None);
            await dispatch.DeliverLeaseAsync(teamId, userId, claim2!.Lease.Id, new DeliverBoardCardLeaseInput
            {
                LeaseToken = claim2.LeaseToken,
                Summary = "Delivered at T-2m",
            }, CancellationToken.None);
            var c2Delivered = await db.BoardCardEvent.SingleAsync(e => e.CardId == preDeadlineReworkCardId && e.EventType == "Delivered");
            c2Delivered.CreatedDate = deadline.AddMinutes(-2);
            await db.SaveChangesAsync();

            await boards.SetCardStatusAsync(teamId, preDeadlineReworkCardId, BoardCardStatus.PendingDispatch, "Reworked before deadline", BoardActor.User(userId), CancellationToken.None);
            var c2Rework = await db.BoardCardEvent.SingleAsync(e => e.CardId == preDeadlineReworkCardId && e.EventType == "StatusChanged");
            c2Rework.CreatedDate = deadline.AddMinutes(-1);
            await db.SaveChangesAsync();

            // Card 3: Delivered at T-1m (PR 903 / Round 1), reworked at T+1m, then delivered AGAIN at T+90s (PR 904 / Round 2) -> MUST return Round 1 PR 903, NOT PR 904!
            var c3 = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Post-deadline second delivery isolation",
                Labels = ["round2"],
            }, BoardActor.Workflow(), CancellationToken.None);
            postDeadlineSecondDeliveryCardId = c3.Card.Id;

            var claim3a = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "pg-w3a",
                Labels = ["round2"],
                Scope = BoardDispatchScope.TeamPool,
                BoardIds = [boardId],
            }, CancellationToken.None);
            await dispatch.DeliverLeaseAsync(teamId, userId, claim3a!.Lease.Id, new DeliverBoardCardLeaseInput
            {
                LeaseToken = claim3a.LeaseToken,
                Summary = "Round 1 pre-deadline summary",
                PrUrl = "https://github.com/acme/repo/pull/903",
            }, CancellationToken.None);
            var c3Delivered1 = await db.BoardCardEvent.SingleAsync(e => e.CardId == postDeadlineSecondDeliveryCardId && e.EventType == "Delivered");
            c3Delivered1.CreatedDate = deadline.AddMinutes(-1);
            await db.SaveChangesAsync();

            await boards.SetCardStatusAsync(teamId, postDeadlineSecondDeliveryCardId, BoardCardStatus.PendingDispatch, "Post-deadline rework", BoardActor.User(userId), CancellationToken.None);
            var c3Rework = await db.BoardCardEvent.SingleAsync(e => e.CardId == postDeadlineSecondDeliveryCardId && e.EventType == "StatusChanged");
            c3Rework.CreatedDate = deadline.AddMinutes(1);
            await db.SaveChangesAsync();

            var claim3b = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "pg-w3b",
                Labels = ["round2"],
                Scope = BoardDispatchScope.TeamPool,
                BoardIds = [boardId],
            }, CancellationToken.None);
            await dispatch.DeliverLeaseAsync(teamId, userId, claim3b!.Lease.Id, new DeliverBoardCardLeaseInput
            {
                LeaseToken = claim3b.LeaseToken,
                Summary = "Round 2 post-deadline summary",
                PrUrl = "https://github.com/acme/repo/pull/904",
            }, CancellationToken.None);
            var c3Delivered2 = await db.BoardCardEvent
                .Where(e => e.CardId == postDeadlineSecondDeliveryCardId && e.EventType == "Delivered")
                .OrderByDescending(e => e.Sequence)
                .FirstAsync();
            c3Delivered2.CreatedDate = deadline.AddSeconds(90);
            await db.SaveChangesAsync();
        }

        var workflowId = await SeedMinimalWorkflowAsync(teamId, userId);
        var postRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var preRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var secondDelRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var postWaitId = Guid.NewGuid();
        var preWaitId = Guid.NewGuid();
        var secondDelWaitId = Guid.NewGuid();

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            await db.WorkflowRun.Where(r => r.Id == postRunId || r.Id == preRunId || r.Id == secondDelRunId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, WorkflowRunStatus.Suspended));

            db.WorkflowRunWait.AddRange(
                new WorkflowRunWait
                {
                    Id = postWaitId,
                    RunId = postRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = postDeadlineReworkCardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    WakeAt = deadline,
                    PayloadJson = JsonSerializer.Serialize(new { cardId = postDeadlineReworkCardId, waitFor = "Delivered", deadlineAt = deadline }),
                    CreatedAt = deadline.AddMinutes(-10),
                },
                new WorkflowRunWait
                {
                    Id = preWaitId,
                    RunId = preRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = preDeadlineReworkCardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    WakeAt = deadline,
                    PayloadJson = JsonSerializer.Serialize(new { cardId = preDeadlineReworkCardId, waitFor = "Delivered", deadlineAt = deadline }),
                    CreatedAt = deadline.AddMinutes(-10),
                },
                new WorkflowRunWait
                {
                    Id = secondDelWaitId,
                    RunId = secondDelRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = postDeadlineSecondDeliveryCardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    WakeAt = deadline,
                    PayloadJson = JsonSerializer.Serialize(new { cardId = postDeadlineSecondDeliveryCardId, waitFor = "Delivered", deadlineAt = deadline }),
                    CreatedAt = deadline.AddMinutes(-10),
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
                var reconciler = scope.Resolve<StuckRunReconcilerService>();
                var recovered = await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
                recovered.ShouldBeGreaterThanOrEqualTo(3);
            }

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                var postWait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == postWaitId);
                postWait.Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                using (var doc = JsonDocument.Parse(postWait.PayloadJson!))
                {
                    doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse("Postgres SQL + C# must keep pre-deadline satisfaction when rework occurred after deadline");
                    doc.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
                    doc.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/901");
                    doc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("Delivered at T-1m");
                    doc.RootElement.GetProperty("card").GetProperty("status").GetString().ShouldBe("PendingReview");
                    doc.RootElement.GetProperty("card").GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/901");
                    doc.RootElement.GetProperty("card").GetProperty("deliverySummary").GetString().ShouldBe("Delivered at T-1m");
                }

                var preWait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == preWaitId);
                preWait.Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                using (var doc = JsonDocument.Parse(preWait.PayloadJson!))
                {
                    doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeTrue("Postgres SQL + C# must time out when rework occurred before deadline");
                    doc.RootElement.GetProperty("cardId").GetGuid().ShouldBe(preDeadlineReworkCardId);
                    doc.RootElement.GetProperty("waitFor").GetString().ShouldBe("Delivered");
                }

                var secondDelWait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == secondDelWaitId);
                secondDelWait.Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                using (var doc = JsonDocument.Parse(secondDelWait.PayloadJson!))
                {
                    doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
                    doc.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
                    doc.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/903");
                    doc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("Round 1 pre-deadline summary");
                    doc.RootElement.GetProperty("card").GetProperty("status").GetString().ShouldBe("PendingReview");
                    doc.RootElement.GetProperty("card").GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/903");
                    doc.RootElement.GetProperty("card").GetProperty("deliverySummary").GetString().ShouldBe("Round 1 pre-deadline summary");
                }
            }
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    [Fact]
    public async Task Postgres_reconciler_treats_review_returned_as_rework_like_the_csharp_evaluator()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();
        var deadline = DateTimeOffset.UtcNow - StuckRunReconcilerService.BoardCardDeadlineLostAfter - TimeSpan.FromMinutes(3);

        Guid preDeadlineReturnCardId;
        Guid postDeadlineReturnCardId;
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var postCommit = scope.Resolve<IPostCommitActions>();
            var boards = new BoardService(db, new NoopBoardCardWaitNotifier(), postCommit, NullLogger<BoardService>.Instance);
            var dispatch = new BoardDispatchService(db, boards, new NoopBoardCardWaitNotifier(), postCommit, NullLogger<BoardDispatchService>.Instance);

            async Task<Guid> DeliverAndReturnAsync(
                string title, string label, string clientInstanceId, string prUrl,
                DateTimeOffset deliveredAt, DateTimeOffset returnedAt)
            {
                var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = title,
                    Labels = [label],
                }, BoardActor.Workflow(), CancellationToken.None);
                var cardId = created.Card.Id;

                var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
                {
                    ClientInstanceId = clientInstanceId,
                    Labels = [label],
                    Scope = BoardDispatchScope.TeamPool,
                    BoardIds = [boardId],
                }, CancellationToken.None);
                await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
                {
                    LeaseToken = claim.LeaseToken,
                    Summary = $"{title} delivered",
                    PrUrl = prUrl,
                }, CancellationToken.None);
                var delivered = await db.BoardCardEvent.SingleAsync(e => e.CardId == cardId && e.EventType == "Delivered");
                delivered.CreatedDate = deliveredAt;
                await db.SaveChangesAsync();

                var card = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == cardId);
                card.Status.ShouldBe(BoardCardStatus.PendingReview);
                await boards.ReturnCardReviewAsync(
                    teamId, cardId, card.AssignmentRevision, card.DeliveredAt, "Needs rework", BoardActor.User(userId), CancellationToken.None);
                var returned = await db.BoardCardEvent.SingleAsync(e => e.CardId == cardId && e.EventType == "ReviewReturned");
                returned.CreatedDate = returnedAt;
                await db.SaveChangesAsync();
                return cardId;
            }

            // Card 1: delivered at T-2m, returned (ReviewReturned) BEFORE the deadline at T-1m -> MUST time out.
            preDeadlineReturnCardId = await DeliverAndReturnAsync(
                "Pre-deadline return SQL parity", "rr-pre", "pg-rr-1",
                "https://github.com/acme/repo/pull/911", deadline.AddMinutes(-2), deadline.AddMinutes(-1));

            // Card 2: delivered at T-2m, returned AFTER the deadline at T+1m -> MUST keep the pre-deadline delivery.
            postDeadlineReturnCardId = await DeliverAndReturnAsync(
                "Post-deadline return SQL parity", "rr-post", "pg-rr-2",
                "https://github.com/acme/repo/pull/912", deadline.AddMinutes(-2), deadline.AddMinutes(1));
        }

        var workflowId = await SeedMinimalWorkflowAsync(teamId, userId);
        var preRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var postRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var preWaitId = Guid.NewGuid();
        var postWaitId = Guid.NewGuid();

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            await db.WorkflowRun.Where(r => r.Id == preRunId || r.Id == postRunId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, WorkflowRunStatus.Suspended));

            db.WorkflowRunWait.AddRange(
                new WorkflowRunWait
                {
                    Id = preWaitId,
                    RunId = preRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = preDeadlineReturnCardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    WakeAt = deadline,
                    PayloadJson = JsonSerializer.Serialize(new { cardId = preDeadlineReturnCardId, waitFor = "Delivered", deadlineAt = deadline }),
                    CreatedAt = deadline.AddMinutes(-10),
                },
                new WorkflowRunWait
                {
                    Id = postWaitId,
                    RunId = postRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = postDeadlineReturnCardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    WakeAt = deadline,
                    PayloadJson = JsonSerializer.Serialize(new { cardId = postDeadlineReturnCardId, waitFor = "Delivered", deadlineAt = deadline }),
                    CreatedAt = deadline.AddMinutes(-10),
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
                var reconciler = scope.Resolve<StuckRunReconcilerService>();
                var recovered = await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
                recovered.ShouldBeGreaterThanOrEqualTo(2);
            }

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                var preWait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == preWaitId);
                preWait.Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                using (var doc = JsonDocument.Parse(preWait.PayloadJson!))
                {
                    doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeTrue("Postgres SQL + C# must treat a ReviewReturned before the deadline as rework");
                    doc.RootElement.GetProperty("cardId").GetGuid().ShouldBe(preDeadlineReturnCardId);
                    doc.RootElement.GetProperty("waitFor").GetString().ShouldBe("Delivered");
                }

                var postWait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == postWaitId);
                postWait.Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                using (var doc = JsonDocument.Parse(postWait.PayloadJson!))
                {
                    doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse("Postgres SQL + C# must keep the pre-deadline delivery when ReviewReturned happened after the deadline");
                    doc.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
                    doc.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/912");
                    doc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("Post-deadline return SQL parity delivered");
                    doc.RootElement.GetProperty("card").GetProperty("status").GetString().ShouldBe("PendingReview");
                    doc.RootElement.GetProperty("card").GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/912");
                    doc.RootElement.GetProperty("card").GetProperty("deliverySummary").GetString().ShouldBe("Post-deadline return SQL parity delivered");
                }
            }
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    [Fact]
    public async Task Postgres_ListCardsPage_returns_board_level_latest_event_sequence_watermark()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();

        using var scope = _fixture.BeginScope();
        var boards = scope.Resolve<IBoardService>();

        var older = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = boardId,
            Title = "Older page 2 card",
        }, BoardActor.User(userId), CancellationToken.None);
        await Task.Delay(15);
        var newer = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = boardId,
            Title = "Newer page 1 card",
        }, BoardActor.User(userId), CancellationToken.None);

        var latestEvent = await boards.CommentCardAsync(teamId, older.Card.Id, "Updated older card", BoardActor.User(userId), CancellationToken.None);

        var page1 = await boards.ListCardsPageAsync(teamId, new ListBoardCardsFilter
        {
            BoardId = boardId,
            Limit = 1,
        }, CancellationToken.None);

        page1.Items.Single().Id.ShouldBe(newer.Card.Id);
        page1.LatestEventSequence.ShouldBe(latestEvent.Sequence);
        page1.LatestEventSequence!.Value.ShouldBeGreaterThan(page1.Items[0].LatestEventSequence);
    }

    /// <summary>
    /// Runs an action on a second independent PostgreSQL connection right after the first SELECT against
    /// <c>board_card</c> executes on the intercepted connection, deterministically opening the exact window
    /// between reading the card row and finishing hydration.
    /// </summary>
    private sealed class TriggerAfterFirstBoardCardSelectInterceptor : DbCommandInterceptor
    {
        private readonly Func<CancellationToken, Task> _onFirstBoardCardSelect;
        private int _fired;

        public TriggerAfterFirstBoardCardSelectInterceptor(Func<CancellationToken, Task> onFirstBoardCardSelect) =>
            _onFirstBoardCardSelect = onFirstBoardCardSelect;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("board_card", StringComparison.OrdinalIgnoreCase)
                && !command.CommandText.Contains("board_card_lease", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                await _onFirstBoardCardSelect(cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
    }

    [Fact]
    public async Task Postgres_wait_card_atomic_snapshot_never_misses_concurrent_delivery_for_unbounded_or_bounded_waits()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();
        var workflowId = await SeedMinimalWorkflowAsync(teamId, userId);

        async Task VerifyPathAsync(int? timeoutMinutes, string label)
        {
            Guid cardId;
            Guid leaseId;
            string leaseToken;
            long claimedEventSeq;

            using (var scope = _fixture.BeginScope())
            {
                var boards = scope.Resolve<IBoardService>();
                var dispatch = scope.Resolve<IBoardDispatchService>();

                var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = $"Atomic snapshot wait test ({label})",
                    Labels = [label],
                    CompletionPolicyOverride = BoardCompletionPolicy.OnDelivery,
                }, BoardActor.Workflow(), CancellationToken.None);
                cardId = created.Card.Id;

                var claimed = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
                {
                    ClientInstanceId = $"snap-worker-{label}",
                    Labels = [label],
                    Scope = BoardDispatchScope.TeamPool,
                    BoardIds = [boardId],
                }, CancellationToken.None);
                claimed.ShouldNotBeNull();
                leaseId = claimed!.Lease.Id;
                leaseToken = claimed.LeaseToken;
                claimedEventSeq = claimed.Card.LatestEventSequence;
            }

            long completedEventSeq = 0;
            var deliveryFired = false;

            // Connection 1 intercepts the BoardCard SELECT inside BoardWaitCardNode -> GetCardAsync and
            // commits DeliverLeaseAsync (InProgress -> Done + Delivered + Completed events) on Connection 2
            // BEFORE Connection 1 finishes hydrating. Because GetCardAsync projects both Card and
            // LatestEventSequence in ONE single SQL statement (one PostgreSQL MVCC snapshot), Connection 1
            // must record parkedAtEventSequence == claimedEventSeq (< completedEventSeq), NEVER completedEventSeq.
            var interceptor = new TriggerAfterFirstBoardCardSelectInterceptor(async ct =>
            {
                using var deliverScope = _fixture.BeginScope();
                var deliverDb = deliverScope.Resolve<CodeSpaceDbContext>();
                var deliverPostCommit = deliverScope.Resolve<IPostCommitActions>();
                var deliverBoards = new BoardService(deliverDb, new NoopBoardCardWaitNotifier(), deliverPostCommit, NullLogger<BoardService>.Instance);
                var deliverDispatch = new BoardDispatchService(deliverDb, deliverBoards, new NoopBoardCardWaitNotifier(), deliverPostCommit, NullLogger<BoardDispatchService>.Instance);

                var delivered = await deliverDispatch.DeliverLeaseAsync(teamId, userId, leaseId, new DeliverBoardCardLeaseInput
                {
                    LeaseToken = leaseToken,
                    Summary = $"Concurrent auto-complete ({label})",
                    PrUrl = $"https://github.com/acme/repo/pull/{(timeoutMinutes.HasValue ? 702 : 701)}",
                }, ct);
                delivered.CompletedImmediately.ShouldBeTrue();
                completedEventSeq = delivered.Card.LatestEventSequence;
                deliveryFired = true;
            });

            await using var waitDb = CreateInterceptedDb(interceptor);
            var waitBoards = CreateDirectBoardService(waitDb);
            var waitNode = new CodeSpace.Core.Services.Workflows.Nodes.Builtin.BoardWaitCardNode(waitBoards);

            var inputs = new Dictionary<string, JsonElement>
            {
                ["cardId"] = JsonSerializer.SerializeToElement(cardId.ToString()),
                ["waitFor"] = JsonSerializer.SerializeToElement("Done"),
            };
            if (timeoutMinutes.HasValue)
                inputs["timeoutMinutes"] = JsonSerializer.SerializeToElement(timeoutMinutes.Value);

            var waitRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
            var runScope = new NodeRunScope
            {
                Trigger = new Dictionary<string, JsonElement>(),
                Sys = new Dictionary<string, JsonElement>
                {
                    [SystemScopeKeys.TeamId] = JsonSerializer.SerializeToElement(teamId.ToString()),
                    [SystemScopeKeys.WorkflowRunId] = JsonSerializer.SerializeToElement(waitRunId.ToString()),
                },
            };
            var ctx = new NodeRunContext
            {
                NodeId = "wait",
                Scope = runScope,
                Inputs = inputs,
                Config = new Dictionary<string, JsonElement>(),
                RawInputs = JsonSerializer.SerializeToElement(inputs),
                RawConfig = WorkflowsTestSeed.EmptyJson(),
                Logger = NullLogger.Instance,
                Observability = NodeObservability.NoOp,
            };

            var suspendResult = await waitNode.RunAsync(ctx, CancellationToken.None);
            deliveryFired.ShouldBeTrue("Connection 2 delivery must have committed during Connection 1 GetCardAsync");
            completedEventSeq.ShouldBeGreaterThan(claimedEventSeq);

            // Connection 1 read InProgress in its snapshot and parked — verify parkedAtEventSequence came from the SAME snapshot!
            suspendResult.Status.ShouldBe(NodeStatus.Suspended);
            suspendResult.SuspendUntil.ShouldNotBeNull();
            BoardCardWaitPayload.TryReadParkedAtEventSequence(suspendResult.SuspendUntil!.Payload, out var parkedSeq).ShouldBeTrue();
            parkedSeq.ShouldBe(claimedEventSeq, "parkedAtEventSequence must come from the same MVCC snapshot as InProgress, not post-delivery Completed");
            parkedSeq.ShouldBeLessThan(completedEventSeq);

            // Persist the parked wait row (simulating post-commit notification already missed while parking).
            var waitId = Guid.NewGuid();
            using (var waitScope = _fixture.BeginScope())
            {
                var db = waitScope.Resolve<CodeSpaceDbContext>();
                await db.WorkflowRun.Where(r => r.Id == waitRunId)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, WorkflowRunStatus.Suspended));
                db.WorkflowRunWait.Add(new WorkflowRunWait
                {
                    Id = waitId,
                    RunId = waitRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = cardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    WakeAt = suspendResult.SuspendUntil.DeadlineAt,
                    PayloadJson = suspendResult.SuspendUntil.Payload.GetRawText(),
                    CreatedAt = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync();
            }

            // Reconciler on real Postgres SQL MUST consume the concurrent Completed event and wake with timedOut=false!
            var jobClient = ResolveJobClient();
            var prevAuto = jobClient.AutoExecute;
            jobClient.Clear();
            jobClient.AutoExecute = false;
            try
            {
                using (var recScope = _fixture.BeginScope())
                {
                    var reconciler = recScope.Resolve<StuckRunReconcilerService>();
                    var recovered = await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
                    recovered.ShouldBeGreaterThanOrEqualTo(1);
                }

                using (var verify = _fixture.BeginScope())
                {
                    var db = verify.Resolve<CodeSpaceDbContext>();
                    var resolved = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitId);
                    resolved.Status.ShouldBe(WorkflowWaitStatuses.Resolved, $"{label} wait must consume concurrent Done event and never strand");
                    using var doc = JsonDocument.Parse(resolved.PayloadJson!);
                    doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
                    doc.RootElement.GetProperty("status").GetString().ShouldBe("Done");
                    doc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe($"Concurrent auto-complete ({label})");
                }

                // For bounded waits, also verify direct timeout-payload resume through BoardWaitCardNode consumes Completed (timedOut=false).
                if (timeoutMinutes.HasValue)
                {
                    using var nodeScope = _fixture.BeginScope();
                    var liveWaitNode = new CodeSpace.Core.Services.Workflows.Nodes.Builtin.BoardWaitCardNode(nodeScope.Resolve<IBoardService>());
                    var resumed = await liveWaitNode.RunAsync(new NodeRunContext
                    {
                        NodeId = "wait",
                        Scope = ctx.Scope,
                        Inputs = inputs,
                        Config = ctx.Config,
                        RawInputs = ctx.RawInputs,
                        RawConfig = ctx.RawConfig,
                        ResumePayload = suspendResult.SuspendUntil.TimeoutPayload,
                        Logger = NullLogger.Instance,
                        Observability = NodeObservability.NoOp,
                    }, CancellationToken.None);
                    resumed.Status.ShouldBe(NodeStatus.Success);
                    resumed.Outputs["timedOut"].GetBoolean().ShouldBeFalse();
                    resumed.Outputs["status"].GetString().ShouldBe("Done");
                    resumed.Outputs["deliverySummary"].GetString().ShouldBe($"Concurrent auto-complete ({label})");
                }
            }
            finally
            {
                jobClient.AutoExecute = prevAuto;
            }
        }

        await VerifyPathAsync(timeoutMinutes: null, label: "unbounded");
        await VerifyPathAsync(timeoutMinutes: 10, label: "bounded");
    }

    [Fact]
    public async Task Postgres_post_deadline_pr_url_update_preserves_matched_delivery_pr_across_notifier_timeout_and_reconciler()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();
        var deadline = DateTimeOffset.UtcNow - StuckRunReconcilerService.BoardCardDeadlineLostAfter - TimeSpan.FromMinutes(3);

        Guid cardId;
        BoardCardDto deliveredCardSnapshot;
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var postCommit = scope.Resolve<IPostCommitActions>();
            var boards = new BoardService(db, new NoopBoardCardWaitNotifier(), postCommit, NullLogger<BoardService>.Instance);
            var dispatch = new BoardDispatchService(db, boards, new NoopBoardCardWaitNotifier(), postCommit, NullLogger<BoardDispatchService>.Instance);

            var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Postgres post-deadline PR URL edit",
                Labels = ["pg-pr-edit"],
            }, BoardActor.Workflow(), CancellationToken.None);
            cardId = created.Card.Id;

            var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "pg-pr-worker",
                AgentName = "PG Worker",
                Labels = ["pg-pr-edit"],
                Scope = BoardDispatchScope.TeamPool,
                BoardIds = [boardId],
            }, CancellationToken.None);
            var delivered = await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
            {
                LeaseToken = claim.LeaseToken,
                Summary = "PG delivered PR A before deadline",
                PrUrl = "https://github.com/acme/repo/pull/910",
            }, CancellationToken.None);
            deliveredCardSnapshot = delivered.Card;

            var deliveredEv = await db.BoardCardEvent.SingleAsync(e => e.CardId == cardId && e.EventType == "Delivered");
            deliveredEv.CreatedDate = deadline.AddMinutes(-1);
            await db.SaveChangesAsync();

            var updated = await boards.UpdateCardAsync(teamId, cardId, new UpdateBoardCardInput
            {
                PrUrl = "https://github.com/acme/repo/pull/920",
            }, BoardActor.Workflow(), CancellationToken.None);
            updated.Status.ShouldBe(BoardCardStatus.PendingReview);
            updated.PrUrl.ShouldBe("https://github.com/acme/repo/pull/920");

            var updatedEv = await db.BoardCardEvent.SingleAsync(e => e.CardId == cardId && e.EventType == "Updated");
            updatedEv.CreatedDate = deadline.AddMinutes(1);
            await db.SaveChangesAsync();
        }

        // 1. Timeout resume via BoardWaitCardNode.
        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var waitNode = new BoardWaitCardNode(boards);
            var timeoutPayload = JsonSerializer.SerializeToElement(new
            {
                cardId,
                waitFor = "Delivered",
                timedOut = true,
                deadlineAt = deadline,
            });
            var ctx = new NodeRunContext
            {
                NodeId = "wait_pr_edit",
                Config = new Dictionary<string, JsonElement>(),
                RawConfig = JsonDocument.Parse("{}").RootElement,
                RawInputs = JsonDocument.Parse("{}").RootElement,
                Inputs = new Dictionary<string, JsonElement>
                {
                    ["cardId"] = JsonSerializer.SerializeToElement(cardId.ToString()),
                    ["waitFor"] = JsonSerializer.SerializeToElement("Delivered"),
                },
                Scope = new NodeRunScope
                {
                    Trigger = new Dictionary<string, JsonElement>(),
                    Sys = new Dictionary<string, JsonElement>
                    {
                        [SystemScopeKeys.TeamId] = JsonSerializer.SerializeToElement(teamId.ToString()),
                        [SystemScopeKeys.WorkflowRunId] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString()),
                    },
                },
                ResumePayload = timeoutPayload,
                Logger = NullLogger.Instance,
                Observability = NodeObservability.NoOp,
            };

            var res = await waitNode.RunAsync(ctx, CancellationToken.None);
            res.Status.ShouldBe(NodeStatus.Success);
            res.Outputs["timedOut"].GetBoolean().ShouldBeFalse();
            res.Outputs["status"].GetString().ShouldBe("PendingReview");
            res.Outputs["prUrl"].GetString().ShouldBe("https://github.com/acme/repo/pull/910");
            res.Outputs["deliverySummary"].GetString().ShouldBe("PG delivered PR A before deadline");
            res.Outputs["card"].GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/910");
        }

        var workflowId = await SeedMinimalWorkflowAsync(teamId, userId);
        var notifierRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var reconcilerRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var notifierWaitId = Guid.NewGuid();
        var reconcilerWaitId = Guid.NewGuid();

        var jobClient = ResolveJobClient();
        var prevAuto = jobClient.AutoExecute;
        jobClient.Clear();
        jobClient.AutoExecute = false;
        try
        {
            // 2. Notifier path (delayed callback running after post-deadline board.update_card).
            using (var scope = _fixture.BeginScope())
            {
                var db = scope.Resolve<CodeSpaceDbContext>();
                await db.WorkflowRun.Where(r => r.Id == notifierRunId)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, WorkflowRunStatus.Suspended));
                db.WorkflowRunWait.Add(new WorkflowRunWait
                {
                    Id = notifierWaitId,
                    RunId = notifierRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = cardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    WakeAt = deadline,
                    PayloadJson = JsonSerializer.Serialize(new { cardId, waitFor = "Delivered", deadlineAt = deadline }),
                    CreatedAt = deadline.AddMinutes(-10),
                });
                await db.SaveChangesAsync();

                var notifier = scope.Resolve<IBoardCardWaitNotifier>();
                await notifier.NotifyCardChangedAsync(deliveredCardSnapshot, CancellationToken.None);
            }

            // 3. Reconciler background sweep path.
            using (var scope = _fixture.BeginScope())
            {
                var db = scope.Resolve<CodeSpaceDbContext>();
                await db.WorkflowRun.Where(r => r.Id == reconcilerRunId)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, WorkflowRunStatus.Suspended));
                db.WorkflowRunWait.Add(new WorkflowRunWait
                {
                    Id = reconcilerWaitId,
                    RunId = reconcilerRunId,
                    NodeId = "wait",
                    IterationKey = "",
                    WaitKind = WorkflowWaitKinds.BoardCard,
                    Token = cardId.ToString(),
                    Status = WorkflowWaitStatuses.Pending,
                    WakeAt = deadline,
                    PayloadJson = JsonSerializer.Serialize(new { cardId, waitFor = "Delivered", deadlineAt = deadline }),
                    CreatedAt = deadline.AddMinutes(-10),
                });
                await db.SaveChangesAsync();

                var reconciler = scope.Resolve<StuckRunReconcilerService>();
                var recovered = await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
                recovered.ShouldBeGreaterThanOrEqualTo(1);
            }

            using (var verify = _fixture.BeginScope())
            {
                var db = verify.Resolve<CodeSpaceDbContext>();
                foreach (var waitId in new[] { notifierWaitId, reconcilerWaitId })
                {
                    var w = await db.WorkflowRunWait.AsNoTracking().SingleAsync(x => x.Id == waitId);
                    w.Status.ShouldBe(WorkflowWaitStatuses.Resolved);
                    using var doc = JsonDocument.Parse(w.PayloadJson!);
                    doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
                    doc.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
                    doc.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/910");
                    doc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("PG delivered PR A before deadline");
                    doc.RootElement.GetProperty("card").GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/910");
                }
            }
        }
        finally
        {
            jobClient.AutoExecute = prevAuto;
        }
    }

    private static WorkflowDefinition TwoParallelTopLevelWaitCardsDefinition(Guid cardAId, Guid cardBId) => new()
    {
        SchemaVersion = 1,
        Nodes =
        [
            new NodeDefinition { Id = "start", TypeKey = "trigger.manual", Config = WorkflowsTestSeed.EmptyJson(), Inputs = WorkflowsTestSeed.EmptyJson() },
            new NodeDefinition
            {
                Id = "waitA",
                TypeKey = "board.wait_card",
                Config = WorkflowsTestSeed.EmptyJson(),
                Inputs = WorkflowsTestSeed.Json($$"""{ "cardId": "{{cardAId}}", "waitFor": "Delivered", "timeoutMinutes": 10 }"""),
            },
            new NodeDefinition
            {
                Id = "waitB",
                TypeKey = "board.wait_card",
                Config = WorkflowsTestSeed.EmptyJson(),
                Inputs = WorkflowsTestSeed.Json($$"""{ "cardId": "{{cardBId}}", "waitFor": "Delivered", "timeoutMinutes": 10 }"""),
            },
            new NodeDefinition
            {
                Id = "done",
                TypeKey = "builtin.terminal",
                Config = WorkflowsTestSeed.EmptyJson(),
                Inputs = WorkflowsTestSeed.Json("""{ "aTimedOut": "{{nodes.waitA.outputs.timedOut}}", "bTimedOut": "{{nodes.waitB.outputs.timedOut}}" }"""),
            },
        ],
        Edges =
        [
            new EdgeDefinition { From = "start", To = "waitA" },
            new EdgeDefinition { From = "start", To = "waitB" },
            new EdgeDefinition { From = "waitA", To = "done" },
            new EdgeDefinition { From = "waitB", To = "done" },
        ],
    };
}
