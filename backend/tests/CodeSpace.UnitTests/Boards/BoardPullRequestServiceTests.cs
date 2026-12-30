using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Core.Services.Providers.Resilience;
using CodeSpace.Core.Services.PullRequests;
using CodeSpace.Core.Handlers.CommandHandlers.Boards;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Dtos.Providers;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Exceptions;
using CodeSpace.Messages.Failures;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

[Trait("Category", "Unit")]
public class BoardPullRequestServiceTests
{
    private static CodeSpaceDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<CodeSpaceDbContext>()
            .UseInMemoryDatabase($"board-pr-{Guid.NewGuid():N}")
            .Options);

    private static (BoardGroup Group, Board Board, BoardCard Card, Repository Repo) SeedBoardAndCard(
        CodeSpaceDbContext db,
        Guid teamId,
        bool bindRepo = true,
        string defaultBranch = "main",
        string? producedBranch = null,
        DateTimeOffset? archivedAt = null)
    {
        var now = DateTimeOffset.UtcNow;
        var userId = Guid.NewGuid();
        var group = new BoardGroup
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            Name = "Core",
            Slug = $"core-{Guid.NewGuid():N}"[..16],
            CreatedDate = now,
            CreatedBy = userId,
            LastModifiedDate = now,
            LastModifiedBy = userId,
        };
        var board = new Board
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            GroupId = group.Id,
            Name = "Delivery",
            Slug = $"delivery-{Guid.NewGuid():N}"[..16],
            CreatedDate = now,
            CreatedBy = userId,
            LastModifiedDate = now,
            LastModifiedBy = userId,
        };
        var repo = new Repository
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            ProviderInstanceId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            NamespacePath = "acme",
            Name = "demo",
            FullPath = "acme/demo",
            DefaultBranch = defaultBranch,
            WebUrl = "https://git.example.com/acme/demo",
            CreatedDate = now,
            CreatedBy = userId,
            LastModifiedDate = now,
            LastModifiedBy = userId,
        };
        var card = new BoardCard
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            BoardId = board.Id,
            CardNumber = 1,
            Title = "Implement feature",
            DescriptionMd = "Details",
            RepositoryId = bindRepo ? repo.Id : null,
            ProducedBranch = producedBranch,
            ArchivedAt = archivedAt,
            CreatedDate = now,
            CreatedBy = userId,
            LastModifiedDate = now,
            LastModifiedBy = userId,
        };
        db.BoardGroup.Add(group);
        db.Board.Add(board);
        db.Repository.Add(repo);
        db.BoardCard.Add(card);
        return (group, board, card, repo);
    }

    private static RemotePullRequest MakePr(
        int number,
        string sourceBranch,
        string targetBranch,
        string? webUrl = null,
        PullRequestState state = PullRequestState.Open)
    {
        var now = DateTimeOffset.UtcNow;
        return new RemotePullRequest
        {
            ExternalId = number.ToString(),
            Number = number,
            Title = $"PR #{number}",
            State = state,
            SourceBranch = sourceBranch,
            TargetBranch = targetBranch,
            CommentsCount = 0,
            CreatedDate = now,
            UpdatedDate = now,
            WebUrl = webUrl ?? $"https://git.example.com/acme/demo/pulls/{number}",
        };
    }

    private sealed class FakePullRequestService : IPullRequestService
    {
        public Func<Guid, Guid, string, string, CancellationToken, Task<RemoteBranchComparison>> OnCompare { get; set; } =
            (_, _, _, _, _) => Task.FromResult(new RemoteBranchComparison
            {
                SourceBranchExists = true,
                TargetBranchExists = true,
                AheadBy = 1,
                ChangedFilesCount = 1,
            });

        public Func<Guid, Guid, PullRequestState?, int, int, CancellationToken, Task<IReadOnlyList<RemotePullRequest>>> OnList { get; set; } =
            (_, _, _, _, _, _) => Task.FromResult<IReadOnlyList<RemotePullRequest>>(Array.Empty<RemotePullRequest>());

        public Func<Guid, Guid, OpenPullRequestInput, Guid?, CancellationToken, Task<RemotePullRequest>> OnOpen { get; set; } =
            (_, _, input, _, _) => Task.FromResult(MakePr(42, input.SourceBranch, input.TargetBranch));

        public int CompareCallCount { get; private set; }
        public (Guid RepoId, Guid TeamId, string TargetBranch, string SourceBranch)? LastCompareArgs { get; private set; }
        public int ListCallCount { get; private set; }
        public int OpenCallCount { get; private set; }
        public OpenPullRequestInput? LastOpenInput { get; private set; }
        public Guid? LastOpenActorUserId { get; private set; }
        public List<(Guid RepoId, Guid TeamId, PullRequestState? State, int Page, int PerPage)> ListCalls { get; } = [];

        public Task<RemoteBranchComparison> CompareBranchesAsync(Guid repositoryId, Guid teamId, string targetBranch, string sourceBranch, CancellationToken cancellationToken)
        {
            CompareCallCount++;
            LastCompareArgs = (repositoryId, teamId, targetBranch, sourceBranch);
            return OnCompare(repositoryId, teamId, targetBranch, sourceBranch, cancellationToken);
        }

        public Task<IReadOnlyList<RemotePullRequest>> ListAsync(Guid repositoryId, Guid teamId, PullRequestState? state, int page, int perPage, CancellationToken cancellationToken)
        {
            ListCallCount++;
            ListCalls.Add((repositoryId, teamId, state, page, perPage));
            return OnList(repositoryId, teamId, state, page, perPage, cancellationToken);
        }

        public Task<RemotePullRequest> OpenPullRequestAsync(Guid repositoryId, Guid teamId, OpenPullRequestInput input, Guid? actorUserId, CancellationToken cancellationToken)
        {
            OpenCallCount++;
            LastOpenInput = input;
            LastOpenActorUserId = actorUserId;
            return OnOpen(repositoryId, teamId, input, actorUserId, cancellationToken);
        }

        public Task<RemotePullRequest> GetAsync(Guid repositoryId, Guid teamId, int number, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemotePullRequestCommit>> ListCommitsAsync(Guid repositoryId, Guid teamId, int number, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemotePullRequestFile>> ListFilesAsync(Guid repositoryId, Guid teamId, int number, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemotePullRequestCounts> GetCountsAsync(Guid repositoryId, Guid teamId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemotePullRequestCheck>> ListChecksAsync(Guid repositoryId, Guid teamId, int number, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemotePullRequestComment> PostCommentAsync(Guid repositoryId, Guid teamId, int number, string body, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemotePullRequestReview> SubmitReviewAsync(Guid repositoryId, Guid teamId, int number, SubmitPullRequestReviewInput input, Guid? actorUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemotePullRequestMergeResult> MergePullRequestAsync(Guid repositoryId, Guid teamId, int number, MergePullRequestInput input, Guid? actorUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Rejects_card_without_repository()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: false);
        await db.SaveChangesAsync();

        var prs = new FakePullRequestService();
        var service = new BoardPullRequestService(db, prs);

        var ex = await Should.ThrowAsync<BoardException>(() => service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/card-1",
            Title = "Implement feature",
            ActorLabel = "agent:local",
        }, CancellationToken.None));

        ex.Kind.ShouldBe(FailureKind.Invalid);
        ex.Message.ShouldContain("仓库");
        prs.ListCallCount.ShouldBe(0);
        prs.OpenCallCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("main")]
    [InlineData("feat/foo")]
    [InlineData("codespace/")]
    [InlineData("codespace/has space")]
    [InlineData("codespace/main")]
    public async Task Rejects_non_codespace_branch_or_branch_equal_to_default(string sourceBranch)
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var defaultBranch = sourceBranch == "codespace/main" ? "codespace/main" : "main";
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true, defaultBranch: defaultBranch);
        await db.SaveChangesAsync();

        var prs = new FakePullRequestService();
        var service = new BoardPullRequestService(db, prs);

        var ex = await Should.ThrowAsync<BoardException>(() => service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = sourceBranch,
            Title = "Implement feature",
            ActorLabel = "agent:local",
        }, CancellationToken.None));

        ex.Kind.ShouldBe(FailureKind.Invalid);
        prs.ListCallCount.ShouldBe(0);
        prs.OpenCallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Reuses_existing_open_pr_for_same_source_and_target_branch()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (_, _, card, repo) = SeedBoardAndCard(db, teamId, bindRepo: true, defaultBranch: "develop");
        await db.SaveChangesAsync();

        var existingPr = MakePr(17, "codespace/card-1", "develop", "https://git.example.com/acme/demo/pulls/17");
        var prs = new FakePullRequestService
        {
            OnList = (_, _, _, _, _, _) => Task.FromResult<IReadOnlyList<RemotePullRequest>>(
            [
                MakePr(16, "codespace/card-1", "main"),
                existingPr,
            ]),
        };
        var service = new BoardPullRequestService(db, prs);

        var result = await service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/card-1",
            TargetBranch = "develop",
            Title = "Implement feature",
            ActorUserId = userId,
            ActorLabel = "alice",
        }, CancellationToken.None);

        result.Reused.ShouldBeTrue();
        result.Number.ShouldBe(17);
        result.PrUrl.ShouldBe(existingPr.WebUrl);
        result.SourceBranch.ShouldBe("codespace/card-1");
        result.TargetBranch.ShouldBe("develop");

        prs.ListCallCount.ShouldBe(1);
        prs.ListCalls[0].ShouldBe((repo.Id, teamId, PullRequestState.Open, 1, 100));
        prs.OpenCallCount.ShouldBe(0);

        var updated = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == card.Id);
        updated.PrUrl.ShouldBe(existingPr.WebUrl);
        updated.ProducedBranch.ShouldBe("codespace/card-1");

        var ev = await db.BoardCardEvent.AsNoTracking().SingleAsync(e => e.CardId == card.Id);
        ev.ActorType.ShouldBe(BoardEventActorType.User);
        ev.ActorId.ShouldBe(userId);
        ev.ActorNameSnapshot.ShouldBe("alice");
        using var payload = JsonDocument.Parse(ev.PayloadJson);
        payload.RootElement.GetProperty("reused").GetBoolean().ShouldBeTrue();
        payload.RootElement.GetProperty("number").GetInt32().ShouldBe(17);
        payload.RootElement.GetProperty("prUrl").GetString().ShouldBe(existingPr.WebUrl);
        payload.RootElement.GetProperty("source").GetString().ShouldBe("alice");
    }

    [Fact]
    public async Task Reuses_existing_open_pr_found_on_second_page()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true, defaultBranch: "main");
        await db.SaveChangesAsync();

        var page1 = Enumerable.Range(1, 100).Select(i => MakePr(i, $"codespace/other-{i}", "main")).ToList();
        var match = MakePr(101, "codespace/card-target", "main");
        var prs = new FakePullRequestService
        {
            OnList = (_, _, _, page, _, _) => Task.FromResult<IReadOnlyList<RemotePullRequest>>(
                page == 1 ? page1 : [match]),
        };
        var service = new BoardPullRequestService(db, prs);

        var result = await service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/card-target",
            Title = "Target feature",
            ActorLabel = "agent:local",
        }, CancellationToken.None);

        result.Reused.ShouldBeTrue();
        result.Number.ShouldBe(101);
        prs.ListCallCount.ShouldBe(2);
        prs.OpenCallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Opens_new_pr_persists_card_fields_and_appends_timeline_event()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();
        var (_, _, card, repo) = SeedBoardAndCard(db, teamId, bindRepo: true, defaultBranch: "release");
        await db.SaveChangesAsync();

        var openedPr = MakePr(88, "codespace/card-88", "release", "https://git.example.com/acme/demo/pulls/88");
        var prs = new FakePullRequestService
        {
            OnOpen = (_, _, input, _, _) => Task.FromResult(openedPr),
        };
        var service = new BoardPullRequestService(db, prs);

        var result = await service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/card-88",
            TargetBranch = null,
            Title = "Add feature 88",
            Body = "PR body",
            Draft = true,
            ActorUserId = actorUserId,
            ActorLabel = "agent:desktop",
        }, CancellationToken.None);

        result.Reused.ShouldBeFalse();
        result.Number.ShouldBe(88);
        result.PrUrl.ShouldBe(openedPr.WebUrl);
        result.SourceBranch.ShouldBe("codespace/card-88");
        result.TargetBranch.ShouldBe("release");

        prs.OpenCallCount.ShouldBe(1);
        prs.LastOpenActorUserId.ShouldBeNull();
        prs.LastOpenInput.ShouldNotBeNull();
        prs.LastOpenInput.Title.ShouldBe("Add feature 88");
        prs.LastOpenInput.SourceBranch.ShouldBe("codespace/card-88");
        prs.LastOpenInput.TargetBranch.ShouldBe("release");
        prs.LastOpenInput.Body.ShouldBe("PR body");
        prs.LastOpenInput.Draft.ShouldBeTrue();

        var updated = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == card.Id);
        updated.PrUrl.ShouldBe(openedPr.WebUrl);
        updated.ProducedBranch.ShouldBe("codespace/card-88");

        var ev = await db.BoardCardEvent.AsNoTracking().SingleAsync(e => e.CardId == card.Id);
        ev.EventType.ShouldBe("PullRequestOpened");
        ev.ActorNameSnapshot.ShouldBe("agent:desktop");
        using var payload = JsonDocument.Parse(ev.PayloadJson);
        payload.RootElement.GetProperty("reused").GetBoolean().ShouldBeFalse();
        payload.RootElement.GetProperty("number").GetInt32().ShouldBe(88);
        payload.RootElement.GetProperty("prUrl").GetString().ShouldBe(openedPr.WebUrl);
        payload.RootElement.GetProperty("sourceBranch").GetString().ShouldBe("codespace/card-88");
        payload.RootElement.GetProperty("targetBranch").GetString().ShouldBe("release");
        payload.RootElement.GetProperty("source").GetString().ShouldBe("agent:desktop");
        repo.DefaultBranch.ShouldBe("release");
    }

    [Fact]
    public async Task Maps_provider_403_and_insufficient_scope_to_actionable_errors()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true);
        await db.SaveChangesAsync();

        var forbiddenPrs = new FakePullRequestService
        {
            OnOpen = (_, _, _, _, _) => throw new ProviderApiException(
                ProviderKind.GitHub,
                403,
                "OpenPullRequestAsync",
                "Resource not accessible by integration",
                new Exception("raw")),
        };
        var forbiddenService = new BoardPullRequestService(db, forbiddenPrs);

        var ex403 = await Should.ThrowAsync<BoardException>(() => forbiddenService.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/card-403",
            Title = "Feature 403",
            ActorLabel = "agent:local",
        }, CancellationToken.None));

        ex403.Kind.ShouldBe(FailureKind.Forbidden);
        ex403.Code.ShouldBe(FailureCodes.ProviderUnauthorized);
        ex403.Message.ShouldContain("403");
        ex403.Message.ShouldContain("写权限");

        var scopePrs = new FakePullRequestService
        {
            OnList = (_, _, _, _, _, _) => throw new ProviderInsufficientScopeException(
                ProviderKind.GitLab,
                "IPullRequestWriteCapability",
                ["api"],
                ["read_api"]),
        };
        var scopeService = new BoardPullRequestService(db, scopePrs);

        var exScope = await Should.ThrowAsync<BoardException>(() => scopeService.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/card-scope",
            Title = "Feature scope",
            ActorLabel = "agent:local",
        }, CancellationToken.None));

        exScope.Kind.ShouldBe(FailureKind.Unprocessable);
        exScope.Code.ShouldBe(FailureCodes.OAuthInsufficientScope);
        exScope.Message.ShouldContain("api");
        exScope.Message.ShouldContain("权限范围");
    }

    [Fact]
    public async Task Maps_provider_404_and_missing_credential_to_actionable_errors()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true);
        await db.SaveChangesAsync();

        var notFoundPrs = new FakePullRequestService
        {
            OnOpen = (_, _, _, _, _) => throw new ProviderApiException(
                ProviderKind.GitHub,
                404,
                "OpenPullRequestAsync",
                "Not Found",
                new Exception("raw")),
        };
        var notFoundService = new BoardPullRequestService(db, notFoundPrs);

        var ex404 = await Should.ThrowAsync<BoardException>(() => notFoundService.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/missing",
            Title = "Missing branch",
            ActorLabel = "agent:local",
        }, CancellationToken.None));

        ex404.Kind.ShouldBe(FailureKind.NotFound);
        ex404.Code.ShouldBe(FailureCodes.NotFound);
        ex404.Message.ShouldContain("codespace/missing");

        var noCredPrs = new FakePullRequestService
        {
            OnList = (repoId, _, _, _, _, _) => throw new InvalidOperationException($"Repository {repoId} has no bound credential — relink first."),
        };
        var noCredService = new BoardPullRequestService(db, noCredPrs);

        var exNoCred = await Should.ThrowAsync<BoardException>(() => noCredService.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/no-cred",
            Title = "No cred",
            ActorLabel = "agent:local",
        }, CancellationToken.None));

        exNoCred.Kind.ShouldBe(FailureKind.Invalid);
        exNoCred.Message.ShouldContain("凭据");
    }

    [Fact]
    public async Task Allows_opening_pr_while_card_has_active_run_and_rejects_archived_card()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, activeCard, _) = SeedBoardAndCard(db, teamId, bindRepo: true);
        activeCard.CurrentAgentRunId = Guid.NewGuid();
        var (_, _, archivedCard, _) = SeedBoardAndCard(db, teamId, bindRepo: true, archivedAt: DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();

        var prs = new FakePullRequestService
        {
            OnOpen = (_, _, input, _, _) => Task.FromResult(MakePr(9, input.SourceBranch, input.TargetBranch)),
        };
        var service = new BoardPullRequestService(db, prs);

        var result = await service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = activeCard.Id,
            SourceBranch = "codespace/active",
            Title = "Active run PR",
            ActorLabel = "agent:local",
        }, CancellationToken.None);
        result.Number.ShouldBe(9);

        var ex = await Should.ThrowAsync<BoardException>(() => service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = archivedCard.Id,
            SourceBranch = "codespace/archived",
            Title = "Archived card PR",
            ActorLabel = "agent:local",
        }, CancellationToken.None));
        ex.Kind.ShouldBe(FailureKind.Conflict);
    }

    [Fact]
    public async Task OpenBoardCardPullRequestCommandHandler_defaults_source_branch_and_title_from_card()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true, producedBranch: "codespace/from-card");
        await db.SaveChangesAsync();

        var prs = new FakePullRequestService
        {
            OnOpen = (_, _, input, _, _) => Task.FromResult(MakePr(55, input.SourceBranch, input.TargetBranch)),
        };
        var prService = new BoardPullRequestService(db, prs);
        var handler = new OpenBoardCardPullRequestCommandHandler(
            prService,
            new StubCurrentTeam(teamId),
            new StubCurrentUser(userId, "Bob"),
            db);

        var result = await handler.Handle(new OpenBoardCardPullRequestCommand
        {
            CardId = card.Id,
        }, CancellationToken.None);

        result.Number.ShouldBe(55);
        result.SourceBranch.ShouldBe("codespace/from-card");
        prs.LastOpenInput.ShouldNotBeNull();
        prs.LastOpenInput.Title.ShouldBe(card.Title);
    }

    [Fact]
    public async Task Truncates_actor_name_snapshot_to_column_limit()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true);
        await db.SaveChangesAsync();

        var prs = new FakePullRequestService
        {
            OnOpen = (_, _, input, _, _) => Task.FromResult(MakePr(91, input.SourceBranch, input.TargetBranch)),
        };
        var service = new BoardPullRequestService(db, prs);
        var longLabel = $"agent:{new string('x', 200)}";

        await service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/card-91",
            Title = "Feature 91",
            ActorLabel = longLabel,
        }, CancellationToken.None);

        var ev = await db.BoardCardEvent.AsNoTracking().SingleAsync(e => e.CardId == card.Id);
        ev.ActorNameSnapshot.ShouldBe(longLabel[..BoardInputRules.AgentNameMaxLength]);
    }

    [Fact]
    public async Task Rejects_when_source_branch_missing_on_remote()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, repo) = SeedBoardAndCard(db, teamId, bindRepo: true, defaultBranch: "master");
        await db.SaveChangesAsync();

        var prs = new FakePullRequestService
        {
            OnCompare = (_, _, _, _, _) => Task.FromResult(new RemoteBranchComparison
            {
                SourceBranchExists = false,
                TargetBranchExists = true,
                AheadBy = 0,
            }),
        };
        var service = new BoardPullRequestService(db, prs);

        var ex = await Should.ThrowAsync<BoardException>(() => service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/blocked-no-push",
            Title = "Blocked card",
            ActorLabel = "user",
        }, CancellationToken.None));

        ex.Kind.ShouldBe(FailureKind.Invalid);
        ex.Message.ShouldContain("codespace/blocked-no-push");
        prs.CompareCallCount.ShouldBe(1);
        prs.LastCompareArgs.ShouldBe((repo.Id, teamId, "master", "codespace/blocked-no-push"));
        prs.ListCallCount.ShouldBe(0);
        prs.OpenCallCount.ShouldBe(0);
        (await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == card.Id)).PrUrl.ShouldBeNull();
        (await db.BoardCardEvent.CountAsync(e => e.CardId == card.Id)).ShouldBe(0);
    }

    [Fact]
    public async Task Rejects_when_target_branch_missing_on_remote()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true, defaultBranch: "master");
        await db.SaveChangesAsync();

        var prs = new FakePullRequestService
        {
            OnCompare = (_, _, _, _, _) => Task.FromResult(new RemoteBranchComparison
            {
                SourceBranchExists = true,
                TargetBranchExists = false,
                AheadBy = 0,
            }),
        };
        var service = new BoardPullRequestService(db, prs);

        var ex = await Should.ThrowAsync<BoardException>(() => service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/card-1",
            TargetBranch = "missing-base",
            Title = "Missing target",
            ActorLabel = "user",
        }, CancellationToken.None));

        ex.Kind.ShouldBe(FailureKind.Invalid);
        ex.Message.ShouldContain("missing-base");
        prs.ListCallCount.ShouldBe(0);
        prs.OpenCallCount.ShouldBe(0);
    }

    [Theory]
    [InlineData(0, 0, "没有任何新提交")]
    [InlineData(0, null, "没有任何新提交")]
    [InlineData(1, 0, "没有有效文件变更")]
    public async Task Rejects_empty_pr_when_no_ahead_commits_or_no_changed_files(int aheadBy, int? changedFilesCount, string expectedMessage)
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true, defaultBranch: "master");
        await db.SaveChangesAsync();

        var prs = new FakePullRequestService
        {
            OnCompare = (_, _, _, _, _) => Task.FromResult(new RemoteBranchComparison
            {
                SourceBranchExists = true,
                TargetBranchExists = true,
                AheadBy = aheadBy,
                ChangedFilesCount = changedFilesCount,
            }),
        };
        var service = new BoardPullRequestService(db, prs);

        var ex = await Should.ThrowAsync<BoardException>(() => service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/empty-diff",
            Title = "Empty diff",
            ActorLabel = "user",
        }, CancellationToken.None));

        ex.Kind.ShouldBe(FailureKind.Invalid);
        ex.Message.ShouldContain(expectedMessage);
        prs.ListCallCount.ShouldBe(0);
        prs.OpenCallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Allows_opening_pr_when_ahead_commit_exists_and_changed_files_count_is_unknown()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true, defaultBranch: "master");
        await db.SaveChangesAsync();

        var prs = new FakePullRequestService
        {
            OnCompare = (_, _, _, _, _) => Task.FromResult(new RemoteBranchComparison
            {
                SourceBranchExists = true,
                TargetBranchExists = true,
                AheadBy = 1,
                ChangedFilesCount = null,
            }),
            OnOpen = (_, _, input, _, _) => Task.FromResult(MakePr(102, input.SourceBranch, input.TargetBranch)),
        };
        var service = new BoardPullRequestService(db, prs);

        var result = await service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/timeout-diff",
            Title = "Large diff PR",
            ActorLabel = "user",
        }, CancellationToken.None);

        result.Number.ShouldBe(102);
        prs.OpenCallCount.ShouldBe(1);
    }

    [Fact]
    public async Task Maps_provider_errors_thrown_during_compare_branches()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true);
        await db.SaveChangesAsync();

        var scopePrs = new FakePullRequestService
        {
            OnCompare = (_, _, _, _, _) => throw new ProviderInsufficientScopeException(
                ProviderKind.GitLab,
                "CompareBranchesAsync",
                ["read_api"],
                ["read_repository"]),
        };
        var exScope = await Should.ThrowAsync<BoardException>(() => new BoardPullRequestService(db, scopePrs).OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/scope",
            Title = "Scope error",
            ActorLabel = "user",
        }, CancellationToken.None));
        exScope.Kind.ShouldBe(FailureKind.Unprocessable);
        exScope.Code.ShouldBe(FailureCodes.OAuthInsufficientScope);

        var authPrs = new FakePullRequestService
        {
            OnCompare = (_, _, _, _, _) => throw new ProviderApiException(
                ProviderKind.GitLab,
                401,
                "CompareBranchesAsync",
                "Unauthorized",
                new Exception("raw")),
        };
        var ex401 = await Should.ThrowAsync<BoardException>(() => new BoardPullRequestService(db, authPrs).OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/unauth",
            Title = "401 error",
            ActorLabel = "user",
        }, CancellationToken.None));
        ex401.Kind.ShouldBe(FailureKind.Unprocessable);
        ex401.Code.ShouldBe(FailureCodes.ProviderUnauthorized);

        var forbiddenPrs = new FakePullRequestService
        {
            OnCompare = (_, _, _, _, _) => throw new ProviderApiException(
                ProviderKind.GitLab,
                403,
                "CompareBranchesAsync",
                "Forbidden",
                new Exception("raw")),
        };
        var ex403 = await Should.ThrowAsync<BoardException>(() => new BoardPullRequestService(db, forbiddenPrs).OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/forbidden",
            Title = "403 error",
            ActorLabel = "user",
        }, CancellationToken.None));
        ex403.Kind.ShouldBe(FailureKind.Forbidden);
        ex403.Code.ShouldBe(FailureCodes.ProviderUnauthorized);
    }

    [Fact]
    public async Task Reloads_card_after_external_call_so_concurrent_update_does_not_fail_persistence()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true, defaultBranch: "main");
        await db.SaveChangesAsync();

        var prs = new FakePullRequestService
        {
            OnOpen = async (_, _, input, _, ct) =>
            {
                // Simulate a concurrent writer modifying the card while HTTP is in flight.
                var concurrent = await db.BoardCard.SingleAsync(c => c.Id == card.Id, ct);
                concurrent.Title = "Concurrently edited title";
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
                return MakePr(202, input.SourceBranch, input.TargetBranch);
            },
        };
        var service = new BoardPullRequestService(db, prs);

        var result = await service.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/card-202",
            Title = "PR 202",
            ActorLabel = "user",
        }, CancellationToken.None);

        result.Number.ShouldBe(202);
        var updated = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == card.Id);
        updated.Title.ShouldBe("Concurrently edited title");
        updated.PrUrl.ShouldBe("https://git.example.com/acme/demo/pulls/202");
        updated.ProducedBranch.ShouldBe("codespace/card-202");
    }

    [Fact]
    public async Task Maps_rate_limit_redirect_network_and_timeout_errors_and_rethrows_caller_cancel()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var (_, _, card, _) = SeedBoardAndCard(db, teamId, bindRepo: true);
        await db.SaveChangesAsync();

        var rateLimitService = new BoardPullRequestService(db, new FakePullRequestService
        {
            OnCompare = (_, _, _, _, _) => throw new ProviderApiException(ProviderKind.GitLab, 429, "CompareBranchesAsync", "Too Many Requests", new Exception("raw")),
        });
        var ex429 = await Should.ThrowAsync<BoardException>(() => rateLimitService.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/429",
            Title = "Rate limited",
            ActorLabel = "user",
        }, CancellationToken.None));
        ex429.Kind.ShouldBe(FailureKind.Unavailable);
        ex429.Message.ShouldContain("429");

        var localRateLimitService = new BoardPullRequestService(db, new FakePullRequestService
        {
            OnOpen = (_, _, _, _, _) => throw new ProviderRateLimitedException(Guid.NewGuid(), "OpenPullRequestAsync"),
        });
        var exLocalRateLimit = await Should.ThrowAsync<BoardException>(() => localRateLimitService.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/local-rate-limit",
            Title = "Local rate limited",
            ActorLabel = "user",
        }, CancellationToken.None));
        exLocalRateLimit.Kind.ShouldBe(FailureKind.Exhausted);
        exLocalRateLimit.Code.ShouldBe(FailureCodes.RateLimited);
        exLocalRateLimit.Message.ShouldContain("限流");

        var redirectService = new BoardPullRequestService(db, new FakePullRequestService
        {
            OnOpen = (_, _, _, _, _) => throw new ProviderBaseUrlRedirectsException(
                ProviderKind.GitLab,
                new Uri("https://git.example.com/api/v4/projects/1"),
                new Uri("https://other.example.com/login")),
        });
        var exRedirect = await Should.ThrowAsync<BoardException>(() => redirectService.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/redirect",
            Title = "Redirect",
            ActorLabel = "user",
        }, CancellationToken.None));
        exRedirect.Kind.ShouldBe(FailureKind.Unavailable);
        exRedirect.Message.ShouldContain("重定向");

        var httpService = new BoardPullRequestService(db, new FakePullRequestService
        {
            OnOpen = (_, _, _, _, _) => throw new HttpRequestException("connection reset"),
        });
        var exHttp = await Should.ThrowAsync<BoardException>(() => httpService.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/http",
            Title = "Network error",
            ActorLabel = "user",
        }, CancellationToken.None));
        exHttp.Kind.ShouldBe(FailureKind.Unavailable);
        exHttp.Message.ShouldContain("网络失败");

        var timeoutService = new BoardPullRequestService(db, new FakePullRequestService
        {
            OnOpen = (_, _, _, _, _) => throw new TaskCanceledException("HttpClient timeout"),
        });
        var exTimeout = await Should.ThrowAsync<BoardException>(() => timeoutService.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/timeout",
            Title = "Timeout",
            ActorLabel = "user",
        }, CancellationToken.None));
        exTimeout.Kind.ShouldBe(FailureKind.Unavailable);
        exTimeout.Message.ShouldContain("超时");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelService = new BoardPullRequestService(db, new FakePullRequestService
        {
            OnOpen = (_, _, _, _, ct) => throw new TaskCanceledException("caller cancelled", null, ct),
        });
        await Should.ThrowAsync<TaskCanceledException>(() => cancelService.OpenForCardAsync(new OpenBoardCardPullRequestInput
        {
            TeamId = teamId,
            CardId = card.Id,
            SourceBranch = "codespace/cancel",
            Title = "Cancel",
            ActorLabel = "user",
        }, cts.Token));
    }

    private sealed class StubCurrentTeam(Guid id) : ICurrentTeam
    {
        public Guid? Id => id;
        public bool IsSet => true;
    }

    private sealed class StubCurrentUser(Guid id, string name) : ICurrentUser
    {
        public Guid? Id => id;
        public string Name => name;
        public IReadOnlyList<string> Roles { get; } = [];
        public IReadOnlyList<string> Permissions { get; } = [];
        public bool HasRole(string role) => false;
        public bool HasPermission(string permission) => false;
        public bool PasswordMustChange => false;
    }
}
