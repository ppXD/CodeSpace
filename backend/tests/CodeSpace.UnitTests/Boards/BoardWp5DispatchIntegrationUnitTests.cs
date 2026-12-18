using System.Text.Json;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

[Trait("Category", "Unit")]
public sealed partial class BoardWp5DispatchIntegrationUnitTests
{
    private static CodeSpaceDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<CodeSpaceDbContext>()
            .UseInMemoryDatabase($"boards-wp5-unit-{Guid.NewGuid():N}")
            .Options;
        return new CodeSpaceDbContext(options);
    }

    private static async Task SeedMemberAsync(CodeSpaceDbContext db, Guid teamId, Guid userId)
    {
        db.User.Add(new User
        {
            Id = userId,
            Name = $"user-{userId:N}"[..16],
            Email = $"{userId:N}@test.local",
            PasswordHash = "hash",
            IsBot = false,
        });
        db.TeamMembership.Add(new TeamMembership
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            UserId = userId,
            Role = TeamRole.Owner,
        });
        await db.SaveChangesAsync();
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

        public Task NotifyCardChangedAsync(BoardCardDto card, CancellationToken cancellationToken)
        {
            Notifications.Add(card);
            return Task.CompletedTask;
        }

        public Task NotifyCardArchivedAsync(BoardCardDto card, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyBoardsDeletedAsync(Guid teamId, IReadOnlyList<Guid> boardIds, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingDispatchService : IBoardCardDispatchService
    {
        public List<(Guid TeamId, Guid CardId, DispatchBoardCardInput Input, BoardActor Actor)> Dispatches { get; } = [];
        public List<(Guid TeamId, CreateBoardCardInput CreateInput, DispatchBoardCardInput DispatchInput, BoardActor Actor)> CreateDispatches { get; } = [];
        public Guid RunIdToReturn { get; set; } = Guid.NewGuid();

        public Task<DispatchBoardCardResult> DispatchCardAsync(Guid teamId, Guid cardId, DispatchBoardCardInput input, BoardActor actor, CancellationToken cancellationToken)
        {
            Dispatches.Add((teamId, cardId, input, actor));
            var requestId = input.ExecutionRequestId ?? Guid.NewGuid();
            var card = MakeCardDto(teamId, Guid.NewGuid(), cardId, "Dispatched", requestId, input.TargetMode,
                input.TargetMode == AgentDispatchTargetModes.Builtin ? RunIdToReturn : null);
            return Task.FromResult(new DispatchBoardCardResult
            {
                Card = card,
                ExecutionRequestId = requestId,
                AssignmentRevision = 1,
                DispatchMode = input.TargetMode,
                TargetAssigneeUserId = input.TargetUserId,
                TargetAgentInstanceId = input.TargetAgentInstanceId,
                DispatchDeadlineAt = input.DispatchDeadlineAt ?? DateTimeOffset.UtcNow.AddMinutes(30),
                CommitSha = input.CommitSha,
                AcceptanceCriteria = input.AcceptanceCriteria,
                AgentRunId = card.CurrentAgentRunId,
            });
        }

        public Task<CreateAndDispatchBoardCardsResult> CreateAndDispatchCardsAsync(Guid teamId, CreateBoardCardInput createInput, DispatchBoardCardInput dispatchInput, BoardActor actor, CancellationToken cancellationToken)
        {
            CreateDispatches.Add((teamId, createInput, dispatchInput, actor));
            var cardId = Guid.NewGuid();
            var requestId = dispatchInput.ExecutionRequestId ?? Guid.NewGuid();
            var card = MakeCardDto(teamId, createInput.BoardId, cardId, createInput.Title, requestId, dispatchInput.TargetMode,
                dispatchInput.TargetMode == AgentDispatchTargetModes.Builtin ? RunIdToReturn : null);
            var dispatch = new DispatchBoardCardResult
            {
                Card = card,
                ExecutionRequestId = requestId,
                AssignmentRevision = 1,
                DispatchMode = dispatchInput.TargetMode,
                TargetAssigneeUserId = dispatchInput.TargetUserId,
                TargetAgentInstanceId = dispatchInput.TargetAgentInstanceId,
                DispatchDeadlineAt = dispatchInput.DispatchDeadlineAt ?? DateTimeOffset.UtcNow.AddMinutes(30),
                CommitSha = dispatchInput.CommitSha,
                AcceptanceCriteria = dispatchInput.AcceptanceCriteria,
                AgentRunId = card.CurrentAgentRunId,
            };
            return Task.FromResult(new CreateAndDispatchBoardCardsResult
            {
                Created = new CreateBoardCardResult { Card = card, Cards = [card], Deduplicated = false },
                Dispatches = [dispatch],
            });
        }

        public Task<CloseBoardCardDispatchResult> CloseCardDispatchAsync(Guid teamId, Guid cardId, CloseBoardCardDispatchInput input, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        private static BoardCardDto MakeCardDto(Guid teamId, Guid boardId, Guid cardId, string title, Guid requestId, string mode, Guid? runId) => new()
        {
            Id = cardId,
            TeamId = teamId,
            BoardId = boardId,
            CardNumber = 1,
            Title = title,
            DescriptionMd = string.Empty,
            Status = BoardCardStatus.PendingDispatch,
            CompletionPolicy = BoardCompletionPolicy.OnDelivery,
            Labels = [],
            CreatedDate = DateTimeOffset.UtcNow,
            LastModifiedDate = DateTimeOffset.UtcNow,
            DispatchManaged = true,
            CurrentExecutionRequestId = requestId,
            AssignmentRevision = 1,
            DispatchMode = mode,
            CurrentAgentRunId = runId,
        };
    }

    private sealed class RecordingCompletionConsumer(Action<Guid> onNotify) : IAgentRunCompletionConsumer
    {
        public Task NotifyCompletedAsync(Guid agentRunId, CancellationToken cancellationToken)
        {
            onNotify(agentRunId);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Legacy_ClaimLease_skips_wp5_managed_cards_and_claims_only_non_wp5_card()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await SeedMemberAsync(db, teamId, userId);
        var boardService = new BoardService(db, new RecordingNotifier(), new InlinePostCommit(), NullLogger<BoardService>.Instance);
        var dispatchService = new BoardDispatchService(db, boardService, new RecordingNotifier(), new InlinePostCommit(), NullLogger<BoardDispatchService>.Instance);

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);

        var wp5Card = (await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "WP5 Card",
            Labels = ["frontend"],
            SplitMode = "single",
            AssigneeUserId = userId,
        }, BoardActor.User(userId, "Owner"), CancellationToken.None)).Card;

        var legacyCard = (await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Legacy Card",
            Labels = ["frontend"],
            SplitMode = "single",
            AssigneeUserId = userId,
        }, BoardActor.User(userId, "Owner"), CancellationToken.None)).Card;

        var wp5Entity = await db.BoardCard.SingleAsync(c => c.Id == wp5Card.Id);
        wp5Entity.DispatchManaged = true;
        wp5Entity.CurrentExecutionRequestId = Guid.NewGuid();
        wp5Entity.AssignmentRevision = 1;
        await db.SaveChangesAsync();

        var claimed1 = await dispatchService.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "client-1",
            BoardIds = [board.Id],
            Labels = ["frontend"],
        }, CancellationToken.None);
        claimed1.ShouldNotBeNull();
        claimed1.Card.Id.ShouldBe(legacyCard.Id);

        var claimed2 = await dispatchService.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "client-1",
            BoardIds = [board.Id],
            Labels = ["frontend"],
        }, CancellationToken.None);
        claimed2.ShouldBeNull();
    }

    [Fact]
    public async Task Legacy_lease_operations_reject_wp5_managed_card()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await SeedMemberAsync(db, teamId, userId);
        var boardService = new BoardService(db, new RecordingNotifier(), new InlinePostCommit(), NullLogger<BoardService>.Instance);
        var dispatchService = new BoardDispatchService(db, boardService, new RecordingNotifier(), new InlinePostCommit(), NullLogger<BoardDispatchService>.Instance);

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);
        var card = (await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Leased then marked WP5",
            Labels = ["backend"],
            SplitMode = "single",
            AssigneeUserId = userId,
        }, BoardActor.User(userId, "Owner"), CancellationToken.None)).Card;

        var claimed = await dispatchService.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "client-1",
            BoardIds = [board.Id],
            Labels = ["backend"],
        }, CancellationToken.None);
        claimed.ShouldNotBeNull();

        var entity = await db.BoardCard.SingleAsync(c => c.Id == card.Id);
        entity.DispatchManaged = true;
        await db.SaveChangesAsync();

        await Should.ThrowAsync<BoardException>(() =>
            dispatchService.HeartbeatLeaseAsync(teamId, userId, claimed.Lease.Id, claimed.LeaseToken, null, CancellationToken.None));
        await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReportProgressAsync(teamId, userId, claimed.Lease.Id, new ReportBoardCardProgressInput
            {
                LeaseToken = claimed.LeaseToken,
                MessageMd = "msg",
                Percent = 50,
            }, CancellationToken.None));
        await Should.ThrowAsync<BoardException>(() =>
            dispatchService.ReleaseLeaseAsync(teamId, userId, claimed.Lease.Id, claimed.LeaseToken, "give up", CancellationToken.None));
        await Should.ThrowAsync<BoardException>(() =>
            dispatchService.DeliverLeaseAsync(teamId, userId, claimed.Lease.Id, new DeliverBoardCardLeaseInput
            {
                LeaseToken = claimed.LeaseToken,
                Summary = "done",
            }, CancellationToken.None));
    }

    [Fact]
    public async Task AssignCardAsync_rejects_active_wp5_dispatch_and_allows_non_wp5_card()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        await SeedMemberAsync(db, teamId, userId);
        await SeedMemberAsync(db, teamId, otherUserId);
        var boardService = new BoardService(db, new RecordingNotifier(), new InlinePostCommit(), NullLogger<BoardService>.Instance);

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);
        var card = (await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Card",
            SplitMode = "single",
        }, BoardActor.User(userId, "Owner"), CancellationToken.None)).Card;

        var updated = await boardService.AssignCardAsync(teamId, card.Id, userId, BoardActor.User(userId, "Owner"), CancellationToken.None);
        updated.AssigneeUserId.ShouldBe(userId);

        var entity = await db.BoardCard.SingleAsync(c => c.Id == card.Id);
        entity.DispatchManaged = true;
        entity.CurrentExecutionRequestId = Guid.NewGuid();
        await db.SaveChangesAsync();

        var ex = await Should.ThrowAsync<BoardException>(() =>
            boardService.AssignCardAsync(teamId, card.Id, otherUserId, BoardActor.User(userId, "Owner"), CancellationToken.None));
        ex.Kind.ShouldBe(FailureKind.Conflict);
    }

    [Fact]
    public async Task BoardCardWaitExecutionEventCommittedNotifier_notifies_when_card_exists_and_ignores_missing()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var boardService = new BoardService(db, new RecordingNotifier(), new InlinePostCommit(), NullLogger<BoardService>.Instance);
        var waitNotifier = new RecordingNotifier();
        var bridge = new BoardCardWaitExecutionEventCommittedNotifier(boardService, waitNotifier);

        await bridge.NotifyCardChangedAsync(teamId, Guid.NewGuid(), CancellationToken.None);
        waitNotifier.Notifications.ShouldBeEmpty();

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);
        var card = (await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Delivered Card",
            SplitMode = "single",
        }, BoardActor.User(userId, "Owner"), CancellationToken.None)).Card;

        await bridge.NotifyCardChangedAsync(teamId, card.Id, CancellationToken.None);
        waitNotifier.Notifications.Count.ShouldBe(1);
        waitNotifier.Notifications[0].Id.ShouldBe(card.Id);
    }

    [Fact]
    public void WithBoardAcceptanceCriteria_appends_criteria_without_mutating_original_task()
    {
        var original = new AgentTask
        {
            Harness = "codex-cli",
            Goal = "Implement widget",
            AcceptanceCriteria = "All unit tests pass\nNo regressions",
        };

        var effective = AgentRunExecutor.WithBoardAcceptanceCriteria(original);
        original.Goal.ShouldBe("Implement widget");
        effective.ShouldNotBeSameAs(original);
        effective.Goal.ShouldContain("Implement widget");
        effective.Goal.ShouldContain("## Acceptance Criteria");
        effective.Goal.ShouldContain("All unit tests pass");

        var noCriteria = new AgentTask { Harness = "codex-cli", Goal = "Plain goal", AcceptanceCriteria = "   " };
        AgentRunExecutor.WithBoardAcceptanceCriteria(noCriteria).ShouldBeSameAs(noCriteria);
    }

    [Fact]
    public async Task CompositeAgentRunCompletionNotifier_isolates_consumer_failures()
    {
        var runId = Guid.NewGuid();
        var called = new List<string>();
        var c1 = new RecordingCompletionConsumer(_ =>
        {
            called.Add("c1");
            throw new InvalidOperationException("boom");
        });
        var c2 = new RecordingCompletionConsumer(id =>
        {
            id.ShouldBe(runId);
            called.Add("c2");
        });

        var composite = new CompositeAgentRunCompletionNotifier([c1, c2], NullLogger<CompositeAgentRunCompletionNotifier>.Instance);
        await composite.NotifyCompletedAsync(runId, CancellationToken.None);
        called.ShouldBe(["c1", "c2"]);
    }

    [Fact]
    public async Task BoardAssignCardNode_keeps_legacy_behavior_without_wp5_fields_and_routes_to_wp5_when_present()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await SeedMemberAsync(db, teamId, userId);
        var instanceId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var boardService = new BoardService(db, new RecordingNotifier(), new InlinePostCommit(), NullLogger<BoardService>.Instance);
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);
        var cardId = (await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Card",
            SplitMode = "single",
        }, BoardActor.User(userId, "Owner"), CancellationToken.None)).Card.Id;
        var dispatchService = new RecordingDispatchService();
        var node = new BoardAssignCardNode(boardService, dispatchService);

        // 1. 仅传 assigneeUserId：保持非 WP5 原有行为
        var legacyResult = await node.RunAsync(BuildNodeContext(teamId, new Dictionary<string, object?>
        {
            ["cardId"] = cardId.ToString(),
            ["assigneeUserId"] = userId.ToString(),
        }), CancellationToken.None);
        legacyResult.Status.ShouldBe(NodeStatus.Success);
        (await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == cardId)).AssigneeUserId.ShouldBe(userId);
        dispatchService.Dispatches.ShouldBeEmpty();

        // 2. 传入 WP5 字段（Instance 模式）
        var wp5Result = await node.RunAsync(BuildNodeContext(teamId, new Dictionary<string, object?>
        {
            ["cardId"] = cardId.ToString(),
            ["dispatchMode"] = "Instance",
            ["targetAgentInstanceId"] = instanceId.ToString(),
            ["executionRequestId"] = requestId.ToString(),
            ["dispatchTimeoutSeconds"] = 600,
            ["commitSha"] = "deadbeef1234",
            ["acceptanceCriteria"] = "Passes CI",
        }), CancellationToken.None);
        wp5Result.Status.ShouldBe(NodeStatus.Success);
        dispatchService.Dispatches.Count.ShouldBe(1);
        var captured = dispatchService.Dispatches[0];
        captured.Input.TargetMode.ShouldBe("Instance");
        captured.Input.TargetAgentInstanceId.ShouldBe(instanceId);
        captured.Input.ExecutionRequestId.ShouldBe(requestId);
        captured.Input.DispatchTimeoutSeconds.ShouldBe(600);
        captured.Input.CommitSha.ShouldBe("deadbeef1234");
        captured.Input.AcceptanceCriteria.ShouldBe("Passes CI");
        wp5Result.Outputs["executionRequestId"].GetString().ShouldBe(requestId.ToString());

        // 3. Builtin 模式输出 agentRunId
        var builtinResult = await node.RunAsync(BuildNodeContext(teamId, new Dictionary<string, object?>
        {
            ["cardId"] = cardId.ToString(),
            ["dispatchMode"] = "Builtin",
            ["harness"] = "codex-cli",
        }), CancellationToken.None);
        builtinResult.Status.ShouldBe(NodeStatus.Success);
        builtinResult.Outputs["agentRunId"].GetString().ShouldBe(dispatchService.RunIdToReturn.ToString());
    }

    [Fact]
    public async Task BoardCreateCardNode_routes_to_wp5_only_when_wp5_fields_supplied()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await SeedMemberAsync(db, teamId, userId);
        var boardService = new BoardService(db, new RecordingNotifier(), new InlinePostCommit(), NullLogger<BoardService>.Instance);
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var boardId = (await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None)).Id;
        var dispatchService = new RecordingDispatchService();
        var node = new BoardCreateCardNode(boardService, dispatchService);

        var legacyResult = await node.RunAsync(BuildNodeContext(teamId, new Dictionary<string, object?>
        {
            ["boardId"] = boardId.ToString(),
            ["title"] = "Legacy Task",
            ["assigneeUserId"] = userId.ToString(),
        }), CancellationToken.None);
        legacyResult.Status.ShouldBe(NodeStatus.Success);
        (await db.BoardCard.CountAsync(c => c.BoardId == boardId)).ShouldBe(1);
        dispatchService.CreateDispatches.ShouldBeEmpty();

        var wp5Result = await node.RunAsync(BuildNodeContext(teamId, new Dictionary<string, object?>
        {
            ["boardId"] = boardId.ToString(),
            ["title"] = "WP5 Task",
            ["assigneeUserId"] = userId.ToString(),
            ["dispatchMode"] = "Member",
            ["acceptanceCriteria"] = "Ship it",
        }), CancellationToken.None);
        wp5Result.Status.ShouldBe(NodeStatus.Success);
        dispatchService.CreateDispatches.Count.ShouldBe(1);
        dispatchService.CreateDispatches[0].DispatchInput.TargetMode.ShouldBe("Member");
        dispatchService.CreateDispatches[0].DispatchInput.TargetUserId.ShouldBe(userId);
        dispatchService.CreateDispatches[0].DispatchInput.AcceptanceCriteria.ShouldBe("Ship it");
    }

    private static NodeRunContext BuildNodeContext(Guid teamId, Dictionary<string, object?> inputs)
    {
        var jsonInputs = inputs.ToDictionary(
            pair => pair.Key,
            pair => JsonSerializer.SerializeToElement(pair.Value));
        var scope = new NodeRunScope
        {
            Trigger = new Dictionary<string, JsonElement>(),
            Sys = new Dictionary<string, JsonElement>
            {
                [SystemScopeKeys.TeamId] = JsonSerializer.SerializeToElement(teamId.ToString()),
                [SystemScopeKeys.WorkflowRunId] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString()),
            },
        };
        return new NodeRunContext
        {
            NodeId = "n1",
            Config = new Dictionary<string, JsonElement>(),
            RawConfig = JsonDocument.Parse("{}").RootElement,
            RawInputs = JsonDocument.Parse("{}").RootElement,
            Inputs = jsonInputs,
            Scope = scope,
            Logger = NullLogger.Instance,
            Observability = NodeObservability.NoOp,
        };
    }
}
