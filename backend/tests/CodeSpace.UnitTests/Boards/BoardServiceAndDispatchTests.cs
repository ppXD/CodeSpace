using System.Text.Json;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

[Trait("Category", "Unit")]
public class BoardServiceAndDispatchTests
{
    private static CodeSpaceDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<CodeSpaceDbContext>()
            .UseInMemoryDatabase($"boards-test-{Guid.NewGuid():N}")
            .Options;
        return new CodeSpaceDbContext(options);
    }

    private sealed class InlinePostCommit : IPostCommitActions
    {
        public Task RunAfterCommitAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken = default) =>
            action(cancellationToken);
        public Task RunAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int CreateCheckpoint() => 0;
        public void RollbackTo(int checkpoint) { }
    }

    private sealed class RecordingNotifier : IBoardCardWaitNotifier
    {
        public List<BoardCardDto> Notifications { get; } = new();
        public List<BoardCardDto> ArchivedNotifications { get; } = new();
        public List<(Guid TeamId, IReadOnlyList<Guid> BoardIds, string Reason)> DeletedBoardNotifications { get; } = new();

        public Task NotifyCardChangedAsync(BoardCardDto card, CancellationToken cancellationToken)
        {
            Notifications.Add(card);
            return Task.CompletedTask;
        }

        public Task NotifyCardArchivedAsync(BoardCardDto card, CancellationToken cancellationToken)
        {
            ArchivedNotifications.Add(card);
            return Task.CompletedTask;
        }

        public Task NotifyBoardsDeletedAsync(Guid teamId, IReadOnlyList<Guid> boardIds, string reason, CancellationToken cancellationToken)
        {
            DeletedBoardNotifications.Add((teamId, boardIds.ToArray(), reason));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task CreateCard_splits_by_label_by_default_and_assigns_monotonic_numbers()
    {
        await using var db = CreateDb();
        var notifier = new RecordingNotifier();
        var service = new BoardService(db, notifier, new InlinePostCommit(), NullLogger<BoardService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await service.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Frontend" }, userId, CancellationToken.None);
        var board = await service.CreateBoardAsync(teamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Feature backlog",
            DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
        }, userId, CancellationToken.None);

        var created = await service.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Login validation",
            Labels = ["frontend", "backend"],
            SplitMode = "by_label",
            SourceType = "tracker",
            SourceId = "ISSUE-101",
        }, BoardActor.Workflow(), CancellationToken.None);

        created.Cards.Count.ShouldBe(2);
        created.SplitBatchId.ShouldNotBeNull();
        created.Cards[0].CardNumber.ShouldBe(1);
        created.Cards[0].Labels.ShouldBe(["backend"]);
        created.Cards[1].CardNumber.ShouldBe(2);
        created.Cards[1].Labels.ShouldBe(["frontend"]);

        // Dedupe query by sourceId finds both split cards.
        var found = await service.ListCardsAsync(teamId, new ListBoardCardsFilter { BoardId = board.Id, SourceId = "ISSUE-101" }, CancellationToken.None);
        found.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Dispatch_enforces_owner_isolation_label_subset_delivery_policy_and_lease_reaping()
    {
        await using var db = CreateDb();
        var notifier = new RecordingNotifier();
        var postCommit = new InlinePostCommit();
        var boardService = new BoardService(db, notifier, postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boardService, notifier, postCommit, NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();

        db.User.AddRange(
            new User { Id = aliceId, Name = "Alice", Email = "alice@example.com", PasswordHash = "x", CreatedDate = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow },
            new User { Id = bobId, Name = "Bob", Email = "bob@example.com", PasswordHash = "x", CreatedDate = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow });
        db.TeamMembership.AddRange(
            new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = aliceId, Role = TeamRole.Member, CreatedDate = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow },
            new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = bobId, Role = TeamRole.Member, CreatedDate = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Dev" }, aliceId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Sprint 1",
            DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
        }, aliceId, CancellationToken.None);

        // Card 1: unassigned frontend card — OwnerAssignedOnly should NOT claim it.
        await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Public FE task",
            Labels = ["frontend"],
            SplitMode = "single",
        }, BoardActor.User(aliceId), CancellationToken.None);

        // Card 2: assigned to Alice with backend label — frontend worker cannot claim (label mismatch).
        await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Alice BE task",
            Labels = ["backend"],
            SplitMode = "single",
            AssigneeUserId = aliceId,
        }, BoardActor.User(aliceId), CancellationToken.None);

        // Card 3: assigned to Alice with frontend label — frontend worker CAN claim.
        var aliceFe = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Alice FE task",
            Labels = ["frontend"],
            SplitMode = "single",
            AssigneeUserId = aliceId,
        }, BoardActor.User(aliceId), CancellationToken.None);

        // Bob's OwnerAssignedOnly agent gets nothing.
        var bobClaim = await dispatch.ClaimLeaseAsync(teamId, bobId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "workstation-bob",
            AgentName = "Frontend Worker",
            Labels = ["frontend"],
            Scope = BoardDispatchScope.OwnerAssignedOnly,
        }, CancellationToken.None);
        bobClaim.ShouldBeNull();

        // Alice's OwnerAssignedOnly agent claims Card 3.
        var aliceClaim = await dispatch.ClaimLeaseAsync(teamId, aliceId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "workstation-alice",
            AgentName = "Frontend Worker",
            Labels = ["frontend"],
            Scope = BoardDispatchScope.OwnerAssignedOnly,
        }, CancellationToken.None);
        aliceClaim.ShouldNotBeNull();
        aliceClaim!.Card.Id.ShouldBe(aliceFe.Card.Id);
        aliceClaim.Card.Status.ShouldBe(BoardCardStatus.InProgress);
        aliceClaim.Lease.AgentName.ShouldBe("Frontend Worker");

        // Deliver moves ExternalConfirm card to PendingReview (NOT Done) and notifies waiters.
        var delivered = await dispatch.DeliverLeaseAsync(teamId, aliceId, aliceClaim.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = aliceClaim.LeaseToken,
            Summary = "Implemented validation and opened PR",
            PrUrl = "https://github.com/org/repo/pull/42",
        }, CancellationToken.None);

        delivered.CompletedImmediately.ShouldBeFalse();
        delivered.Card.Status.ShouldBe(BoardCardStatus.PendingReview);
        delivered.Card.PrUrl.ShouldBe("https://github.com/org/repo/pull/42");
        notifier.Notifications.Count.ShouldBe(1);

        // External confirmation marks Done once; second Done is idempotent no-op.
        var done1 = await boardService.SetCardStatusAsync(teamId, aliceFe.Card.Id, BoardCardStatus.Done, "PR merged", BoardActor.Workflow(), CancellationToken.None);
        done1.AlreadyCompleted.ShouldBeFalse();
        done1.Card.Status.ShouldBe(BoardCardStatus.Done);
        var firstCompletedAt = done1.Card.CompletedAt;

        var done2 = await boardService.SetCardStatusAsync(teamId, aliceFe.Card.Id, BoardCardStatus.Done, "Duplicate PR webhook", BoardActor.Workflow(), CancellationToken.None);
        done2.AlreadyCompleted.ShouldBeTrue();
        done2.Card.CompletedAt.ShouldBe(firstCompletedAt);

        // TeamPool claim picks up Card 1, then expiry reaps it back to PendingDispatch.
        var poolClaim = await dispatch.ClaimLeaseAsync(teamId, bobId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "workstation-bob",
            Labels = ["frontend"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        poolClaim.ShouldNotBeNull();
        poolClaim!.Lease.AgentName.ShouldBe("workstation-bob");

        var leaseRow = await db.BoardCardLease.FirstAsync(l => l.Id == poolClaim!.Lease.Id);
        leaseRow.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await db.SaveChangesAsync();

        var reaped = await dispatch.ReapExpiredLeasesAsync(CancellationToken.None);
        reaped.ShouldBe(1);

        var requeuedCard = await boardService.GetCardAsync(teamId, poolClaim!.Card.Id, CancellationToken.None);
        requeuedCard!.Status.ShouldBe(BoardCardStatus.PendingDispatch);
        requeuedCard.ActiveLeaseId.ShouldBeNull();
    }

    [Fact]
    public async Task SetStatus_revokes_active_lease_before_transitioning()
    {
        await using var db = CreateDb();
        var notifier = new RecordingNotifier();
        var postCommit = new InlinePostCommit();
        var boardService = new BoardService(db, notifier, postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boardService, notifier, postCommit, NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);
        var card = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Task" }, BoardActor.User(userId), CancellationToken.None);

        var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "host-1",
            AgentName = "Local Agent",
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        claim.ShouldNotBeNull();

        var res = await boardService.SetCardStatusAsync(teamId, card.Card.Id, BoardCardStatus.Done, "Closed externally", BoardActor.Workflow(), CancellationToken.None);
        res.LeaseRevoked.ShouldBeTrue();
        res.Card.ActiveLeaseId.ShouldBeNull();

        var lease = await db.BoardCardLease.AsNoTracking().FirstAsync(l => l.Id == claim!.Lease.Id);
        lease.Status.ShouldBe(BoardLeaseStatus.Revoked);
    }

    private sealed record Fixture(
        CodeSpaceDbContext Db,
        BoardService Boards,
        BoardDispatchService Dispatch,
        RecordingNotifier Notifier,
        Guid TeamId,
        Guid AliceId,
        Guid BobId,
        BoardGroupSummary Group,
        BoardSummary Board);

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var db = CreateDb();
        var notifier = new RecordingNotifier();
        var postCommit = new InlinePostCommit();
        var boards = new BoardService(db, notifier, postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boards, notifier, postCommit, NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.Team.Add(new Team { Id = teamId, Name = "Dev Team", Slug = $"dev-{teamId:N}", CreatedDate = now, LastModifiedDate = now });
        db.User.AddRange(
            new User { Id = aliceId, Name = "Alice", Email = "alice@example.com", PasswordHash = "x", CreatedDate = now, LastModifiedDate = now },
            new User { Id = bobId, Name = "Bob", Email = "bob@example.com", PasswordHash = "x", CreatedDate = now, LastModifiedDate = now });
        db.TeamMembership.AddRange(
            new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = aliceId, Role = TeamRole.Member, CreatedDate = now, LastModifiedDate = now },
            new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = bobId, Role = TeamRole.Member, CreatedDate = now, LastModifiedDate = now });
        await db.SaveChangesAsync();

        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Dev" }, aliceId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Sprint" }, aliceId, CancellationToken.None);
        return new Fixture(db, boards, dispatch, notifier, teamId, aliceId, bobId, group, board);
    }

    private static Task<ClaimBoardCardLeaseResult?> ClaimAsync(Fixture f, Guid userId, BoardDispatchScope scope, IReadOnlyList<string>? labels = null, string? agentName = "Local Worker") =>
        f.Dispatch.ClaimLeaseAsync(f.TeamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = $"host-{userId:N}",
            AgentName = agentName,
            Labels = labels,
            Scope = scope,
        }, CancellationToken.None);

    [Fact]
    public async Task Card_assigned_to_member_is_only_claimable_by_that_member()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Alice task",
            AssigneeUserId = f.AliceId,
        }, BoardActor.User(f.AliceId), CancellationToken.None);

        (await ClaimAsync(f, f.BobId, BoardDispatchScope.OwnerAssignedOnly)).ShouldBeNull();
        (await ClaimAsync(f, f.BobId, BoardDispatchScope.TeamPool)).ShouldBeNull();
        (await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Unassigned_card_is_a_team_pool_card()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Pool task",
            Labels = ["frontend"],
        }, BoardActor.User(f.AliceId), CancellationToken.None);

        (await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly, ["frontend"])).ShouldBeNull();
        (await ClaimAsync(f, f.BobId, BoardDispatchScope.TeamPool, ["backend"])).ShouldBeNull();
        (await ClaimAsync(f, f.BobId, BoardDispatchScope.TeamPool, ["frontend", "react"])).ShouldNotBeNull();
    }

    [Fact]
    public async Task Deleting_a_board_revokes_leases_archives_cards_and_stops_dispatch()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        var leased = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Leased", AssigneeUserId = f.AliceId }, BoardActor.User(f.AliceId), CancellationToken.None);
        var claim = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);
        claim!.Card.Id.ShouldBe(leased.Card.Id);
        var queued = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Queued", AssigneeUserId = f.AliceId }, BoardActor.User(f.AliceId), CancellationToken.None);

        await f.Boards.DeleteBoardAsync(f.TeamId, f.Board.Id, f.AliceId, CancellationToken.None);

        var lease = await f.Db.BoardCardLease.AsNoTracking().FirstAsync(l => l.Id == claim.Lease.Id);
        lease.Status.ShouldBe(BoardLeaseStatus.Revoked);
        var cards = await f.Db.BoardCard.AsNoTracking().Where(c => c.BoardId == f.Board.Id).ToListAsync();
        cards.ShouldAllBe(c => c.ArchivedAt != null && c.ActiveLeaseId == null);
        (await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly)).ShouldBeNull();
        queued.Card.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task Cards_on_a_deleted_group_are_not_dispatched()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Queued", AssigneeUserId = f.AliceId }, BoardActor.User(f.AliceId), CancellationToken.None);

        await f.Boards.DeleteGroupAsync(f.TeamId, f.Group.Id, f.AliceId, CancellationToken.None);

        (await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly)).ShouldBeNull();
    }

    [Fact]
    public async Task SetStatus_rejects_InProgress_without_a_lease()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        var card = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Task" }, BoardActor.User(f.AliceId), CancellationToken.None);

        var ex = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.SetCardStatusAsync(f.TeamId, card.Card.Id, BoardCardStatus.InProgress, null, BoardActor.Workflow(), CancellationToken.None));
        ex.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);
    }

    [Fact]
    public async Task Rework_clears_previous_delivery_and_pr_url_so_wait_and_stale_pr_lookup_do_not_match()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        const string oldPrUrl = "https://github.com/org/repo/pull/101";
        var card = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Task", AssigneeUserId = f.AliceId }, BoardActor.User(f.AliceId), CancellationToken.None);
        var claim1 = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);
        await f.Dispatch.DeliverLeaseAsync(f.TeamId, f.AliceId, claim1!.Lease.Id, new DeliverBoardCardLeaseInput { LeaseToken = claim1.LeaseToken, Summary = "v1", PrUrl = oldPrUrl }, CancellationToken.None);

        var reworked = await f.Boards.SetCardStatusAsync(f.TeamId, card.Card.Id, BoardCardStatus.PendingDispatch, "Needs changes", BoardActor.User(f.AliceId), CancellationToken.None);

        reworked.Card.DeliveredAt.ShouldBeNull();
        reworked.Card.DeliverySummary.ShouldBeNull();
        reworked.Card.PrUrl.ShouldBeNull();
        BoardCardStateMachine.SatisfiesWaitCondition(reworked.Card.Status, reworked.Card.DeliveredAt, BoardCardWaitCondition.Delivered).ShouldBeFalse();

        // Worker 2 claims the rework card; a late merge lookup for the old rejected PR must NOT find it.
        var claim2 = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);
        claim2.ShouldNotBeNull();
        var staleLookup = await f.Boards.ListCardsAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, PrUrl = oldPrUrl }, CancellationToken.None);
        staleLookup.ShouldBeEmpty();

        // Historical PR link remains preserved in the Delivered timeline event for rework context.
        var detail = await f.Boards.GetCardDetailAsync(f.TeamId, card.Card.Id, CancellationToken.None);
        detail!.Timeline.ShouldContain(e => e.EventType == "Delivered" && e.PayloadJson.Contains(oldPrUrl, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Card_numbers_continue_across_separate_creates()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        var first = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Split", Labels = ["a", "b"], SplitMode = "by_label" }, BoardActor.Workflow(), CancellationToken.None);
        var second = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Single" }, BoardActor.Workflow(), CancellationToken.None);

        first.Cards.Select(c => c.CardNumber).ShouldBe([1, 2]);
        second.Card.CardNumber.ShouldBe(3);
    }

    [Fact]
    public async Task CreateCard_is_idempotent_per_source_and_tops_up_missing_split_labels()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        CreateBoardCardInput Input(params string[] labels) => new()
        {
            BoardId = f.Board.Id,
            Title = "ISSUE-7 login",
            Labels = labels,
            SplitMode = "by_label",
            SourceType = "tracker",
            SourceId = "ISSUE-7",
        };

        var first = await f.Boards.CreateCardAsync(f.TeamId, Input("frontend", "backend"), BoardActor.Workflow(), CancellationToken.None);
        first.Deduplicated.ShouldBeFalse();
        first.Cards.Count.ShouldBe(2);

        var retry = await f.Boards.CreateCardAsync(f.TeamId, Input("frontend", "backend"), BoardActor.Workflow(), CancellationToken.None);
        retry.Deduplicated.ShouldBeTrue();
        retry.Cards.Select(c => c.Id).ShouldBe(first.Cards.Select(c => c.Id));

        var topUp = await f.Boards.CreateCardAsync(f.TeamId, Input("frontend", "backend", "qa"), BoardActor.Workflow(), CancellationToken.None);
        topUp.Deduplicated.ShouldBeFalse();
        topUp.Cards.Count.ShouldBe(3);
        topUp.SplitBatchId.ShouldBe(first.SplitBatchId);

        (await f.Db.BoardCard.CountAsync(c => c.SourceId == "ISSUE-7")).ShouldBe(3);
    }

    [Fact]
    public async Task Single_mode_dedupes_reversed_label_order_and_persists_canonical_sorted_labels()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var first = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Fullstack task",
            Labels = ["Frontend", " backend ", "frontend"],
            SplitMode = "single",
            SourceType = "tracker",
            SourceId = "ISSUE-ORDER-1",
        }, BoardActor.Workflow(), CancellationToken.None);

        first.Deduplicated.ShouldBeFalse();
        first.Card.Labels.ShouldBe(["backend", "frontend"]);

        var reversed = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Fullstack task",
            Labels = ["backend", "frontend"],
            SplitMode = "single",
            SourceType = "tracker",
            SourceId = "ISSUE-ORDER-1",
        }, BoardActor.Workflow(), CancellationToken.None);

        reversed.Deduplicated.ShouldBeTrue();
        reversed.Card.Id.ShouldBe(first.Card.Id);

        var updated = await f.Boards.UpdateCardAsync(f.TeamId, first.Card.Id, new UpdateBoardCardInput
        {
            Labels = ["z-label", "a-label", "A-LABEL"],
        }, BoardActor.Workflow(), CancellationToken.None);

        updated.Labels.ShouldBe(["a-label", "z-label"]);
        var storedRow = await f.Db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == first.Card.Id);
        storedRow.LabelsJson.ShouldBe("""["a-label","z-label"]""");
    }

    [Fact]
    public async Task Single_mode_label_key_does_not_collide_on_unit_separator_character()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var combined = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Combined label",
            Labels = ["a\u001fb"],
            SplitMode = "single",
            SourceType = "tracker",
            SourceId = "ISSUE-SEP-1",
        }, BoardActor.Workflow(), CancellationToken.None);

        var separate = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Two labels",
            Labels = ["a", "b"],
            SplitMode = "single",
            SourceType = "tracker",
            SourceId = "ISSUE-SEP-1",
        }, BoardActor.Workflow(), CancellationToken.None);

        separate.Deduplicated.ShouldBeFalse();
        separate.Cards.Count.ShouldBe(2);
        separate.Cards.Select(c => c.Id).Distinct().Count().ShouldBe(2);
        separate.Cards.ShouldContain(c => c.Id != combined.Card.Id && c.Labels.SequenceEqual(new[] { "a", "b" }));
        (await f.Db.BoardCard.CountAsync(c => c.SourceId == "ISSUE-SEP-1")).ShouldBe(2);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.com/x")]
    [InlineData("not a url")]
    public async Task CreateCard_rejects_non_http_links(string url)
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        await Should.ThrowAsync<BoardException>(() => f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Bad link",
            PrUrl = url,
        }, BoardActor.Workflow(), CancellationToken.None));
    }

    [Fact]
    public async Task CreateCard_rejects_oversized_source_id()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        await Should.ThrowAsync<BoardException>(() => f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Too long",
            SourceId = new string('x', 257),
        }, BoardActor.Workflow(), CancellationToken.None));
    }

    [Fact]
    public async Task Lease_token_is_stored_as_digest_and_lease_ops_require_the_owner()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Task", AssigneeUserId = f.AliceId }, BoardActor.User(f.AliceId), CancellationToken.None);
        var claim = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);

        var row = await f.Db.BoardCardLease.AsNoTracking().FirstAsync(l => l.Id == claim!.Lease.Id);
        row.LeaseTokenDigest.ShouldNotBe(claim!.LeaseToken);
        row.LeaseTokenDigest.Length.ShouldBe(64);

        // Bob holds the token but not the lease; a wrong token for Alice fails the same way.
        var bob = await Should.ThrowAsync<BoardException>(() =>
            f.Dispatch.HeartbeatLeaseAsync(f.TeamId, f.BobId, claim.Lease.Id, claim.LeaseToken, null, CancellationToken.None));
        bob.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.NotFound);
        var wrongToken = await Should.ThrowAsync<BoardException>(() =>
            f.Dispatch.HeartbeatLeaseAsync(f.TeamId, f.AliceId, claim.Lease.Id, "not-the-token", null, CancellationToken.None));
        wrongToken.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.NotFound);

        var ok = await f.Dispatch.HeartbeatLeaseAsync(f.TeamId, f.AliceId, claim.Lease.Id, claim.LeaseToken, 120, CancellationToken.None);
        ok.Status.ShouldBe(BoardLeaseStatus.Active);
    }

    [Fact]
    public async Task Lease_ttl_is_capped_at_the_board_default_and_invalid_values_are_rejected()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        await f.Boards.UpdateBoardAsync(f.TeamId, f.Board.Id, new UpdateBoardInput { Name = f.Board.Name, DefaultLeaseTtlSeconds = 600 }, f.AliceId, CancellationToken.None);
        await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Task", AssigneeUserId = f.AliceId }, BoardActor.User(f.AliceId), CancellationToken.None);

        await Should.ThrowAsync<BoardException>(() => f.Dispatch.ClaimLeaseAsync(f.TeamId, f.AliceId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "host",
            LeaseTtlSeconds = 10,
        }, CancellationToken.None));

        var claim = await f.Dispatch.ClaimLeaseAsync(f.TeamId, f.AliceId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "host",
            LeaseTtlSeconds = 86400,
        }, CancellationToken.None);

        var window = claim!.Lease.ExpiresAt - claim.Lease.LeasedAt;
        window.TotalSeconds.ShouldBe(600, tolerance: 1);
    }

    [Fact]
    public async Task Deliver_rejects_non_http_pr_url()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;
        await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Task", AssigneeUserId = f.AliceId }, BoardActor.User(f.AliceId), CancellationToken.None);
        var claim = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);

        await Should.ThrowAsync<BoardException>(() => f.Dispatch.DeliverLeaseAsync(f.TeamId, f.AliceId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim.LeaseToken,
            Summary = "done",
            PrUrl = "javascript:alert(1)",
        }, CancellationToken.None));
    }

    [Fact]
    public async Task UpdateCard_invalid_pr_url_does_not_leak_partial_title_mutation_into_shared_db_context()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var created = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Original title",
        }, BoardActor.Workflow(), CancellationToken.None);

        var ex = await Should.ThrowAsync<BoardException>(() => f.Boards.UpdateCardAsync(f.TeamId, created.Card.Id, new UpdateBoardCardInput
        {
            Title = "Should not persist",
            PrUrl = "javascript:alert(1)",
        }, BoardActor.Workflow(), CancellationToken.None));
        ex.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        // Simulate WorkflowEngine.FinalizeFailureAsync saving a node.failed record on the SAME scoped DbContext.
        await f.Db.SaveChangesAsync();

        var detail = await f.Boards.GetCardDetailAsync(f.TeamId, created.Card.Id, CancellationToken.None);
        detail!.Card.Title.ShouldBe("Original title");
        detail.Timeline.ShouldNotContain(e => e.EventType == "Updated");
    }

    [Fact]
    public async Task SetStatus_with_expected_pr_url_guards_reworked_cards_and_active_leases()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        const string pr101 = "https://github.com/org/repo/pull/101";
        const string pr102 = "https://github.com/org/repo/pull/102";

        var created = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Implement auth",
            AssigneeUserId = f.AliceId,
        }, BoardActor.Workflow(), CancellationToken.None);

        // Round 1: Worker 1 delivers PR #101 -> PendingReview.
        var claim1 = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);
        await f.Dispatch.DeliverLeaseAsync(f.TeamId, f.AliceId, claim1!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim1.LeaseToken,
            Summary = "First attempt",
            PrUrl = pr101,
        }, CancellationToken.None);

        // Merge workflow finds cardId while it is PendingReview, then card is sent back and Worker 2 claims it.
        var foundBeforeRework = await f.Boards.ListCardsAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, PrUrl = pr101 }, CancellationToken.None);
        foundBeforeRework.Select(c => c.Id).ShouldBe([created.Card.Id]);

        await f.Boards.SetCardStatusAsync(f.TeamId, created.Card.Id, BoardCardStatus.PendingDispatch, "Needs fixes", BoardActor.Workflow(), CancellationToken.None);
        var claim2 = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);
        claim2.ShouldNotBeNull();

        // Stale merge workflow for PR #101 calls guarded set_status(Done): MUST reject and MUST NOT revoke Worker 2's lease.
        var staleWhileWorking = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.SetCardStatusAsync(f.TeamId, created.Card.Id, BoardCardStatus.Done, "PR #101 merged", BoardActor.Workflow(), pr101, CancellationToken.None));
        staleWhileWorking.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);

        var activeLease = await f.Db.BoardCardLease.AsNoTracking().FirstAsync(l => l.Id == claim2!.Lease.Id);
        activeLease.Status.ShouldBe(BoardLeaseStatus.Active);
        var inProgressCard = await f.Boards.GetCardAsync(f.TeamId, created.Card.Id, CancellationToken.None);
        inProgressCard!.Status.ShouldBe(BoardCardStatus.InProgress);
        inProgressCard.ActiveLeaseId.ShouldBe(claim2.Lease.Id);

        // Worker 2 delivers a brand-new PR #102 -> stale merge for PR #101 must STILL be rejected.
        await f.Dispatch.DeliverLeaseAsync(f.TeamId, f.AliceId, claim2.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim2.LeaseToken,
            Summary = "Rework on PR #102",
            PrUrl = pr102,
        }, CancellationToken.None);

        var staleAfterNewPr = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.SetCardStatusAsync(f.TeamId, created.Card.Id, BoardCardStatus.Done, "Late PR #101 merged", BoardActor.Workflow(), pr101, CancellationToken.None));
        staleAfterNewPr.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);

        // Guarded completion with the current PR #102 succeeds, and a duplicate PR #102 webhook is idempotent.
        var completed = await f.Boards.SetCardStatusAsync(f.TeamId, created.Card.Id, BoardCardStatus.Done, "PR #102 merged", BoardActor.Workflow(), pr102, CancellationToken.None);
        completed.AlreadyCompleted.ShouldBeFalse();
        completed.Card.Status.ShouldBe(BoardCardStatus.Done);

        var duplicate = await f.Boards.SetCardStatusAsync(f.TeamId, created.Card.Id, BoardCardStatus.Done, "Duplicate PR #102", BoardActor.Workflow(), pr102, CancellationToken.None);
        duplicate.AlreadyCompleted.ShouldBeTrue();

        // A stale PR #101 webhook arriving after PR #102 completed still reports conflict (PR #101 was not the winning PR).
        await Should.ThrowAsync<BoardException>(() =>
            f.Boards.SetCardStatusAsync(f.TeamId, created.Card.Id, BoardCardStatus.Done, "Very late PR #101", BoardActor.Workflow(), pr101, CancellationToken.None));
    }

    [Fact]
    public async Task SetStatus_with_expected_pr_url_succeeds_when_rework_redelivers_the_same_pr()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        const string pr101 = "https://github.com/org/repo/pull/101";

        var created = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Same-PR rework",
            AssigneeUserId = f.AliceId,
        }, BoardActor.Workflow(), CancellationToken.None);

        var claim1 = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);
        await f.Dispatch.DeliverLeaseAsync(f.TeamId, f.AliceId, claim1!.Lease.Id, new DeliverBoardCardLeaseInput { LeaseToken = claim1.LeaseToken, Summary = "v1", PrUrl = pr101 }, CancellationToken.None);
        await f.Boards.SetCardStatusAsync(f.TeamId, created.Card.Id, BoardCardStatus.PendingDispatch, "Fix lint", BoardActor.Workflow(), CancellationToken.None);

        var claim2 = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);
        await f.Dispatch.DeliverLeaseAsync(f.TeamId, f.AliceId, claim2!.Lease.Id, new DeliverBoardCardLeaseInput { LeaseToken = claim2.LeaseToken, Summary = "v2 pushed to #101", PrUrl = pr101 }, CancellationToken.None);

        var completed = await f.Boards.SetCardStatusAsync(f.TeamId, created.Card.Id, BoardCardStatus.Done, "PR #101 merged", BoardActor.Workflow(), pr101, CancellationToken.None);
        completed.AlreadyCompleted.ShouldBeFalse();
        completed.Card.Status.ShouldBe(BoardCardStatus.Done);
    }

    [Fact]
    public async Task Enforces_max_labels_utf8_url_byte_limit_and_split_mode_whitelist()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var tooManyLabels = Enumerable.Range(1, BoardInputRules.MaxLabelsPerCard + 1).Select(i => $"lbl-{i}").ToList();
        var tooManyEx = await Should.ThrowAsync<BoardException>(() => f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Too many labels",
            Labels = tooManyLabels,
            SplitMode = "single",
        }, BoardActor.Workflow(), CancellationToken.None));
        tooManyEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        // Multi-byte UTF-8 URL under 2048 chars (700 CJK chars = 2100 UTF-8 bytes) exceeds B-tree safe UTF-8 cap.
        var multiByteUrl = "https://example.com/" + new string('汉', 700);
        multiByteUrl.Length.ShouldBeLessThanOrEqualTo(BoardInputRules.UrlMaxLength);
        var urlEx = await Should.ThrowAsync<BoardException>(() => f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Huge UTF-8 URL",
            PrUrl = multiByteUrl,
        }, BoardActor.Workflow(), CancellationToken.None));
        urlEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        var splitEx = await Should.ThrowAsync<BoardException>(() => f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Bad split mode",
            SplitMode = "unknown",
        }, BoardActor.Workflow(), CancellationToken.None));
        splitEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        var card = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Valid" }, BoardActor.Workflow(), CancellationToken.None);
        var updateLabelsEx = await Should.ThrowAsync<BoardException>(() => f.Boards.UpdateCardAsync(f.TeamId, card.Card.Id, new UpdateBoardCardInput
        {
            Labels = tooManyLabels,
        }, BoardActor.Workflow(), CancellationToken.None));
        updateLabelsEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
    }

    [Fact]
    public async Task Deleted_board_returns_not_found_and_archived_cards_reject_mutations()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var card = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Live card" }, BoardActor.Workflow(), CancellationToken.None);
        await f.Boards.ArchiveCardAsync(f.TeamId, card.Card.Id, "Done with it", BoardActor.User(f.AliceId), CancellationToken.None);

        // Archived card rejects Update / Assign / SetStatus with Conflict, while Archive remains idempotent.
        (await Should.ThrowAsync<BoardException>(() => f.Boards.UpdateCardAsync(f.TeamId, card.Card.Id, new UpdateBoardCardInput { Title = "Nope" }, BoardActor.Workflow(), CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);
        (await Should.ThrowAsync<BoardException>(() => f.Boards.AssignCardAsync(f.TeamId, card.Card.Id, f.AliceId, BoardActor.Workflow(), CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);
        (await Should.ThrowAsync<BoardException>(() => f.Boards.SetCardStatusAsync(f.TeamId, card.Card.Id, BoardCardStatus.Done, null, BoardActor.Workflow(), CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);
        var idempotentArchive = await f.Boards.ArchiveCardAsync(f.TeamId, card.Card.Id, "Again", BoardActor.User(f.AliceId), CancellationToken.None);
        idempotentArchive.ArchivedAt.ShouldNotBeNull();

        // Deleting the board makes ListCards(boardId), GetCard, and card mutations return NotFound, and hides cards from team-wide ListCards.
        await f.Boards.DeleteBoardAsync(f.TeamId, f.Board.Id, f.AliceId, CancellationToken.None);

        (await Should.ThrowAsync<BoardException>(() => f.Boards.ListCardsAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id }, CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.NotFound);
        (await f.Boards.ListCardsAsync(f.TeamId, new ListBoardCardsFilter { IncludeArchived = true }, CancellationToken.None)).ShouldBeEmpty();
        (await f.Boards.GetCardAsync(f.TeamId, card.Card.Id, CancellationToken.None)).ShouldBeNull();
        (await f.Boards.GetCardDetailAsync(f.TeamId, card.Card.Id, CancellationToken.None)).ShouldBeNull();
        (await Should.ThrowAsync<BoardException>(() => f.Boards.CommentCardAsync(f.TeamId, card.Card.Id, "hello", BoardActor.Workflow(), CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.NotFound);
    }

    [Fact]
    public async Task Deliver_rejects_empty_summary()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Need summary", AssigneeUserId = f.AliceId }, BoardActor.User(f.AliceId), CancellationToken.None);
        var claim = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);

        var ex = await Should.ThrowAsync<BoardException>(() => f.Dispatch.DeliverLeaseAsync(f.TeamId, f.AliceId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim.LeaseToken,
            Summary = "   ",
        }, CancellationToken.None));
        ex.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
    }

    [Fact]
    public async Task Single_label_top_up_inherits_existing_split_batch_id_and_title_suffix()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var initial = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "ISSUE-42 checkout",
            Labels = ["frontend", "backend"],
            SplitMode = "by_label",
            SourceType = "tracker",
            SourceId = "ISSUE-42",
        }, BoardActor.Workflow(), CancellationToken.None);
        initial.SplitBatchId.ShouldNotBeNull();

        var topUp = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "ISSUE-42 checkout",
            Labels = ["qa"],
            SplitMode = "by_label",
            SourceType = "tracker",
            SourceId = "ISSUE-42",
        }, BoardActor.Workflow(), CancellationToken.None);

        topUp.Deduplicated.ShouldBeFalse();
        topUp.SplitBatchId.ShouldBe(initial.SplitBatchId);
        var qaCard = topUp.Cards.Single(c => c.Labels.Contains("qa"));
        qaCard.SplitBatchId.ShouldBe(initial.SplitBatchId);
        qaCard.Title.ShouldBe("ISSUE-42 checkout [qa]");
    }

    [Fact]
    public async Task Archive_board_delete_and_group_delete_emit_post_commit_wait_notifications()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var card = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Notify test" }, BoardActor.Workflow(), CancellationToken.None);
        await f.Boards.ArchiveCardAsync(f.TeamId, card.Card.Id, "No longer needed", BoardActor.User(f.AliceId), CancellationToken.None);
        f.Notifier.ArchivedNotifications.Count.ShouldBe(1);
        f.Notifier.ArchivedNotifications[0].Id.ShouldBe(card.Card.Id);

        var board2 = await f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput { GroupId = f.Group.Id, Name = "Board 2" }, f.AliceId, CancellationToken.None);
        await f.Boards.DeleteBoardAsync(f.TeamId, board2.Id, f.AliceId, CancellationToken.None);
        f.Notifier.DeletedBoardNotifications.ShouldContain(n => n.TeamId == f.TeamId && n.Reason == "board_deleted" && n.BoardIds.SequenceEqual(new[] { board2.Id }));

        await f.Boards.DeleteGroupAsync(f.TeamId, f.Group.Id, f.AliceId, CancellationToken.None);
        f.Notifier.DeletedBoardNotifications.ShouldContain(n => n.TeamId == f.TeamId && n.Reason == "group_deleted" && n.BoardIds.Contains(f.Board.Id));
    }

    [Fact]
    public async Task Cursor_pagination_handles_identical_created_dates_search_and_label_match_modes()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var sameTime = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var seededIds = new List<Guid>();
        for (var i = 1; i <= 6; i++)
        {
            var id = Guid.NewGuid();
            seededIds.Add(id);
            f.Db.BoardCard.Add(new CodeSpace.Core.Persistence.Entities.BoardCard
            {
                Id = id,
                TeamId = f.TeamId,
                BoardId = f.Board.Id,
                CardNumber = i,
                Title = i == 1 ? "Oldest critical item" : $"Bulk done item {i}",
                DescriptionMd = "",
                Status = i == 1 ? BoardCardStatus.PendingDispatch : BoardCardStatus.Done,
                CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
                LabelsJson = i % 2 == 0 ? """["backend"]""" : """["frontend"]""",
                SourceId = $"SRC-{i}",
                CreatedDate = i <= 4 ? sameTime : sameTime.AddSeconds(i),
                CreatedBy = f.AliceId,
                LastModifiedDate = sameTime,
                LastModifiedBy = f.AliceId,
            });
        }
        await f.Db.SaveChangesAsync();

        // Walk all 6 cards with limit=2 across identical CreatedDate ties -> zero duplicates, zero skips.
        var walked = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter
            {
                BoardId = f.Board.Id,
                Cursor = cursor,
                Limit = 2,
            }, CancellationToken.None);
            walked.AddRange(page.Items.Select(c => c.Id));
            cursor = page.NextCursor;
            page.HasMore.ShouldBe(cursor != null);
        } while (cursor != null);

        walked.Count.ShouldBe(6);
        walked.Distinct().Count().ShouldBe(6);
        walked.ShouldContain(seededIds[0]);

        // MatchAnyLabel=true returns union of frontend + backend; default (false) returns intersection (empty).
        var anyLabels = await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter
        {
            BoardId = f.Board.Id,
            Labels = ["frontend", "backend"],
            MatchAnyLabel = true,
        }, CancellationToken.None);
        anyLabels.Items.Count.ShouldBe(6);

        var allLabels = await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter
        {
            BoardId = f.Board.Id,
            Labels = ["frontend", "backend"],
            MatchAnyLabel = false,
        }, CancellationToken.None);
        allLabels.Items.ShouldBeEmpty();

        // Search supports #cardNumber, title, and sourceId.
        (await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Search = "#1" }, CancellationToken.None))
            .Items.Select(c => c.CardNumber).ShouldBe([1]);
        (await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Search = "SRC-4" }, CancellationToken.None))
            .Items.Select(c => c.CardNumber).ShouldBe([4]);

        // Malformed cursor and invalid limits throw Invalid.
        (await Should.ThrowAsync<BoardException>(() => f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Cursor = "!!!bad!!!" }, CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
        (await Should.ThrowAsync<BoardException>(() => f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Limit = 0 }, CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
        (await Should.ThrowAsync<BoardException>(() => f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Limit = 501 }, CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
    }

    [Fact]
    public async Task Services_reject_undefined_numeric_enum_values()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        (await Should.ThrowAsync<BoardException>(() => f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput
        {
            GroupId = f.Group.Id,
            Name = "Bad policy",
            DefaultCompletionPolicy = (BoardCompletionPolicy)999,
        }, f.AliceId, CancellationToken.None))).Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        (await Should.ThrowAsync<BoardException>(() => f.Boards.UpdateBoardAsync(f.TeamId, f.Board.Id, new UpdateBoardInput
        {
            Name = "Bad policy",
            DefaultCompletionPolicy = (BoardCompletionPolicy)999,
        }, f.AliceId, CancellationToken.None))).Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        (await Should.ThrowAsync<BoardException>(() => f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Bad override",
            CompletionPolicyOverride = (BoardCompletionPolicy)999,
        }, BoardActor.Workflow(), CancellationToken.None))).Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        var card = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput { BoardId = f.Board.Id, Title = "Ok" }, BoardActor.Workflow(), CancellationToken.None);

        (await Should.ThrowAsync<BoardException>(() => f.Boards.SetCardStatusAsync(f.TeamId, card.Card.Id, (BoardCardStatus)999, null, BoardActor.Workflow(), CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        (await Should.ThrowAsync<BoardException>(() => f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Status = (BoardCardStatus)999 }, CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        (await Should.ThrowAsync<BoardException>(() => f.Dispatch.ClaimLeaseAsync(f.TeamId, f.AliceId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "bot-1",
            Scope = (BoardDispatchScope)999,
        }, CancellationToken.None))).Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
    }

    [Fact]
    public async Task Inmemory_search_matches_label_substrings_unicode_special_chars_and_card_number_substrings()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var c1 = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "A task",
            Labels = ["frontend"],
            SplitMode = "single",
        }, BoardActor.Workflow(), CancellationToken.None);

        // Seed 10 cards so the next card is #12, letting us verify "#1" substring matches both #1 and #12.
        for (var i = 0; i < 10; i++)
        {
            await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
            {
                BoardId = f.Board.Id,
                Title = $"Filler {i}",
                Labels = ["ops"],
                SplitMode = "single",
            }, BoardActor.Workflow(), CancellationToken.None);
        }

        var c12 = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Special label card",
            Labels = ["前端核心", "100%_a\\b"],
            SplitMode = "single",
        }, BoardActor.Workflow(), CancellationToken.None);
        c12.Card.CardNumber.ShouldBe(12);

        // Partial label substrings (prefix, suffix, mixed case, exact)
        foreach (var q in new[] { "front", "end", "FRONT", "frontend" })
        {
            var res = await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Search = q }, CancellationToken.None);
            res.Items.Select(c => c.Id).ShouldBe([c1.Card.Id], $"query '{q}' should match label 'frontend'");
        }

        // Unicode / Chinese and literal wildcard characters (%, _, \)
        foreach (var q in new[] { "前端", "核心", "%", "_", "\\", "a\\b" })
        {
            var res = await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Search = q }, CancellationToken.None);
            res.Items.Select(c => c.Id).ShouldBe([c12.Card.Id], $"query '{q}' should match only the literal special-char/Chinese label");
        }

        // JSON syntax characters must not falsely match labels_jsonb formatting.
        foreach (var q in new[] { "\"", "[", "]" })
        {
            var res = await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Search = q }, CancellationToken.None);
            res.Items.ShouldBeEmpty($"query '{q}' must not match JSON punctuation");
        }

        // Card-number substring matches "#1" -> #1, #10, #11, #12 (preserving client `#${cardNumber}.includes(q)` semantics).
        var numSub = await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Search = "#1" }, CancellationToken.None);
        numSub.Items.Select(c => c.CardNumber).OrderBy(n => n).ShouldBe([1, 10, 11, 12]);
        var numExact = await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter { BoardId = f.Board.Id, Search = "#12" }, CancellationToken.None);
        numExact.Items.Select(c => c.CardNumber).ShouldBe([12]);
    }

    [Fact]
    public async Task ReorderBoards_persists_sort_order_appends_new_boards_and_rejects_invalid_or_cross_group_ids()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        // Seed 4 boards: A, B, C, D in a fresh group.
        var group = await f.Boards.CreateGroupAsync(f.TeamId, new CreateBoardGroupInput { Name = "Tabs Group" }, f.AliceId, CancellationToken.None);
        var a = await f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput { GroupId = group.Id, Name = "A" }, f.AliceId, CancellationToken.None);
        var b = await f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, f.AliceId, CancellationToken.None);
        var c = await f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput { GroupId = group.Id, Name = "C" }, f.AliceId, CancellationToken.None);
        var d = await f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput { GroupId = group.Id, Name = "D" }, f.AliceId, CancellationToken.None);

        // Move A after C -> [B, C, A, D]
        var reordered = await f.Boards.ReorderBoardsAsync(f.TeamId, group.Id, [b.Id, c.Id, a.Id, d.Id], f.AliceId, CancellationToken.None);
        reordered.Select(x => x.Name).ShouldBe(["B", "C", "A", "D"]);
        reordered.Select(x => x.SortOrder).ShouldBe([0, 1, 2, 3]);

        // Group detail read reflects persisted order.
        var detail = await f.Boards.GetGroupByRefAsync(f.TeamId, group.Slug, CancellationToken.None);
        detail!.Boards.Select(x => x.Name).ShouldBe(["B", "C", "A", "D"]);

        // Creating a new board E without explicit sortOrder appends at the end (SortOrder = 4).
        var e = await f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput { GroupId = group.Id, Name = "E" }, f.AliceId, CancellationToken.None);
        e.SortOrder.ShouldBe(4);
        (await f.Boards.ListBoardsAsync(f.TeamId, group.Id, CancellationToken.None))
            .Select(x => x.Name).ShouldBe(["B", "C", "A", "D", "E"]);

        // Partial list preserves concurrently added boards at the end.
        var partial = await f.Boards.ReorderBoardsAsync(f.TeamId, group.Id, [d.Id, a.Id, c.Id, b.Id], f.AliceId, CancellationToken.None);
        partial.Select(x => x.Name).ShouldBe(["D", "A", "C", "B", "E"]);

        // Reject empty, duplicate, Guid.Empty, and foreign-group board IDs.
        (await Should.ThrowAsync<BoardException>(() => f.Boards.ReorderBoardsAsync(f.TeamId, group.Id, [], f.AliceId, CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
        (await Should.ThrowAsync<BoardException>(() => f.Boards.ReorderBoardsAsync(f.TeamId, group.Id, [a.Id, a.Id], f.AliceId, CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
        (await Should.ThrowAsync<BoardException>(() => f.Boards.ReorderBoardsAsync(f.TeamId, group.Id, [Guid.Empty], f.AliceId, CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
        (await Should.ThrowAsync<BoardException>(() => f.Boards.ReorderBoardsAsync(f.TeamId, group.Id, [f.Board.Id], f.AliceId, CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
        (await Should.ThrowAsync<BoardException>(() => f.Boards.ReorderBoardsAsync(Guid.NewGuid(), group.Id, [a.Id], f.AliceId, CancellationToken.None)))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.NotFound);

        // Stale ExpectedBoardIds optimistic concurrency check -> 409 Conflict.
        (await Should.ThrowAsync<BoardException>(() => f.Boards.ReorderBoardsAsync(
                f.TeamId,
                group.Id,
                [a.Id, b.Id, c.Id, d.Id, e.Id],
                f.AliceId,
                CancellationToken.None,
                expectedBoardIds: [a.Id, b.Id, c.Id, d.Id, e.Id])))
            .Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);
    }

    [Fact]
    public async Task UpdateBoard_partial_patch_preserves_concurrent_changes_and_distinguishes_omitted_vs_cleared_description()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var group = await f.Boards.CreateGroupAsync(f.TeamId, new CreateBoardGroupInput { Name = "Settings Group", Description = "Group desc" }, f.AliceId, CancellationToken.None);
        var board = await f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Original",
            Description = "Keep me",
            DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
            DefaultLeaseTtlSeconds = 1800,
        }, f.AliceId, CancellationToken.None);

        // Client A switches completion policy to OnDelivery.
        await f.Boards.UpdateBoardAsync(f.TeamId, board.Id, new UpdateBoardInput
        {
            DefaultCompletionPolicy = BoardCompletionPolicy.OnDelivery,
        }, f.AliceId, CancellationToken.None);

        // Client B renames the board ONLY (omitting Description & DefaultCompletionPolicy).
        var afterRename = await f.Boards.UpdateBoardAsync(f.TeamId, board.Id, new UpdateBoardInput
        {
            Name = "Renamed",
        }, f.BobId, CancellationToken.None);

        afterRename.Name.ShouldBe("Renamed");
        afterRename.DefaultCompletionPolicy.ShouldBe(BoardCompletionPolicy.OnDelivery);
        afterRename.Description.ShouldBe("Keep me");
        afterRename.DefaultLeaseTtlSeconds.ShouldBe(1800);

        // Explicit Description = null clears it without touching Name or DefaultCompletionPolicy.
        var afterClear = await f.Boards.UpdateBoardAsync(f.TeamId, board.Id, new UpdateBoardInput
        {
            Description = null,
        }, f.BobId, CancellationToken.None);

        afterClear.Name.ShouldBe("Renamed");
        afterClear.DefaultCompletionPolicy.ShouldBe(BoardCompletionPolicy.OnDelivery);
        afterClear.Description.ShouldBeNull();

        // Same partial semantics via JSON deserialization of UpdateBoardCommand (omitted vs explicit null).
        var renameCmd = JsonSerializer.Deserialize<CodeSpace.Messages.Commands.Boards.UpdateBoardCommand>("""{"name":"JsonRenamed"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        renameCmd.NameProvided.ShouldBeTrue();
        renameCmd.DescriptionProvided.ShouldBeFalse();
        var clearCmd = JsonSerializer.Deserialize<CodeSpace.Messages.Commands.Boards.UpdateBoardCommand>("""{"description":null}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        clearCmd.NameProvided.ShouldBeFalse();
        clearCmd.DescriptionProvided.ShouldBeTrue();
        clearCmd.Description.ShouldBeNull();
        var nullNameCmd = JsonSerializer.Deserialize<CodeSpace.Messages.Commands.Boards.UpdateBoardCommand>("""{"name":null}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        nullNameCmd.NameProvided.ShouldBeTrue();
        nullNameCmd.Name.ShouldBeNull();

        // Explicit Name = null is rejected as Invalid; initializer order for DescriptionProvided is respected.
        (await Should.ThrowAsync<BoardException>(() => f.Boards.UpdateBoardAsync(f.TeamId, board.Id, new UpdateBoardInput
        {
            Name = null,
            NameProvided = true,
        }, f.BobId, CancellationToken.None))).Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        var orderIndependent = new UpdateBoardInput { DescriptionProvided = false, Description = null };
        orderIndependent.DescriptionProvided.ShouldBeFalse();

        // No-op patch preserves LastModifiedDate without writing an unnecessary update.
        var beforeNoOp = (await f.Db.Board.AsNoTracking().SingleAsync(b => b.Id == board.Id)).LastModifiedDate;
        await Task.Delay(15);
        await f.Boards.UpdateBoardAsync(f.TeamId, board.Id, new UpdateBoardInput(), f.BobId, CancellationToken.None);
        var afterNoOp = (await f.Db.Board.AsNoTracking().SingleAsync(b => b.Id == board.Id)).LastModifiedDate;
        afterNoOp.ShouldBe(beforeNoOp);
    }

    [Fact]
    public async Task SortOrder_bounds_reject_extreme_inputs_and_compacts_legacy_int_max_without_overflow()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var group = await f.Boards.CreateGroupAsync(f.TeamId, new CreateBoardGroupInput { Name = "Bounds Group" }, f.AliceId, CancellationToken.None);

        // Create and Update reject out-of-range sort orders (< 0 or > MaxSortOrder, including int.MaxValue).
        (await Should.ThrowAsync<BoardException>(() => f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Overflow",
            SortOrder = int.MaxValue,
        }, f.AliceId, CancellationToken.None))).Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        (await Should.ThrowAsync<BoardException>(() => f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Negative",
            SortOrder = -1,
        }, f.AliceId, CancellationToken.None))).Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        var b1 = await f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput { GroupId = group.Id, Name = "B1", SortOrder = 0 }, f.AliceId, CancellationToken.None);
        var b2 = await f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput { GroupId = group.Id, Name = "B2", SortOrder = 1 }, f.AliceId, CancellationToken.None);

        (await Should.ThrowAsync<BoardException>(() => f.Boards.UpdateBoardAsync(f.TeamId, b2.Id, new UpdateBoardInput
        {
            SortOrder = int.MaxValue,
        }, f.AliceId, CancellationToken.None))).Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        // Simulate a legacy row already at int.MaxValue in DB: creating a new board compacts 0..N-1 instead of overflowing!
        var b2Entity = await f.Db.Board.SingleAsync(b => b.Id == b2.Id);
        b2Entity.SortOrder = int.MaxValue;
        await f.Db.SaveChangesAsync();

        var b3 = await f.Boards.CreateBoardAsync(f.TeamId, new CreateBoardInput { GroupId = group.Id, Name = "B3" }, f.AliceId, CancellationToken.None);
        b3.SortOrder.ShouldBe(2);

        var listed = await f.Boards.ListBoardsAsync(f.TeamId, group.Id, CancellationToken.None);
        listed.Select(x => x.Name).ShouldBe(["B1", "B2", "B3"]);
        listed.Select(x => x.SortOrder).ShouldBe([0, 1, 2]);
    }

    [Fact]
    public async Task Card_assignment_requires_effective_board_write_permission_and_honors_global_admin_elevation()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var viewerId = Guid.NewGuid();
        var globalAdminViewerId = Guid.NewGuid();
        var adminRoleId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        f.Db.User.AddRange(
            new User { Id = viewerId, Name = "Viewer", Email = "viewer@example.com", PasswordHash = "x", CreatedDate = now, LastModifiedDate = now },
            new User { Id = globalAdminViewerId, Name = "GlobalAdmin", Email = "gadmin@example.com", PasswordHash = "x", CreatedDate = now, LastModifiedDate = now });
        f.Db.Role.Add(new Role { Id = adminRoleId, Name = CodeSpace.Messages.Constants.Roles.Admin, DisplayName = "Admin", Status = true, CreatedDate = now, LastModifiedDate = now });
        f.Db.RoleUser.Add(new RoleUser { Id = Guid.NewGuid(), UserId = globalAdminViewerId, RoleId = adminRoleId, CreatedDate = now, LastModifiedDate = now });
        f.Db.TeamMembership.AddRange(
            new TeamMembership { Id = Guid.NewGuid(), TeamId = f.TeamId, UserId = viewerId, Role = TeamRole.Viewer, CreatedDate = now, LastModifiedDate = now },
            new TeamMembership { Id = Guid.NewGuid(), TeamId = f.TeamId, UserId = globalAdminViewerId, Role = TeamRole.Viewer, CreatedDate = now, LastModifiedDate = now });
        await f.Db.SaveChangesAsync();

        // Creating a card assigned to a regular Viewer is rejected (Viewer cannot claim leases).
        var createViewerEx = await Should.ThrowAsync<BoardException>(() => f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Unclaimable card",
            AssigneeUserId = viewerId,
        }, BoardActor.User(f.AliceId), CancellationToken.None));
        createViewerEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        // Creating a card assigned to a Viewer who holds the active global Admin role succeeds.
        var adminCard = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Admin-claimable card",
            AssigneeUserId = globalAdminViewerId,
        }, BoardActor.User(f.AliceId), CancellationToken.None);
        adminCard.Card.AssigneeUserId.ShouldBe(globalAdminViewerId);

        // Reassigning an existing card to a regular Viewer is rejected; reassigning to Member or global Admin succeeds.
        var reassignViewerEx = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.AssignCardAsync(f.TeamId, adminCard.Card.Id, viewerId, BoardActor.Workflow(), CancellationToken.None));
        reassignViewerEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        var reassignedMember = await f.Boards.AssignCardAsync(f.TeamId, adminCard.Card.Id, f.BobId, BoardActor.Workflow(), CancellationToken.None);
        reassignedMember.AssigneeUserId.ShouldBe(f.BobId);

        var reassignedGlobalAdmin = await f.Boards.AssignCardAsync(f.TeamId, adminCard.Card.Id, globalAdminViewerId, BoardActor.Workflow(), CancellationToken.None);
        reassignedGlobalAdmin.AssigneeUserId.ShouldBe(globalAdminViewerId);
    }

    [Fact]
    public async Task AssignCard_rejects_reassignment_or_unassignment_while_active_lease_is_held_by_another_owner()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var created = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Leased assignment test",
            AssigneeUserId = f.AliceId,
        }, BoardActor.User(f.AliceId), CancellationToken.None);

        var claim = await ClaimAsync(f, f.AliceId, BoardDispatchScope.OwnerAssignedOnly);
        claim.ShouldNotBeNull();

        // Reassigning to Bob while Alice holds an active lease must fail with 409 Conflict.
        var reassignConflict = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.AssignCardAsync(f.TeamId, created.Card.Id, f.BobId, BoardActor.User(f.AliceId), CancellationToken.None));
        reassignConflict.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);

        // Clearing assignee (to null / team pool) while Alice holds an active lease must fail with 409 Conflict.
        var unassignConflict = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.AssignCardAsync(f.TeamId, created.Card.Id, null, BoardActor.User(f.AliceId), CancellationToken.None));
        unassignConflict.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);

        // Reassigning idempotently to the current lease owner (Alice) is allowed.
        var sameOwner = await f.Boards.AssignCardAsync(f.TeamId, created.Card.Id, f.AliceId, BoardActor.User(f.AliceId), CancellationToken.None);
        sameOwner.AssigneeUserId.ShouldBe(f.AliceId);

        // Once the lease is released, reassigning to Bob succeeds and Bob can claim it.
        await f.Dispatch.ReleaseLeaseAsync(f.TeamId, f.AliceId, claim!.Lease.Id, claim.LeaseToken, "Handing off", CancellationToken.None);
        var handedOff = await f.Boards.AssignCardAsync(f.TeamId, created.Card.Id, f.BobId, BoardActor.User(f.AliceId), CancellationToken.None);
        handedOff.AssigneeUserId.ShouldBe(f.BobId);

        var bobClaim = await ClaimAsync(f, f.BobId, BoardDispatchScope.OwnerAssignedOnly);
        bobClaim.ShouldNotBeNull();
        bobClaim!.Card.Id.ShouldBe(created.Card.Id);
    }

    [Fact]
    public async Task ListCardsPage_returns_board_level_latest_event_sequence_above_page_one_max()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        // Create older card first, then newer card second so newer card lands on page 1 (limit=1)
        // and older card lands on page 2.
        var older = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Older card updated recently",
        }, BoardActor.User(f.AliceId), CancellationToken.None);
        await Task.Delay(15);
        var newer = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Newer card on page 1",
        }, BoardActor.User(f.AliceId), CancellationToken.None);

        // Comment on the older (page 2) card so its latestEventSequence exceeds page 1's card.
        var commentEvent = await f.Boards.CommentCardAsync(f.TeamId, older.Card.Id, "Recent comment on older card", BoardActor.User(f.AliceId), CancellationToken.None);

        var page1 = await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter
        {
            BoardId = f.Board.Id,
            Limit = 1,
        }, CancellationToken.None);

        page1.Items.Count.ShouldBe(1);
        page1.Items[0].Id.ShouldBe(newer.Card.Id);
        page1.HasMore.ShouldBeTrue();
        page1.LatestEventSequence.ShouldNotBeNull();
        page1.LatestEventSequence!.Value.ShouldBe(commentEvent.Sequence);
        page1.LatestEventSequence!.Value.ShouldBeGreaterThan(page1.Items[0].LatestEventSequence);

        var page2 = await f.Boards.ListCardsPageAsync(f.TeamId, new ListBoardCardsFilter
        {
            BoardId = f.Board.Id,
            Cursor = page1.NextCursor,
            Limit = 1,
        }, CancellationToken.None);

        page2.Items.Count.ShouldBe(1);
        page2.Items[0].Id.ShouldBe(older.Card.Id);
        page2.Items[0].LatestEventSequence.ShouldBe(commentEvent.Sequence);
    }

    [Fact]
    public async Task CreateCard_AssignCard_and_ListTeamMembers_reject_deactivated_member_and_restore_eligibility_on_reactivation()
    {
        var f = await CreateFixtureAsync();
        await using var _ = f.Db;

        var userService = new CodeSpace.Core.Services.Users.UserService(f.Db, null!, null!, null!);

        // Active Member can be assigned on create & reassign, and receives boards.write in ListTeamMembersAsync.
        var activeMembers = await userService.ListTeamMembersAsync(f.TeamId, CancellationToken.None);
        activeMembers.Single(m => m.UserId == f.BobId).EffectivePermissions
            .ShouldContain(CodeSpace.Messages.Constants.TeamPermissions.BoardsWrite);

        var initialCard = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Initial active member card",
            AssigneeUserId = f.BobId,
        }, BoardActor.User(f.AliceId), CancellationToken.None);
        initialCard.Card.AssigneeUserId.ShouldBe(f.BobId);

        // Deactivate Bob while keeping his TeamMembership (Role = Member) intact.
        var bobUser = await f.Db.User.SingleAsync(u => u.Id == f.BobId);
        bobUser.DeactivatedAt = DateTimeOffset.UtcNow;
        await f.Db.SaveChangesAsync();

        // ListTeamMembersAsync reports empty effectivePermissions so UI pickers exclude deactivated members.
        var membersWhileDeactivated = await userService.ListTeamMembersAsync(f.TeamId, CancellationToken.None);
        var deactivatedBob = membersWhileDeactivated.Single(m => m.UserId == f.BobId);
        deactivatedBob.Role.ShouldBe(TeamRole.Member);
        deactivatedBob.EffectivePermissions.ShouldNotBeNull();
        deactivatedBob.EffectivePermissions.ShouldBeEmpty();

        // Manual create & reassignment reject the deactivated Member.
        var createEx = await Should.ThrowAsync<BoardException>(() => f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Assigned to deactivated member",
            AssigneeUserId = f.BobId,
        }, BoardActor.User(f.AliceId), CancellationToken.None));
        createEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        var reassignEx = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.AssignCardAsync(f.TeamId, initialCard.Card.Id, f.BobId, BoardActor.Workflow(), CancellationToken.None));
        reassignEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);

        // Reactivate Bob -> regains boards.write and card assignment eligibility immediately.
        bobUser.DeactivatedAt = null;
        await f.Db.SaveChangesAsync();

        var membersAfterReactivation = await userService.ListTeamMembersAsync(f.TeamId, CancellationToken.None);
        membersAfterReactivation.Single(m => m.UserId == f.BobId).EffectivePermissions
            .ShouldContain(CodeSpace.Messages.Constants.TeamPermissions.BoardsWrite);

        var recreated = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = "Assigned after reactivation",
            AssigneeUserId = f.BobId,
        }, BoardActor.User(f.AliceId), CancellationToken.None);
        recreated.Card.AssigneeUserId.ShouldBe(f.BobId);

        var reassigned = await f.Boards.AssignCardAsync(f.TeamId, initialCard.Card.Id, f.BobId, BoardActor.Workflow(), CancellationToken.None);
        reassigned.AssigneeUserId.ShouldBe(f.BobId);
    }
}
