using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Boards;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Boards;

/// <summary>
/// Real PostgreSQL regression tests for concurrent overlapping split creation (topping up missing labels)
/// and canonical sorted label storage matching PostgreSQL ux_board_card_source_labels uniqueness.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public class BoardConcurrentDedupeTests
{
    private readonly PostgresFixture _fixture;

    public BoardConcurrentDedupeTests(PostgresFixture fixture) { _fixture = fixture; }

    [Fact]
    public async Task Concurrent_overlapping_split_creates_persist_all_requested_labels_without_duplicates()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();
        const string sourceId = "ISSUE-CONCURRENT-OVERLAP";

        // Run multiple overlapping rounds to exercise real 23505 collisions on ux_board_card_source_labels.
        for (var round = 0; round < 5; round++)
        {
            var roundSource = $"{sourceId}-{round}";
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<CreateBoardCardResult> RunCreateAsync(string[] labels)
            {
                using var scope = _fixture.BeginScope();
                var boards = scope.Resolve<IBoardService>();
                await gate.Task;
                return await boards.CreateCardAsync(teamId, new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = $"Overlap {round}",
                    Labels = labels,
                    SplitMode = "by_label",
                    SourceType = "tracker",
                    SourceId = roundSource,
                }, BoardActor.Workflow(), CancellationToken.None);
            }

            var t1 = RunCreateAsync(["a", "b"]);
            var t2 = RunCreateAsync(["a", "c"]);
            gate.SetResult();

            var results = await Task.WhenAll(t1, t2);
            results.Length.ShouldBe(2);

            using var verifyScope = _fixture.BeginScope();
            var db = verifyScope.Resolve<CodeSpaceDbContext>();
            var persisted = await db.BoardCard.AsNoTracking()
                .Where(c => c.TeamId == teamId && c.BoardId == boardId && c.SourceId == roundSource && c.DeletedDate == null)
                .OrderBy(c => c.CardNumber)
                .ToListAsync();

            persisted.Count.ShouldBe(3, $"Round {round} must persist a, b, and c");
            persisted.SelectMany(c => BoardCardStateMachine.ParseLabels(c.LabelsJson)).OrderBy(l => l).ShouldBe(["a", "b", "c"]);
            persisted.Select(c => c.CardNumber).Distinct().Count().ShouldBe(3);
        }
    }

    [Fact]
    public async Task Concurrent_identical_split_creates_produce_zero_duplicates()
    {
        var (teamId, _, boardId) = await SeedTeamAndBoardAsync();
        const string sourceId = "ISSUE-CONCURRENT-IDENTICAL";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<CreateBoardCardResult> RunCreateAsync()
        {
            using var scope = _fixture.BeginScope();
            var boards = scope.Resolve<IBoardService>();
            await gate.Task;
            return await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Identical split",
                Labels = ["frontend", "backend"],
                SplitMode = "by_label",
                SourceType = "tracker",
                SourceId = sourceId,
            }, BoardActor.Workflow(), CancellationToken.None);
        }

        var t1 = RunCreateAsync();
        var t2 = RunCreateAsync();
        var t3 = RunCreateAsync();
        gate.SetResult();

        await Task.WhenAll(t1, t2, t3);

        using var verifyScope = _fixture.BeginScope();
        var db = verifyScope.Resolve<CodeSpaceDbContext>();
        var persisted = await db.BoardCard.AsNoTracking()
            .Where(c => c.TeamId == teamId && c.BoardId == boardId && c.SourceId == sourceId && c.DeletedDate == null)
            .ToListAsync();

        persisted.Count.ShouldBe(2);
        persisted.SelectMany(c => BoardCardStateMachine.ParseLabels(c.LabelsJson)).OrderBy(l => l).ShouldBe(["backend", "frontend"]);
    }

    [Fact]
    public async Task Concurrent_single_mode_reversed_labels_dedupe_to_one_canonical_card_in_postgres()
    {
        var (teamId, _, boardId) = await SeedTeamAndBoardAsync();

        for (var round = 0; round < 5; round++)
        {
            var sourceId = $"ISSUE-SINGLE-ORDER-{round}";
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<CreateBoardCardResult> RunCreateAsync(string[] labels)
            {
                using var scope = _fixture.BeginScope();
                var boards = scope.Resolve<IBoardService>();
                await gate.Task;
                return await boards.CreateCardAsync(teamId, new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = "Fullstack reversed labels",
                    Labels = labels,
                    SplitMode = "single",
                    SourceType = "tracker",
                    SourceId = sourceId,
                }, BoardActor.Workflow(), CancellationToken.None);
            }

            var t1 = RunCreateAsync(["Frontend", "backend"]);
            var t2 = RunCreateAsync([" backend ", "frontend"]);
            gate.SetResult();

            var results = await Task.WhenAll(t1, t2);
            results[0].Card.Id.ShouldBe(results[1].Card.Id);

            using var verifyScope = _fixture.BeginScope();
            var db = verifyScope.Resolve<CodeSpaceDbContext>();
            var persisted = await db.BoardCard.AsNoTracking()
                .Where(c => c.TeamId == teamId && c.BoardId == boardId && c.SourceId == sourceId && c.DeletedDate == null)
                .ToListAsync();

            persisted.Count.ShouldBe(1);
            BoardCardStateMachine.ParseLabels(persisted[0].LabelsJson).ShouldBe(["backend", "frontend"]);
        }
    }

    [Fact]
    public async Task P2_2_concurrent_disjoint_split_creates_for_same_source_share_one_split_batch_id()
    {
        var (teamId, _, boardId) = await SeedTeamAndBoardAsync();

        for (var round = 0; round < 5; round++)
        {
            var sourceId = $"ISSUE-DISJOINT-SPLIT-{round}";
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<CreateBoardCardResult> RunCreateAsync(string[] labels)
            {
                using var scope = _fixture.BeginScope();
                var boards = scope.Resolve<IBoardService>();
                await gate.Task;
                return await boards.CreateCardAsync(teamId, new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = $"Disjoint {round}",
                    Labels = labels,
                    SplitMode = "by_label",
                    SourceType = "tracker",
                    SourceId = sourceId,
                }, BoardActor.Workflow(), CancellationToken.None);
            }

            var t1 = RunCreateAsync(["a", "b"]);
            var t2 = RunCreateAsync(["c", "d"]);
            gate.SetResult();

            var results = await Task.WhenAll(t1, t2);
            results[0].SplitBatchId.ShouldNotBeNull();
            results[1].SplitBatchId.ShouldBe(results[0].SplitBatchId);

            using var verifyScope = _fixture.BeginScope();
            var db = verifyScope.Resolve<CodeSpaceDbContext>();
            var persisted = await db.BoardCard.AsNoTracking()
                .Where(c => c.TeamId == teamId && c.BoardId == boardId && c.SourceId == sourceId && c.DeletedDate == null)
                .OrderBy(c => c.CardNumber)
                .ToListAsync();

            persisted.Count.ShouldBe(4, $"Round {round} must persist a, b, c, d");
            persisted.SelectMany(c => BoardCardStateMachine.ParseLabels(c.LabelsJson)).OrderBy(l => l).ShouldBe(["a", "b", "c", "d"]);
            persisted.Select(c => c.SplitBatchId).Distinct().Count().ShouldBe(1, $"Round {round} must share a single SplitBatchId");
            persisted[0].SplitBatchId.ShouldNotBeNull();
        }
    }

    [Fact]
    public async Task P2_2_failed_card_updates_do_not_poison_shared_postgres_db_context()
    {
        var (teamId, _, boardId) = await SeedTeamAndBoardAsync();

        Guid cardAId;
        Guid cardBId;
        using (var seedScope = _fixture.BeginScope())
        {
            var boards = seedScope.Resolve<IBoardService>();
            var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Shared source",
                Labels = ["alpha", "beta"],
                SplitMode = "by_label",
                SourceType = "tracker",
                SourceId = "ISSUE-DIRTY-CTX",
            }, BoardActor.Workflow(), CancellationToken.None);
            cardAId = created.Cards.Single(c => c.Labels.Contains("alpha")).Id;
            cardBId = created.Cards.Single(c => c.Labels.Contains("beta")).Id;
        }

        // Case 1: Invalid prUrl after valid title leaves shared DbContext clean so subsequent workflow SaveChanges
        // does not silently persist the rejected title.
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var boards = scope.Resolve<IBoardService>();

            var ex = await Should.ThrowAsync<BoardException>(() => boards.UpdateCardAsync(teamId, cardAId, new UpdateBoardCardInput
            {
                Title = "Leaked title",
                PrUrl = "javascript:alert(1)",
            }, BoardActor.Workflow(), CancellationToken.None));
            ex.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

            // Simulate WorkflowEngine writing a record on the SAME scoped DbContext.
            db.BoardCardEvent.Add(new BoardCardEvent
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                CardId = cardAId,
                EventType = "Commented",
                ActorType = BoardEventActorType.Workflow,
                ActorNameSnapshot = "Workflow",
                BodyMd = "Error branch ran after invalid prUrl",
                PayloadJson = "{}",
                CreatedDate = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        // Case 2: Unique constraint violation (ux_board_card_source_labels) on UpdateCardAsync discards pending
        // board mutations and maps to BoardException.Duplicate, leaving the shared DbContext (and ambient tx) usable.
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var boards = scope.Resolve<IBoardService>();

            await using var ambientTx = await db.Database.BeginTransactionAsync();

            var ex = await Should.ThrowAsync<BoardException>(() => boards.UpdateCardAsync(teamId, cardBId, new UpdateBoardCardInput
            {
                Labels = ["alpha"],
            }, BoardActor.Workflow(), CancellationToken.None));
            ex.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);

            // Subsequent save on the SAME DbContext inside the SAME transaction must succeed cleanly.
            db.BoardCardEvent.Add(new BoardCardEvent
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                CardId = cardBId,
                EventType = "Commented",
                ActorType = BoardEventActorType.Workflow,
                ActorNameSnapshot = "Workflow",
                BodyMd = "Error branch ran after duplicate labels",
                PayloadJson = "{}",
                CreatedDate = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            await ambientTx.CommitAsync();
        }

        using (var verifyScope = _fixture.BeginScope())
        {
            var boards = verifyScope.Resolve<IBoardService>();
            var detailA = await boards.GetCardDetailAsync(teamId, cardAId, CancellationToken.None);
            detailA!.Card.Title.ShouldBe("Shared source [alpha]");
            detailA.Timeline.ShouldNotContain(e => e.EventType == "Updated");
            detailA.Timeline.ShouldContain(e => e.BodyMd == "Error branch ran after invalid prUrl");

            var detailB = await boards.GetCardDetailAsync(teamId, cardBId, CancellationToken.None);
            detailB!.Card.Labels.ShouldBe(["beta"]);
            detailB.Timeline.ShouldNotContain(e => e.EventType == "Updated");
            detailB.Timeline.ShouldContain(e => e.BodyMd == "Error branch ran after duplicate labels");
        }
    }

    [Fact]
    public async Task P2_1_guarded_set_status_rejects_stale_pr_after_rework_without_revoking_new_lease_in_postgres()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();
        const string oldPrUrl = "https://github.com/acme/repo/pull/101";

        Guid cardId;
        Guid worker2LeaseId;
        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var dispatch = scope.Resolve<IBoardDispatchService>();

            var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Guarded merge race",
                Labels = ["frontend"],
            }, BoardActor.Workflow(), CancellationToken.None);
            cardId = created.Card.Id;

            var claim1 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "worker-1",
                Labels = ["frontend"],
                Scope = BoardDispatchScope.TeamPool,
            }, CancellationToken.None);
            await dispatch.DeliverLeaseAsync(teamId, userId, claim1!.Lease.Id, new DeliverBoardCardLeaseInput
            {
                LeaseToken = claim1.LeaseToken,
                Summary = "Round 1",
                PrUrl = oldPrUrl,
            }, CancellationToken.None);

            // Merge workflow already resolved cardId before rework happened.
            var found = await boards.ListCardsAsync(teamId, new ListBoardCardsFilter { BoardId = boardId, PrUrl = oldPrUrl }, CancellationToken.None);
            found.Select(c => c.Id).ShouldBe([cardId]);

            // Card gets rejected and Worker 2 claims it before set_status executes.
            await boards.SetCardStatusAsync(teamId, cardId, BoardCardStatus.PendingDispatch, "Rejected", BoardActor.Workflow(), CancellationToken.None);
            var claim2 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "worker-2",
                Labels = ["frontend"],
                Scope = BoardDispatchScope.TeamPool,
            }, CancellationToken.None);
            worker2LeaseId = claim2!.Lease.Id;
        }

        using (var mergeScope = _fixture.BeginScope())
        {
            var boards = mergeScope.Resolve<IBoardService>();
            var ex = await Should.ThrowAsync<BoardException>(() =>
                boards.SetCardStatusAsync(teamId, cardId, BoardCardStatus.Done, "Old PR merged", BoardActor.Workflow(), oldPrUrl, CancellationToken.None));
            ex.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);
        }

        using (var verifyScope = _fixture.BeginScope())
        {
            var db = verifyScope.Resolve<CodeSpaceDbContext>();
            var card = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == cardId);
            card.Status.ShouldBe(BoardCardStatus.InProgress);
            card.ActiveLeaseId.ShouldBe(worker2LeaseId);

            var lease = await db.BoardCardLease.AsNoTracking().SingleAsync(l => l.Id == worker2LeaseId);
            lease.Status.ShouldBe(BoardLeaseStatus.Active);
        }
    }

    [Fact]
    public async Task P3_4_unicode_supplementary_labels_match_postgres_c_collation_and_dedupe()
    {
        var (teamId, userId, boardId) = await SeedTeamAndBoardAsync();
        const string sourceId = "ISSUE-UNICODE-COLLATE";
        string[] rawLabels = ["🚀", "！", "backend"];

        // Compute the exact canonical JSONB array that migration 0258 produces using PostgreSQL COLLATE "C".
        string postgresCanonicalJson;
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var rawJson = System.Text.Json.JsonSerializer.Serialize(rawLabels);
            var rows = await db.Database.SqlQuery<string>($"""
                SELECT COALESCE(jsonb_agg(val ORDER BY val COLLATE "C"), '[]'::jsonb)::text AS "Value"
                FROM (
                    SELECT DISTINCT left(lower(btrim(elem)), 64) AS val
                    FROM jsonb_array_elements_text({rawJson}::jsonb) AS elem
                    WHERE btrim(elem) <> ''
                ) s
                """).ToListAsync();
            postgresCanonicalJson = rows.Single();

            // App normalization order MUST match PostgreSQL COLLATE "C" element-for-element.
            var pgElements = System.Text.Json.JsonSerializer.Deserialize<string[]>(postgresCanonicalJson)!;
            BoardCardStateMachine.NormalizeLabels(rawLabels).ShouldBe(pgElements);

            // Seed a legacy-migrated card with PostgreSQL's canonical JSONB array, then verify runtime
            // CreateCardAsync deduplicates against it and ux_board_card_source_labels rejects duplicates.
            var now = DateTimeOffset.UtcNow;
            db.BoardCard.Add(new BoardCard
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                BoardId = boardId,
                CardNumber = 1,
                Title = "Migrated unicode card",
                DescriptionMd = string.Empty,
                Status = BoardCardStatus.PendingDispatch,
                CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                LabelsJson = postgresCanonicalJson,
                SourceType = "tracker",
                SourceId = sourceId,
                CreatedDate = now,
                CreatedBy = userId,
                LastModifiedDate = now,
                LastModifiedBy = userId,
            });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE board SET next_card_number = 2 WHERE id = {boardId}");
        }

        using (var scope = _fixture.BeginScope())
        {
            var boards = scope.Resolve<IBoardService>();
            var deduped = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Runtime unicode card",
                Labels = rawLabels,
                SplitMode = "single",
                SourceType = "tracker",
                SourceId = sourceId,
            }, BoardActor.Workflow(), CancellationToken.None);

            deduped.Deduplicated.ShouldBeTrue();

            // Also verify the database unique index itself (ux_board_card_source_labels) sees the runtime
            // serialized JSONB as identical to PostgreSQL COLLATE "C"'s migrated JSONB.
            var second = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Second unicode card",
                Labels = ["other"],
                SplitMode = "single",
                SourceType = "tracker",
                SourceId = sourceId,
            }, BoardActor.Workflow(), CancellationToken.None);
            var secondCard = second.Cards.Single(c => c.Labels.Contains("other"));

            var dupEx = await Should.ThrowAsync<BoardException>(() => boards.UpdateCardAsync(teamId, secondCard.Id, new UpdateBoardCardInput
            {
                Labels = rawLabels,
            }, BoardActor.Workflow(), CancellationToken.None));
            dupEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);

            var db = scope.Resolve<CodeSpaceDbContext>();
            var count = await db.BoardCard.AsNoTracking()
                .CountAsync(c => c.TeamId == teamId && c.BoardId == boardId && c.SourceId == sourceId && c.DeletedDate == null);
            count.ShouldBe(2);
        }
    }

    private async Task<(Guid TeamId, Guid UserId, Guid BoardId)> SeedTeamAndBoardAsync()
    {
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            db.Team.Add(new Team
            {
                Id = teamId,
                Slug = $"board-it-{teamId:N}"[..24],
                Name = "Board IT Team",
                CreatedDate = now,
                CreatedBy = userId,
                LastModifiedDate = now,
                LastModifiedBy = userId,
            });
            await db.SaveChangesAsync();

            var boards = scope.Resolve<IBoardService>();
            var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "IT Group" }, userId, CancellationToken.None);
            var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "IT Board" }, userId, CancellationToken.None);
            return (teamId, userId, board.Id);
        }
    }
}
