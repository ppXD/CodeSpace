using System.Text.Json;
using CodeSpace.Core.Authorization;
using CodeSpace.Core.Handlers.CommandHandlers.Boards;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace CodeSpace.UnitTests.Boards;

[Trait("Category", "Unit")]
public class BoardProgressAndStreamTests
{
    private static ServiceProvider CreateProvider(string dbName, FakeTeamStandingCheck standing)
    {
        var services = new ServiceCollection();
        services.AddDbContext<CodeSpaceDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        services.AddScoped<ITeamStandingCheck>(_ => standing);
        return services.BuildServiceProvider();
    }

    private sealed class FakeTeamStandingCheck : ITeamStandingCheck
    {
        public bool TokenLive { get; set; } = true;
        public bool StandingHolds { get; set; } = true;
        public bool WithinTokenLifetime() => TokenLive;
        public Task<bool> HoldsAsync(Guid teamId, CancellationToken cancellationToken) => Task.FromResult(TokenLive && StandingHolds);
    }

    private sealed class NoopNotifier : IBoardCardWaitNotifier
    {
        public Task NotifyCardChangedAsync(BoardCardDto card, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyCardArchivedAsync(BoardCardDto card, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyBoardsDeletedAsync(Guid teamId, IReadOnlyList<Guid> boardIds, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeCurrentTeam(Guid id) : ICurrentTeam
    {
        public Guid? Id => id;
        public bool IsSet => true;
    }

    private sealed class FakeCurrentUser(Guid id, string name) : ICurrentUser
    {
        public Guid? Id => id;
        public string Name => name;
        public IReadOnlyList<string> Roles => Array.Empty<string>();
        public IReadOnlyList<string> Permissions => Array.Empty<string>();
        public bool HasRole(string role) => false;
        public bool HasPermission(string permission) => false;
        public bool PasswordMustChange => false;
    }

    private sealed class NoopPostCommit : IPostCommitActions
    {
        public Task RunAfterCommitAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken = default) => action(cancellationToken);
        public Task RunAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int CreateCheckpoint() => 0;
        public void RollbackTo(int checkpoint) { }
    }

    [Fact]
    public async Task ReportProgress_appends_agent_progress_event_renews_lease_and_hydrates_agent_and_sequence()
    {
        var dbName = $"board-progress-{Guid.NewGuid()}";
        var standing = new FakeTeamStandingCheck();
        await using var provider = CreateProvider(dbName, standing);
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();

        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
        var dispatchService = new BoardDispatchService(db, boardService, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Sprint", DefaultLeaseTtlSeconds = 600 }, userId, CancellationToken.None);
        var created = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Implement SSE progress",
            Labels = ["backend"],
        }, BoardActor.Workflow(), CancellationToken.None);

        // Before claim: no last agent, sequence > 0 from Created event.
        created.Card.LastAgentName.ShouldBeNull();
        created.Card.LatestEventSequence.ShouldBeGreaterThan(0);

        var claimed = await dispatchService.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "mac-01",
            AgentName = "Codex Local Agent",
            Labels = ["backend"],
            Scope = BoardDispatchScope.TeamPool,
            LeaseTtlSeconds = 300,
        }, CancellationToken.None);
        claimed.ShouldNotBeNull();
        claimed!.Card.LastAgentName.ShouldBe("Codex Local Agent");
        claimed.Card.LatestEventSequence.ShouldBeGreaterThan(created.Card.LatestEventSequence);

        // Report progress with phase + percent and requested TTL exceeding board ceiling (must clamp to 600s).
        var progress = await dispatchService.ReportProgressAsync(teamId, userId, claimed.Lease.Id, new ReportBoardCardProgressInput
        {
            LeaseToken = claimed.LeaseToken,
            MessageMd = "Running **unit tests** (42/42 passing).",
            Phase = "testing",
            Percent = 75,
            ExtendTtlSeconds = 3600,
        }, CancellationToken.None);

        progress.Event.EventType.ShouldBe("Progress");
        progress.Event.ActorType.ShouldBe(BoardEventActorType.Agent);
        progress.Event.ActorNameSnapshot.ShouldBe("Codex Local Agent");
        progress.Event.BodyMd.ShouldBe("Running **unit tests** (42/42 passing).");
        progress.Event.Sequence.ShouldBeGreaterThan(claimed.Card.LatestEventSequence);
        using (var payload = JsonDocument.Parse(progress.Event.PayloadJson))
        {
            payload.RootElement.GetProperty("phase").GetString().ShouldBe("testing");
            payload.RootElement.GetProperty("percent").GetInt32().ShouldBe(75);
            payload.RootElement.GetProperty("agentName").GetString().ShouldBe("Codex Local Agent");
        }
        (progress.Lease.ExpiresAt - progress.Lease.HeartbeatAt).TotalSeconds.ShouldBeLessThanOrEqualTo(600.5);

        // Deliver the card -> active lease becomes null, yet LastAgentName stays populated for PendingReview / Done views.
        var delivered = await dispatchService.DeliverLeaseAsync(teamId, userId, claimed.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claimed.LeaseToken,
            Summary = "Opened PR #42",
            PrUrl = "https://github.com/example/repo/pull/42",
        }, CancellationToken.None);

        delivered.Card.Status.ShouldBe(BoardCardStatus.PendingReview);
        delivered.Card.ActiveLease.ShouldBeNull();
        delivered.Card.LastAgentName.ShouldBe("Codex Local Agent");
        delivered.Card.LatestEventSequence.ShouldBeGreaterThan(progress.Event.Sequence);
    }

    [Fact]
    public async Task ReportProgress_enforces_validation_ownership_token_and_live_card_guards()
    {
        var dbName = $"board-progress-guards-{Guid.NewGuid()}";
        var standing = new FakeTeamStandingCheck();
        await using var provider = CreateProvider(dbName, standing);
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();

        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
        var dispatchService = new BoardDispatchService(db, boardService, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, ownerId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Sprint" }, ownerId, CancellationToken.None);
        var created = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Guard test", Labels = ["qa"] }, BoardActor.Workflow(), CancellationToken.None);

        var claimed = await dispatchService.ClaimLeaseAsync(teamId, ownerId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "cli-1",
            AgentName = "QA Agent",
            Labels = ["qa"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        claimed.ShouldNotBeNull();

        // Validation errors -> 400 Invalid.
        var emptyMsgEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed!.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = "   " }, CancellationToken.None));
        emptyMsgEx.Kind.ShouldBe(FailureKind.Invalid);

        var badPercentEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed!.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = "ok", Percent = 101 }, CancellationToken.None));
        badPercentEx.Kind.ShouldBe(FailureKind.Invalid);

        var oversizedPhaseEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed!.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = "ok", Phase = new string('x', 65) }, CancellationToken.None));
        oversizedPhaseEx.Kind.ShouldBe(FailureKind.Invalid);

        var oversizedMsgEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed!.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = new string('a', BoardInputRules.ProgressMessageMaxLength + 1) }, CancellationToken.None));
        oversizedMsgEx.Kind.ShouldBe(FailureKind.Invalid);

        var negativePercentEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed!.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = "ok", Percent = -1 }, CancellationToken.None));
        negativePercentEx.Kind.ShouldBe(FailureKind.Invalid);

        var badTtlEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed!.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = "ok", ExtendTtlSeconds = 10 }, CancellationToken.None));
        badTtlEx.Kind.ShouldBe(FailureKind.Invalid);

        // Wrong owner / wrong token -> 404 NotFound (no enumeration oracle).
        var wrongOwnerEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, otherUserId, claimed!.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = "hi" }, CancellationToken.None));
        wrongOwnerEx.Kind.ShouldBe(FailureKind.NotFound);

        var wrongTokenEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed!.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = "deadbeef", MessageMd = "hi" }, CancellationToken.None));
        wrongTokenEx.Kind.ShouldBe(FailureKind.NotFound);

        // Expired lease -> 409 Conflict.
        var leaseRow = await db.BoardCardLease.FindAsync(claimed!.Lease.Id);
        var originalExpiresAt = leaseRow!.ExpiresAt;
        leaseRow.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        await db.SaveChangesAsync();

        var expiredEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = "too late" }, CancellationToken.None));
        expiredEx.Kind.ShouldBe(FailureKind.Conflict);

        // Restore expiry, then test detached ActiveLeaseId -> 409 Conflict.
        leaseRow.ExpiresAt = originalExpiresAt;
        var cardRow = await db.BoardCard.FindAsync(created.Card.Id);
        cardRow!.ActiveLeaseId = null;
        await db.SaveChangesAsync();

        var detachedEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = "detached" }, CancellationToken.None));
        detachedEx.Kind.ShouldBe(FailureKind.Conflict);

        // Restore ActiveLeaseId, then test archived card -> 409 Conflict.
        cardRow.ActiveLeaseId = claimed.Lease.Id;
        cardRow.ArchivedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        var archivedEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = "still running" }, CancellationToken.None));
        archivedEx.Kind.ShouldBe(FailureKind.Conflict);

        // Restore archive, release lease -> non-Active lease rejects progress with 409 Conflict.
        cardRow.ArchivedAt = null;
        await db.SaveChangesAsync();
        await dispatchService.ReleaseLeaseAsync(teamId, ownerId, claimed.Lease.Id, claimed.LeaseToken, "done", CancellationToken.None);

        var releasedEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, ownerId, claimed.Lease.Id, new ReportBoardCardProgressInput { LeaseToken = claimed.LeaseToken, MessageMd = "after release" }, CancellationToken.None));
        releasedEx.Kind.ShouldBe(FailureKind.Conflict);
    }

    [Fact]
    public async Task BoardCardEventStreamer_terminates_open_stream_on_token_expiry_or_mid_stream_board_deletion()
    {
        var dbName = $"board-stream-mid-{Guid.NewGuid()}";
        var standing = new FakeTeamStandingCheck();
        await using var provider = CreateProvider(dbName, standing);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        Guid boardId;
        Guid cardId;
        long createdSeq;

        using (var setupScope = provider.CreateScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
            var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
            var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Main" }, userId, CancellationToken.None);
            boardId = board.Id;
            var created = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Mid-stream close" }, BoardActor.Workflow(), CancellationToken.None);
            cardId = created.Card.Id;
            createdSeq = created.Card.LatestEventSequence;
        }

        var streamer = new BoardCardEventStreamer(
            provider.GetRequiredService<IServiceScopeFactory>(),
            pollInterval: TimeSpan.FromMilliseconds(15),
            keepaliveInterval: TimeSpan.FromMilliseconds(40));

        // 1. Token expiry while idle closes the open stream cleanly.
        var tail1 = await streamer.OpenTailAsync(teamId, cardId, createdSeq, CancellationToken.None);
        tail1.ShouldNotBeNull();
        using (var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            await using var e1 = tail1!.GetAsyncEnumerator(cts1.Token);
            (await e1.MoveNextAsync()).ShouldBeTrue();
            e1.Current.ShouldBeNull(); // keepalive
            standing.TokenLive = false;
            (await e1.MoveNextAsync()).ShouldBeFalse();
        }

        // 2. Deleting the board while a stream is open closes it on the next keepalive/verification tick.
        standing.TokenLive = true;
        var tail2 = await streamer.OpenTailAsync(teamId, cardId, createdSeq, CancellationToken.None);
        tail2.ShouldNotBeNull();
        using (var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            await using var e2 = tail2!.GetAsyncEnumerator(cts2.Token);
            (await e2.MoveNextAsync()).ShouldBeTrue();
            e2.Current.ShouldBeNull();

            using (var delScope = provider.CreateScope())
            {
                var db = delScope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
                var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
                await boardService.DeleteBoardAsync(teamId, boardId, userId, CancellationToken.None);
            }

            (await e2.MoveNextAsync()).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task BoardCardEventStreamer_tails_events_beyond_cursor_emits_keepalive_and_closes_on_revocation_or_deletion()
    {
        var dbName = $"board-stream-{Guid.NewGuid()}";
        var standing = new FakeTeamStandingCheck();
        await using var provider = CreateProvider(dbName, standing);

        Guid teamId = Guid.NewGuid();
        Guid otherTeamId = Guid.NewGuid();
        Guid userId = Guid.NewGuid();
        Guid boardId;
        Guid cardId;
        long createdSeq;

        using (var setupScope = provider.CreateScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
            var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
            var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Main" }, userId, CancellationToken.None);
            boardId = board.Id;
            var created = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Stream target", Labels = ["web"] }, BoardActor.Workflow(), CancellationToken.None);
            cardId = created.Card.Id;
            createdSeq = created.Card.LatestEventSequence;
        }

        var streamer = new BoardCardEventStreamer(
            provider.GetRequiredService<IServiceScopeFactory>(),
            pollInterval: TimeSpan.FromMilliseconds(20),
            keepaliveInterval: TimeSpan.FromMilliseconds(50));

        // 1. Foreign team or missing card returns null before opening stream.
        (await streamer.OpenTailAsync(otherTeamId, cardId, 0, CancellationToken.None)).ShouldBeNull();
        (await streamer.OpenTailAsync(teamId, Guid.NewGuid(), 0, CancellationToken.None)).ShouldBeNull();

        // 2. Open tail after `createdSeq`, receive keepalive while idle, then receive live Progress event.
        var tail = await streamer.OpenTailAsync(teamId, cardId, createdSeq, CancellationToken.None);
        tail.ShouldNotBeNull();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var enumerator = tail!.GetAsyncEnumerator(cts.Token);

        // Idle -> first yielded frame should be a null keepalive ping.
        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        enumerator.Current.ShouldBeNull();

        // Now append a lease + progress event in a separate scope and verify they stream in order.
        string leaseToken;
        Guid leaseId;
        using (var writeScope = provider.CreateScope())
        {
            var db = writeScope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
            var dispatchService = new BoardDispatchService(db, boardService, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardDispatchService>.Instance);
            var claimed = await dispatchService.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "mac-1",
                AgentName = "Live Agent",
                Labels = ["web"],
                Scope = BoardDispatchScope.TeamPool,
            }, CancellationToken.None);
            leaseId = claimed!.Lease.Id;
            leaseToken = claimed.LeaseToken;

            await dispatchService.ReportProgressAsync(teamId, userId, leaseId, new ReportBoardCardProgressInput
            {
                LeaseToken = leaseToken,
                MessageMd = "Building bundle...",
                Phase = "build",
                Percent = 50,
            }, CancellationToken.None);
        }

        var received = new List<BoardCardEventDto>();
        while (received.Count < 2)
        {
            (await enumerator.MoveNextAsync()).ShouldBeTrue();
            if (enumerator.Current != null)
                received.Add(enumerator.Current);
        }

        received[0].EventType.ShouldBe("Leased");
        received[1].EventType.ShouldBe("Progress");
        received[1].Sequence.ShouldBeGreaterThan(received[0].Sequence);
        received[1].BodyMd.ShouldBe("Building bundle...");

        // 3. When caller loses team standing, stream terminates cleanly without yielding subsequent events.
        standing.StandingHolds = false;
        using (var writeScope = provider.CreateScope())
        {
            var db = writeScope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
            var dispatchService = new BoardDispatchService(db, boardService, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardDispatchService>.Instance);
            await dispatchService.ReportProgressAsync(teamId, userId, leaseId, new ReportBoardCardProgressInput
            {
                LeaseToken = leaseToken,
                MessageMd = "Secret post-revocation progress",
            }, CancellationToken.None);
        }

        while (await enumerator.MoveNextAsync())
        {
            if (enumerator.Current != null)
                enumerator.Current.BodyMd.ShouldNotBe("Secret post-revocation progress");
        }

        // 4. Deleting the board causes subsequent OpenTailAsync to return null.
        standing.StandingHolds = true;
        using (var deleteScope = provider.CreateScope())
        {
            var db = deleteScope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
            await boardService.DeleteBoardAsync(teamId, boardId, userId, CancellationToken.None);
        }

        (await streamer.OpenTailAsync(teamId, cardId, 0, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task CreateBoardCardCommandHandler_creates_single_card_with_multiple_labels_and_validates_description_length()
    {
        var dbName = $"board-create-card-{Guid.NewGuid()}";
        await using var provider = CreateProvider(dbName, new FakeTeamStandingCheck());

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Backlog",
            DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
        }, userId, CancellationToken.None);

        var handler = new CreateBoardCardCommandHandler(
            boardService,
            new FakeCurrentTeam(teamId),
            new FakeCurrentUser(userId, "Alice"));

        // Multiple labels must produce ONE card (SplitMode = "single"), not split into N cards.
        var created = await handler.Handle(new CreateBoardCardCommand
        {
            BoardId = board.Id,
            Title = "  Manual task  ",
            DescriptionMd = "## Scope\n- item 1",
            Labels = ["Frontend", "backend", "frontend"],
            CompletionPolicyOverride = BoardCompletionPolicy.OnDelivery,
        }, CancellationToken.None);

        created.Title.ShouldBe("Manual task");
        created.DescriptionMd.ShouldBe("## Scope\n- item 1");
        created.Status.ShouldBe(BoardCardStatus.PendingDispatch);
        created.CompletionPolicy.ShouldBe(BoardCompletionPolicy.OnDelivery);
        created.Labels.ShouldBe(["backend", "frontend"]);
        created.SplitBatchId.ShouldBeNull();
        created.LatestEventSequence.ShouldBeGreaterThan(0);

        var allCards = await boardService.ListCardsAsync(teamId, new ListBoardCardsFilter { BoardId = board.Id }, CancellationToken.None);
        allCards.Count.ShouldBe(1);

        var detail = await boardService.GetCardDetailAsync(teamId, created.Id, CancellationToken.None);
        detail.ShouldNotBeNull();
        detail!.Timeline.Count.ShouldBe(1);
        detail.Timeline[0].EventType.ShouldBe("Created");
        detail.Timeline[0].ActorType.ShouldBe(BoardEventActorType.User);
        detail.Timeline[0].ActorId.ShouldBe(userId);
        detail.Timeline[0].ActorNameSnapshot.ShouldBe("Alice");

        // Oversized descriptions are rejected before touching persistence.
        var tooLong = await Should.ThrowAsync<BoardException>(() => handler.Handle(new CreateBoardCardCommand
        {
            BoardId = board.Id,
            Title = "Too big",
            DescriptionMd = new string('x', BoardInputRules.CardDescriptionMaxLength + 1),
        }, CancellationToken.None));
        tooLong.Kind.ShouldBe(FailureKind.Invalid);

        // UpdateCardAsync also rejects oversized descriptions before mutating persisted state.
        var tooLongUpdate = await Should.ThrowAsync<BoardException>(() => boardService.UpdateCardAsync(
            teamId,
            created.Id,
            new UpdateBoardCardInput
            {
                Title = "Should not persist",
                DescriptionMd = new string('y', BoardInputRules.CardDescriptionMaxLength + 1),
            },
            BoardActor.User(userId, "Alice"),
            CancellationToken.None));
        tooLongUpdate.Kind.ShouldBe(FailureKind.Invalid);
        var unchanged = await boardService.GetCardAsync(teamId, created.Id, CancellationToken.None);
        unchanged!.Title.ShouldBe("Manual task");
        unchanged.DescriptionMd.ShouldBe("## Scope\n- item 1");
    }
}
