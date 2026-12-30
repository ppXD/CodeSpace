using System.Text.Json;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

[Trait("Category", "Unit")]
public class BoardProjectAndDeliveryTests
{
    private static CodeSpaceDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<CodeSpaceDbContext>()
            .UseInMemoryDatabase($"board-project-delivery-{Guid.NewGuid():N}")
            .Options);

    private sealed class NoopPostCommit : IPostCommitActions
    {
        public Task RunAfterCommitAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken = default) => action(cancellationToken);
        public Task RunAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int CreateCheckpoint() => 0;
        public void RollbackTo(int checkpoint) { }
    }

    private sealed class NoopNotifier : IBoardCardWaitNotifier
    {
        public Task NotifyCardChangedAsync(BoardCardDto card, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyCardArchivedAsync(BoardCardDto card, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyBoardsDeletedAsync(Guid teamId, IReadOnlyList<Guid> boardIds, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static (BoardService Service, Guid TeamId, Guid UserId) CreateService(CodeSpaceDbContext db) =>
        (new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance), Guid.NewGuid(), Guid.NewGuid());

    private static Project SeedProject(CodeSpaceDbContext db, Guid teamId, string slug, string name, DateTimeOffset? deletedDate = null)
    {
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            Slug = slug,
            Name = name,
            DeletedDate = deletedDate,
            CreatedDate = now,
            CreatedBy = Guid.NewGuid(),
            LastModifiedDate = now,
            LastModifiedBy = Guid.NewGuid(),
        };
        db.Project.Add(project);
        return project;
    }

    private static Repository SeedRepository(CodeSpaceDbContext db, Guid teamId, string fullPath, string defaultBranch = "main")
    {
        var now = DateTimeOffset.UtcNow;
        var repo = new Repository
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            ProviderInstanceId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            NamespacePath = "acme",
            Name = fullPath.Split('/').Last(),
            FullPath = fullPath,
            DefaultBranch = defaultBranch,
            WebUrl = $"https://git.example.com/{fullPath}",
            CreatedDate = now,
            CreatedBy = Guid.NewGuid(),
            LastModifiedDate = now,
            LastModifiedBy = Guid.NewGuid(),
        };
        db.Repository.Add(repo);
        return repo;
    }

    private static void LinkProjectRepo(CodeSpaceDbContext db, Guid teamId, Guid projectId, Guid repoId, DateTimeOffset? deletedDate = null)
    {
        var now = DateTimeOffset.UtcNow;
        db.ProjectRepository.Add(new ProjectRepository
        {
            TeamId = teamId,
            ProjectId = projectId,
            RepositoryId = repoId,
            DeletedDate = deletedDate,
            CreatedDate = now,
            CreatedBy = Guid.NewGuid(),
            LastModifiedDate = now,
            LastModifiedBy = Guid.NewGuid(),
        });
    }

    private static NodeRunContext BuildNodeContext(Guid teamId, Dictionary<string, object?> inputs, JsonElement? resumePayload = null)
    {
        var inputMap = inputs.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value));
        return new NodeRunContext
        {
            NodeId = "n1",
            Config = new Dictionary<string, JsonElement>(),
            RawConfig = JsonDocument.Parse("{}").RootElement,
            RawInputs = JsonDocument.Parse("{}").RootElement,
            Inputs = inputMap,
            Scope = new NodeRunScope
            {
                Trigger = new Dictionary<string, JsonElement>(),
                Sys = new Dictionary<string, JsonElement>
                {
                    [SystemScopeKeys.TeamId] = JsonSerializer.SerializeToElement(teamId.ToString()),
                    [SystemScopeKeys.WorkflowRunId] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString()),
                },
            },
            ResumePayload = resumePayload,
            Logger = NullLogger.Instance,
            Observability = NodeObservability.NoOp,
        };
    }

    [Fact]
    public async Task CreateCard_prefers_explicit_project_over_board_default_and_repo_inference()
    {
        await using var db = CreateDb();
        var (service, teamId, userId) = CreateService(db);

        var projectBoardDefault = SeedProject(db, teamId, "proj-board", "Board Project");
        var projectExplicit = SeedProject(db, teamId, "proj-explicit", "Explicit Project");
        var projectRepoOnly = SeedProject(db, teamId, "proj-repo", "Repo Project");
        var repoShared = SeedRepository(db, teamId, "acme/shared", "develop");
        var repoOnly = SeedRepository(db, teamId, "acme/only", "trunk");

        LinkProjectRepo(db, teamId, projectBoardDefault.Id, repoShared.Id);
        LinkProjectRepo(db, teamId, projectExplicit.Id, repoShared.Id);
        LinkProjectRepo(db, teamId, projectRepoOnly.Id, repoOnly.Id);
        await db.SaveChangesAsync();

        var group = await service.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var boardWithDefault = await service.CreateBoardAsync(teamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Defaulted Board",
            ProjectId = projectBoardDefault.Id,
        }, userId, CancellationToken.None);
        boardWithDefault.ProjectId.ShouldBe(projectBoardDefault.Id);
        boardWithDefault.ProjectSlug.ShouldBe("proj-board");
        boardWithDefault.ProjectName.ShouldBe("Board Project");

        var boardNoDefault = await service.CreateBoardAsync(teamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Open Board",
        }, userId, CancellationToken.None);

        // 1. Explicit projectId beats board default and repo inference
        var explicitCard = await service.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = boardWithDefault.Id,
            Title = "Explicit wins",
            ProjectId = projectExplicit.Id,
            RepositoryId = repoShared.Id,
            SplitMode = "single",
        }, BoardActor.User(userId), CancellationToken.None);
        explicitCard.Card.ProjectId.ShouldBe(projectExplicit.Id);
        explicitCard.Card.ProjectSlug.ShouldBe("proj-explicit");
        explicitCard.Card.ProjectName.ShouldBe("Explicit Project");
        explicitCard.Card.RepositoryDefaultBranch.ShouldBe("develop");

        // 2. Board default beats repo inference when explicit projectId is omitted
        var boardDefaultCard = await service.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = boardWithDefault.Id,
            Title = "Board default wins",
            RepositoryId = repoShared.Id,
            SplitMode = "single",
        }, BoardActor.User(userId), CancellationToken.None);
        boardDefaultCard.Card.ProjectId.ShouldBe(projectBoardDefault.Id);
        boardDefaultCard.Card.ProjectSlug.ShouldBe("proj-board");

        // 3. Unique active project linked to repositoryId is inferred when neither explicit nor board default is set
        var inferredCard = await service.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = boardNoDefault.Id,
            Title = "Repo inferred",
            RepositoryId = repoOnly.Id,
            SplitMode = "single",
        }, BoardActor.User(userId), CancellationToken.None);
        inferredCard.Card.ProjectId.ShouldBe(projectRepoOnly.Id);
        inferredCard.Card.ProjectSlug.ShouldBe("proj-repo");
        inferredCard.Card.ProjectName.ShouldBe("Repo Project");
        inferredCard.Card.RepositoryDefaultBranch.ShouldBe("trunk");
    }

    [Fact]
    public async Task CreateCard_leaves_project_null_when_repo_belongs_to_multiple_projects()
    {
        await using var db = CreateDb();
        var (service, teamId, userId) = CreateService(db);

        var projA = SeedProject(db, teamId, "proj-a", "Project A");
        var projB = SeedProject(db, teamId, "proj-b", "Project B");
        var sharedRepo = SeedRepository(db, teamId, "acme/shared-lib");
        LinkProjectRepo(db, teamId, projA.Id, sharedRepo.Id);
        LinkProjectRepo(db, teamId, projB.Id, sharedRepo.Id);
        await db.SaveChangesAsync();

        var group = await service.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await service.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Shared" }, userId, CancellationToken.None);

        var created = await service.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Ambiguous repo",
            RepositoryId = sharedRepo.Id,
            SplitMode = "single",
        }, BoardActor.User(userId), CancellationToken.None);

        created.Card.ProjectId.ShouldBeNull();
        created.Card.ProjectSlug.ShouldBeNull();
        created.Card.ProjectName.ShouldBeNull();
        created.Card.RepositoryDefaultBranch.ShouldBe("main");
    }

    [Fact]
    public async Task CreateCard_rejects_mismatched_project_and_repository_link()
    {
        await using var db = CreateDb();
        var (service, teamId, userId) = CreateService(db);

        var projA = SeedProject(db, teamId, "proj-a", "Project A");
        var projB = SeedProject(db, teamId, "proj-b", "Project B");
        var repoB = SeedRepository(db, teamId, "acme/repo-b");
        LinkProjectRepo(db, teamId, projB.Id, repoB.Id);
        // Soft-deleted link to projA must NOT count as active
        LinkProjectRepo(db, teamId, projA.Id, repoB.Id, deletedDate: DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();

        var group = await service.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await service.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Strict" }, userId, CancellationToken.None);

        var ex = await Should.ThrowAsync<BoardException>(() => service.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Mismatched",
            ProjectId = projA.Id,
            RepositoryId = repoB.Id,
            SplitMode = "single",
        }, BoardActor.User(userId), CancellationToken.None));

        ex.Kind.ShouldBe(FailureKind.Invalid);
    }

    [Fact]
    public async Task CreateCard_rejects_cross_team_or_deleted_project()
    {
        await using var db = CreateDb();
        var (service, teamId, userId) = CreateService(db);
        var otherTeamId = Guid.NewGuid();

        var otherTeamProject = SeedProject(db, otherTeamId, "other", "Other Team Project");
        var deletedProject = SeedProject(db, teamId, "deleted", "Deleted Project", deletedDate: DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();

        var group = await service.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await service.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Board" }, userId, CancellationToken.None);

        var crossTeamEx = await Should.ThrowAsync<BoardException>(() => service.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Cross team",
            ProjectId = otherTeamProject.Id,
            SplitMode = "single",
        }, BoardActor.User(userId), CancellationToken.None));
        crossTeamEx.Kind.ShouldBe(FailureKind.Invalid);

        var deletedEx = await Should.ThrowAsync<BoardException>(() => service.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Deleted project",
            ProjectId = deletedProject.Id,
            SplitMode = "single",
        }, BoardActor.User(userId), CancellationToken.None));
        deletedEx.Kind.ShouldBe(FailureKind.Invalid);
    }

    [Fact]
    public async Task BoardWaitCardNode_outputs_branch_repo_project_changed_files_and_default_branch()
    {
        await using var db = CreateDb();
        var (service, teamId, userId) = CreateService(db);

        var project = SeedProject(db, teamId, "web-app", "Web App");
        var repo = SeedRepository(db, teamId, "acme/web-app", "release");
        LinkProjectRepo(db, teamId, project.Id, repo.Id);
        await db.SaveChangesAsync();

        var group = await service.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await service.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Delivery" }, userId, CancellationToken.None);

        var createNode = new BoardCreateCardNode(service);
        var createResult = await createNode.RunAsync(BuildNodeContext(teamId, new()
        {
            ["boardId"] = board.Id.ToString(),
            ["title"] = "Ship login",
            ["projectId"] = project.Id.ToString(),
            ["repositoryId"] = repo.Id.ToString(),
            ["splitMode"] = "single",
        }), CancellationToken.None);
        createResult.Status.ShouldBe(NodeStatus.Success);
        var cardId = Guid.Parse(createResult.Outputs["cardId"].GetString()!);

        // Persist delivery fields directly to simulate terminal delivery writeback
        var cardEntity = await db.BoardCard.SingleAsync(c => c.Id == cardId);
        cardEntity.ProducedBranch = "codespace/ship-login";
        cardEntity.ChangedFilesCount = 7;
        cardEntity.PrUrl = "https://git.example.com/acme/web-app/pull/42";
        cardEntity.DeliverySummary = "Done";
        cardEntity.Status = BoardCardStatus.PendingReview;
        cardEntity.DeliveredAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        var waitNode = new BoardWaitCardNode(service);
        var outputProps = waitNode.Manifest.OutputSchema.GetProperty("properties");
        outputProps.TryGetProperty("branchName", out _).ShouldBeTrue();
        outputProps.TryGetProperty("repositoryId", out _).ShouldBeTrue();
        outputProps.TryGetProperty("projectId", out _).ShouldBeTrue();
        outputProps.TryGetProperty("changedFilesCount", out _).ShouldBeTrue();
        outputProps.TryGetProperty("defaultBranch", out _).ShouldBeTrue();

        // Immediate satisfaction path (uses ToNodeOutputs)
        var immediate = await waitNode.RunAsync(BuildNodeContext(teamId, new()
        {
            ["cardId"] = cardId.ToString(),
            ["waitFor"] = "Delivered",
        }), CancellationToken.None);
        immediate.Status.ShouldBe(NodeStatus.Success);
        immediate.Outputs["branchName"].GetString().ShouldBe("codespace/ship-login");
        immediate.Outputs["repositoryId"].GetGuid().ShouldBe(repo.Id);
        immediate.Outputs["projectId"].GetGuid().ShouldBe(project.Id);
        immediate.Outputs["changedFilesCount"].GetInt32().ShouldBe(7);
        immediate.Outputs["defaultBranch"].GetString().ShouldBe("release");

        // Resume path (BoardCardWaitPayload.ToElement -> BoardWaitCardNode resume)
        var hydratedCard = (await service.GetCardAsync(teamId, cardId, CancellationToken.None)).ShouldNotBeNull();
        var resumePayload = BoardCardWaitPayload.ToElement(hydratedCard, timedOut: false);
        var resumed = await waitNode.RunAsync(BuildNodeContext(teamId, new()
        {
            ["cardId"] = cardId.ToString(),
            ["waitFor"] = "Delivered",
        }, resumePayload), CancellationToken.None);

        resumed.Status.ShouldBe(NodeStatus.Success);
        resumed.Outputs["branchName"].GetString().ShouldBe("codespace/ship-login");
        resumed.Outputs["repositoryId"].GetGuid().ShouldBe(repo.Id);
        resumed.Outputs["projectId"].GetGuid().ShouldBe(project.Id);
        resumed.Outputs["changedFilesCount"].GetInt32().ShouldBe(7);
        resumed.Outputs["defaultBranch"].GetString().ShouldBe("release");

        // Ensure ToNodeOutputs and resume output share the exact same key set
        resumed.Outputs.Keys.OrderBy(k => k).ShouldBe(immediate.Outputs.Keys.OrderBy(k => k));
    }
}
