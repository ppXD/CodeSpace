using System.Text.Json;
using CodeSpace.Core.Authorization;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Plugins.Builtin;
using CodeSpace.Core.Services.Workflows.RunSources.Matchers;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Events.PullRequest;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

[Trait("Category", "Unit")]
public class BoardWorkflowNodesTests
{
    private static CodeSpaceDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<CodeSpaceDbContext>()
            .UseInMemoryDatabase($"board-nodes-{Guid.NewGuid():N}")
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

    private static NodeRunContext BuildContext(Guid teamId, Dictionary<string, object?> inputs, JsonElement? resumePayload = null)
    {
        var inputMap = inputs.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value));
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
            Inputs = inputMap,
            Scope = scope,
            ResumePayload = resumePayload,
            Logger = NullLogger.Instance,
            Observability = NodeObservability.NoOp,
        };
    }

    [Fact]
    public void BoardPlugin_registers_all_8_board_nodes()
    {
        var plugin = new BoardPlugin();
        plugin.Nodes.Count.ShouldBe(8);
    }

    [Fact]
    public async Task BoardWaitCardNode_parks_until_delivered_and_surfaces_payload_on_resume()
    {
        await using var db = CreateDb();
        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Dev" }, userId, CancellationToken.None);

        // 1. Create card via board.create_card
        var createNode = new BoardCreateCardNode(boardService);
        var created = await createNode.RunAsync(BuildContext(teamId, new()
        {
            ["boardId"] = board.Id.ToString(),
            ["title"] = "Build checkout",
            ["labels"] = new[] { "frontend" },
            ["sourceId"] = "EVT-1",
        }), CancellationToken.None);

        created.Status.ShouldBe(NodeStatus.Success);
        var cardId = created.Outputs["cardId"].GetString()!;

        // 2. First pass of board.wait_card parks on WorkflowWaitKinds.BoardCard
        var waitNode = new BoardWaitCardNode(boardService);
        var parked = await waitNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = cardId,
            ["waitFor"] = "Delivered",
        }), CancellationToken.None);

        parked.Status.ShouldBe(NodeStatus.Suspended);
        parked.SuspendUntil.ShouldNotBeNull();
        parked.SuspendUntil!.Kind.ShouldBe(WorkflowWaitKinds.BoardCard);
        parked.SuspendUntil.CorrelationToken.ShouldBe(cardId);

        // 3. Resumed pass surfaces PR URL and delivery summary
        var resumePayload = JsonSerializer.SerializeToElement(new
        {
            card = new { id = cardId, status = "PendingReview" },
            status = "PendingReview",
            prUrl = "https://github.com/org/repo/pull/99",
            deliverySummary = "All tests green",
            timedOut = false,
        });

        var resumed = await waitNode.RunAsync(BuildContext(teamId, new() { ["cardId"] = cardId }, resumePayload), CancellationToken.None);
        resumed.Status.ShouldBe(NodeStatus.Success);
        resumed.Outputs["status"].GetString().ShouldBe("PendingReview");
        resumed.Outputs["prUrl"].GetString().ShouldBe("https://github.com/org/repo/pull/99");
        resumed.Outputs["deliverySummary"].GetString().ShouldBe("All tests green");
        resumed.Outputs["timedOut"].GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task PrMergedEvent_webUrl_connects_TriggerPrMerged_to_BoardListCards_and_guarded_BoardSetStatus()
    {
        await using var db = CreateDb();
        var postCommit = new NoopPostCommit();
        var notifier = new NoopNotifier();
        var boardService = new BoardService(db, notifier, postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boardService, notifier, postCommit, NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var repoId = Guid.NewGuid();
        const string prUrl = "https://github.com/acme/repo/pull/101";

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Dev",
            DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
        }, userId, CancellationToken.None);

        var created = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Ship PR #101",
            Labels = ["frontend"],
        }, BoardActor.Workflow(), CancellationToken.None);

        var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "worker-1",
            Labels = ["frontend"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        claim.ShouldNotBeNull();
        await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim.LeaseToken,
            Summary = "Opened PR #101",
            PrUrl = prUrl,
        }, CancellationToken.None);

        // 1. PullRequestMergedEvent -> PrMergedMatcher -> TriggerPrMergedNode outputs webUrl.
        var mergedEvent = new PullRequestMergedEvent
        {
            RepositoryId = repoId,
            ProviderEventId = "del-101",
            OccurredAt = DateTimeOffset.UtcNow,
            ExternalPullRequestId = "101",
            Number = 101,
            MergedByExternalId = "u1",
            MergedByName = "alice",
            MergeCommitSha = "deadbeef",
            WebUrl = prUrl,
            Labels = ["frontend"],
        };
        var triggerPayload = new PrMergedMatcher().BuildPayload(mergedEvent);
        var triggerScope = new NodeRunScope
        {
            Trigger = triggerPayload.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
            Sys = new Dictionary<string, JsonElement>
            {
                [SystemScopeKeys.TeamId] = JsonSerializer.SerializeToElement(teamId.ToString()),
                [SystemScopeKeys.WorkflowRunId] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString()),
            },
        };
        var triggerResult = await new TriggerPrMergedNode().RunAsync(new NodeRunContext
        {
            NodeId = "trigger",
            Config = new Dictionary<string, JsonElement>(),
            RawConfig = JsonDocument.Parse("{}").RootElement,
            RawInputs = JsonDocument.Parse("{}").RootElement,
            Inputs = new Dictionary<string, JsonElement>(),
            Scope = triggerScope,
            Logger = NullLogger.Instance,
            Observability = NodeObservability.NoOp,
        }, CancellationToken.None);

        triggerResult.Status.ShouldBe(NodeStatus.Success);
        var mergedWebUrl = triggerResult.Outputs["webUrl"].GetString();
        mergedWebUrl.ShouldBe(prUrl);

        // 2. Feed {{trigger.webUrl}} into board.list_cards(prUrl).
        var listResult = await new BoardListCardsNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["boardId"] = board.Id.ToString(),
            ["prUrl"] = mergedWebUrl,
        }), CancellationToken.None);

        listResult.Status.ShouldBe(NodeStatus.Success);
        listResult.Outputs["count"].GetInt32().ShouldBe(1);
        var matchedCardId = listResult.Outputs["firstCard"].GetProperty("id").GetString()!;
        matchedCardId.ShouldBe(created.Card.Id.ToString());

        // 3. Complete via board.set_status with expectedPrUrl = {{trigger.webUrl}}.
        var setStatusNode = new BoardSetStatusNode(boardService);
        var doneResult = await setStatusNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = matchedCardId,
            ["status"] = "Done",
            ["reason"] = "PR merged",
            ["expectedPrUrl"] = mergedWebUrl,
        }), CancellationToken.None);

        doneResult.Status.ShouldBe(NodeStatus.Success);
        doneResult.Outputs["card"].GetProperty("status").GetString().ShouldBe("Done");

        // 4. Stale expectedPrUrl against an in-progress rework card fails cleanly without revoking the lease.
        var card2 = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Reworked card",
            Labels = ["frontend"],
        }, BoardActor.Workflow(), CancellationToken.None);
        var c2Claim1 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput { ClientInstanceId = "worker-1", Labels = ["frontend"], Scope = BoardDispatchScope.TeamPool }, CancellationToken.None);
        await dispatch.DeliverLeaseAsync(teamId, userId, c2Claim1!.Lease.Id, new DeliverBoardCardLeaseInput { LeaseToken = c2Claim1.LeaseToken, Summary = "v1", PrUrl = "https://github.com/acme/repo/pull/201" }, CancellationToken.None);
        await boardService.SetCardStatusAsync(teamId, card2.Card.Id, BoardCardStatus.PendingDispatch, "Rejected", BoardActor.Workflow(), CancellationToken.None);
        var c2Claim2 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput { ClientInstanceId = "worker-2", Labels = ["frontend"], Scope = BoardDispatchScope.TeamPool }, CancellationToken.None);

        var staleSetStatus = await setStatusNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = card2.Card.Id.ToString(),
            ["status"] = "Done",
            ["expectedPrUrl"] = "https://github.com/acme/repo/pull/201",
        }), CancellationToken.None);

        staleSetStatus.Status.ShouldBe(NodeStatus.Failure);
        var card2State = await boardService.GetCardAsync(teamId, card2.Card.Id, CancellationToken.None);
        card2State!.Status.ShouldBe(BoardCardStatus.InProgress);
        card2State.ActiveLeaseId.ShouldBe(c2Claim2!.Lease.Id);
    }

    [Fact]
    public async Task Board_nodes_fail_fast_on_malformed_optional_inputs_instead_of_silently_ignoring_them()
    {
        await using var db = CreateDb();
        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        db.User.Add(new CodeSpace.Core.Persistence.Entities.User { Id = userId, Name = "Alice", Email = "alice@example.com", PasswordHash = "x", CreatedDate = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow });
        db.TeamMembership.Add(new CodeSpace.Core.Persistence.Entities.TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = userId, Role = TeamRole.Member, CreatedDate = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Dev" }, userId, CancellationToken.None);
        var card = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Assigned card",
            AssigneeUserId = userId,
            PrUrl = "https://github.com/acme/repo/pull/10",
        }, BoardActor.Workflow(), CancellationToken.None);

        // board.assign_card: invalid UUID must FAIL, NOT silently unassign the card!
        var badAssign = await new BoardAssignCardNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = card.Card.Id.ToString(),
            ["assigneeUserId"] = "not-a-uuid",
        }), CancellationToken.None);
        badAssign.Status.ShouldBe(NodeStatus.Failure);
        (await boardService.GetCardAsync(teamId, card.Card.Id, CancellationToken.None))!.AssigneeUserId.ShouldBe(userId);

        // board.assign_card: Guid.Empty is rejected too.
        var emptyGuidAssign = await new BoardAssignCardNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = card.Card.Id.ToString(),
            ["assigneeUserId"] = Guid.Empty.ToString(),
        }), CancellationToken.None);
        emptyGuidAssign.Status.ShouldBe(NodeStatus.Failure);

        // board.list_cards: invalid boardId / groupId must FAIL, NOT return all team cards!
        var badListBoard = await new BoardListCardsNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["boardId"] = "bad-board-id",
        }), CancellationToken.None);
        badListBoard.Status.ShouldBe(NodeStatus.Failure);

        var badListGroup = await new BoardListCardsNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["groupId"] = "bad-group-id",
        }), CancellationToken.None);
        badListGroup.Status.ShouldBe(NodeStatus.Failure);

        // board.list_cards: deleted board returns NodeStatus.Failure (BoardException caught cleanly).
        var missingBoardList = await new BoardListCardsNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["boardId"] = Guid.NewGuid().ToString(),
        }), CancellationToken.None);
        missingBoardList.Status.ShouldBe(NodeStatus.Failure);

        // board.create_card: malformed repositoryId / assigneeUserId / unknown splitMode fail cleanly.
        var badCreateRepo = await new BoardCreateCardNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["boardId"] = board.Id.ToString(),
            ["title"] = "Task",
            ["repositoryId"] = "not-a-guid",
        }), CancellationToken.None);
        badCreateRepo.Status.ShouldBe(NodeStatus.Failure);

        var badSplitMode = await new BoardCreateCardNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["boardId"] = board.Id.ToString(),
            ["title"] = "Task",
            ["splitMode"] = "per_label",
        }), CancellationToken.None);
        badSplitMode.Status.ShouldBe(NodeStatus.Failure);

        // board.update_card: malformed repositoryId fails, whitespace title fails, empty prUrl clears prUrl.
        var badUpdateRepo = await new BoardUpdateCardNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = card.Card.Id.ToString(),
            ["repositoryId"] = "invalid-uuid",
        }), CancellationToken.None);
        badUpdateRepo.Status.ShouldBe(NodeStatus.Failure);

        var blankTitleUpdate = await new BoardUpdateCardNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = card.Card.Id.ToString(),
            ["title"] = "   ",
        }), CancellationToken.None);
        blankTitleUpdate.Status.ShouldBe(NodeStatus.Failure);

        var clearPrUpdate = await new BoardUpdateCardNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = card.Card.Id.ToString(),
            ["prUrl"] = "",
        }), CancellationToken.None);
        clearPrUpdate.Status.ShouldBe(NodeStatus.Success);
        (await boardService.GetCardAsync(teamId, card.Card.Id, CancellationToken.None))!.PrUrl.ShouldBeNull();

        // board.wait_card: non-positive or non-numeric timeoutMinutes fails instead of silently parking forever.
        var waitNode = new BoardWaitCardNode(boardService);
        (await waitNode.RunAsync(BuildContext(teamId, new() { ["cardId"] = card.Card.Id.ToString(), ["timeoutMinutes"] = 0 }), CancellationToken.None)).Status.ShouldBe(NodeStatus.Failure);
        (await waitNode.RunAsync(BuildContext(teamId, new() { ["cardId"] = card.Card.Id.ToString(), ["timeoutMinutes"] = -5 }), CancellationToken.None)).Status.ShouldBe(NodeStatus.Failure);
        (await waitNode.RunAsync(BuildContext(teamId, new() { ["cardId"] = card.Card.Id.ToString(), ["timeoutMinutes"] = "abc" }), CancellationToken.None)).Status.ShouldBe(NodeStatus.Failure);
    }

    [Fact]
    public async Task BoardWaitCardNode_rehydrates_live_card_on_timeout_and_fails_fast_on_archived_card()
    {
        await using var db = CreateDb();
        var postCommit = new NoopPostCommit();
        var notifier = new NoopNotifier();
        var boardService = new BoardService(db, notifier, postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boardService, notifier, postCommit, NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Dev" }, userId, CancellationToken.None);
        var created = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Initial title",
            Labels = ["backend"],
        }, BoardActor.Workflow(), CancellationToken.None);

        var waitNode = new BoardWaitCardNode(boardService);

        // 1. Park with timeoutMinutes: TimeoutPayload must be a lightweight marker, NOT a stale card snapshot.
        var parked = await waitNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = created.Card.Id.ToString(),
            ["waitFor"] = "Delivered",
            ["timeoutMinutes"] = 10,
        }), CancellationToken.None);

        parked.Status.ShouldBe(NodeStatus.Suspended);
        parked.SuspendUntil!.TimeoutPayload.ShouldNotBeNull();
        var marker = parked.SuspendUntil.TimeoutPayload!.Value;
        marker.GetProperty("timedOut").GetBoolean().ShouldBeTrue();
        marker.TryGetProperty("card", out _).ShouldBeFalse("TimeoutPayload must not freeze a t=0 card snapshot");

        // 2. Card gets updated + claimed (InProgress) while parked; timeout fires -> must return LIVE card state.
        await boardService.UpdateCardAsync(teamId, created.Card.Id, new UpdateBoardCardInput
        {
            Title = "Updated while waiting",
            PrUrl = "https://github.com/acme/repo/pull/55",
        }, BoardActor.Workflow(), CancellationToken.None);
        var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "worker-1",
            Labels = ["backend"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);

        var timedOutResult = await waitNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = created.Card.Id.ToString(),
            ["waitFor"] = "Delivered",
        }, marker.Clone()), CancellationToken.None);

        timedOutResult.Status.ShouldBe(NodeStatus.Success);
        timedOutResult.Outputs["timedOut"].GetBoolean().ShouldBeTrue();
        timedOutResult.Outputs["status"].GetString().ShouldBe("InProgress");
        timedOutResult.Outputs["card"].GetProperty("title").GetString().ShouldBe("Updated while waiting");
        timedOutResult.Outputs["prUrl"].GetString().ShouldBe("https://github.com/acme/repo/pull/55");

        // 3. Race: card gets delivered right before timeout pass runs -> live rehydration reports timedOut=false!
        await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim.LeaseToken,
            Summary = "Delivered right before deadline",
            PrUrl = "https://github.com/acme/repo/pull/55",
        }, CancellationToken.None);

        var deliveryWinsResult = await waitNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = created.Card.Id.ToString(),
            ["waitFor"] = "Delivered",
        }, marker.Clone()), CancellationToken.None);

        deliveryWinsResult.Status.ShouldBe(NodeStatus.Success);
        deliveryWinsResult.Outputs["timedOut"].GetBoolean().ShouldBeFalse();
        deliveryWinsResult.Outputs["status"].GetString().ShouldBe("PendingReview");
        deliveryWinsResult.Outputs["deliverySummary"].GetString().ShouldBe("Delivered right before deadline");

        // 4. Archived card that does not satisfy waitFor must fail fast instead of parking indefinitely.
        var archivedCard = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "To archive" }, BoardActor.Workflow(), CancellationToken.None);
        await boardService.ArchiveCardAsync(teamId, archivedCard.Card.Id, "Obsolete", BoardActor.User(userId), CancellationToken.None);

        var archivedPark = await waitNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = archivedCard.Card.Id.ToString(),
            ["waitFor"] = "Delivered",
        }), CancellationToken.None);
        archivedPark.Status.ShouldBe(NodeStatus.Failure);

        // 5. Timeout wakeup after board deletion:
        //    - board deleted BEFORE deadline fails terminally;
        //    - board deleted AFTER deadline resolves as timedOut=true with card=null;
        //    - a card already delivered before deadline still preserves timedOut=false.
        var undeliveredBeforeDelete = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Unsatisfied before delete" }, BoardActor.Workflow(), CancellationToken.None);
        var undeliveredPark = await waitNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = undeliveredBeforeDelete.Card.Id.ToString(),
            ["waitFor"] = "Delivered",
            ["timeoutMinutes"] = 10,
        }), CancellationToken.None);
        var expiredDeadlineMarker = JsonSerializer.SerializeToElement(new
        {
            cardId = undeliveredBeforeDelete.Card.Id,
            waitFor = "Delivered",
            timedOut = true,
            deadlineAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        });
        await boardService.DeleteBoardAsync(teamId, board.Id, userId, CancellationToken.None);

        var deletedBeforeDeadline = await waitNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = undeliveredBeforeDelete.Card.Id.ToString(),
            ["waitFor"] = "Delivered",
        }, undeliveredPark.SuspendUntil!.TimeoutPayload!.Value.Clone()), CancellationToken.None);
        deletedBeforeDeadline.Status.ShouldBe(NodeStatus.Failure);
        deletedBeforeDeadline.Error!.ShouldContain("deleted");

        var deletedAfterDeadline = await waitNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = undeliveredBeforeDelete.Card.Id.ToString(),
            ["waitFor"] = "Delivered",
        }, expiredDeadlineMarker.Clone()), CancellationToken.None);
        deletedAfterDeadline.Status.ShouldBe(NodeStatus.Success);
        deletedAfterDeadline.Outputs["timedOut"].GetBoolean().ShouldBeTrue();
        deletedAfterDeadline.Outputs["card"].ValueKind.ShouldBe(JsonValueKind.Null);

        var preDeadlineDeletedRes = await waitNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = created.Card.Id.ToString(),
            ["waitFor"] = "Delivered",
        }, marker.Clone()), CancellationToken.None);
        preDeadlineDeletedRes.Status.ShouldBe(NodeStatus.Success);
        preDeadlineDeletedRes.Outputs["timedOut"].GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Wait_card_resumed_with_terminal_error_payload_fails_with_diagnostic_message()
    {
        await using var db = CreateDb();
        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
        var waitNode = new BoardWaitCardNode(boardService);

        var teamId = Guid.NewGuid();
        var payloadJson = BoardCardWaitPayload.SerializeTerminalFailure(
            card: null,
            terminalReason: "archived",
            errorMessage: "Board card 'abc' was archived before reaching 'Delivered'.");
        using var doc = JsonDocument.Parse(payloadJson);

        var res = await waitNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = Guid.NewGuid().ToString(),
            ["waitFor"] = "Delivered",
        }, doc.RootElement.Clone()), CancellationToken.None);

        res.Status.ShouldBe(NodeStatus.Failure);
        res.Error.ShouldNotBeNull();
        res.Error!.ShouldContain("archived");
    }

    [Fact]
    public async Task Board_nodes_reject_undefined_numeric_and_non_string_enum_inputs()
    {
        await using var db = CreateDb();
        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);
        var created = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Card" }, BoardActor.Workflow(), CancellationToken.None);

        // board.wait_card rejects "999", JSON number 999, and bogus values immediately (must NOT park).
        var waitNode = new BoardWaitCardNode(boardService);
        foreach (object badWait in new object[] { "999", 999, "Bogus", true })
        {
            var res = await waitNode.RunAsync(BuildContext(teamId, new()
            {
                ["cardId"] = created.Card.Id.ToString(),
                ["waitFor"] = badWait,
            }), CancellationToken.None);
            res.Status.ShouldBe(NodeStatus.Failure, $"waitFor={badWait} must fail immediately instead of parking");
            res.SuspendUntil.ShouldBeNull();
        }

        // Defined conditions ("Delivered", "PendingReview", "Done", and omitted default) continue working.
        foreach (string? validWait in new string?[] { null, "Delivered", "PendingReview", "Done" })
        {
            var inputs = new Dictionary<string, object?> { ["cardId"] = created.Card.Id.ToString() };
            if (validWait != null) inputs["waitFor"] = validWait;
            var res = await waitNode.RunAsync(BuildContext(teamId, inputs), CancellationToken.None);
            res.Status.ShouldBe(NodeStatus.Suspended);
        }

        // board.create_card rejects undefined completionPolicy ("999" and 999).
        var createNode = new BoardCreateCardNode(boardService);
        foreach (object badPolicy in new object[] { "999", 999 })
        {
            var res = await createNode.RunAsync(BuildContext(teamId, new()
            {
                ["boardId"] = board.Id.ToString(),
                ["title"] = "Bad policy",
                ["completionPolicy"] = badPolicy,
            }), CancellationToken.None);
            res.Status.ShouldBe(NodeStatus.Failure);
        }

        // board.set_status rejects undefined status ("999").
        var setStatusNode = new BoardSetStatusNode(boardService);
        var badStatusRes = await setStatusNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = created.Card.Id.ToString(),
            ["status"] = "999",
        }), CancellationToken.None);
        badStatusRes.Status.ShouldBe(NodeStatus.Failure);

        // board.list_cards rejects undefined status ("999" and 999).
        var listNode = new BoardListCardsNode(boardService);
        foreach (object badStatus in new object[] { "999", 999 })
        {
            var res = await listNode.RunAsync(BuildContext(teamId, new()
            {
                ["boardId"] = board.Id.ToString(),
                ["status"] = badStatus,
            }), CancellationToken.None);
            res.Status.ShouldBe(NodeStatus.Failure);
        }
    }

    [Fact]
    public async Task List_cards_node_supports_cursor_pagination_search_and_backwards_compatible_outputs()
    {
        await using var db = CreateDb();
        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);

        var createdIds = new List<Guid>();
        for (var i = 1; i <= 5; i++)
        {
            var c = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = board.Id,
                Title = i == 1 ? "Unique needle task" : $"Batch task {i}",
                Labels = ["backend"],
                SplitMode = "single",
            }, BoardActor.Workflow(), CancellationToken.None);
            createdIds.Add(c.Card.Id);
        }

        var listNode = new BoardListCardsNode(boardService);
        var collected = new List<Guid>();
        string? cursor = null;
        var pages = 0;

        do
        {
            var inputs = new Dictionary<string, object?>
            {
                ["boardId"] = board.Id.ToString(),
                ["limit"] = 2,
            };
            if (cursor != null) inputs["cursor"] = cursor;

            var pageRes = await listNode.RunAsync(BuildContext(teamId, inputs), CancellationToken.None);
            pageRes.Status.ShouldBe(NodeStatus.Success);
            var cards = pageRes.Outputs["cards"].EnumerateArray().ToList();
            pageRes.Outputs["count"].GetInt32().ShouldBe(cards.Count);
            pageRes.Outputs["firstCard"].GetProperty("id").GetGuid().ShouldBe(cards[0].GetProperty("id").GetGuid());
            collected.AddRange(cards.Select(c => c.GetProperty("id").GetGuid()));

            var hasMore = pageRes.Outputs["hasMore"].GetBoolean();
            cursor = pageRes.Outputs["nextCursor"].ValueKind == JsonValueKind.String
                ? pageRes.Outputs["nextCursor"].GetString()
                : null;
            if (hasMore) cursor.ShouldNotBeNullOrWhiteSpace();
            else cursor.ShouldBeNull();
            pages++;
        } while (cursor != null);

        pages.ShouldBe(3);
        collected.Count.ShouldBe(5);
        collected.Distinct().Count().ShouldBe(5);
        collected.ShouldContain(createdIds[0]);

        // Search input finds the needle directly on page 1.
        var searchRes = await listNode.RunAsync(BuildContext(teamId, new()
        {
            ["boardId"] = board.Id.ToString(),
            ["search"] = "needle",
        }), CancellationToken.None);
        searchRes.Status.ShouldBe(NodeStatus.Success);
        searchRes.Outputs["count"].GetInt32().ShouldBe(1);
        searchRes.Outputs["hasMore"].GetBoolean().ShouldBeFalse();
        searchRes.Outputs["firstCard"].GetProperty("id").GetGuid().ShouldBe(createdIds[0]);

        // Invalid limit > 500 or malformed cursor fails cleanly.
        (await listNode.RunAsync(BuildContext(teamId, new() { ["boardId"] = board.Id.ToString(), ["limit"] = 501 }), CancellationToken.None))
            .Status.ShouldBe(NodeStatus.Failure);
        (await listNode.RunAsync(BuildContext(teamId, new() { ["boardId"] = board.Id.ToString(), ["cursor"] = "not-a-valid-cursor" }), CancellationToken.None))
            .Status.ShouldBe(NodeStatus.Failure);
    }

    [Fact]
    public async Task BoardWaitCardNode_timeout_rehydration_fails_when_card_missing_or_unavailable_before_deadline()
    {
        await using var db = CreateDb();
        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);
        var waitNode = new BoardWaitCardNode(boardService);

        // 1. Missing card fails terminally on timeout resume instead of returning Ok(timedOut: true).
        var missingCardId = Guid.NewGuid();
        var futureDeadline = DateTimeOffset.UtcNow.AddMinutes(5);
        var missingRes = await waitNode.RunAsync(BuildContext(
            teamId,
            new() { ["cardId"] = missingCardId.ToString(), ["waitFor"] = "Delivered" },
            resumePayload: JsonSerializer.SerializeToElement(new { cardId = missingCardId, waitFor = "Delivered", timedOut = true, deadlineAt = futureDeadline })),
            CancellationToken.None);
        missingRes.Status.ShouldBe(NodeStatus.Failure);
        missingRes.Error!.ShouldContain("no longer exists");

        // 2. Card archived BEFORE deadline fails terminally on timeout resume.
        var archivedCard = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Archived before deadline" }, BoardActor.Workflow(), CancellationToken.None);
        await boardService.ArchiveCardAsync(teamId, archivedCard.Card.Id, "Archived early", BoardActor.User(userId), CancellationToken.None);
        var archivedBeforeRes = await waitNode.RunAsync(BuildContext(
            teamId,
            new() { ["cardId"] = archivedCard.Card.Id.ToString(), ["waitFor"] = "Delivered" },
            resumePayload: JsonSerializer.SerializeToElement(new { cardId = archivedCard.Card.Id, waitFor = "Delivered", timedOut = true, deadlineAt = DateTimeOffset.UtcNow.AddMinutes(5) })),
            CancellationToken.None);
        archivedBeforeRes.Status.ShouldBe(NodeStatus.Failure);
        archivedBeforeRes.Error!.ShouldContain("archived");

        // 3. Card archived AFTER deadline still resolves as timedOut=true (deadline expired before archive).
        var archivedAfterRes = await waitNode.RunAsync(BuildContext(
            teamId,
            new() { ["cardId"] = archivedCard.Card.Id.ToString(), ["waitFor"] = "Delivered" },
            resumePayload: JsonSerializer.SerializeToElement(new { cardId = archivedCard.Card.Id, waitFor = "Delivered", timedOut = true, deadlineAt = DateTimeOffset.UtcNow.AddMinutes(-5) })),
            CancellationToken.None);
        archivedAfterRes.Status.ShouldBe(NodeStatus.Success);
        archivedAfterRes.Outputs["timedOut"].GetBoolean().ShouldBeTrue();

        // 4. Board deleted BEFORE deadline fails terminally on timeout resume.
        var board2 = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B2" }, userId, CancellationToken.None);
        var cardOnDeletedBoard = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board2.Id, Title = "On deleted board" }, BoardActor.Workflow(), CancellationToken.None);
        await boardService.DeleteBoardAsync(teamId, board2.Id, userId, CancellationToken.None);
        var deletedBoardRes = await waitNode.RunAsync(BuildContext(
            teamId,
            new() { ["cardId"] = cardOnDeletedBoard.Card.Id.ToString(), ["waitFor"] = "Delivered" },
            resumePayload: JsonSerializer.SerializeToElement(new { cardId = cardOnDeletedBoard.Card.Id, waitFor = "Delivered", timedOut = true, deadlineAt = DateTimeOffset.UtcNow.AddMinutes(5) })),
            CancellationToken.None);
        deletedBoardRes.Status.ShouldBe(NodeStatus.Failure);
        deletedBoardRes.Error!.ShouldContain("Board");
        deletedBoardRes.Error!.ShouldContain("deleted");

        // 5. Group deleted BEFORE deadline fails terminally with group-deletion diagnostic.
        var group2 = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G2" }, userId, CancellationToken.None);
        var board3 = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group2.Id, Name = "B3" }, userId, CancellationToken.None);
        var cardOnDeletedGroup = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board3.Id, Title = "On deleted group" }, BoardActor.Workflow(), CancellationToken.None);
        await boardService.DeleteGroupAsync(teamId, group2.Id, userId, CancellationToken.None);
        var deletedGroupRes = await waitNode.RunAsync(BuildContext(
            teamId,
            new() { ["cardId"] = cardOnDeletedGroup.Card.Id.ToString(), ["waitFor"] = "Delivered" },
            resumePayload: JsonSerializer.SerializeToElement(new { cardId = cardOnDeletedGroup.Card.Id, waitFor = "Delivered", timedOut = true, deadlineAt = DateTimeOffset.UtcNow.AddMinutes(5) })),
            CancellationToken.None);
        deletedGroupRes.Status.ShouldBe(NodeStatus.Failure);
        deletedGroupRes.Error!.ShouldContain("group");
        deletedGroupRes.Error!.ShouldContain("deleted");
    }

    [Fact]
    public async Task Heartbeat_rejects_lease_when_card_becomes_archived_or_loses_active_ownership()
    {
        await using var db = CreateDb();
        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
        var dispatchService = new BoardDispatchService(db, boardService, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);

        // Case A: detached active_lease_id while lease row is still marked Active.
        var detachedCard = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Detached target", Labels = ["frontend"] }, BoardActor.Workflow(), CancellationToken.None);
        var detachedClaim = await dispatchService.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "cli-1",
            AgentName = "Agent",
            Labels = ["frontend"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        detachedClaim.ShouldNotBeNull();

        var detachedRow = await db.BoardCard.FindAsync(detachedCard.Card.Id);
        detachedRow!.ActiveLeaseId = null;
        await db.SaveChangesAsync();

        var detachedEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.HeartbeatLeaseAsync(teamId, userId, detachedClaim!.Lease.Id, detachedClaim.LeaseToken, 600, CancellationToken.None));
        detachedEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);

        // Case B: card is archived while a stale lease row still points at it.
        var archivedCard = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Archived target", Labels = ["backend"] }, BoardActor.Workflow(), CancellationToken.None);
        var archivedClaim = await dispatchService.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "cli-2",
            AgentName = "Agent",
            Labels = ["backend"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        archivedClaim.ShouldNotBeNull();

        var archivedRow = await db.BoardCard.FindAsync(archivedCard.Card.Id);
        archivedRow!.ArchivedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        var archivedEx = await Should.ThrowAsync<BoardException>(() =>
            dispatchService.HeartbeatLeaseAsync(teamId, userId, archivedClaim!.Lease.Id, archivedClaim.LeaseToken, 600, CancellationToken.None));
        archivedEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Conflict);
    }

    [Fact]
    public void Board_node_manifests_declare_friendly_enum_labels_for_all_enum_inputs()
    {
        var nodes = new INodeRuntime[]
        {
            new BoardCreateCardNode(null!),
            new BoardSetStatusNode(null!),
            new BoardWaitCardNode(null!),
            new BoardListCardsNode(null!),
        };

        foreach (var node in nodes)
        {
            var props = node.Manifest.InputSchema.GetProperty("properties");
            foreach (var prop in props.EnumerateObject())
            {
                if (!prop.Value.TryGetProperty("enum", out var enumEl)) continue;

                prop.Value.TryGetProperty("x-enumLabels", out var labelsEl)
                    .ShouldBeTrue($"{node.TypeKey}.{prop.Name} must declare x-enumLabels");

                foreach (var val in enumEl.EnumerateArray())
                {
                    var key = val.GetString()!;
                    labelsEl.TryGetProperty(key, out var friendly)
                        .ShouldBeTrue($"{node.TypeKey}.{prop.Name} missing x-enumLabels entry for '{key}'");
                    friendly.GetString().ShouldNotBeNullOrWhiteSpace();
                }
            }
        }
    }

    private static NodeRunContext BuildResolvedContext(
        Guid teamId,
        string rawInputsJson,
        NodeRunScope scope,
        PersistenceSecretRedactor? redactor = null,
        JsonElement? resumePayload = null)
    {
        var rawInputs = JsonDocument.Parse(rawInputsJson).RootElement.Clone();
        var resolvedInputs = VariableResolver.ResolveBag(rawInputs, scope);
        return new NodeRunContext
        {
            NodeId = "n1",
            Config = new Dictionary<string, JsonElement>(),
            RawConfig = JsonDocument.Parse("{}").RootElement,
            RawInputs = rawInputs,
            Inputs = resolvedInputs,
            Scope = scope,
            PersistenceRedactor = redactor ?? PersistenceSecretRedactor.FromScope(scope),
            ResumePayload = resumePayload,
            Logger = NullLogger.Instance,
            Observability = NodeObservability.NoOp,
        };
    }

    private static NodeRunScope BuildScope(
        Guid teamId,
        Dictionary<string, JsonElement>? trigger = null,
        Dictionary<string, JsonElement>? team = null,
        Dictionary<string, IReadOnlyDictionary<string, JsonElement>>? projects = null,
        HashSet<string>? secretPaths = null) =>
        new()
        {
            Trigger = trigger ?? new Dictionary<string, JsonElement>(),
            Team = team ?? new Dictionary<string, JsonElement>(),
            Projects = projects ?? new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(),
            SecretPaths = secretPaths ?? new HashSet<string>(),
            Sys = new Dictionary<string, JsonElement>
            {
                [SystemScopeKeys.TeamId] = JsonSerializer.SerializeToElement(teamId.ToString()),
                [SystemScopeKeys.WorkflowRunId] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString()),
            },
        };

    [Fact]
    public async Task Bound_missing_webUrl_fails_list_cards_and_set_status_without_completing_or_revoking_other_claimed_card()
    {
        await using var db = CreateDb();
        var postCommit = new NoopPostCommit();
        var notifier = new NoopNotifier();
        var boardService = new BoardService(db, notifier, postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boardService, notifier, postCommit, NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Dev",
            DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
        }, userId, CancellationToken.None);

        // Seed another active claimed card on the same board that MUST NOT be matched, completed, or have its lease revoked.
        var otherCard = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Unrelated active task",
            Labels = ["frontend"],
        }, BoardActor.Workflow(), CancellationToken.None);
        var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "worker-other",
            Labels = ["frontend"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        claim.ShouldNotBeNull();

        // Trigger payload with missing (null) webUrl — valid for trigger.pr.merged.
        var nullUrlScope = BuildScope(teamId, trigger: new Dictionary<string, JsonElement>
        {
            ["webUrl"] = JsonSerializer.SerializeToElement<string?>(null),
        });

        var listNode = new BoardListCardsNode(boardService);
        var listRaw = JsonSerializer.Serialize(new { boardId = board.Id.ToString(), prUrl = "{{trigger.webUrl}}" });
        var listRes = await listNode.RunAsync(
            BuildResolvedContext(teamId, listRaw, nullUrlScope),
            CancellationToken.None);
        listRes.Status.ShouldBe(NodeStatus.Failure);

        var setStatusNode = new BoardSetStatusNode(boardService);
        var setStatusRaw = JsonSerializer.Serialize(new { cardId = otherCard.Card.Id.ToString(), status = "Done", expectedPrUrl = "{{trigger.webUrl}}" });
        var setStatusRes = await setStatusNode.RunAsync(
            BuildResolvedContext(teamId, setStatusRaw, nullUrlScope),
            CancellationToken.None);
        setStatusRes.Status.ShouldBe(NodeStatus.Failure);

        // Blank, wrong-type, and non-http(s) bound URLs also fail.
        foreach (var badTriggerValue in new JsonElement[]
        {
            JsonSerializer.SerializeToElement("   "),
            JsonSerializer.SerializeToElement(12345),
            JsonSerializer.SerializeToElement("javascript:alert(1)"),
        })
        {
            var badScope = BuildScope(teamId, trigger: new Dictionary<string, JsonElement> { ["webUrl"] = badTriggerValue });
            (await listNode.RunAsync(
                BuildResolvedContext(teamId, listRaw, badScope),
                CancellationToken.None)).Status.ShouldBe(NodeStatus.Failure);
            (await setStatusNode.RunAsync(
                BuildResolvedContext(teamId, setStatusRaw, badScope),
                CancellationToken.None)).Status.ShouldBe(NodeStatus.Failure);
        }

        // The other claimed card's status and active lease must remain completely untouched!
        var liveOther = await boardService.GetCardAsync(teamId, otherCard.Card.Id, CancellationToken.None);
        liveOther!.Status.ShouldBe(BoardCardStatus.InProgress);
        liveOther.ActiveLeaseId.ShouldBe(claim!.Lease.Id);
    }

    [Fact]
    public async Task Board_write_nodes_reject_secrets_before_truncation_or_normalization_and_keep_detail_and_stream_clean()
    {
        var dbName = $"board-secret-guard-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddDbContext<CodeSpaceDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        services.AddScoped<ITeamStandingCheck>(_ => new AlwaysValidStandingCheck());
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();

        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Sec" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Board" }, userId, CancellationToken.None);
        var existing = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Clean card",
            Labels = ["backend"],
        }, BoardActor.Workflow(), CancellationToken.None);

        const string secretVal = "SUPER_SECRET_TOKEN_XYZ_98765";
        var secretScope = BuildScope(
            teamId,
            team: new Dictionary<string, JsonElement> { ["API_TOKEN"] = JsonSerializer.SerializeToElement(secretVal) },
            secretPaths: new HashSet<string>(StringComparer.Ordinal) { "team.API_TOKEN" });
        var redactor = new PersistenceSecretRedactor([secretVal]);

        var createNode = new BoardCreateCardNode(boardService);
        var updateNode = new BoardUpdateCardNode(boardService);
        var commentNode = new BoardCommentCardNode(boardService);
        var setStatusNode = new BoardSetStatusNode(boardService);
        var archiveNode = new BoardArchiveCardNode(boardService);

        // 1. Direct secret reference in title, description, labels (even >64 runes & mixed case!), sourceType, sourceId, sourceUrl.
        var longLabelWithSecret = new string('a', 70) + secretVal;
        var longDescWithSecret = new string('x', 65_000) + secretVal;

        var createAttempts = new[]
        {
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { boardId = board.Id.ToString(), title = "Token {{team.API_TOKEN}}" }), secretScope),
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { boardId = board.Id.ToString(), title = "T", description = longDescWithSecret }), secretScope, redactor),
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { boardId = board.Id.ToString(), title = "T", labels = new[] { longLabelWithSecret } }), secretScope, redactor),
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { boardId = board.Id.ToString(), title = "T", sourceType = "{{team.API_TOKEN}}" }), secretScope),
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { boardId = board.Id.ToString(), title = "T", sourceId = "{{team.API_TOKEN}}" }), secretScope),
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { boardId = board.Id.ToString(), title = "T", sourceUrl = "https://example.com/?k={{team.API_TOKEN}}" }), secretScope),
        };
        foreach (var ctx in createAttempts)
        {
            var res = await createNode.RunAsync(ctx, CancellationToken.None);
            res.Status.ShouldBe(NodeStatus.Failure);
            res.Error.ShouldNotBeNull();
            res.Error!.ShouldNotContain(secretVal);
        }

        // 2. Update card: title, description, labels, prUrl (propagated secret via redactor).
        var updateAttempts = new[]
        {
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { cardId = existing.Card.Id.ToString(), title = $"Leaked {secretVal}" }), BuildScope(teamId), redactor),
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { cardId = existing.Card.Id.ToString(), description = $"Leaked {secretVal}" }), BuildScope(teamId), redactor),
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { cardId = existing.Card.Id.ToString(), labels = new[] { secretVal } }), BuildScope(teamId), redactor),
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { cardId = existing.Card.Id.ToString(), prUrl = $"https://github.com/org/repo/pull/1?t={secretVal}" }), BuildScope(teamId), redactor),
        };
        foreach (var ctx in updateAttempts)
        {
            var res = await updateNode.RunAsync(ctx, CancellationToken.None);
            res.Status.ShouldBe(NodeStatus.Failure);
            res.Error!.ShouldNotContain(secretVal);
        }

        // 3. Comment, SetStatus (reason & expectedPrUrl), Archive (reason).
        var commentRes = await commentNode.RunAsync(
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { cardId = existing.Card.Id.ToString(), body = "Auth: {{team.API_TOKEN}}" }), secretScope),
            CancellationToken.None);
        commentRes.Status.ShouldBe(NodeStatus.Failure);
        commentRes.Error!.ShouldNotContain(secretVal);

        var statusReasonRes = await setStatusNode.RunAsync(
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { cardId = existing.Card.Id.ToString(), status = "PendingReview", reason = "Key {{team.API_TOKEN}}" }), secretScope),
            CancellationToken.None);
        statusReasonRes.Status.ShouldBe(NodeStatus.Failure);
        statusReasonRes.Error!.ShouldNotContain(secretVal);

        var statusPrRes = await setStatusNode.RunAsync(
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { cardId = existing.Card.Id.ToString(), status = "Done", expectedPrUrl = "https://github.com/org/repo/pull/1?t={{team.API_TOKEN}}" }), secretScope),
            CancellationToken.None);
        statusPrRes.Status.ShouldBe(NodeStatus.Failure);
        statusPrRes.Error!.ShouldNotContain(secretVal);

        var archiveRes = await archiveNode.RunAsync(
            BuildResolvedContext(teamId, JsonSerializer.Serialize(new { cardId = existing.Card.Id.ToString(), reason = "Drop {{team.API_TOKEN}}" }), secretScope),
            CancellationToken.None);
        archiveRes.Status.ShouldBe(NodeStatus.Failure);
        archiveRes.Error!.ShouldNotContain(secretVal);

        // Verify card detail, board card list, and SSE event stream contain ZERO secret values.
        (await boardService.ListCardsAsync(teamId, new ListBoardCardsFilter { BoardId = board.Id }, CancellationToken.None)).Count.ShouldBe(1);
        var detail = await boardService.GetCardDetailAsync(teamId, existing.Card.Id, CancellationToken.None);
        JsonSerializer.Serialize(detail).ShouldNotContain(secretVal);

        var streamer = new BoardCardEventStreamer(provider.GetRequiredService<IServiceScopeFactory>(), TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(5));
        var tail = await streamer.OpenTailAsync(teamId, existing.Card.Id, afterSequence: 0, CancellationToken.None);
        tail.ShouldNotBeNull();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        try
        {
            await foreach (var ev in tail!.WithCancellation(cts.Token))
            {
                if (ev != null) JsonSerializer.Serialize(ev).ShouldNotContain(secretVal);
            }
        }
        catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task Numeric_sourceId_from_VariableResolver_converts_cleanly_for_dedupe_and_list_and_invalid_types_fail()
    {
        await using var db = CreateDb();
        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Dev" }, userId, CancellationToken.None);

        // Real VariableResolver preserves integer type for sole-placeholder {{trigger.number}}.
        var triggerScope = BuildScope(teamId, trigger: new Dictionary<string, JsonElement>
        {
            ["number"] = JsonSerializer.SerializeToElement(42),
        });

        var createNode = new BoardCreateCardNode(boardService);
        var createRaw = JsonSerializer.Serialize(new
        {
            boardId = board.Id.ToString(),
            title = "Issue #42",
            sourceType = "github",
            sourceId = "{{trigger.number}}",
        });

        var first = await createNode.RunAsync(BuildResolvedContext(teamId, createRaw, triggerScope), CancellationToken.None);
        first.Status.ShouldBe(NodeStatus.Success);
        first.Outputs["deduplicated"].GetBoolean().ShouldBeFalse();
        first.Outputs["card"].GetProperty("sourceId").GetString().ShouldBe("42");

        var second = await createNode.RunAsync(BuildResolvedContext(teamId, createRaw, triggerScope), CancellationToken.None);
        second.Status.ShouldBe(NodeStatus.Success);
        second.Outputs["deduplicated"].GetBoolean().ShouldBeTrue();
        second.Outputs["cardId"].GetString().ShouldBe(first.Outputs["cardId"].GetString());

        // board.list_cards using the same {{trigger.number}} binding finds the exact card.
        var listNode = new BoardListCardsNode(boardService);
        var listRaw = JsonSerializer.Serialize(new { boardId = board.Id.ToString(), sourceId = "{{trigger.number}}" });
        var listed = await listNode.RunAsync(
            BuildResolvedContext(teamId, listRaw, triggerScope),
            CancellationToken.None);
        listed.Status.ShouldBe(NodeStatus.Success);
        listed.Outputs["count"].GetInt32().ShouldBe(1);
        listed.Outputs["firstCard"].GetProperty("id").GetString().ShouldBe(first.Outputs["cardId"].GetString());

        // Non-integral numbers, booleans, objects, arrays, and bound nulls fail instead of silently dropping sourceId!
        foreach (var badVal in new JsonElement[]
        {
            JsonSerializer.SerializeToElement(12.5),
            JsonSerializer.SerializeToElement(true),
            JsonSerializer.SerializeToElement(new { id = 42 }),
            JsonSerializer.SerializeToElement(new[] { 42 }),
            JsonSerializer.SerializeToElement<string?>(null),
        })
        {
            var badScope = BuildScope(teamId, trigger: new Dictionary<string, JsonElement> { ["number"] = badVal });
            (await createNode.RunAsync(BuildResolvedContext(teamId, createRaw, badScope), CancellationToken.None)).Status.ShouldBe(NodeStatus.Failure);
            (await listNode.RunAsync(BuildResolvedContext(teamId, listRaw, badScope), CancellationToken.None)).Status.ShouldBe(NodeStatus.Failure);
        }
    }

    [Fact]
    public async Task BoardWaitCardNode_timeout_resume_prioritizes_persisted_payload_over_modified_bound_variables()
    {
        await using var db = CreateDb();
        var postCommit = new NoopPostCommit();
        var notifier = new NoopNotifier();
        var boardService = new BoardService(db, notifier, postCommit, NullLogger<BoardService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);

        var cardA = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Card A (still pending)" }, BoardActor.Workflow(), CancellationToken.None);
        var cardB = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Card B (already done)" }, BoardActor.Workflow(), CancellationToken.None);
        await boardService.SetCardStatusAsync(teamId, cardB.Card.Id, BoardCardStatus.Done, "Completed early", BoardActor.Workflow(), CancellationToken.None);

        var waitNode = new BoardWaitCardNode(boardService);
        var rawInputs = """{"cardId":"{{project.app.targetCardId}}","waitFor":"{{project.app.targetWait}}","timeoutMinutes":10}""";

        // 1. Park while project variable points to Card A (waitFor = Done).
        var parkScope = BuildScope(teamId, projects: new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>
        {
            ["app"] = new Dictionary<string, JsonElement>
            {
                ["targetCardId"] = JsonSerializer.SerializeToElement(cardA.Card.Id.ToString()),
                ["targetWait"] = JsonSerializer.SerializeToElement("Done"),
            },
        });
        var parked = await waitNode.RunAsync(BuildResolvedContext(teamId, rawInputs, parkScope), CancellationToken.None);
        parked.Status.ShouldBe(NodeStatus.Suspended);
        var timeoutPayload = parked.SuspendUntil!.TimeoutPayload!.Value.Clone();

        // 2. While waiting, operator changes project variable to point to Card B (which is already Done) and waitFor = Delivered!
        var mutatedScope = BuildScope(teamId, projects: new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>
        {
            ["app"] = new Dictionary<string, JsonElement>
            {
                ["targetCardId"] = JsonSerializer.SerializeToElement(cardB.Card.Id.ToString()),
                ["targetWait"] = JsonSerializer.SerializeToElement("Delivered"),
            },
        });

        // 3. Timeout resumes: MUST evaluate original Card A (timedOut=true), NEVER Card B!
        var resumed = await waitNode.RunAsync(BuildResolvedContext(teamId, rawInputs, mutatedScope, resumePayload: timeoutPayload), CancellationToken.None);
        resumed.Status.ShouldBe(NodeStatus.Success);
        resumed.Outputs["timedOut"].GetBoolean().ShouldBeTrue();
        resumed.Outputs["card"].GetProperty("id").GetGuid().ShouldBe(cardA.Card.Id);

        // 4. Legacy timeout payload without cardId/waitFor still falls back to inputs cleanly.
        var legacyPayload = JsonSerializer.SerializeToElement(new { timedOut = true, deadlineAt = DateTimeOffset.UtcNow.AddMinutes(5) });
        var legacyResumed = await waitNode.RunAsync(BuildResolvedContext(teamId, rawInputs, mutatedScope, resumePayload: legacyPayload), CancellationToken.None);
        legacyResumed.Status.ShouldBe(NodeStatus.Success);
        legacyResumed.Outputs["card"].GetProperty("id").GetGuid().ShouldBe(cardB.Card.Id);
        legacyResumed.Outputs["timedOut"].GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Board_nodes_reject_invalid_labels_elements_and_preserve_existing_labels_while_allowing_explicit_empty_clear()
    {
        await using var db = CreateDb();
        var boardService = new BoardService(db, new NoopNotifier(), new NoopPostCommit(), NullLogger<BoardService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);
        var card = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Labeled card",
            Labels = ["backend", "frontend"],
            SplitMode = "single",
        }, BoardActor.Workflow(), CancellationToken.None);

        var createNode = new BoardCreateCardNode(boardService);
        var updateNode = new BoardUpdateCardNode(boardService);
        var listNode = new BoardListCardsNode(boardService);

        object[] invalidLabelsInputs =
        [
            new[] { new { name = "backend" } },
            new object[] { "backend", 123 },
            new object[] { "backend", "   " },
            new { name = "backend" },
            42,
        ];

        foreach (var badLabels in invalidLabelsInputs)
        {
            (await createNode.RunAsync(BuildContext(teamId, new()
            {
                ["boardId"] = board.Id.ToString(),
                ["title"] = "Bad labels",
                ["labels"] = badLabels,
            }), CancellationToken.None)).Status.ShouldBe(NodeStatus.Failure);

            (await updateNode.RunAsync(BuildContext(teamId, new()
            {
                ["cardId"] = card.Card.Id.ToString(),
                ["labels"] = badLabels,
            }), CancellationToken.None)).Status.ShouldBe(NodeStatus.Failure);

            (await listNode.RunAsync(BuildContext(teamId, new()
            {
                ["boardId"] = board.Id.ToString(),
                ["labels"] = badLabels,
            }), CancellationToken.None)).Status.ShouldBe(NodeStatus.Failure);
        }

        // Original labels must remain completely intact after failed updates.
        var afterFailedUpdates = await boardService.GetCardAsync(teamId, card.Card.Id, CancellationToken.None);
        afterFailedUpdates!.Labels.ShouldBe(["backend", "frontend"]);

        // Explicit empty array [] still clears labels as intended.
        var cleared = await updateNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = card.Card.Id.ToString(),
            ["labels"] = Array.Empty<string>(),
        }), CancellationToken.None);
        cleared.Status.ShouldBe(NodeStatus.Success);
        (await boardService.GetCardAsync(teamId, card.Card.Id, CancellationToken.None))!.Labels.ShouldBeEmpty();
    }

    [Fact]
    public async Task Board_nodes_reject_comma_combined_enum_status_and_enforce_assignee_permission_and_active_lease_guard()
    {
        await using var db = CreateDb();
        var postCommit = new NoopPostCommit();
        var notifier = new NoopNotifier();
        var boardService = new BoardService(db, notifier, postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boardService, notifier, postCommit, NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var memberA = Guid.NewGuid();
        var memberB = Guid.NewGuid();
        var viewerId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.User.AddRange(
            new User { Id = memberA, Name = "Alice", Email = "a@example.com", PasswordHash = "x", CreatedDate = now, LastModifiedDate = now },
            new User { Id = memberB, Name = "Bob", Email = "b@example.com", PasswordHash = "x", CreatedDate = now, LastModifiedDate = now },
            new User { Id = viewerId, Name = "Vic", Email = "v@example.com", PasswordHash = "x", CreatedDate = now, LastModifiedDate = now });
        db.TeamMembership.AddRange(
            new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = memberA, Role = TeamRole.Member, CreatedDate = now, LastModifiedDate = now },
            new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = memberB, Role = TeamRole.Member, CreatedDate = now, LastModifiedDate = now },
            new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = viewerId, Role = TeamRole.Viewer, CreatedDate = now, LastModifiedDate = now });
        await db.SaveChangesAsync();

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, memberA, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, memberA, CancellationToken.None);

        // Comma-combined enum string "InProgress, PendingReview" must fail board.set_status (never bitwise-OR to Done).
        var card = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Enum guard card",
            AssigneeUserId = memberA,
        }, BoardActor.Workflow(), CancellationToken.None);
        var badStatus = await new BoardSetStatusNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = card.Card.Id.ToString(),
            ["status"] = "InProgress, PendingReview",
        }), CancellationToken.None);
        badStatus.Status.ShouldBe(NodeStatus.Failure);
        (await boardService.GetCardAsync(teamId, card.Card.Id, CancellationToken.None))!.Status.ShouldBe(BoardCardStatus.PendingDispatch);

        // Assigning Viewer via board.create_card and board.assign_card fails cleanly.
        var createViewer = await new BoardCreateCardNode(boardService).RunAsync(BuildContext(teamId, new()
        {
            ["boardId"] = board.Id.ToString(),
            ["title"] = "Viewer assigned",
            ["assigneeUserId"] = viewerId.ToString(),
        }), CancellationToken.None);
        createViewer.Status.ShouldBe(NodeStatus.Failure);

        var assignNode = new BoardAssignCardNode(boardService);
        var assignViewer = await assignNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = card.Card.Id.ToString(),
            ["assigneeUserId"] = viewerId.ToString(),
        }), CancellationToken.None);
        assignViewer.Status.ShouldBe(NodeStatus.Failure);

        // Reassigning while Alice holds an active lease fails cleanly through board.assign_card.
        var claim = await dispatch.ClaimLeaseAsync(teamId, memberA, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "worker-a",
            Scope = BoardDispatchScope.OwnerAssignedOnly,
        }, CancellationToken.None);
        claim.ShouldNotBeNull();

        var conflictAssign = await assignNode.RunAsync(BuildContext(teamId, new()
        {
            ["cardId"] = card.Card.Id.ToString(),
            ["assigneeUserId"] = memberB.ToString(),
        }), CancellationToken.None);
        conflictAssign.Status.ShouldBe(NodeStatus.Failure);
        conflictAssign.Error!.ShouldContain("active lease");
    }

    private sealed class AlwaysValidStandingCheck : ITeamStandingCheck
    {
        public bool WithinTokenLifetime() => true;
        public Task<bool> HoldsAsync(Guid teamId, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
