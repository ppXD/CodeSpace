using System.Collections.Concurrent;
using System.Text.Json;
using Autofac;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Dispatch.BoardEvents;
using CodeSpace.Core.Services.Agents.Dispatch.Ports;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Jobs;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Reconciliation;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.IntegrationTests.Infrastructure.Jobs;
using CodeSpace.IntegrationTests.Workflows.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Commands.Workflows;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.IntegrationTests.Boards;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed partial class BoardWp5DispatchIntegrationFlowTests : IClassFixture<PerClassJobClientReset>
{
    private readonly PostgresFixture _fixture;

    public BoardWp5DispatchIntegrationFlowTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Legacy_claim_excludes_wp5_card_and_wp5_dispatch_rejects_active_legacy_lease()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var cardWp5 = await CreateCardAsync(teamId, ownerId, boardId, "WP5 Managed Card", ["backend"], ownerId);
        var cardLegacy = await CreateCardAsync(teamId, ownerId, boardId, "Legacy Leased Card", ["backend"], ownerId);

        // 1. 通过正式业务命令派工 cardWp5
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardWp5.Id,
                TargetMode = AgentDispatchTargetModes.Member,
                TargetUserId = ownerId,
                DispatchTimeoutSeconds = 600,
            });
            dispatched.Card.DispatchManaged.ShouldBeTrue();
            dispatched.Card.CurrentExecutionRequestId.ShouldBe(dispatched.ExecutionRequestId);
            dispatched.AssignmentRevision.ShouldBe(1);
        }

        // 2. 旧看板租约领取入口（Postgres SQL FOR UPDATE SKIP LOCKED）必须跳过 WP5 托管卡片，只领普通卡片
        Guid legacyLeaseId;
        string legacyLeaseToken;
        using (var scope = _fixture.BeginScope())
        {
            var legacyDispatch = scope.Resolve<IBoardDispatchService>();
            var claim1 = await legacyDispatch.ClaimLeaseAsync(teamId, ownerId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "legacy-worker-1",
                Labels = ["backend"],
                BoardIds = [boardId],
                Scope = BoardDispatchScope.OwnerAssignedOnly,
            }, CancellationToken.None);
            claim1.ShouldNotBeNull();
            claim1.Card.Id.ShouldBe(cardLegacy.Id);
            legacyLeaseId = claim1.Lease.Id;
            legacyLeaseToken = claim1.LeaseToken;

            // 第二次旧领取必须返回 null，不得领取 cardWp5
            var claim2 = await legacyDispatch.ClaimLeaseAsync(teamId, ownerId, new ClaimBoardCardLeaseInput
            {
                ClientInstanceId = "legacy-worker-2",
                Labels = ["backend"],
                BoardIds = [boardId],
                Scope = BoardDispatchScope.OwnerAssignedOnly,
            }, CancellationToken.None);
            claim2.ShouldBeNull();
        }

        // 3. 对持有旧租约的 cardLegacy 发起 WP5 派工必须被拒绝（Busy -> Conflict）
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var ex = await Should.ThrowAsync<BoardException>(() =>
                scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
                {
                    CardId = cardLegacy.Id,
                    TargetMode = AgentDispatchTargetModes.Member,
                    TargetUserId = ownerId,
                }));
            ex.Kind.ShouldBe(FailureKind.Conflict);
        }

        // 4. 对活跃 WP5 派工的 cardWp5 调用非 WP5 AssignCardAsync 必须被拒绝
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var ex = await Should.ThrowAsync<BoardException>(() =>
                scope.Resolve<IBoardService>().AssignCardAsync(teamId, cardWp5.Id, null, BoardActor.User(ownerId, "Owner"), CancellationToken.None));
            ex.Kind.ShouldBe(FailureKind.Conflict);
        }

        // 5. 普通卡片旧交付路径不受影响
        using (var scope = _fixture.BeginScope())
        {
            var delivered = await scope.Resolve<IBoardDispatchService>().DeliverLeaseAsync(
                teamId, ownerId, legacyLeaseId,
                new DeliverBoardCardLeaseInput { LeaseToken = legacyLeaseToken, Summary = "Legacy OK" },
                CancellationToken.None);
            delivered.Card.Status.ShouldBe(BoardCardStatus.Done);
        }
    }

    [Fact]
    public async Task Business_dispatch_and_close_commands_enforce_idempotent_deadline_rollback_safety_and_post_commit_push()
    {
        var (teamId, ownerId, boardId, repoId) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.ExternalConfirm);
        var instance = await RegisterInstanceAsync(teamId, ownerId, repoId, ["backend"]);
        var card = await CreateCardAsync(teamId, ownerId, boardId, "Dispatch Flow Card", ["backend"], null, repoId);

        var pushes = new ConcurrentQueue<WsEnvelope>();
        using var connScope = _fixture.BeginScope();
        var registry = connScope.Resolve<IAgentInstanceConnectionRegistry>();
        using var reg = registry.Register(instance.AgentInstanceId, (env, _) =>
        {
            pushes.Enqueue(env);
            return Task.CompletedTask;
        }, () => { });

        // 1. 事务回滚不得遗留孤立派工，也不得提前推送 WorkAvailable
        var rolledBackRequestId = Guid.NewGuid();
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var postCommit = scope.Resolve<IPostCommitActions>();
            var dispatchSvc = scope.Resolve<IBoardCardDispatchService>();
            var checkpoint = postCommit.CreateCheckpoint();
            await using (var tx = await ScopedTransaction.OwnOrJoinAsync(db.Database, CancellationToken.None))
            {
                var dispatchedInTx = await dispatchSvc.DispatchCardAsync(teamId, card.Id, new DispatchBoardCardInput
                {
                    TargetMode = AgentDispatchTargetModes.Instance,
                    TargetAgentInstanceId = instance.AgentInstanceId,
                    ExecutionRequestId = rolledBackRequestId,
                    DispatchTimeoutSeconds = 600,
                }, BoardActor.User(ownerId, "Owner"), CancellationToken.None);
                dispatchedInTx.ExecutionRequestId.ShouldBe(rolledBackRequestId);
                // 提交前绝对没有推送 WorkAvailable
                pushes.ShouldBeEmpty();
                // 模拟业务异常回滚
                postCommit.RollbackTo(checkpoint);
            }
        }
        pushes.ShouldBeEmpty();
        using (var verifyScope = _fixture.BeginScope())
        {
            var db = verifyScope.Resolve<CodeSpaceDbContext>();
            var refreshed = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == card.Id);
            refreshed.CurrentExecutionRequestId.ShouldBeNull();
            refreshed.DispatchManaged.ShouldBeFalse();
        }

        // 2. 通过正式 MediatR 命令提交派工：提交后才推送 WorkAvailable，且同请求号重试不延长截止时间
        var requestId = Guid.NewGuid();
        DateTimeOffset originalDeadline;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var first = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = card.Id,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                ExecutionRequestId = requestId,
                DispatchTimeoutSeconds = 300,
                CommitSha = "0123456789abcdef0123456789abcdef01234567",
                AcceptanceCriteria = "Unit & integration tests green",
            });
            originalDeadline = first.DispatchDeadlineAt;
            first.AssignmentRevision.ShouldBe(1);
            first.CommitSha.ShouldBe("0123456789abcdef0123456789abcdef01234567");
            first.AcceptanceCriteria.ShouldBe("Unit & integration tests green");
        }
        pushes.Count.ShouldBe(1);

        await Task.Delay(50);
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var retry = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = card.Id,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                ExecutionRequestId = requestId,
                DispatchTimeoutSeconds = 900,
                CommitSha = "0123456789abcdef0123456789abcdef01234567",
                AcceptanceCriteria = "Unit & integration tests green",
            });
            retry.ExecutionRequestId.ShouldBe(requestId);
            retry.AssignmentRevision.ShouldBe(1);
            retry.DispatchDeadlineAt.ShouldBe(originalDeadline);
        }

        // 3. 关闭未认领派工后，显式重派递增 assignmentRevision = 2
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var closed = await scope.Resolve<IMediator>().Send(new CloseBoardCardDispatchCommand
            {
                CardId = card.Id,
                Reason = "ManualReassign",
                ReturnToPending = true,
            });
            closed.ExecutionRequestId.ShouldBe(requestId);
            closed.Card.CurrentExecutionRequestId.ShouldBeNull();
            closed.Card.Status.ShouldBe(BoardCardStatus.PendingDispatch);
        }

        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var redispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = card.Id,
                TargetMode = AgentDispatchTargetModes.Member,
                TargetUserId = ownerId,
                DispatchTimeoutSeconds = 600,
            });
            redispatched.ExecutionRequestId.ShouldNotBe(requestId);
            redispatched.AssignmentRevision.ShouldBe(2);
        }

        // 4. Workflow 节点 board.create_card + board.assign_card：传入 WP5 参数写入 Workflow 操作人审计事件
        using (var scope = _fixture.BeginScope())
        {
            var createNode = new BoardCreateCardNode(scope.Resolve<IBoardService>(), scope.Resolve<IBoardCardDispatchService>());
            var workflowRunId = Guid.NewGuid();
            var createdRes = await createNode.RunAsync(BuildWorkflowNodeContext(teamId, workflowRunId, new Dictionary<string, object?>
            {
                ["boardId"] = boardId.ToString(),
                ["title"] = "Workflow Dispatched Card",
                ["splitMode"] = "single",
                ["assigneeUserId"] = ownerId.ToString(),
                ["dispatchMode"] = "Member",
                ["acceptanceCriteria"] = "WF criteria",
            }), CancellationToken.None);
            createdRes.Status.ShouldBe(NodeStatus.Success);
            var wfCardId = Guid.Parse(createdRes.Outputs["cardId"].GetString()!);
            createdRes.Outputs["assignmentRevision"].GetInt64().ShouldBe(1);

            var db = scope.Resolve<CodeSpaceDbContext>();
            var dispatchEvent = await db.BoardCardEvent.AsNoTracking()
                .Where(e => e.CardId == wfCardId && e.EventType == "Dispatched")
                .SingleAsync();
            dispatchEvent.ActorType.ShouldBe(BoardEventActorType.Workflow);
            dispatchEvent.ActorId.ShouldBe(workflowRunId);
        }
    }

    [Fact]
    public async Task Builtin_dispatch_command_creates_run_with_pinned_sha_and_acceptance_criteria_and_settles_via_immediate_outbox_trigger()
    {
        var (teamId, ownerId, boardId, repoId) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var card = await CreateCardAsync(teamId, ownerId, boardId, "Builtin Task", ["backend"], null, repoId, "Implement feature X");
        var waitId = await SeedBoardCardWaitAsync(teamId, ownerId, card.Id, "Done");

        var jobs = ResolveJobClient();
        jobs.Clear();

        var requestId = Guid.NewGuid();
        const string commitSha = "abcdef1234567890abcdef1234567890abcdef12";
        const string criteria = "Must pass dotnet test with 0 warnings";
        Guid agentRunId;

        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = card.Id,
                TargetMode = AgentDispatchTargetModes.Builtin,
                ExecutionRequestId = requestId,
                DispatchTimeoutSeconds = 600,
                CommitSha = commitSha,
                AcceptanceCriteria = criteria,
                Harness = "codex-cli",
            });
            dispatched.AgentRunId.ShouldNotBeNull();
            agentRunId = dispatched.AgentRunId.Value;
            dispatched.Card.CurrentAgentRunId.ShouldBe(agentRunId);
            dispatched.Card.DispatchManaged.ShouldBeTrue();
        }

        // 验证 AgentQueue 入队执行任务，且 TaskJson 持久化了 PinnedSha 与 AcceptanceCriteria 且未污染 Goal
        jobs.Calls.ShouldContain(c => c.Queue == HangfireConstants.AgentQueue && c.MethodName == nameof(IAgentRunExecutor.ExecuteAsync));
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var run = await db.AgentRun.AsNoTracking().SingleAsync(r => r.Id == agentRunId);
            run.AgentHostType.ShouldBe(AgentHostTypes.BuiltIn);
            var task = JsonSerializer.Deserialize<AgentTask>(run.TaskJson!, AgentJson.Options).ShouldNotBeNull();
            task.Goal.ShouldBe("Implement feature X");
            task.RepositoryId.ShouldBe(repoId);
            task.Workspace.ShouldNotBeNull();
            task.Workspace!.Primary.ShouldNotBeNull();
            task.Workspace.Primary!.PinnedSha.ShouldBe(commitSha);
            task.AcceptanceCriteria.ShouldBe(criteria);
            // 运行时内存构造才附加 Acceptance Criteria，不污染持久化 Goal
            AgentRunExecutor.WithBoardAcceptanceCriteria(task).Goal.ShouldContain("## Acceptance Criteria");
        }

        // 同请求号重试（模拟首次入队失败后的安全重放）：不创建第二个 run，幂等重新入队同一 run
        jobs.Clear();
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var replay = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = card.Id,
                TargetMode = AgentDispatchTargetModes.Builtin,
                ExecutionRequestId = requestId,
                DispatchTimeoutSeconds = 900,
                CommitSha = commitSha,
                AcceptanceCriteria = criteria,
                Harness = "codex-cli",
            });
            replay.AgentRunId.ShouldBe(agentRunId);
        }
        jobs.Calls.ShouldContain(c => c.Queue == HangfireConstants.AgentQueue && c.MethodName == nameof(IAgentRunExecutor.ExecuteAsync));

        // 模拟内置执行端抢占并完成：应立即通过 CompositeAgentRunCompletionNotifier -> BuiltInBoardDispatchRunCompletionNotifier
        // 结算 agent_run_dispatch，并通过 AgentDispatchOutboxTrigger 立即向 DefaultQueue 入队 DeliverPendingBoardEventsAsync！
        using (var scope = _fixture.BeginScope())
        {
            var runSvc = scope.Resolve<IAgentRunService>();
            var owner = await runSvc.ClaimOwnershipAsync(agentRunId, CancellationToken.None);
            owner.ShouldNotBeNull();
            await scope.Resolve<IAgentDispatchService>().SyncBuiltInDispatchAsync(agentRunId, CancellationToken.None);

            jobs.Clear();
            await runSvc.CompleteAsync(owner, new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                Summary = "Feature X implemented",
                ExitReason = "completed",
            }, CancellationToken.None);
            await scope.Resolve<IAgentRunCompletionNotifier>().NotifyCompletedAsync(agentRunId, CancellationToken.None);
        }

        jobs.Calls.ShouldContain(c => c.Queue == HangfireConstants.DefaultQueue
            && c.MethodName == nameof(AgentDispatchOutboxService.DeliverPendingBoardEventsAsync));

        // 执行排队的 Outbox 投递任务（同时校验重复投递幂等）
        using (var scope = _fixture.BeginScope())
        {
            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);
            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);
        }

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var finalCard = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == card.Id);
            finalCard.Status.ShouldBe(BoardCardStatus.Done);
            finalCard.CurrentAgentRunId.ShouldBeNull();

            var wait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitId);
            wait.Status.ShouldBe(WorkflowWaitStatuses.Resolved);
        }
    }

    [Fact]
    public async Task Builtin_dispatch_deadline_expiry_cancels_queued_run_and_returns_card_to_pending_without_waking_wait()
    {
        var (teamId, ownerId, boardId, repoId) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var card = await CreateCardAsync(teamId, ownerId, boardId, "Timeout Builtin Card", ["backend"], null, repoId);
        var waitId = await SeedBoardCardWaitAsync(teamId, ownerId, card.Id, "Delivered");

        Guid agentRunId;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dispatched = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = card.Id,
                TargetMode = AgentDispatchTargetModes.Builtin,
                DispatchTimeoutSeconds = 60,
            });
            agentRunId = dispatched.AgentRunId.ShouldNotBeNull();
        }

        // 将截止时间回拨至过去并触发后台同步
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var past = DateTimeOffset.UtcNow.AddMinutes(-5);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE agent_run_dispatch SET dispatch_deadline_at = {past} WHERE agent_run_id = {agentRunId}");
            var synced = await scope.Resolve<IAgentDispatchService>().SyncBuiltInDispatchesAsync(CancellationToken.None);
            synced.ShouldBeGreaterThanOrEqualTo(1);
            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);
        }

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var run = await db.AgentRun.AsNoTracking().SingleAsync(r => r.Id == agentRunId);
            run.Status.ShouldBe(AgentRunStatus.Cancelled);

            var finalCard = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == card.Id);
            finalCard.Status.ShouldBe(BoardCardStatus.PendingDispatch);
            finalCard.CurrentAgentRunId.ShouldBeNull();

            // Cancelled 绝不误唤醒 board.wait_card
            var wait = await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitId);
            wait.Status.ShouldBe(WorkflowWaitStatuses.Pending);
        }
    }

    [Fact]
    public async Task Board_wait_card_matrix_isolates_notifier_failure_and_blocks_stale_redispatch_overwrite()
    {
        var (teamId, ownerId, boardId, repoId) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.ExternalConfirm);
        var instance = await RegisterInstanceAsync(teamId, ownerId, repoId, ["backend"]);

        // === 场景 A：blocked / needs_input -> Failed 回 PendingDispatch，不自动重领，不误唤醒等待；显式重派递增 revision 且旧结果降级 HistoryOnly ===
        var cardA = await CreateCardAsync(teamId, ownerId, boardId, "Blocked Then Redispatch", ["backend"], null, repoId);
        var waitDeliveredA = await SeedBoardCardWaitAsync(teamId, ownerId, cardA.Id, "Delivered");
        var waitPendingReviewA = await SeedBoardCardWaitAsync(teamId, ownerId, cardA.Id, "PendingReview");
        var waitDoneA = await SeedBoardCardWaitAsync(teamId, ownerId, cardA.Id, "Done");

        Guid req1;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var d1 = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardA.Id,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            req1 = d1.ExecutionRequestId;
            d1.AssignmentRevision.ShouldBe(1);
        }

        // 领取并上报 needs_input -> Failed
        Guid run1Id;
        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(req1, Guid.NewGuid(), AgentClaimModes.Auto));
            claimed.Error.ShouldBeNull();
            var lease = claimed.Lease.ShouldNotBeNull();
            run1Id = lease.AgentRunId;
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-1"))).Error.ShouldBeNull();
            var completed = await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, AgentRunStatus.Failed,
                JsonSerializer.SerializeToElement(new { summary = "Need API token", outcome = "needs_input" })));
            completed.Error.ShouldBeNull();

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);
        }

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var cardRow = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == cardA.Id);
            cardRow.Status.ShouldBe(BoardCardStatus.PendingDispatch);
            cardRow.CurrentAgentRunId.ShouldBeNull();

            // 所有等待均未被误唤醒
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitDeliveredA)).Status.ShouldBe(WorkflowWaitStatuses.Pending);
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitPendingReviewA)).Status.ShouldBe(WorkflowWaitStatuses.Pending);
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitDoneA)).Status.ShouldBe(WorkflowWaitStatuses.Pending);

            // 不会自动被旧请求号重领
            var reclaim = await scope.Resolve<IAgentDispatchService>().ClaimAsync(
                instance, new ClaimDispatchCommand(req1, Guid.NewGuid(), AgentClaimModes.Auto));
            reclaim.Error.ShouldNotBeNull();
        }

        // 显式重派生成新 executionRequestId 与 revision = 2
        Guid req2;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var d2 = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardA.Id,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            req2 = d2.ExecutionRequestId;
            req2.ShouldNotBe(req1);
            d2.AssignmentRevision.ShouldBe(2);
        }

        // 在另一个真实卡片上验证：旧版本（revision = 1）已落盘的 Delivered Outbox 事件若晚于 revision = 2 到达，
        // 必须由 BoardExecutionEventSink 降级为 HistoryOnly，不覆盖当前 revision = 2 且不误唤醒等待！
        var cardStale = await CreateCardAsync(teamId, ownerId, boardId, "Stale Delivery Guard", ["backend"], null, repoId);
        var waitStale = await SeedBoardCardWaitAsync(teamId, ownerId, cardStale.Id, "Delivered");
        Guid staleReq1;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            staleReq1 = (await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardStale.Id,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            })).ExecutionRequestId;
        }

        Guid staleRun1;
        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(staleReq1, Guid.NewGuid(), AgentClaimModes.Auto));
            var lease = claimed.Lease.ShouldNotBeNull();
            staleRun1 = lease.AgentRunId;
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-stale"))).Error.ShouldBeNull();
            (await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, AgentRunStatus.Succeeded,
                JsonSerializer.SerializeToElement(new { summary = "stale late delivery", outcome = "completed" })))).Error.ShouldBeNull();

            // 在 staleRun1 的 Delivered Outbox 事件尚未投递前，模拟卡片已进入显式重派 revision = 2
            var db = scope.Resolve<CodeSpaceDbContext>();
            var staleReq2 = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE agent_dispatch_board_assignment
                SET closed_at = {now}, close_reason = 'Superseded', updated_at = {now}
                WHERE execution_request_id = {staleReq1};
                UPDATE board_card
                SET status = 'PendingDispatch',
                    current_execution_request_id = {staleReq2},
                    assignment_revision = 2,
                    current_agent_run_id = NULL,
                    dispatch_deadline_at = {now.AddMinutes(10)}
                WHERE id = {cardStale.Id};
                """);

            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);

            var receiptOutcome = await db.Database.SqlQuery<string>(
                $"""
                SELECT r.outcome AS "Value"
                FROM agent_dispatch_board_receipt r
                JOIN agent_run_dispatch_event e
                  ON e.agent_run_id = r.agent_run_id AND e.event_seq = r.event_seq
                WHERE r.agent_run_id = {staleRun1} AND e.event_kind = 'Delivered'
                """)
                .SingleAsync();
            receiptOutcome.ShouldBe("HistoryOnly");

            var cardRow = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == cardStale.Id);
            cardRow.Status.ShouldBe(BoardCardStatus.PendingDispatch);
            cardRow.CurrentExecutionRequestId.ShouldBe(staleReq2);
            cardRow.AssignmentRevision.ShouldBe(2);
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitStale)).Status.ShouldBe(WorkflowWaitStatuses.Pending);
        }

        // === 场景 B：ExternalConfirm 卡片交付：唤醒 Delivered & PendingReview，不唤醒 Done；通知器异常不破坏已提交事务并由 Reconciler 补偿 ===
        var cardB = await CreateCardAsync(teamId, ownerId, boardId, "External Confirm Wait Matrix", ["backend"], null, repoId);
        var waitDeliveredB = await SeedBoardCardWaitAsync(teamId, ownerId, cardB.Id, "Delivered");
        var waitPendingReviewB = await SeedBoardCardWaitAsync(teamId, ownerId, cardB.Id, "PendingReview");
        var waitDoneB = await SeedBoardCardWaitAsync(teamId, ownerId, cardB.Id, "Done");

        Guid reqB;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            var dB = await scope.Resolve<IMediator>().Send(new DispatchBoardCardCommand
            {
                CardId = cardB.Id,
                TargetMode = AgentDispatchTargetModes.Instance,
                TargetAgentInstanceId = instance.AgentInstanceId,
                DispatchTimeoutSeconds = 600,
            });
            reqB = dB.ExecutionRequestId;
        }

        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var claimed = await dispatch.ClaimAsync(instance, new ClaimDispatchCommand(reqB, Guid.NewGuid(), AgentClaimModes.Auto));
            var lease = claimed.Lease.ShouldNotBeNull();
            (await dispatch.GrantStartAsync(instance, new GrantStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration))).Error.ShouldBeNull();
            (await dispatch.MarkStartedAsync(instance, new MarkRunStartedCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "ext-2"))).Error.ShouldBeNull();
            (await dispatch.CompleteAsync(instance, new CompleteRunCommand(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, AgentRunStatus.Succeeded,
                JsonSerializer.SerializeToElement(new { summary = "PR ready", outcome = "completed" })))).Error.ShouldBeNull();
        }

        // 用会抛异常的 IBoardCardWaitNotifier 替换真实唤醒器执行 Outbox 投递：异常被隔离、已提交状态不受影响，随后由 Reconciler 补偿唤醒
        using (var throwingScope = _fixture.BeginScope(b =>
        {
            b.RegisterInstance(new ThrowingBoardCardWaitNotifier())
                .As<IBoardCardWaitNotifier>()
                .SingleInstance();
        }))
        {
            await throwingScope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);
        }

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var cardRow = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == cardB.Id);
            cardRow.Status.ShouldBe(BoardCardStatus.PendingReview);

            // 因通知器抛异常，此时 wait 尚未被即时唤醒
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitDeliveredB)).Status.ShouldBe(WorkflowWaitStatuses.Pending);
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitPendingReviewB)).Status.ShouldBe(WorkflowWaitStatuses.Pending);
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitDoneB)).Status.ShouldBe(WorkflowWaitStatuses.Pending);

            // StuckRunReconcilerService 补偿唤醒 Delivered 与 PendingReview，但不误唤醒 Done
            await scope.Resolve<StuckRunReconcilerService>().ReconcileAsync(CancellationToken.None);
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitDeliveredB)).Status.ShouldBe(WorkflowWaitStatuses.Resolved);
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitPendingReviewB)).Status.ShouldBe(WorkflowWaitStatuses.Resolved);
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitDoneB)).Status.ShouldBe(WorkflowWaitStatuses.Pending);

            // 外部确认进入 Done 后唤醒 waitDoneB
            await scope.Resolve<IBoardService>().SetCardStatusAsync(
                teamId, cardB.Id, BoardCardStatus.Done, "Approved", BoardActor.User(ownerId, "Reviewer"), CancellationToken.None);
            (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == waitDoneB)).Status.ShouldBe(WorkflowWaitStatuses.Resolved);
        }
    }

    [Fact]
    public async Task Hydrator_populates_target_instance_name_and_wp5_last_agent_name_and_timeout_supports_72h_to_7d()
    {
        var (teamId, ownerId, boardId, repoId) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var instance = await RegisterInstanceAsync(teamId, ownerId, repoId, []);
        var card = await CreateCardAsync(teamId, ownerId, boardId, "Hydration and 72h window test", [], null, null);

        // 超过 7 天上限报 400 Invalid；支持 72h 且 hydrator 填充 TargetAgentInstanceName
        Guid requestId;
        using (var scope = _fixture.BeginScope())
        {
            var service = scope.Resolve<IBoardCardDispatchService>();
            var ex = await Should.ThrowAsync<BoardException>(() => service.DispatchCardAsync(
                teamId,
                card.Id,
                new DispatchBoardCardInput
                {
                    TargetMode = AgentDispatchTargetModes.Instance,
                    TargetAgentInstanceId = instance.AgentInstanceId,
                    DispatchTimeoutSeconds = BoardCardDispatchService.MaxDispatchTimeoutSeconds + 1,
                },
                BoardActor.User(ownerId, "tester"),
                CancellationToken.None));
            ex.Message.ShouldContain(BoardCardDispatchService.MaxDispatchTimeoutSeconds.ToString());

            var dispatched = await service.DispatchCardAsync(
                teamId,
                card.Id,
                new DispatchBoardCardInput
                {
                    TargetMode = AgentDispatchTargetModes.Instance,
                    TargetAgentInstanceId = instance.AgentInstanceId,
                    DispatchTimeoutSeconds = 72 * 3600,
                    AcceptanceCriteria = "Verify 72h dispatch window",
                },
                BoardActor.User(ownerId, "tester"),
                CancellationToken.None);
            requestId = dispatched.ExecutionRequestId;

            var remaining = dispatched.DispatchDeadlineAt - DateTimeOffset.UtcNow;
            remaining.ShouldBeGreaterThan(TimeSpan.FromHours(71));
            remaining.ShouldBeLessThanOrEqualTo(TimeSpan.FromHours(72) + TimeSpan.FromMinutes(1));
            dispatched.Card.TargetAgentInstanceId.ShouldBe(instance.AgentInstanceId);
            dispatched.Card.TargetAgentInstanceName.ShouldNotBeNullOrWhiteSpace();
            dispatched.Card.TargetAgentInstanceName!.ShouldContain("Codex");
            dispatched.Card.LastAgentName.ShouldBeNull();
        }

        // 领取后，WP5 托管卡片通过 hydrator 展示执行端名称（LastAgentName）
        using (var scope = _fixture.BeginScope())
        {
            var dispatch = scope.Resolve<IAgentDispatchService>();
            var boardService = scope.Resolve<IBoardService>();

            var claim = await dispatch.ClaimAsync(
                instance,
                new ClaimDispatchCommand(requestId, Guid.NewGuid(), AgentClaimModes.Manual),
                CancellationToken.None);
            claim.Error.ShouldBeNull();

            var list = await boardService.ListCardsAsync(teamId, new ListBoardCardsFilter { BoardId = boardId }, CancellationToken.None);
            var listed = list.Single(c => c.Id == card.Id);
            listed.TargetAgentInstanceName.ShouldNotBeNullOrWhiteSpace();
            listed.TargetAgentInstanceName!.ShouldContain("Codex");
            listed.LastAgentName.ShouldNotBeNullOrWhiteSpace();
            listed.LastAgentName!.ShouldContain("Codex");
        }
    }

    [Fact]
    public async Task Reconciler_records_DispatchExpired_event_idempotently_and_keeps_card_pending_for_redispatch()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var card = await CreateCardAsync(teamId, ownerId, boardId, "Expiry timeline event test", [], null, null);

        Guid firstRequestId;
        using (var scope = _fixture.BeginScope())
        {
            var service = scope.Resolve<IBoardCardDispatchService>();
            var dispatched = await service.DispatchCardAsync(
                teamId,
                card.Id,
                new DispatchBoardCardInput
                {
                    TargetMode = AgentDispatchTargetModes.Member,
                    TargetUserId = ownerId,
                },
                BoardActor.User(ownerId, "tester"),
                CancellationToken.None);
            firstRequestId = dispatched.ExecutionRequestId;
            // 默认派工窗口为 24 小时
            var remaining = dispatched.DispatchDeadlineAt - DateTimeOffset.UtcNow;
            remaining.ShouldBeGreaterThan(TimeSpan.FromHours(23));
            remaining.ShouldBeLessThanOrEqualTo(TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1));
        }

        // 将首次派工回拨至已过期
        var past = DateTimeOffset.UtcNow.AddMinutes(-2);
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE agent_dispatch_board_assignment
                SET dispatch_deadline_at = {past}
                WHERE team_id = {teamId} AND execution_request_id = {firstRequestId};
                UPDATE board_card
                SET dispatch_deadline_at = {past}
                WHERE team_id = {teamId} AND id = {card.Id};
                """);
        }

        // 经 ReconcileAgentDispatchesCommand 第一次扫描记录 1 条 DispatchExpired；第二次严格幂等
        using (var scope = _fixture.BeginScope())
        {
            var mediator = scope.Resolve<IMediator>();
            var firstPass = await mediator.Send(new ReconcileAgentDispatchesCommand(), CancellationToken.None);
            firstPass.ShouldBeGreaterThanOrEqualTo(1);
            var secondPass = await mediator.Send(new ReconcileAgentDispatchesCommand(), CancellationToken.None);
            secondPass.ShouldBe(0);
        }

        using (var scope = _fixture.BeginScope())
        {
            var detail = (await scope.Resolve<IBoardService>().GetCardDetailAsync(teamId, card.Id, CancellationToken.None)).ShouldNotBeNull();
            detail.Card.Status.ShouldBe(BoardCardStatus.PendingDispatch);
            detail.Card.DispatchManaged.ShouldBeTrue();
            detail.Card.CurrentExecutionRequestId.ShouldBe(firstRequestId);
            detail.Card.DispatchDeadlineAt.ShouldNotBeNull();
            detail.Card.DispatchDeadlineAt!.Value.ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow);
            var expiredEvents = detail.Timeline.Where(e => e.EventType == "DispatchExpired").ToList();
            expiredEvents.Count.ShouldBe(1);
            expiredEvents[0].PayloadJson.ShouldNotBeNull();
            expiredEvents[0].PayloadJson!.ShouldContain(firstRequestId.ToString("D"));
        }

        // 显式重新派工后再次过期，应能为新的 executionRequestId 再记一条 DispatchExpired
        Guid secondRequestId;
        using (var scope = _fixture.BeginScope())
        {
            var service = scope.Resolve<IBoardCardDispatchService>();
            var redispatched = await service.DispatchCardAsync(
                teamId,
                card.Id,
                new DispatchBoardCardInput
                {
                    TargetMode = AgentDispatchTargetModes.Member,
                    TargetUserId = ownerId,
                    DispatchTimeoutSeconds = 3600,
                },
                BoardActor.User(ownerId, "tester"),
                CancellationToken.None);
            secondRequestId = redispatched.ExecutionRequestId;
            secondRequestId.ShouldNotBe(firstRequestId);
            redispatched.AssignmentRevision.ShouldBe(2);
        }

        var past2 = DateTimeOffset.UtcNow.AddMinutes(-1);
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE agent_dispatch_board_assignment
                SET dispatch_deadline_at = {past2}
                WHERE team_id = {teamId} AND execution_request_id = {secondRequestId};
                UPDATE board_card
                SET dispatch_deadline_at = {past2}
                WHERE team_id = {teamId} AND id = {card.Id};
                """);
        }

        using (var scope = _fixture.BeginScope())
        {
            var lifecycle = scope.Resolve<BoardDispatchLifecycleService>();
            (await lifecycle.RecordExpiredDispatchesAsync(CancellationToken.None)).ShouldBeGreaterThanOrEqualTo(1);
            (await lifecycle.RecordExpiredDispatchesAsync(CancellationToken.None)).ShouldBe(0);

            var detail = (await scope.Resolve<IBoardService>().GetCardDetailAsync(teamId, card.Id, CancellationToken.None)).ShouldNotBeNull();
            var expiredEvents = detail.Timeline.Where(e => e.EventType == "DispatchExpired").ToList();
            expiredEvents.Count.ShouldBe(2);
            expiredEvents.Any(e => e.PayloadJson != null && e.PayloadJson.Contains(secondRequestId.ToString("D"))).ShouldBeTrue();
        }
    }

    private sealed class ThrowingBoardCardWaitNotifier : IBoardCardWaitNotifier
    {
        public Task NotifyCardChangedAsync(BoardCardDto card, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated notifier failure after commit");
        public Task NotifyCardArchivedAsync(BoardCardDto card, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyBoardsDeletedAsync(Guid teamId, IReadOnlyList<Guid> boardIds, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private InMemoryBackgroundJobClient ResolveJobClient()
    {
        using var scope = _fixture.BeginScope();
        return (InMemoryBackgroundJobClient)scope.Resolve<ICodeSpaceBackgroundJobClient>();
    }

    private async Task<(Guid TeamId, Guid OwnerId, Guid BoardId, Guid RepoId)> SeedTeamBoardAndRepoAsync(BoardCompletionPolicy policy)
    {
        var teamId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var providerInstanceId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            db.User.Add(new User
            {
                Id = ownerId,
                Email = $"wp5-int-{ownerId:N}@example.test",
                Name = "WP5 Owner",
                CreatedBy = ownerId,
                LastModifiedBy = ownerId,
            });
            db.Team.Add(new Team
            {
                Id = teamId,
                Slug = $"wp5-int-{teamId:N}",
                Name = "WP5 Integration Team",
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
            db.ProviderInstance.Add(new ProviderInstance
            {
                Id = providerInstanceId,
                TeamId = teamId,
                Provider = ProviderKind.GitHub,
                DisplayName = "github-wp5-int",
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
                FullPath = $"acme/wp5-{repoId:N}",
                Name = "wp5-repo",
                DefaultBranch = "main",
                WebUrl = $"https://github.com/acme/wp5-{repoId:N}",
                CreatedBy = ownerId,
                LastModifiedBy = ownerId,
            });
            await db.SaveChangesAsync();

            var boardService = scope.Resolve<IBoardService>();
            var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Integration" }, ownerId, CancellationToken.None);
            var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput
            {
                GroupId = group.Id,
                Name = "WP5 Board",
                DefaultCompletionPolicy = policy,
            }, ownerId, CancellationToken.None);
            return (teamId, ownerId, board.Id, repoId);
        }
    }

    private async Task<BoardCardDto> CreateCardAsync(
        Guid teamId,
        Guid ownerId,
        Guid boardId,
        string title,
        IReadOnlyList<string> labels,
        Guid? assigneeUserId,
        Guid? repositoryId = null,
        string? descriptionMd = null)
    {
        using var scope = _fixture.BeginScope();
        var res = await scope.Resolve<IBoardService>().CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = boardId,
            Title = title,
            DescriptionMd = descriptionMd,
            Labels = labels,
            SplitMode = "single",
            AssigneeUserId = assigneeUserId,
            RepositoryId = repositoryId,
        }, BoardActor.User(ownerId, "Owner"), CancellationToken.None);
        return res.Card;
    }

    private async Task<AuthenticatedAgentInstance> RegisterInstanceAsync(
        Guid teamId,
        Guid ownerId,
        Guid repoId,
        string[] labels)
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
        binding.RawToken.ShouldNotBeNull();
        await mediator.Send(new ReplaceAgentInstanceLabelsCommand(binding.InstanceId, 1, labels));
        await mediator.Send(new ReplaceAgentInstanceGrantsCommand(binding.InstanceId, 2, [repoId]));
        return (await scope.Resolve<IAgentInstanceAuthVerifier>().VerifyTokenAsync(binding.RawToken!, CancellationToken.None))
            .ShouldNotBeNull();
    }

    private async Task<Guid> SeedBoardCardWaitAsync(Guid teamId, Guid ownerId, Guid cardId, string waitFor)
    {
        Guid workflowId;
        using (var scope = _fixture.BeginScopeAs(ownerId, teamId))
        {
            workflowId = await scope.Resolve<IMediator>().Send(new CreateWorkflowCommand
            {
                Name = $"wp5-wait-{Guid.NewGuid():N}",
                Definition = WorkflowsTestSeed.MinimalDefinition(),
                Activations = [],
                Enabled = true,
            });
        }
        var runId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var waitId = Guid.NewGuid();
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var run = await db.WorkflowRun.SingleAsync(r => r.Id == runId);
            run.Status = WorkflowRunStatus.Suspended;
            db.WorkflowRunWait.Add(new WorkflowRunWait
            {
                Id = waitId,
                RunId = runId,
                NodeId = "wait_card",
                IterationKey = string.Empty,
                WaitKind = "BoardCard",
                Token = cardId.ToString(),
                Status = WorkflowWaitStatuses.Pending,
                PayloadJson = JsonSerializer.Serialize(new { waitFor }),
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        return waitId;
    }

    private static NodeRunContext BuildWorkflowNodeContext(Guid teamId, Guid workflowRunId, Dictionary<string, object?> inputs)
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
                    [SystemScopeKeys.WorkflowRunId] = JsonSerializer.SerializeToElement(workflowRunId.ToString()),
                },
            },
            Logger = NullLogger.Instance,
            Observability = NodeObservability.NoOp,
        };
    }
}
