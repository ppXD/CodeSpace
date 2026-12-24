using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Authority;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.IntegrationTests.Workflows.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Commands.Workflows;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using CodeSpace.Messages.Workflows;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Boards;

public sealed partial class BoardWp5DispatchIntegrationFlowTests
{
    [Fact]
    public async Task Close_dispatch_rejects_cross_card_execution_request_id_and_preserves_other_card()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var cardA = await CreateCardAsync(teamId, ownerId, boardId, "Card A", ["backend"], ownerId);
        var cardB = await CreateCardAsync(teamId, ownerId, boardId, "Card B", ["backend"], ownerId);

        DispatchBoardCardResult dispatchA;
        DispatchBoardCardResult dispatchB;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var mediator = scope.Resolve<IMediator>();
            dispatchA = await mediator.Send(new DispatchBoardCardCommand
            {
                CardId = cardA.Id,
                TargetMode = "Member",
                TargetUserId = ownerId,
            });
            dispatchB = await mediator.Send(new DispatchBoardCardCommand
            {
                CardId = cardB.Id,
                TargetMode = "Member",
                TargetUserId = ownerId,
            });
        }

        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var ex = await Should.ThrowAsync<BoardException>(() => scope.Resolve<IMediator>().Send(
                new CloseBoardCardDispatchCommand
                {
                    CardId = cardA.Id,
                    ExecutionRequestId = dispatchB.ExecutionRequestId,
                    Reason = "CrossCardAttempt",
                    ReturnToPending = true,
                }));
            ex.Kind.ShouldBe(FailureKind.Conflict);
        }

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            (await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == cardA.Id))
                .CurrentExecutionRequestId.ShouldBe(dispatchA.ExecutionRequestId);
            (await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == cardB.Id))
                .CurrentExecutionRequestId.ShouldBe(dispatchB.ExecutionRequestId);
            (await db.AgentDispatchBoardAssignment.AsNoTracking().SingleAsync(a => a.ExecutionRequestId == dispatchB.ExecutionRequestId))
                .ClosedAt.ShouldBeNull();
        }
    }

    [Fact]
    public async Task Close_dispatch_clears_agent_run_on_return_to_pending_and_blocks_inprogress_non_delivery_keep()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var cardReturn = await CreateCardAsync(teamId, ownerId, boardId, "Return Card", ["backend"], ownerId);
        var cardKeep = await CreateCardAsync(teamId, ownerId, boardId, "Keep Card", ["backend"], ownerId);

        Guid reqReturn;
        Guid runReturn;
        Guid reqKeep;
        Guid runKeep;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var mediator = scope.Resolve<IMediator>();
            var r1 = await mediator.Send(new DispatchBoardCardCommand
            {
                CardId = cardReturn.Id,
                TargetMode = "Builtin",
                Harness = "codex-cli",
            });
            var r2 = await mediator.Send(new DispatchBoardCardCommand
            {
                CardId = cardKeep.Id,
                TargetMode = "Builtin",
                Harness = "codex-cli",
            });
            reqReturn = r1.ExecutionRequestId;
            runReturn = r1.AgentRunId.ShouldNotBeNull();
            reqKeep = r2.ExecutionRequestId;
            runKeep = r2.AgentRunId.ShouldNotBeNull();
        }

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            await db.AgentRun.Where(r => r.Id == runReturn || r.Id == runKeep)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, AgentRunStatus.Failed));
            await db.BoardCard.Where(c => c.Id == cardKeep.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, BoardCardStatus.InProgress));
        }

        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var lifecycle = scope.Resolve<BoardDispatchLifecycleService>();
            var blocked = await lifecycle.CloseAsync(
                new CloseBoardDispatchCommand(teamId, reqKeep, "KeepFailedInProgress", ReturnToPending: false, ExpectedCardId: cardKeep.Id),
                CancellationToken.None);
            blocked.Error.ShouldBe("Conflict");

            var closed = await lifecycle.CloseAsync(
                new CloseBoardDispatchCommand(teamId, reqReturn, "ResetFailed", ReturnToPending: true, ExpectedCardId: cardReturn.Id),
                CancellationToken.None);
            closed.Error.ShouldBeNull();

            var moved = await scope.Resolve<IBoardService>().SetCardStatusAsync(
                teamId,
                cardReturn.Id,
                BoardCardStatus.PendingReview,
                "Manual move after reset",
                BoardActor.User(ownerId, "Owner"),
                CancellationToken.None);
            moved.Card.CurrentAgentRunId.ShouldBeNull();
            moved.Card.Status.ShouldBe(BoardCardStatus.PendingReview);
        }
    }

    [Fact]
    public async Task Workflow_inline_builtin_dispatch_uses_workflow_authority_without_http_user()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        Guid workflowId;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            workflowId = await scope.Resolve<IMediator>().Send(new CreateWorkflowCommand
            {
                Name = $"inline-builtin-{Guid.NewGuid():N}",
                Definition = WorkflowsTestSeed.MinimalDefinition(),
                Activations = [],
                Enabled = true,
            });
        }

        var workflowRunId = await WorkflowsTestSeed.SeedAdmittedManualRunAsync(_fixture, workflowId, teamId);
        Guid agentRunId;
        using (var scope = _fixture.BeginScope())
        {
            var node = new BoardCreateCardNode(scope.Resolve<IBoardService>(), scope.Resolve<IBoardCardDispatchService>());
            var result = await node.RunAsync(BuildWorkflowNodeContext(teamId, workflowRunId, new Dictionary<string, object?>
            {
                ["boardId"] = boardId,
                ["title"] = "Inline workflow builtin",
                ["splitMode"] = "single",
                ["dispatchMode"] = "Builtin",
                ["harness"] = "codex-cli",
            }), CancellationToken.None);
            result.Status.ShouldBe(NodeStatus.Success, result.Error);
            agentRunId = result.Outputs!["agentRunId"].GetGuid();
        }

        using (var scope = _fixture.BeginScope())
        {
            await scope.Resolve<ExecutionAuthorityService>().EnsureAgentActionAsync(agentRunId, teamId, CancellationToken.None);
            var db = scope.Resolve<CodeSpaceDbContext>();
            var run = await db.AgentRun.AsNoTracking().SingleAsync(r => r.Id == agentRunId);
            run.AgentDefinitionId.ShouldBeNull();
            run.WorkflowRunId.ShouldBeNull();
        }
    }

    [Fact]
    public async Task Create_and_dispatch_cards_deduplicates_full_retry_and_tops_up_partial_split()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var sourceId = $"src-{Guid.NewGuid():N}";

        using var scope = _fixture.BeginScopeAs(ownerId, teamId);
        var dispatchService = scope.Resolve<IBoardCardDispatchService>();
        var actor = BoardActor.User(ownerId, "Owner");
        var dispatchInput = new DispatchBoardCardInput { TargetMode = "Member", TargetUserId = ownerId };

        var first = await dispatchService.CreateAndDispatchCardsAsync(
            teamId,
            new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Split item",
                Labels = ["backend"],
                SplitMode = "by_label",
                SourceType = "webhook",
                SourceId = sourceId,
            },
            dispatchInput,
            actor,
            CancellationToken.None);
        first.Created.Deduplicated.ShouldBeFalse();
        first.Dispatches.Count.ShouldBe(1);
        var originalReqId = first.Dispatches[0].ExecutionRequestId;

        // Full retry returns deduplicated card and preserves existing dispatch without 409.
        var retry = await dispatchService.CreateAndDispatchCardsAsync(
            teamId,
            new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Split item",
                Labels = ["backend"],
                SplitMode = "by_label",
                SourceType = "webhook",
                SourceId = sourceId,
            },
            dispatchInput,
            actor,
            CancellationToken.None);
        retry.Created.Deduplicated.ShouldBeTrue();
        retry.Dispatches.ShouldHaveSingleItem().ExecutionRequestId.ShouldBe(originalReqId);

        // Partial top-up keeps the existing backend card's dispatch and dispatches only the new frontend card.
        var topUp = await dispatchService.CreateAndDispatchCardsAsync(
            teamId,
            new CreateBoardCardInput
            {
                BoardId = boardId,
                Title = "Split item",
                Labels = ["backend", "frontend"],
                SplitMode = "by_label",
                SourceType = "webhook",
                SourceId = sourceId,
            },
            dispatchInput,
            actor,
            CancellationToken.None);
        topUp.Created.Cards.Count.ShouldBe(2);
        topUp.Dispatches.Count.ShouldBe(2);
        topUp.Dispatches.Single(d => d.Card.Id == first.Created.Card.Id).ExecutionRequestId.ShouldBe(originalReqId);
        topUp.Dispatches.Single(d => d.Card.Id != first.Created.Card.Id).ExecutionRequestId.ShouldNotBe(originalReqId);
    }

    [Fact]
    public async Task Create_and_dispatch_explicit_request_replays_member_dispatch_and_rejects_conflict_or_archived_card()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.ExternalConfirm);
        var requestId = Guid.NewGuid();
        var actor = BoardActor.User(ownerId, "Owner");
        var createInput = new CreateBoardCardInput
        {
            BoardId = boardId,
            Title = "Explicit replay card",
            Labels = ["backend"],
        };
        var dispatchInput = new DispatchBoardCardInput
        {
            TargetMode = "Member",
            TargetUserId = ownerId,
            ExecutionRequestId = requestId,
        };

        Guid cardId;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatchService = scope.Resolve<IBoardCardDispatchService>();

            var first = await dispatchService.CreateAndDispatchCardsAsync(teamId, createInput, dispatchInput, actor, CancellationToken.None);
            first.Created.Deduplicated.ShouldBeFalse();
            var dispatch = first.Dispatches.ShouldHaveSingleItem();
            dispatch.ExecutionRequestId.ShouldBe(requestId);
            cardId = dispatch.Card.Id;

            // Same explicit key + same parameters replays through the normal lifecycle path: the existing
            // card and dispatch are returned instead of creating a second card or failing with 409.
            var retry = await dispatchService.CreateAndDispatchCardsAsync(teamId, createInput, dispatchInput, actor, CancellationToken.None);
            retry.Created.Deduplicated.ShouldBeTrue();
            retry.Created.Card.Id.ShouldBe(cardId);
            var replayed = retry.Dispatches.ShouldHaveSingleItem();
            replayed.ExecutionRequestId.ShouldBe(requestId);
            replayed.Card.Id.ShouldBe(cardId);

            // Same key with different dispatch parameters must conflict.
            var dispatchConflict = await Should.ThrowAsync<BoardException>(() => dispatchService.CreateAndDispatchCardsAsync(
                teamId,
                createInput,
                new DispatchBoardCardInput
                {
                    TargetMode = "Member",
                    TargetUserId = ownerId,
                    ExecutionRequestId = requestId,
                    CommitSha = "abcdef1",
                },
                actor,
                CancellationToken.None));
            dispatchConflict.Kind.ShouldBe(FailureKind.Conflict);

            // Same key with different card parameters must conflict as well.
            var createConflict = await Should.ThrowAsync<BoardException>(() => dispatchService.CreateAndDispatchCardsAsync(
                teamId,
                new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = "Explicit replay card renamed",
                    Labels = ["backend"],
                },
                dispatchInput,
                actor,
                CancellationToken.None));
            createConflict.Kind.ShouldBe(FailureKind.Conflict);

            // Replaying an explicit executionRequestId with multi-label by_label split returns an explicit
            // Invalid error instead of a misleading title-mismatch 409.
            var splitReplayError = await Should.ThrowAsync<BoardException>(() => dispatchService.CreateAndDispatchCardsAsync(
                teamId,
                new CreateBoardCardInput
                {
                    BoardId = boardId,
                    Title = "Explicit replay card",
                    Labels = ["backend", "frontend"],
                    SplitMode = "by_label",
                },
                dispatchInput,
                actor,
                CancellationToken.None));
            splitReplayError.Kind.ShouldBe(FailureKind.Invalid);
            splitReplayError.Message.ShouldContain("splitMode='single'");
        }

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            (await db.BoardCard.AsNoTracking().CountAsync(c => c.BoardId == boardId)).ShouldBe(1);
            (await db.AgentDispatchBoardAssignment.AsNoTracking().CountAsync(a => a.ExecutionRequestId == requestId)).ShouldBe(1);
        }

        // Archiving closes the unclaimed WP5 dispatch; replaying the key against the archived card conflicts.
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            await scope.Resolve<IBoardService>().ArchiveCardAsync(teamId, cardId, "Archived for replay test", actor, CancellationToken.None);
        }

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var assignment = await db.AgentDispatchBoardAssignment.AsNoTracking().SingleAsync(a => a.ExecutionRequestId == requestId);
            assignment.ClosedAt.ShouldNotBeNull();
            assignment.CloseReason.ShouldBe("Archived");
        }

        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var archived = await Should.ThrowAsync<BoardException>(() => scope.Resolve<IBoardCardDispatchService>()
                .CreateAndDispatchCardsAsync(teamId, createInput, dispatchInput, actor, CancellationToken.None));
            archived.Kind.ShouldBe(FailureKind.Conflict);
        }
    }

    [Fact]
    public async Task Create_and_dispatch_explicit_request_replays_builtin_dispatch_after_runtime_writes_back_harness_and_model()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.ExternalConfirm);
        var requestId = Guid.NewGuid();
        var actor = BoardActor.User(ownerId, "Owner");
        var createInput = new CreateBoardCardInput
        {
            BoardId = boardId,
            Title = "Builtin replay card",
            Labels = ["backend"],
        };
        var dispatchInput = new DispatchBoardCardInput
        {
            TargetMode = "Builtin",
            ExecutionRequestId = requestId,
            Harness = "claude-code",
            Model = "claude-sonnet-4",
        };

        Guid cardId;
        Guid runId;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatchService = scope.Resolve<IBoardCardDispatchService>();
            var first = await dispatchService.CreateAndDispatchCardsAsync(teamId, createInput, dispatchInput, actor, CancellationToken.None);
            first.Created.Deduplicated.ShouldBeFalse();
            var dispatch = first.Dispatches.ShouldHaveSingleItem();
            dispatch.DispatchMode.ShouldBe("Builtin");
            dispatch.ExecutionRequestId.ShouldBe(requestId);
            dispatch.AgentRunId.ShouldNotBeNull();
            cardId = dispatch.Card.Id;
            runId = dispatch.AgentRunId!.Value;
        }

        // Simulate the runner resolving harness/model at runtime and writing them back to agent_run.
        // Those runtime values are not parameters of the original request and must not break replay.
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var run = await db.AgentRun.SingleAsync(r => r.Id == runId);
            run.Harness = "runtime-harness";
            var task = JsonSerializer.Deserialize<AgentTask>(run.TaskJson, AgentJson.Options)!;
            run.TaskJson = JsonSerializer.Serialize(task with { Model = "resolved-model" }, AgentJson.Options);
            await db.SaveChangesAsync();
        }

        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatchService = scope.Resolve<IBoardCardDispatchService>();
            var retry = await dispatchService.CreateAndDispatchCardsAsync(teamId, createInput, dispatchInput, actor, CancellationToken.None);
            retry.Created.Deduplicated.ShouldBeTrue();
            retry.Created.Card.Id.ShouldBe(cardId);
            var replayed = retry.Dispatches.ShouldHaveSingleItem();
            replayed.ExecutionRequestId.ShouldBe(requestId);
            replayed.AgentRunId.ShouldBe(runId);

            // The request parameters are the immutable fingerprint; changing them must conflict.
            var conflict = await Should.ThrowAsync<BoardException>(() => dispatchService.CreateAndDispatchCardsAsync(
                teamId,
                createInput,
                new DispatchBoardCardInput
                {
                    TargetMode = "Builtin",
                    ExecutionRequestId = requestId,
                    Harness = "claude-code",
                    Model = "claude-opus-4",
                },
                actor,
                CancellationToken.None));
            conflict.Kind.ShouldBe(FailureKind.Conflict);
        }

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            (await db.AgentRun.AsNoTracking().CountAsync(r => r.TeamId == teamId)).ShouldBe(1);
            (await db.AgentRunDispatch.AsNoTracking().CountAsync(d => d.ExecutionRequestId == requestId)).ShouldBe(1);
        }
    }
}
