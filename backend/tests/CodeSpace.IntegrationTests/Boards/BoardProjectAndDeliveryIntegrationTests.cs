using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Core.Services.Boards;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;

namespace CodeSpace.IntegrationTests.Boards;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class BoardProjectAndDeliveryIntegrationTests
{
    private readonly PostgresFixture _fixture;

    public BoardProjectAndDeliveryIntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Migration_0269_supports_board_project_resolution_and_delivery_field_writeback()
    {
        var (teamId, ownerId, projectId, otherProjectId, repoId) = await SeedTeamProjectsAndRepoAsync();

        Guid boardWithDefaultId;
        Guid boardNoDefaultId;
        Guid inferredCardId;

        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var boards = scope.Resolve<IBoardService>();
            var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "ProjInt" }, ownerId, CancellationToken.None);

            var boardWithDefault = await boards.CreateBoardAsync(teamId, new CreateBoardInput
            {
                GroupId = group.Id,
                Name = "Default Project Board",
                ProjectId = projectId,
                DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
            }, ownerId, CancellationToken.None);
            boardWithDefaultId = boardWithDefault.Id;
            boardWithDefault.ProjectId.ShouldBe(projectId);
            boardWithDefault.ProjectSlug.ShouldNotBeNullOrWhiteSpace();
            boardWithDefault.ProjectName.ShouldBe("Alpha Project");

            var boardNoDefault = await boards.CreateBoardAsync(teamId, new CreateBoardInput
            {
                GroupId = group.Id,
                Name = "Open Board",
                DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
            }, ownerId, CancellationToken.None);
            boardNoDefaultId = boardNoDefault.Id;

            // Unique active project linked to repoId is inferred automatically
            var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardNoDefaultId,
                Title = "Infer project card",
                RepositoryId = repoId,
                SplitMode = "single",
            }, BoardActor.User(ownerId, "Owner"), CancellationToken.None);
            inferredCardId = created.Card.Id;
            created.Card.ProjectId.ShouldBe(projectId);
            created.Card.ProjectName.ShouldBe("Alpha Project");
            created.Card.RepositoryDefaultBranch.ShouldBe("develop");

            // Mismatched (otherProjectId, repoId) is rejected with Invalid
            var mismatchEx = await Should.ThrowAsync<BoardException>(() => boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = boardWithDefaultId,
                Title = "Mismatch card",
                ProjectId = otherProjectId,
                RepositoryId = repoId,
                SplitMode = "single",
            }, BoardActor.User(ownerId, "Owner"), CancellationToken.None));
            mismatchEx.Kind.ShouldBe(FailureKind.Invalid);
        }

        // Dispatch to an instance and complete with branchName + changedFilesCount
        var instance = await RegisterInstanceAsync(teamId, ownerId, repoId);
        Guid reqId;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = inferredCardId,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            reqId = dispatched.ExecutionRequestId;
        }

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(reqId, Guid.NewGuid(), AgentClaimModes.Auto));
            claimed.Error.ShouldBeNull();
            var lease = claimed.Lease.ShouldNotBeNull();
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-0269"))).Error.ShouldBeNull();
            var completed = await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                AgentRunStatus.Succeeded,
                JsonSerializer.SerializeToElement(new
                {
                    summary = "Implemented task",
                    outcome = "completed",
                    prUrl = $"https://github.com/acme/proj-{repoId:N}/pull/99",
                    branchName = "codespace/task-0269",
                    changedFilesCount = 5,
                })));
            completed.Error.ShouldBeNull();

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);
        }

        // Verify writeback persisted in DB and hydrated on read
        using (var scope = _fixture.BeginScope())
        {
            var hydrated = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, inferredCardId, CancellationToken.None)).ShouldNotBeNull();
            hydrated.Status.ShouldBe(BoardCardStatus.PendingReview);
            hydrated.ProducedBranch.ShouldBe("codespace/task-0269");
            hydrated.ChangedFilesCount.ShouldBe(5);
            hydrated.PrUrl.ShouldBe($"https://github.com/acme/proj-{repoId:N}/pull/99");
            hydrated.RepositoryDefaultBranch.ShouldBe("develop");

            // Negative changed_files_count must be rejected by DB CHECK constraint ck_board_card_changed_files_count
            var db = scope.Resolve<CodeSpaceDbContext>();
            await Should.ThrowAsync<PostgresException>(() =>
                db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE board_card SET changed_files_count = -1 WHERE id = {inferredCardId}"));
        }

        // Subsequent failed/released run carrying null/empty branchName and null changedFilesCount must NOT overwrite existing values
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            await scope.Resolve<IMediator>().Send(new ReturnBoardCardReviewCommand
            {
                CardId = inferredCardId,
                ExpectedAssignmentRevision = 1,
                ExpectedDeliveredAt = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, inferredCardId, CancellationToken.None))!.DeliveredAt,
                Reason = "Need polish",
            });
        }

        Guid reqId2;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = inferredCardId,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            reqId2 = dispatched.ExecutionRequestId;
        }

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(reqId2, Guid.NewGuid(), AgentClaimModes.Auto));
            var lease = claimed.Lease.ShouldNotBeNull();
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-0269-2"))).Error.ShouldBeNull();
            (await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                AgentRunStatus.Failed,
                JsonSerializer.SerializeToElement(new
                {
                    summary = "Blocked with empty branch",
                    outcome = "blocked",
                    branchName = "   ",
                })))).Error.ShouldBeNull();

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);

            var afterFailure = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, inferredCardId, CancellationToken.None)).ShouldNotBeNull();
            afterFailure.Status.ShouldBe(BoardCardStatus.PendingDispatch);
            afterFailure.ProducedBranch.ShouldBe("codespace/task-0269");
            afterFailure.ChangedFilesCount.ShouldBe(5);
        }

        // Round 3: failed run carrying a NEW non-blank branchName with null changedFilesCount must replace BOTH fields atomically (no mixed-round leakage)
        Guid reqId3;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = inferredCardId,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            reqId3 = dispatched.ExecutionRequestId;
        }

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(reqId3, Guid.NewGuid(), AgentClaimModes.Auto));
            var lease = claimed.Lease.ShouldNotBeNull();
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-0269-3"))).Error.ShouldBeNull();
            (await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                AgentRunStatus.Failed,
                JsonSerializer.SerializeToElement(new
                {
                    summary = "Blocked on new branch without file count",
                    outcome = "blocked",
                    branchName = "  codespace/wip-b  ",
                })))).Error.ShouldBeNull();

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);

            var afterNewBranchFailure = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, inferredCardId, CancellationToken.None)).ShouldNotBeNull();
            afterNewBranchFailure.Status.ShouldBe(BoardCardStatus.PendingDispatch);
            afterNewBranchFailure.ProducedBranch.ShouldBe("codespace/wip-b");
            afterNewBranchFailure.ChangedFilesCount.ShouldBeNull();
        }
    }

    [Fact]
    public async Task Blocked_zero_change_release_does_not_persist_produced_branch()
    {
        var (teamId, ownerId, projectId, _, repoId) = await SeedTeamProjectsAndRepoAsync();
        Guid cardId;

        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var boards = scope.Resolve<IBoardService>();
            var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "BlockedZero" }, ownerId, CancellationToken.None);
            var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput
            {
                GroupId = group.Id,
                Name = "Blocked Zero Board",
                ProjectId = projectId,
                DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
            }, ownerId, CancellationToken.None);

            var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = board.Id,
                Title = "Blocked empty card",
                RepositoryId = repoId,
                SplitMode = "single",
            }, BoardActor.User(ownerId, "Owner"), CancellationToken.None);
            cardId = created.Card.Id;
        }

        var instance = await RegisterInstanceAsync(teamId, ownerId, repoId);

        // Round 1: fresh card ends blocked with branchName + changedFilesCount = 0 -> must keep both fields null
        Guid reqId1;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardId,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            reqId1 = dispatched.ExecutionRequestId;
        }

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(reqId1, Guid.NewGuid(), AgentClaimModes.Auto));
            var lease = claimed.Lease.ShouldNotBeNull();
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-blocked-0"))).Error.ShouldBeNull();
            (await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                AgentRunStatus.Failed,
                JsonSerializer.SerializeToElement(new
                {
                    summary = "Blocked with zero changes",
                    outcome = "blocked",
                    branchName = "codespace/blocked-empty",
                    changedFilesCount = 0,
                })))).Error.ShouldBeNull();

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);

            var afterFreshBlocked = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, cardId, CancellationToken.None)).ShouldNotBeNull();
            afterFreshBlocked.Status.ShouldBe(BoardCardStatus.PendingDispatch);
            afterFreshBlocked.ProducedBranch.ShouldBeNull();
            afterFreshBlocked.ChangedFilesCount.ShouldBeNull();
        }

        // Round 2: card ends needs_input with real branch + changedFilesCount = 1 -> persists both
        Guid reqId2;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardId,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            reqId2 = dispatched.ExecutionRequestId;
        }

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(reqId2, Guid.NewGuid(), AgentClaimModes.Auto));
            var lease = claimed.Lease.ShouldNotBeNull();
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-needs-input-1"))).Error.ShouldBeNull();
            (await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                AgentRunStatus.Failed,
                JsonSerializer.SerializeToElement(new
                {
                    summary = "Needs input after pushing one file",
                    outcome = "needs_input",
                    branchName = "codespace/valid-wip",
                    changedFilesCount = 1,
                })))).Error.ShouldBeNull();

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);

            var afterValid = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, cardId, CancellationToken.None)).ShouldNotBeNull();
            afterValid.Status.ShouldBe(BoardCardStatus.PendingDispatch);
            afterValid.ProducedBranch.ShouldBe("codespace/valid-wip");
            afterValid.ChangedFilesCount.ShouldBe(1);
        }

        // Round 3: subsequent blocked run with changedFilesCount = 0 must NOT overwrite existing valid branch/count
        Guid reqId3;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardId,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            reqId3 = dispatched.ExecutionRequestId;
        }

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(reqId3, Guid.NewGuid(), AgentClaimModes.Auto));
            var lease = claimed.Lease.ShouldNotBeNull();
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-blocked-0-retry"))).Error.ShouldBeNull();
            (await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                AgentRunStatus.Failed,
                JsonSerializer.SerializeToElement(new
                {
                    summary = "Blocked retry with zero changes",
                    outcome = "blocked",
                    branchName = "codespace/blocked-empty",
                    changedFilesCount = 0,
                })))).Error.ShouldBeNull();

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);

            var afterRetryBlocked = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, cardId, CancellationToken.None)).ShouldNotBeNull();
            afterRetryBlocked.Status.ShouldBe(BoardCardStatus.PendingDispatch);
            afterRetryBlocked.ProducedBranch.ShouldBe("codespace/valid-wip");
            afterRetryBlocked.ChangedFilesCount.ShouldBe(1);
        }
    }

    [Fact]
    public async Task Delivered_event_updates_branch_and_count_atomically_and_ignores_zero_change_branch()
    {
        var (teamId, ownerId, projectId, _, repoId) = await SeedTeamProjectsAndRepoAsync();
        Guid cardId;

        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var boards = scope.Resolve<IBoardService>();
            var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "DeliveredAtomic" }, ownerId, CancellationToken.None);
            var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput
            {
                GroupId = group.Id,
                Name = "Delivered Atomic Board",
                ProjectId = projectId,
                DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
            }, ownerId, CancellationToken.None);

            var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
            {
                BoardId = board.Id,
                Title = "Delivered atomic card",
                RepositoryId = repoId,
                SplitMode = "single",
            }, BoardActor.User(ownerId, "Owner"), CancellationToken.None);
            cardId = created.Card.Id;
        }

        var instance = await RegisterInstanceAsync(teamId, ownerId, repoId);

        // Round 1: delivered with branch + changedFilesCount = 0 -> must NOT persist produced_branch or 0
        Guid reqId1;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardId,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            reqId1 = dispatched.ExecutionRequestId;
        }

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(reqId1, Guid.NewGuid(), AgentClaimModes.Auto));
            var lease = claimed.Lease.ShouldNotBeNull();
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-del-0"))).Error.ShouldBeNull();
            (await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                AgentRunStatus.Succeeded,
                JsonSerializer.SerializeToElement(new
                {
                    summary = "Delivered with zero changes",
                    outcome = "completed",
                    branchName = "codespace/empty-delivered",
                    changedFilesCount = 0,
                })))).Error.ShouldBeNull();

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);

            var afterZeroDelivered = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, cardId, CancellationToken.None)).ShouldNotBeNull();
            afterZeroDelivered.Status.ShouldBe(BoardCardStatus.PendingReview);
            afterZeroDelivered.ProducedBranch.ShouldBeNull();
            afterZeroDelivered.ChangedFilesCount.ShouldBeNull();
        }

        // Round 2: return review, deliver valid branch with changedFilesCount = 3
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var current = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, cardId, CancellationToken.None))!;
            await scope.Resolve<IMediator>().Send(new ReturnBoardCardReviewCommand
            {
                CardId = cardId,
                ExpectedAssignmentRevision = 1,
                ExpectedDeliveredAt = current.DeliveredAt,
                Reason = "Add changes",
            });
        }

        Guid reqId2;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardId,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            reqId2 = dispatched.ExecutionRequestId;
        }

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(reqId2, Guid.NewGuid(), AgentClaimModes.Auto));
            var lease = claimed.Lease.ShouldNotBeNull();
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-del-3"))).Error.ShouldBeNull();
            (await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                AgentRunStatus.Succeeded,
                JsonSerializer.SerializeToElement(new
                {
                    summary = "Delivered three files",
                    outcome = "completed",
                    branchName = "codespace/round-two",
                    changedFilesCount = 3,
                })))).Error.ShouldBeNull();

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);

            var afterRoundTwo = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, cardId, CancellationToken.None)).ShouldNotBeNull();
            afterRoundTwo.ProducedBranch.ShouldBe("codespace/round-two");
            afterRoundTwo.ChangedFilesCount.ShouldBe(3);
        }

        // Round 3: return review, deliver NEW branch with null changedFilesCount -> must clear stale count 3 to null atomically
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var current = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, cardId, CancellationToken.None))!;
            await scope.Resolve<IMediator>().Send(new ReturnBoardCardReviewCommand
            {
                CardId = cardId,
                ExpectedAssignmentRevision = 2,
                ExpectedDeliveredAt = current.DeliveredAt,
                Reason = "Rework on new branch",
            });
        }

        Guid reqId3;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardId,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            reqId3 = dispatched.ExecutionRequestId;
        }

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(reqId3, Guid.NewGuid(), AgentClaimModes.Auto));
            var lease = claimed.Lease.ShouldNotBeNull();
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-del-null"))).Error.ShouldBeNull();
            (await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                AgentRunStatus.Succeeded,
                JsonSerializer.SerializeToElement(new
                {
                    summary = "Delivered new branch without file count",
                    outcome = "completed",
                    branchName = "codespace/round-three",
                })))).Error.ShouldBeNull();

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);

            var afterRoundThree = (await scope.Resolve<IBoardService>().GetCardAsync(teamId, cardId, CancellationToken.None)).ShouldNotBeNull();
            afterRoundThree.ProducedBranch.ShouldBe("codespace/round-three");
            afterRoundThree.ChangedFilesCount.ShouldBeNull();
        }
    }

    private async Task<(Guid TeamId, Guid OwnerId, Guid ProjectId, Guid OtherProjectId, Guid RepoId)> SeedTeamProjectsAndRepoAsync()
    {
        var teamId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var otherProjectId = Guid.NewGuid();
        var providerInstanceId = Guid.NewGuid();
        var repoId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        db.User.Add(new User
        {
            Id = ownerId,
            Email = $"proj-0269-{ownerId:N}@example.test",
            Name = "Owner",
            CreatedBy = ownerId,
            LastModifiedBy = ownerId,
        });
        db.Team.Add(new Team
        {
            Id = teamId,
            Slug = $"proj-0269-{teamId:N}",
            Name = "Project 0269 Team",
            CreatedBy = ownerId,
            LastModifiedBy = ownerId,
        });
        db.TeamMembership.Add(new TeamMembership
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            UserId = ownerId,
            Role = TeamRole.Owner,
        });
        db.Project.Add(new Project
        {
            Id = projectId,
            TeamId = teamId,
            Slug = $"alpha-{projectId:N}"[..24],
            Name = "Alpha Project",
            CreatedDate = now,
            CreatedBy = ownerId,
            LastModifiedDate = now,
            LastModifiedBy = ownerId,
        });
        db.Project.Add(new Project
        {
            Id = otherProjectId,
            TeamId = teamId,
            Slug = $"beta-{otherProjectId:N}"[..24],
            Name = "Beta Project",
            CreatedDate = now,
            CreatedBy = ownerId,
            LastModifiedDate = now,
            LastModifiedBy = ownerId,
        });
        db.ProviderInstance.Add(new ProviderInstance
        {
            Id = providerInstanceId,
            TeamId = teamId,
            Provider = ProviderKind.GitHub,
            DisplayName = "github-0269",
            BaseUrl = "https://github.com",
            CreatedBy = ownerId,
            LastModifiedBy = ownerId,
        });
        db.Repository.Add(new Repository
        {
            Id = repoId,
            TeamId = teamId,
            ProviderInstanceId = providerInstanceId,
            ExternalId = $"ext-{repoId:N}",
            NamespacePath = "acme",
            FullPath = $"acme/proj-{repoId:N}",
            Name = "proj-repo",
            DefaultBranch = "develop",
            WebUrl = $"https://github.com/acme/proj-{repoId:N}",
            CreatedBy = ownerId,
            LastModifiedBy = ownerId,
        });
        db.ProjectRepository.Add(new ProjectRepository
        {
            TeamId = teamId,
            ProjectId = projectId,
            RepositoryId = repoId,
            CreatedDate = now,
            CreatedBy = ownerId,
            LastModifiedDate = now,
            LastModifiedBy = ownerId,
        });
        await db.SaveChangesAsync();
        return (teamId, ownerId, projectId, otherProjectId, repoId);
    }

    private async Task<AuthenticatedAgentInstance> RegisterInstanceAsync(Guid teamId, Guid ownerId, Guid repoId)
    {
        using var scope = _fixture.BeginScopeAs(ownerId, teamId);
        var mediator = scope.Resolve<IMediator>();
        var binding = await mediator.Send(new RegisterAgentInstanceCommand
        {
            HostAppId = "codex",
            HostAppName = "Codex",
            BindingKey = $"binding-{Guid.NewGuid():N}",
            Os = "linux",
            Harness = "codex-cli",
            RepositoryIds = [repoId],
            AutoAcceptEnabled = true,
        });
        await mediator.Send(new ReplaceAgentInstanceGrantsCommand(binding.InstanceId, 1, [repoId]));
        return (await scope.Resolve<IAgentInstanceAuthVerifier>().VerifyTokenAsync(binding.RawToken!, CancellationToken.None))
            .ShouldNotBeNull();
    }
}
