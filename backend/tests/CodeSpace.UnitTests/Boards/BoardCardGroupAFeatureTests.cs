using System.Text.Json;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

[Trait("Category", "Unit")]
public sealed class BoardCardGroupAFeatureTests
{
    private static CodeSpaceDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<CodeSpaceDbContext>()
            .UseInMemoryDatabase($"boards-group-a-{Guid.NewGuid():N}")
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
        public List<BoardCardDto> Notifications { get; } = [];
        public List<BoardCardDto> ArchivedNotifications { get; } = [];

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

        public Task NotifyBoardsDeletedAsync(Guid teamId, IReadOnlyList<Guid> boardIds, string reason, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed record Fixture(
        CodeSpaceDbContext Db,
        BoardService Boards,
        RecordingNotifier Notifier,
        InlinePostCommit PostCommit,
        Guid TeamId,
        Guid OwnerId,
        Guid OtherId,
        BoardSummary Board);

    private static async Task<Fixture> CreateFixtureAsync(BoardCompletionPolicy policy = BoardCompletionPolicy.ExternalConfirm)
    {
        var db = CreateDb();
        var teamId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.User.AddRange(
            new User { Id = ownerId, Name = "Alice", Email = $"alice-{ownerId:N}@test.local", PasswordHash = "hash", IsBot = false },
            new User { Id = otherId, Name = "Bob", Email = $"bob-{otherId:N}@test.local", PasswordHash = "hash", IsBot = false });
        db.TeamMembership.AddRange(
            new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = ownerId, Role = TeamRole.Owner },
            new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = otherId, Role = TeamRole.Member });
        await db.SaveChangesAsync();

        var notifier = new RecordingNotifier();
        var postCommit = new InlinePostCommit();
        var boards = new BoardService(db, notifier, postCommit, NullLogger<BoardService>.Instance);
        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Delivery" }, ownerId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Board",
            DefaultCompletionPolicy = policy,
        }, ownerId, CancellationToken.None);

        return new Fixture(db, boards, notifier, postCommit, teamId, ownerId, otherId, board);
    }

    private static async Task<BoardCardDto> CreateCardAsync(Fixture f, string title = "Card", Guid? repositoryId = null)
    {
        var created = await f.Boards.CreateCardAsync(f.TeamId, new CreateBoardCardInput
        {
            BoardId = f.Board.Id,
            Title = title,
            SplitMode = "single",
            RepositoryId = repositoryId,
            AssigneeUserId = f.OwnerId,
        }, BoardActor.User(f.OwnerId, "Alice"), CancellationToken.None);
        return created.Card;
    }

    private static async Task SetPendingReviewAsync(
        Fixture f,
        Guid cardId,
        long revision,
        DateTimeOffset deliveredAt,
        string summary,
        string? prUrl)
    {
        var entity = await f.Db.BoardCard.SingleAsync(c => c.Id == cardId);
        entity.Status = BoardCardStatus.PendingReview;
        entity.AssignmentRevision = revision;
        entity.DeliveredAt = deliveredAt;
        entity.DeliverySummary = summary;
        entity.PrUrl = prUrl;
        entity.DispatchManaged = true;
        entity.CurrentExecutionRequestId = null;
        entity.CurrentAgentRunId = null;
        entity.ActiveLeaseId = null;
        await f.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task Confirm_review_is_versioned_idempotent_and_wakes_wait_once_without_requiring_pr_url()
    {
        var f = await CreateFixtureAsync();
        var card = await CreateCardAsync(f, "Needs manual confirmation");
        var deliveredAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        await SetPendingReviewAsync(f, card.Id, 3, deliveredAt, "Delivered without a PR link", null);

        var actor = BoardActor.User(f.OwnerId, "Alice");

        var staleRevision = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.ConfirmCardReviewAsync(f.TeamId, card.Id, 2, deliveredAt, null, actor, CancellationToken.None));
        staleRevision.Kind.ShouldBe(FailureKind.Conflict);

        var staleDelivery = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.ConfirmCardReviewAsync(f.TeamId, card.Id, 3, deliveredAt.AddMinutes(-1), null, actor, CancellationToken.None));
        staleDelivery.Kind.ShouldBe(FailureKind.Conflict);

        // A caller without a delivery timestamp must not bypass the check for a card that has one.
        var missingDelivery = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.ConfirmCardReviewAsync(f.TeamId, card.Id, 3, null, null, actor, CancellationToken.None));
        missingDelivery.Kind.ShouldBe(FailureKind.Conflict);

        var confirmed = await f.Boards.ConfirmCardReviewAsync(
            f.TeamId, card.Id, 3, deliveredAt, "Verified manually", actor, CancellationToken.None);
        confirmed.PreviousStatus.ShouldBe(BoardCardStatus.PendingReview);
        confirmed.AlreadyCompleted.ShouldBeFalse();
        confirmed.Card.Status.ShouldBe(BoardCardStatus.Done);
        confirmed.Card.CompletedAt.ShouldNotBeNull();
        confirmed.Card.PrUrl.ShouldBeNull();
        f.Notifier.Notifications.Count.ShouldBe(1);
        f.Notifier.Notifications[0].Id.ShouldBe(card.Id);

        var completedEvents = await f.Db.BoardCardEvent
            .Where(e => e.CardId == card.Id && e.EventType == "Completed")
            .ToListAsync();
        completedEvents.Count.ShouldBe(1);
        using (var payload = JsonDocument.Parse(completedEvents[0].PayloadJson))
        {
            payload.RootElement.GetProperty("assignmentRevision").GetInt64().ShouldBe(3);
            payload.RootElement.GetProperty("reason").GetString().ShouldBe("Verified manually");
            Math.Abs((payload.RootElement.GetProperty("deliveredAt").GetDateTimeOffset() - deliveredAt).Ticks)
                .ShouldBeLessThan(TimeSpan.TicksPerMillisecond);
        }

        var duplicate = await f.Boards.ConfirmCardReviewAsync(
            f.TeamId, card.Id, 3, deliveredAt, "Verified manually", actor, CancellationToken.None);
        duplicate.AlreadyCompleted.ShouldBeTrue();
        duplicate.Card.Status.ShouldBe(BoardCardStatus.Done);
        f.Notifier.Notifications.Count.ShouldBe(1, "duplicate confirm must not wake waiters twice");
        (await f.Db.BoardCardEvent.CountAsync(e => e.CardId == card.Id && e.EventType == "Completed")).ShouldBe(1);
    }

    [Fact]
    public async Task Confirm_and_return_reject_archived_or_active_cards_and_return_preserves_history()
    {
        var f = await CreateFixtureAsync();
        var actor = BoardActor.User(f.OwnerId, "Alice");

        var activeCard = await CreateCardAsync(f, "Active card");
        var deliveredAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await SetPendingReviewAsync(f, activeCard.Id, 4, deliveredAt, "Active delivery", "https://example.test/pr/1");

        foreach (var mutate in new Action<BoardCard>[]
        {
            c => c.CurrentExecutionRequestId = Guid.NewGuid(),
            c => c.CurrentAgentRunId = Guid.NewGuid(),
            c => c.ActiveLeaseId = Guid.NewGuid(),
        })
        {
            var entity = await f.Db.BoardCard.SingleAsync(c => c.Id == activeCard.Id);
            mutate(entity);
            await f.Db.SaveChangesAsync();

            var confirmEx = await Should.ThrowAsync<BoardException>(() =>
                f.Boards.ConfirmCardReviewAsync(f.TeamId, activeCard.Id, 4, deliveredAt, null, actor, CancellationToken.None));
            confirmEx.Kind.ShouldBe(FailureKind.Conflict);
            var returnEx = await Should.ThrowAsync<BoardException>(() =>
                f.Boards.ReturnCardReviewAsync(f.TeamId, activeCard.Id, 4, deliveredAt, "Needs work", actor, CancellationToken.None));
            returnEx.Kind.ShouldBe(FailureKind.Conflict);

            entity.CurrentExecutionRequestId = null;
            entity.CurrentAgentRunId = null;
            entity.ActiveLeaseId = null;
            await f.Db.SaveChangesAsync();
        }

        var archivedEntity = await f.Db.BoardCard.SingleAsync(c => c.Id == activeCard.Id);
        archivedEntity.ArchivedAt = DateTimeOffset.UtcNow;
        await f.Db.SaveChangesAsync();
        var archivedConfirm = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.ConfirmCardReviewAsync(f.TeamId, activeCard.Id, 4, deliveredAt, null, actor, CancellationToken.None));
        archivedConfirm.Kind.ShouldBe(FailureKind.Conflict);
        var archivedReturn = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.ReturnCardReviewAsync(f.TeamId, activeCard.Id, 4, deliveredAt, "reason", actor, CancellationToken.None));
        archivedReturn.Kind.ShouldBe(FailureKind.Conflict);

        var returnCard = await CreateCardAsync(f, "Return card");
        await SetPendingReviewAsync(f, returnCard.Id, 5, deliveredAt, "First delivery summary", "https://example.test/pr/2");

        var missingReason = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.ReturnCardReviewAsync(f.TeamId, returnCard.Id, 5, deliveredAt, "   ", actor, CancellationToken.None));
        missingReason.Kind.ShouldBe(FailureKind.Invalid);

        // Omitting the delivery timestamp must not bypass the check for a card that carries one.
        var missingDelivery = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.ReturnCardReviewAsync(f.TeamId, returnCard.Id, 5, null, "No timestamp", actor, CancellationToken.None));
        missingDelivery.Kind.ShouldBe(FailureKind.Conflict);

        var returned = await f.Boards.ReturnCardReviewAsync(
            f.TeamId, returnCard.Id, 5, deliveredAt, "Missing regression tests", actor, CancellationToken.None);
        returned.PreviousStatus.ShouldBe(BoardCardStatus.PendingReview);
        returned.AlreadyReturned.ShouldBeFalse();
        returned.Card.Status.ShouldBe(BoardCardStatus.PendingDispatch);
        returned.Card.DeliveredAt.ShouldBeNull();
        returned.Card.DeliverySummary.ShouldBeNull();
        returned.Card.PrUrl.ShouldBeNull();
        returned.Card.AssignmentRevision.ShouldBe(5);
        f.Notifier.Notifications.Count.ShouldBe(0, "returning a delivery must not wake completion waiters");

        var returnEvents = await f.Db.BoardCardEvent
            .Where(e => e.CardId == returnCard.Id && e.EventType == "ReviewReturned")
            .ToListAsync();
        returnEvents.Count.ShouldBe(1);
        returnEvents[0].BodyMd.ShouldBe("Missing regression tests");
        returnEvents[0].ActorId.ShouldBe(f.OwnerId);
        using (var payload = JsonDocument.Parse(returnEvents[0].PayloadJson))
        {
            payload.RootElement.GetProperty("reason").GetString().ShouldBe("Missing regression tests");
            payload.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("First delivery summary");
            payload.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://example.test/pr/2");
            payload.RootElement.GetProperty("assignmentRevision").GetInt64().ShouldBe(5);
            payload.RootElement.GetProperty("from").GetString().ShouldBe("PendingReview");
            payload.RootElement.GetProperty("to").GetString().ShouldBe("PendingDispatch");
        }

        var duplicate = await f.Boards.ReturnCardReviewAsync(
            f.TeamId, returnCard.Id, 5, deliveredAt, "Missing regression tests", actor, CancellationToken.None);
        duplicate.AlreadyReturned.ShouldBeTrue();
        (await f.Db.BoardCardEvent.CountAsync(e => e.CardId == returnCard.Id && e.EventType == "ReviewReturned")).ShouldBe(1);

        var staleDelivery = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.ReturnCardReviewAsync(
                f.TeamId, returnCard.Id, 5, deliveredAt.AddSeconds(-10), "Missing regression tests", actor, CancellationToken.None));
        staleDelivery.Kind.ShouldBe(FailureKind.Conflict);

        var staleRevisionAfterNewDispatch = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.ReturnCardReviewAsync(
                f.TeamId, returnCard.Id, 4, deliveredAt, "Old dialog", actor, CancellationToken.None));
        staleRevisionAfterNewDispatch.Kind.ShouldBe(FailureKind.Conflict);
    }

    [Fact]
    public async Task Update_card_rejects_active_work_clears_refs_and_logs_previous_repository_and_pr()
    {
        var f = await CreateFixtureAsync();
        var repoA = Guid.NewGuid();
        var repoB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        f.Db.Repository.AddRange(
            new Repository
            {
                Id = repoA, TeamId = f.TeamId, ProviderInstanceId = Guid.NewGuid(), ExternalId = "1",
                NamespacePath = "acme", Name = "api", FullPath = "acme/api", WebUrl = "https://example.test/acme/api",
                CreatedBy = f.OwnerId, LastModifiedBy = f.OwnerId, CreatedDate = now, LastModifiedDate = now,
            },
            new Repository
            {
                Id = repoB, TeamId = f.TeamId, ProviderInstanceId = Guid.NewGuid(), ExternalId = "2",
                NamespacePath = "acme", Name = "web", FullPath = "acme/web", WebUrl = "https://example.test/acme/web",
                CreatedBy = f.OwnerId, LastModifiedBy = f.OwnerId, CreatedDate = now, LastModifiedDate = now,
            });
        await f.Db.SaveChangesAsync();

        var card = await CreateCardAsync(f, "Editable", repoA);
        var actor = BoardActor.User(f.OwnerId, "Alice");

        foreach (var mutate in new Action<BoardCard>[]
        {
            c => c.ActiveLeaseId = Guid.NewGuid(),
            c => c.CurrentAgentRunId = Guid.NewGuid(),
            c => c.CurrentExecutionRequestId = Guid.NewGuid(),
        })
        {
            var entity = await f.Db.BoardCard.SingleAsync(c => c.Id == card.Id);
            mutate(entity);
            await f.Db.SaveChangesAsync();
            var ex = await Should.ThrowAsync<BoardException>(() =>
                f.Boards.UpdateCardAsync(f.TeamId, card.Id, new UpdateBoardCardInput { Title = "Blocked" }, actor, CancellationToken.None));
            ex.Kind.ShouldBe(FailureKind.Conflict);
            entity.ActiveLeaseId = null;
            entity.CurrentAgentRunId = null;
            entity.CurrentExecutionRequestId = null;
            await f.Db.SaveChangesAsync();
        }

        var updated = await f.Boards.UpdateCardAsync(f.TeamId, card.Id, new UpdateBoardCardInput
        {
            Title = "Edited title",
            RepositoryId = repoB,
            PrUrl = "https://example.test/pr/99",
        }, actor, CancellationToken.None);
        updated.Title.ShouldBe("Edited title");
        updated.RepositoryId.ShouldBe(repoB);
        updated.RepositoryFullPath.ShouldBe("acme/web");
        updated.PrUrl.ShouldBe("https://example.test/pr/99");

        var updatedEvent = await f.Db.BoardCardEvent
            .Where(e => e.CardId == card.Id && e.EventType == "Updated")
            .OrderByDescending(e => e.CreatedDate)
            .FirstAsync();
        using (var payload = JsonDocument.Parse(updatedEvent.PayloadJson))
        {
            payload.RootElement.GetProperty("previousRepositoryId").GetGuid().ShouldBe(repoA);
            payload.RootElement.GetProperty("repositoryId").GetGuid().ShouldBe(repoB);
            payload.RootElement.GetProperty("previousPrUrl").ValueKind.ShouldBe(JsonValueKind.Null);
            payload.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://example.test/pr/99");
        }

        var cleared = await f.Boards.UpdateCardAsync(f.TeamId, card.Id, new UpdateBoardCardInput
        {
            RepositoryId = null,
            ClearRepository = true,
            PrUrl = null,
            ClearPrUrl = true,
        }, actor, CancellationToken.None);
        cleared.RepositoryId.ShouldBeNull();
        cleared.RepositoryFullPath.ShouldBeNull();
        cleared.PrUrl.ShouldBeNull();

        var clearingEvent = await f.Db.BoardCardEvent
            .Where(e => e.CardId == card.Id && e.EventType == "Updated")
            .OrderByDescending(e => e.CreatedDate)
            .FirstAsync();
        using (var payload = JsonDocument.Parse(clearingEvent.PayloadJson))
        {
            payload.RootElement.GetProperty("previousRepositoryId").GetGuid().ShouldBe(repoB);
            payload.RootElement.GetProperty("repositoryId").ValueKind.ShouldBe(JsonValueKind.Null);
            payload.RootElement.GetProperty("previousPrUrl").GetString().ShouldBe("https://example.test/pr/99");
            payload.RootElement.GetProperty("prUrl").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        var conflictingClear = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.UpdateCardAsync(f.TeamId, card.Id, new UpdateBoardCardInput
            {
                RepositoryId = repoA,
                ClearRepository = true,
            }, actor, CancellationToken.None));
        conflictingClear.Kind.ShouldBe(FailureKind.Invalid);
    }

    [Fact]
    public async Task Archive_closes_unclaimed_dispatch_revokes_lease_rejects_active_run_and_hydrator_exposes_target_and_last_run()
    {
        var f = await CreateFixtureAsync();
        var actor = BoardActor.User(f.OwnerId, "Alice");

        var card = await CreateCardAsync(f, "Archive me");
        var leaseId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var entity = await f.Db.BoardCard.SingleAsync(c => c.Id == card.Id);
        entity.ActiveLeaseId = leaseId;
        entity.CurrentExecutionRequestId = requestId;
        entity.DispatchManaged = true;
        entity.AssignmentRevision = 2;
        f.Db.BoardCardLease.Add(new BoardCardLease
        {
            Id = leaseId,
            TeamId = f.TeamId,
            CardId = card.Id,
            AgentName = "Legacy Worker",
            OwnerUserId = f.OwnerId,
            ClientInstanceId = "legacy-1",
            LeaseTokenDigest = "digest",
            Status = BoardLeaseStatus.Active,
            LeasedAt = now,
            HeartbeatAt = now,
            ExpiresAt = now.AddMinutes(30),
        });
        f.Db.AgentDispatchBoardAssignment.Add(new AgentDispatchBoardAssignment
        {
            ExecutionRequestId = requestId,
            TeamId = f.TeamId,
            BoardId = f.Board.Id,
            CardId = card.Id,
            AssignmentRevision = 2,
            DispatchMode = "Member",
            DispatchDeadlineAt = now.AddMinutes(30),
            CreatedAt = now,
            UpdatedAt = now,
        });
        await f.Db.SaveChangesAsync();

        var archived = await f.Boards.ArchiveCardAsync(f.TeamId, card.Id, "No longer needed", actor, CancellationToken.None);
        archived.ArchivedAt.ShouldNotBeNull();
        archived.ActiveLeaseId.ShouldBeNull();
        archived.CurrentExecutionRequestId.ShouldBeNull();
        archived.DispatchClosedAt.ShouldNotBeNull();
        archived.DispatchClosedReason.ShouldBe("Archived");

        var lease = await f.Db.BoardCardLease.SingleAsync(l => l.Id == leaseId);
        lease.Status.ShouldBe(BoardLeaseStatus.Revoked);
        lease.ClosedAt.ShouldNotBeNull();
        lease.CloseReason.ShouldBe("No longer needed");
        f.Notifier.ArchivedNotifications.Count.ShouldBe(1);
        (await f.Db.BoardCardEvent.CountAsync(e => e.CardId == card.Id && e.EventType == "LeaseRevoked")).ShouldBe(1);
        (await f.Db.BoardCardEvent.CountAsync(e => e.CardId == card.Id && e.EventType == "Archived")).ShouldBe(1);

        // Archiving an unclaimed WP5 dispatch closes its assignment row through the lifecycle service
        // and records the same DispatchClosed timeline event the manual close path writes.
        var assignment = await f.Db.AgentDispatchBoardAssignment.SingleAsync(a => a.ExecutionRequestId == requestId);
        assignment.ClosedAt.ShouldNotBeNull();
        assignment.CloseReason.ShouldBe("Archived");
        var dispatchClosed = await f.Db.BoardCardEvent
            .SingleAsync(e => e.CardId == card.Id && e.EventType == "DispatchClosed");
        using (var payload = JsonDocument.Parse(dispatchClosed.PayloadJson))
        {
            payload.RootElement.GetProperty("executionRequestId").GetGuid().ShouldBe(requestId);
            payload.RootElement.GetProperty("assignmentRevision").GetInt64().ShouldBe(2);
            payload.RootElement.GetProperty("reason").GetString().ShouldBe("Archived");
            payload.RootElement.GetProperty("returnToPending").GetBoolean().ShouldBeFalse();
        }

        var updateArchived = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.UpdateCardAsync(f.TeamId, card.Id, new UpdateBoardCardInput { Title = "Nope" }, actor, CancellationToken.None));
        updateArchived.Kind.ShouldBe(FailureKind.Conflict);

        var activeRunCard = await CreateCardAsync(f, "Active run card");
        var activeRunEntity = await f.Db.BoardCard.SingleAsync(c => c.Id == activeRunCard.Id);
        activeRunEntity.CurrentAgentRunId = Guid.NewGuid();
        await f.Db.SaveChangesAsync();
        var activeRunEx = await Should.ThrowAsync<BoardException>(() =>
            f.Boards.ArchiveCardAsync(f.TeamId, activeRunCard.Id, "Stop", actor, CancellationToken.None));
        activeRunEx.Kind.ShouldBe(FailureKind.Conflict);

        // Hydrator: card owner and dispatch target stay distinct, last run ID is only exposed for the current revision.
        var metadataCard = await CreateCardAsync(f, "Metadata");
        var runId = Guid.NewGuid();
        f.Db.AgentRun.Add(new AgentRun
        {
            Id = runId,
            TeamId = f.TeamId,
            AgentHostType = "builtin",
            Harness = "codex-cli",
            TaskJson = "{}",
        });
        f.Db.AgentRunDispatch.Add(new AgentRunDispatch
        {
            AgentRunId = runId,
            TeamId = f.TeamId,
            AgentHostType = "builtin",
            SourceKind = "BoardCard",
            SourceId = metadataCard.Id,
            AssignmentRevision = 5,
            RequestFingerprint = [1],
            DispatchState = "Settled",
            CreatedAt = now,
        });
        var metaEntity = await f.Db.BoardCard.SingleAsync(c => c.Id == metadataCard.Id);
        metaEntity.DispatchManaged = true;
        metaEntity.DispatchMode = "Member";
        metaEntity.TargetAssigneeUserId = f.OtherId;
        metaEntity.AssignmentRevision = 5;
        metaEntity.CurrentExecutionRequestId = Guid.NewGuid();
        metaEntity.DispatchClosedAt = now;
        metaEntity.DispatchClosedReason = "Reviewed";
        await f.Db.SaveChangesAsync();

        var hydrated = await f.Boards.GetCardAsync(f.TeamId, metadataCard.Id, CancellationToken.None);
        hydrated.ShouldNotBeNull();
        hydrated!.AssigneeUserId.ShouldBe(f.OwnerId);
        hydrated.AssigneeUserName.ShouldBe("Alice");
        hydrated.TargetAssigneeUserId.ShouldBe(f.OtherId);
        hydrated.TargetAssigneeUserName.ShouldBe("Bob");
        hydrated.LastAgentRunId.ShouldBe(runId);
        hydrated.DispatchClosedAt.ShouldNotBeNull();
        hydrated.DispatchClosedReason.ShouldBe("Reviewed");

        metaEntity.AssignmentRevision = 6;
        await f.Db.SaveChangesAsync();
        var nextRevision = await f.Boards.GetCardAsync(f.TeamId, metadataCard.Id, CancellationToken.None);
        nextRevision!.LastAgentRunId.ShouldBeNull("stale run from an older assignment revision must not be linked");
    }

    [Fact]
    public void Wait_evaluator_resets_wait_round_when_delivery_is_returned_to_pending_dispatch()
    {
        var cardId = Guid.NewGuid();
        var teamId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        var t1 = t0.AddMinutes(1);
        var t2 = t0.AddMinutes(2);
        var t3 = t0.AddMinutes(3);

        var card = new BoardCardDto
        {
            Id = cardId,
            TeamId = teamId,
            BoardId = boardId,
            CardNumber = 1,
            Title = "Wait card",
            DescriptionMd = "",
            Status = BoardCardStatus.PendingDispatch,
            CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
            Labels = [],
            CreatedDate = t0,
            LastModifiedDate = t2,
        };

        var timeline = new List<BoardCardEventDto>
        {
            new()
            {
                Id = Guid.NewGuid(),
                CardId = cardId,
                Sequence = 1,
                EventType = "Delivered",
                ActorType = BoardEventActorType.Agent,
                PayloadJson = JsonSerializer.Serialize(new { from = "InProgress", to = "PendingReview" }),
                CreatedDate = t1,
            },
            new()
            {
                Id = Guid.NewGuid(),
                CardId = cardId,
                Sequence = 2,
                EventType = "ReviewReturned",
                ActorType = BoardEventActorType.User,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    from = "PendingReview",
                    to = "PendingDispatch",
                    reason = "Needs rework",
                    assignmentRevision = 1,
                }),
                CreatedDate = t2,
            },
        };

        BoardCardWaitEvaluator.ResolveSatisfiedAt(card, timeline, BoardCardWaitCondition.PendingReview)
            .ShouldBeNull("returning a delivery resets the prior review round");

        timeline.Add(new BoardCardEventDto
        {
            Id = Guid.NewGuid(),
            CardId = cardId,
            Sequence = 3,
            EventType = "Delivered",
            ActorType = BoardEventActorType.Agent,
            PayloadJson = JsonSerializer.Serialize(new { from = "InProgress", to = "PendingReview" }),
            CreatedDate = t3,
        });
        var secondRoundCard = card with
        {
            Status = BoardCardStatus.PendingReview,
            DeliveredAt = t3,
            LastModifiedDate = t3,
        };
        var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(secondRoundCard, timeline, BoardCardWaitCondition.PendingReview);
        satisfiedAt.ShouldNotBeNull();
        Math.Abs((satisfiedAt!.Value - t3).Ticks).ShouldBeLessThan(TimeSpan.TicksPerMillisecond);
    }

    [Theory]
    [InlineData(BoardCardStatus.InProgress, BoardCardStatus.PendingDispatch, true)]
    [InlineData(BoardCardStatus.PendingReview, BoardCardStatus.Done, false)]
    public async Task SetCardStatus_closes_unclaimed_wp5_assignment_and_records_dispatch_closed_event(
        BoardCardStatus initialStatus,
        BoardCardStatus targetStatus,
        bool expectedReturnToPending)
    {
        var f = await CreateFixtureAsync();
        var actor = BoardActor.User(f.OwnerId, "Alice");
        var card = await CreateCardAsync(f, "Status close dispatch");
        var requestId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var entity = await f.Db.BoardCard.SingleAsync(c => c.Id == card.Id);
        entity.Status = initialStatus;
        entity.CurrentExecutionRequestId = requestId;
        entity.DispatchManaged = true;
        entity.AssignmentRevision = 3;
        f.Db.AgentDispatchBoardAssignment.Add(new AgentDispatchBoardAssignment
        {
            ExecutionRequestId = requestId,
            TeamId = f.TeamId,
            BoardId = f.Board.Id,
            CardId = card.Id,
            AssignmentRevision = 3,
            DispatchMode = "Member",
            DispatchDeadlineAt = now.AddMinutes(30),
            CreatedAt = now,
            UpdatedAt = now,
        });
        await f.Db.SaveChangesAsync();

        var result = await f.Boards.SetCardStatusAsync(
            f.TeamId, card.Id, targetStatus, "Transitioned", actor, CancellationToken.None);

        result.Card.Status.ShouldBe(targetStatus);
        result.Card.CurrentExecutionRequestId.ShouldBeNull();
        result.Card.DispatchClosedAt.ShouldNotBeNull();
        result.Card.DispatchClosedReason.ShouldBe("StatusChanged");

        var assignment = await f.Db.AgentDispatchBoardAssignment
            .SingleAsync(a => a.ExecutionRequestId == requestId);
        assignment.ClosedAt.ShouldNotBeNull();
        assignment.CloseReason.ShouldBe("StatusChanged");

        var closedEvent = await f.Db.BoardCardEvent
            .SingleAsync(e => e.CardId == card.Id && e.EventType == "DispatchClosed");
        using var payload = JsonDocument.Parse(closedEvent.PayloadJson);
        payload.RootElement.GetProperty("executionRequestId").GetGuid().ShouldBe(requestId);
        payload.RootElement.GetProperty("assignmentRevision").GetInt64().ShouldBe(3);
        payload.RootElement.GetProperty("reason").GetString().ShouldBe("StatusChanged");
        payload.RootElement.GetProperty("returnToPending").GetBoolean().ShouldBe(expectedReturnToPending);
    }
}
