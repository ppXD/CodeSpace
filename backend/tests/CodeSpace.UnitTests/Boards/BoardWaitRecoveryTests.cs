using System.Text.Json;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Reconciliation;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

/// <summary>
/// Regression tests for string enum serialization parity across immediate return / notifier / reconciler,
/// full BoardCardDto hydration on reconciler recovery, and expired bounded BoardCard wait recovery.
/// </summary>
[Trait("Category", "Unit")]
public class BoardWaitRecoveryTests
{
    private static CodeSpaceDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<CodeSpaceDbContext>()
            .UseInMemoryDatabase($"board-wait-recovery-{Guid.NewGuid():N}")
            .Options);

    private sealed class InlinePostCommit : IPostCommitActions
    {
        public Task RunAfterCommitAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken = default) => action(cancellationToken);
        public Task RunAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int CreateCheckpoint() => 0;
        public void RollbackTo(int checkpoint) { }
    }

    private sealed class CapturingResumeService : IWorkflowResumeService
    {
        private readonly CodeSpaceDbContext _db;

        public CapturingResumeService(CodeSpaceDbContext db) { _db = db; }

        public List<(Guid RunId, Guid WaitId, string? PayloadJson)> WaitResumes { get; } = new();
        public List<(Guid WaitId, string PayloadJson)> DeadlineResumes { get; } = new();

        public async Task<bool> ResumeWaitAsync(Guid runId, Guid waitId, string? resumePayloadJson, CancellationToken cancellationToken)
        {
            var wait = await _db.WorkflowRunWait.FirstOrDefaultAsync(w => w.Id == waitId && w.Status == WorkflowWaitStatuses.Pending, cancellationToken);
            if (wait == null) return false;
            wait.Status = WorkflowWaitStatuses.Resolved;
            wait.PayloadJson = resumePayloadJson;
            await _db.SaveChangesAsync(cancellationToken);
            WaitResumes.Add((runId, waitId, resumePayloadJson));
            return true;
        }

        public async Task<bool> ResumeByDeadlineAsync(Guid waitId, string timeoutPayloadJson, CancellationToken cancellationToken)
        {
            var wait = await _db.WorkflowRunWait.FirstOrDefaultAsync(w => w.Id == waitId && w.Status == WorkflowWaitStatuses.Pending, cancellationToken);
            if (wait == null) return false;
            wait.Status = WorkflowWaitStatuses.Resolved;
            wait.PayloadJson = timeoutPayloadJson;
            await _db.SaveChangesAsync(cancellationToken);
            DeadlineResumes.Add((waitId, timeoutPayloadJson));
            return true;
        }

        public Task<bool> ResumeOnWaitCompletionAsync(Guid runId, Guid waitId, string resumePayloadJson, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<bool> ResumeByCallbackTokenAsync(string token, string bodyJson, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<ActionResumeResult> ResumeByActionTokenAsync(string token, string actionKey, Guid actorUserId, string? comment, IReadOnlyDictionary<string, JsonElement>? values, Guid teamId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static NodeRunContext BuildWaitContext(Guid teamId, Guid cardId, string waitFor, JsonElement? resumePayload = null)
    {
        var inputs = new Dictionary<string, JsonElement>
        {
            ["cardId"] = JsonSerializer.SerializeToElement(cardId.ToString()),
            ["waitFor"] = JsonSerializer.SerializeToElement(waitFor),
        };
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
            NodeId = "wait_card",
            Config = new Dictionary<string, JsonElement>(),
            RawConfig = JsonDocument.Parse("{}").RootElement,
            RawInputs = JsonDocument.Parse("{}").RootElement,
            Inputs = inputs,
            Scope = scope,
            ResumePayload = resumePayload,
            Logger = NullLogger.Instance,
            Observability = NodeObservability.NoOp,
        };
    }

    [Theory]
    [InlineData(BoardCompletionPolicy.ExternalConfirm, false, "PendingReview")]
    [InlineData(BoardCompletionPolicy.OnDelivery, false, "Done")]
    [InlineData(BoardCompletionPolicy.ExternalConfirm, true, "Done")]
    public async Task Notifier_async_resume_matches_immediate_node_return_with_string_nested_enums(
        BoardCompletionPolicy policy,
        bool markDoneAfterDelivery,
        string expectedStatus)
    {
        await using var db = CreateDb();
        var resume = new CapturingResumeService(db);
        var notifier = new BoardCardWaitNotifier(db, new Lazy<IWorkflowResumeService>(() => resume), NullLogger<BoardCardWaitNotifier>.Instance);
        var postCommit = new InlinePostCommit();
        var boards = new BoardService(db, notifier, postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boards, notifier, postCommit, NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        db.User.Add(new User { Id = userId, Name = "Alice", Email = "alice@example.com", PasswordHash = "x", CreatedDate = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow });
        db.TeamMembership.Add(new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = userId, Role = TeamRole.Member, CreatedDate = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Dev", DefaultCompletionPolicy = policy }, userId, CancellationToken.None);
        var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Implement auth",
            Labels = ["frontend"],
            AssigneeUserId = userId,
        }, BoardActor.Workflow(), CancellationToken.None);

        var runId = Guid.NewGuid();
        var waitId = Guid.NewGuid();
        var waitFor = markDoneAfterDelivery ? "Done" : "Delivered";
        db.WorkflowRun.Add(new WorkflowRun { Id = runId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = DateTimeOffset.UtcNow });
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = waitId,
            RunId = runId,
            NodeId = "wait_card",
            IterationKey = string.Empty,
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = created.Card.Id.ToString(),
            Status = WorkflowWaitStatuses.Pending,
            PayloadJson = JsonSerializer.Serialize(new { cardId = created.Card.Id, waitFor }),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "dev-host",
            AgentName = "Local FE",
            Labels = ["frontend"],
            Scope = BoardDispatchScope.OwnerAssignedOnly,
        }, CancellationToken.None);
        claim.ShouldNotBeNull();

        await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim.LeaseToken,
            Summary = "Ready for review",
            PrUrl = "https://github.com/org/repo/pull/77",
        }, CancellationToken.None);

        if (markDoneAfterDelivery)
        {
            await boards.SetCardStatusAsync(teamId, created.Card.Id, BoardCardStatus.Done, "Merged", BoardActor.Workflow(), CancellationToken.None);
        }

        resume.WaitResumes.Count.ShouldBe(1);
        var capturedJson = resume.WaitResumes[0].PayloadJson!;
        using var doc = JsonDocument.Parse(capturedJson);
        var asyncCard = doc.RootElement.GetProperty("card");
        asyncCard.GetProperty("status").ValueKind.ShouldBe(JsonValueKind.String);
        asyncCard.GetProperty("status").GetString().ShouldBe(expectedStatus);
        asyncCard.GetProperty("completionPolicy").ValueKind.ShouldBe(JsonValueKind.String);
        asyncCard.GetProperty("completionPolicy").GetString().ShouldBe(policy.ToString());

        // Compare outputs when fed back through real BoardWaitCardNode vs immediate return on the same card.
        var waitNode = new BoardWaitCardNode(boards);
        var immediateResult = await waitNode.RunAsync(BuildWaitContext(teamId, created.Card.Id, waitFor), CancellationToken.None);
        var resumedResult = await waitNode.RunAsync(BuildWaitContext(teamId, created.Card.Id, waitFor, doc.RootElement.Clone()), CancellationToken.None);

        immediateResult.Status.ShouldBe(NodeStatus.Success);
        resumedResult.Status.ShouldBe(NodeStatus.Success);
        AssertJsonElementsEqual(immediateResult.Outputs["card"], resumedResult.Outputs["card"]);
        resumedResult.Outputs["status"].GetString().ShouldBe(immediateResult.Outputs["status"].GetString());
        resumedResult.Outputs["prUrl"].GetString().ShouldBe(immediateResult.Outputs["prUrl"].GetString());
        resumedResult.Outputs["deliverySummary"].GetString().ShouldBe(immediateResult.Outputs["deliverySummary"].GetString());
        resumedResult.Outputs["timedOut"].GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Reconciler_recovery_emits_full_board_card_dto_matching_notifier_and_is_idempotent()
    {
        await using var db = CreateDb();
        var noopResume = new CapturingResumeService(db);
        var liveNotifier = new BoardCardWaitNotifier(db, new Lazy<IWorkflowResumeService>(() => noopResume), NullLogger<BoardCardWaitNotifier>.Instance);
        var postCommit = new InlinePostCommit();
        var boards = new BoardService(db, new NoopNotifier(), postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boards, new NoopNotifier(), postCommit, NullLogger<BoardDispatchService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var repoId = Guid.NewGuid();
        db.User.Add(new User { Id = userId, Name = "Alice", Email = "alice@example.com", PasswordHash = "x", CreatedDate = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow });
        db.TeamMembership.Add(new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = userId, Role = TeamRole.Member, CreatedDate = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow });
        db.Repository.Add(new Repository
        {
            Id = repoId,
            TeamId = teamId,
            ProviderInstanceId = Guid.NewGuid(),
            ExternalId = "101",
            NamespacePath = "acme",
            Name = "web",
            FullPath = "acme/web",
            WebUrl = "https://git.example/acme/web",
            CreatedDate = DateTimeOffset.UtcNow,
            LastModifiedDate = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Dev" }, userId, CancellationToken.None);
        var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Split feature",
            DescriptionMd = "Details",
            Labels = ["frontend", "backend"],
            SplitMode = "by_label",
            SourceType = "tracker",
            SourceId = "ISSUE-404",
            SourceUrl = "https://tracker.example/404",
            RepositoryId = repoId,
            AssigneeUserId = userId,
        }, BoardActor.Workflow(), CancellationToken.None);
        var targetCard = created.Cards.Single(c => c.Labels.Contains("frontend"));

        // Deliver while notifier is suppressed (simulating lost post-commit notification).
        var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "workstation-1",
            AgentName = "FE Bot",
            Labels = ["frontend"],
            Scope = BoardDispatchScope.OwnerAssignedOnly,
        }, CancellationToken.None);
        var delivered = await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim.LeaseToken,
            Summary = "Delivered FE",
            PrUrl = "https://git.example/acme/web/-/merge_requests/12",
        }, CancellationToken.None);

        // Seed 3 waits: 1 stranded Pending (should recover), 1 Discarded (must skip), 1 Pending waiting for Done (unsatisfied, must skip).
        var strandedRunId = Guid.NewGuid();
        var strandedWaitId = Guid.NewGuid();
        var discardedWaitId = Guid.NewGuid();
        var unsatisfiedWaitId = Guid.NewGuid();
        var liveNotifyRunId = Guid.NewGuid();
        var liveNotifyWaitId = Guid.NewGuid();

        db.WorkflowRun.AddRange(
            new WorkflowRun { Id = strandedRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = DateTimeOffset.UtcNow },
            new WorkflowRun { Id = liveNotifyRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = DateTimeOffset.UtcNow });
        db.WorkflowRunWait.AddRange(
            new WorkflowRunWait { Id = strandedWaitId, RunId = strandedRunId, NodeId = "w1", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = targetCard.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5) },
            new WorkflowRunWait { Id = discardedWaitId, RunId = strandedRunId, NodeId = "w2", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = targetCard.Id.ToString(), Status = WorkflowWaitStatuses.Discarded, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5) },
            new WorkflowRunWait { Id = unsatisfiedWaitId, RunId = strandedRunId, NodeId = "w3", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = targetCard.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Done"}""", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5) });
        await db.SaveChangesAsync();

        var reconcilerResume = new CapturingResumeService(db);
        var reconciler = new StuckRunReconcilerService(db, null!, reconcilerResume, null!, null!, null!, NullLogger<StuckRunReconcilerService>.Instance);

        var count1 = await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
        count1.ShouldBe(1);
        reconcilerResume.WaitResumes.Count.ShouldBe(1);
        reconcilerResume.WaitResumes[0].WaitId.ShouldBe(strandedWaitId);

        // Second sweep must be idempotent (0 recovered).
        var count2 = await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
        count2.ShouldBe(0);

        // Compare full payload from reconciler against real BoardCardWaitNotifier on the same card.
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = liveNotifyWaitId,
            RunId = liveNotifyRunId,
            NodeId = "w-live",
            IterationKey = "",
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = targetCard.Id.ToString(),
            Status = WorkflowWaitStatuses.Pending,
            PayloadJson = """{"waitFor":"Delivered"}""",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        await liveNotifier.NotifyCardChangedAsync(delivered.Card, CancellationToken.None);
        noopResume.WaitResumes.Count.ShouldBe(1);

        using var recoveredDoc = JsonDocument.Parse(reconcilerResume.WaitResumes[0].PayloadJson!);
        using var liveDoc = JsonDocument.Parse(noopResume.WaitResumes[0].PayloadJson!);
        AssertJsonElementsEqual(liveDoc.RootElement, recoveredDoc.RootElement);

        // Explicitly check fields previously omitted by the hand-rolled reconciler object.
        var recCard = recoveredDoc.RootElement.GetProperty("card");
        recCard.GetProperty("assigneeUserId").GetString().ShouldBe(userId.ToString());
        recCard.GetProperty("assigneeUserName").GetString().ShouldBe("Alice");
        recCard.GetProperty("repositoryFullPath").GetString().ShouldBe("acme/web");
        recCard.GetProperty("splitBatchId").GetString().ShouldBe(created.SplitBatchId.ToString());
        recCard.GetProperty("status").GetString().ShouldBe("PendingReview");
        recCard.GetProperty("completionPolicy").GetString().ShouldBe("ExternalConfirm");
        recCard.TryGetProperty("createdDate", out _).ShouldBeTrue();
        recCard.TryGetProperty("lastModifiedDate", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task Reconciler_recovers_expired_board_card_waits_without_starvation_and_respects_boundaries()
    {
        await using var db = CreateDb();
        var postCommit = new InlinePostCommit();
        var boards = new BoardService(db, new NoopNotifier(), postCommit, NullLogger<BoardService>.Instance);

        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "Eng" }, userId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "Dev" }, userId, CancellationToken.None);
        var unsatisfiedCard = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Waiting card",
            Labels = ["frontend"],
        }, BoardActor.Workflow(), CancellationToken.None);

        var now = DateTimeOffset.UtcNow;
        var pastGrace = now - StuckRunReconcilerService.BoardCardDeadlineLostAfter - TimeSpan.FromMinutes(2);

        // Seed more than a full BatchSize of OLDER non-expired unsatisfied waits so we prove expired waits are never starved.
        for (var i = 0; i < StuckRunReconcilerService.BatchSize + 10; i++)
        {
            var runId = Guid.NewGuid();
            db.WorkflowRun.Add(new WorkflowRun { Id = runId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now.AddHours(-3) });
            db.WorkflowRunWait.Add(new WorkflowRunWait
            {
                Id = Guid.NewGuid(),
                RunId = runId,
                NodeId = "wait",
                IterationKey = "",
                WaitKind = WorkflowWaitKinds.BoardCard,
                Token = unsatisfiedCard.Card.Id.ToString(),
                Status = WorkflowWaitStatuses.Pending,
                WakeAt = i % 2 == 0 ? null : now.AddMinutes(30), // no deadline or future deadline
                PayloadJson = """{"waitFor":"Delivered"}""",
                CreatedAt = now.AddHours(-2).AddSeconds(i),
            });
        }

        // Within-grace wait (just expired 30s ago — must NOT race healthy Hangfire deadline job).
        var withinGraceRunId = Guid.NewGuid();
        var withinGraceWaitId = Guid.NewGuid();
        db.WorkflowRun.Add(new WorkflowRun { Id = withinGraceRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now.AddHours(-1) });
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = withinGraceWaitId,
            RunId = withinGraceRunId,
            NodeId = "wait",
            IterationKey = "",
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = unsatisfiedCard.Card.Id.ToString(),
            Status = WorkflowWaitStatuses.Pending,
            WakeAt = now.AddSeconds(-30),
            PayloadJson = """{"waitFor":"Delivered"}""",
            CreatedAt = now.AddMinutes(-10),
        });

        // Discarded expired wait (must NOT recover).
        var discardedRunId = Guid.NewGuid();
        db.WorkflowRun.Add(new WorkflowRun { Id = discardedRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now.AddHours(-1) });
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = Guid.NewGuid(),
            RunId = discardedRunId,
            NodeId = "wait",
            IterationKey = "",
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = unsatisfiedCard.Card.Id.ToString(),
            Status = WorkflowWaitStatuses.Discarded,
            WakeAt = pastGrace,
            PayloadJson = """{"waitFor":"Delivered"}""",
            CreatedAt = now.AddMinutes(-10),
        });

        // The genuinely expired wait whose Hangfire deadline job was lost (newer CreatedAt than the 60 non-expired waits!).
        var expiredRunId = Guid.NewGuid();
        var expiredWaitId = Guid.NewGuid();
        db.WorkflowRun.Add(new WorkflowRun { Id = expiredRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now.AddMinutes(-10) });
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = expiredWaitId,
            RunId = expiredRunId,
            NodeId = "wait",
            IterationKey = "",
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = unsatisfiedCard.Card.Id.ToString(),
            Status = WorkflowWaitStatuses.Pending,
            WakeAt = pastGrace,
            PayloadJson = """{"waitFor":"Delivered"}""",
            CreatedAt = now.AddMinutes(-5),
        });

        // Also seed a card that IS ALREADY DONE strictly BEFORE the expired deadline — satisfied recovery (timedOut=false) must win over timeout!
        var doneCard = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Done card" }, BoardActor.Workflow(), CancellationToken.None);
        await boards.SetCardStatusAsync(teamId, doneCard.Card.Id, BoardCardStatus.Done, "Done before deadline", BoardActor.Workflow(), CancellationToken.None);
        var doneEntity = await db.BoardCard.SingleAsync(c => c.Id == doneCard.Card.Id);
        doneEntity.CompletedAt = pastGrace.AddMinutes(-1);
        foreach (var ev in await db.BoardCardEvent.Where(e => e.CardId == doneCard.Card.Id).ToListAsync())
            ev.CreatedDate = pastGrace.AddMinutes(-1);

        // And seed a card completed AFTER the expired deadline — deadline semantics require timedOut=true via ResumeByDeadlineAsync!
        var lateDoneCard = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Late done card" }, BoardActor.Workflow(), CancellationToken.None);
        await boards.SetCardStatusAsync(teamId, lateDoneCard.Card.Id, BoardCardStatus.Done, "Done after deadline", BoardActor.Workflow(), CancellationToken.None);
        var lateRunId = Guid.NewGuid();
        var lateWaitId = Guid.NewGuid();
        db.WorkflowRun.Add(new WorkflowRun { Id = lateRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now.AddMinutes(-10) });
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = lateWaitId,
            RunId = lateRunId,
            NodeId = "wait",
            IterationKey = "",
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = lateDoneCard.Card.Id.ToString(),
            Status = WorkflowWaitStatuses.Pending,
            WakeAt = pastGrace,
            PayloadJson = """{"waitFor":"Done"}""",
            CreatedAt = now.AddMinutes(-5),
        });

        var raceRunId = Guid.NewGuid();
        var raceWaitId = Guid.NewGuid();
        db.WorkflowRun.Add(new WorkflowRun { Id = raceRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now.AddMinutes(-10) });
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = raceWaitId,
            RunId = raceRunId,
            NodeId = "wait",
            IterationKey = "",
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = doneCard.Card.Id.ToString(),
            Status = WorkflowWaitStatuses.Pending,
            WakeAt = pastGrace,
            PayloadJson = """{"waitFor":"Done"}""",
            CreatedAt = now.AddMinutes(-5),
        });

        await db.SaveChangesAsync();

        var resume = new CapturingResumeService(db);
        var reconciler = new StuckRunReconcilerService(db, null!, resume, null!, null!, null!, NullLogger<StuckRunReconcilerService>.Instance);

        var recovered = await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
        recovered.ShouldBe(3);

        // Satisfied-before-deadline wait woke via ResumeWaitAsync with timedOut=false (never double-woken by deadline).
        resume.WaitResumes.Count.ShouldBe(1);
        resume.WaitResumes[0].WaitId.ShouldBe(raceWaitId);
        using (var doc = JsonDocument.Parse(resume.WaitResumes[0].PayloadJson!))
        {
            doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
            doc.RootElement.GetProperty("card").GetProperty("status").GetString().ShouldBe("Done");
        }

        // Expired unsatisfied wait AND post-deadline completed wait BOTH woke via ResumeByDeadlineAsync with timedOut=true.
        resume.DeadlineResumes.Count.ShouldBe(2);
        var expiredResume = resume.DeadlineResumes.Single(r => r.WaitId == expiredWaitId);
        using (var doc = JsonDocument.Parse(expiredResume.PayloadJson))
        {
            doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeTrue();
            doc.RootElement.GetProperty("status").GetString().ShouldBe("PendingDispatch");
            var cardEl = doc.RootElement.GetProperty("card");
            cardEl.GetProperty("id").GetString().ShouldBe(unsatisfiedCard.Card.Id.ToString());
            cardEl.GetProperty("status").ValueKind.ShouldBe(JsonValueKind.String);
            cardEl.GetProperty("status").GetString().ShouldBe("PendingDispatch");
            cardEl.GetProperty("completionPolicy").ValueKind.ShouldBe(JsonValueKind.String);
        }
        var lateResume = resume.DeadlineResumes.Single(r => r.WaitId == lateWaitId);
        using (var doc = JsonDocument.Parse(lateResume.PayloadJson))
        {
            doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeTrue();
            BoardCardWaitPayload.TryReadDeadlineAt(doc.RootElement, out var recordedDeadline).ShouldBeTrue();
            recordedDeadline.ShouldBe(pastGrace);
        }

        // Repeated sweep must recover 0.
        (await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public async Task Notifier_scopes_by_team_and_isolates_per_wait_resume_failures()
    {
        await using var db = CreateDb();
        var teamA = Guid.NewGuid();
        var teamB = Guid.NewGuid();
        var cardId = Guid.NewGuid();

        var runFailId = Guid.NewGuid();
        var runOkId = Guid.NewGuid();
        var runOtherTeamId = Guid.NewGuid();
        var waitFailId = Guid.NewGuid();
        var waitOkId = Guid.NewGuid();
        var waitOtherTeamId = Guid.NewGuid();

        var boardId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.BoardCard.Add(new BoardCard
        {
            Id = cardId,
            TeamId = teamA,
            BoardId = boardId,
            CardNumber = 1,
            Title = "Card",
            DescriptionMd = "",
            Status = BoardCardStatus.PendingReview,
            CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
            LabelsJson = "[]",
            DeliveredAt = now,
            CreatedDate = now,
            LastModifiedDate = now,
        });
        db.WorkflowRun.AddRange(
            new WorkflowRun { Id = runFailId, TeamId = teamA, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now },
            new WorkflowRun { Id = runOkId, TeamId = teamA, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now },
            new WorkflowRun { Id = runOtherTeamId, TeamId = teamB, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now });

        db.WorkflowRunWait.AddRange(
            new WorkflowRunWait { Id = waitFailId, RunId = runFailId, NodeId = "w1", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = cardId.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = now },
            new WorkflowRunWait { Id = waitOkId, RunId = runOkId, NodeId = "w2", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = cardId.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = now },
            new WorkflowRunWait { Id = waitOtherTeamId, RunId = runOtherTeamId, NodeId = "w3", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = cardId.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = now });
        await db.SaveChangesAsync();

        var wokeIds = new List<Guid>();
        var flakyResume = new FlakyResumeService(waitFailId, wokeIds);
        var notifier = new BoardCardWaitNotifier(db, new Lazy<IWorkflowResumeService>(() => flakyResume), NullLogger<BoardCardWaitNotifier>.Instance);

        var dto = new BoardCardDto
        {
            Id = cardId,
            TeamId = teamA,
            BoardId = boardId,
            CardNumber = 1,
            Title = "Card",
            DescriptionMd = "",
            Status = BoardCardStatus.PendingReview,
            CompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
            Labels = [],
            DeliveredAt = now,
            CreatedDate = now,
            LastModifiedDate = now,
        };

        // Must NOT throw even though waitFailId throws, must still wake waitOkId, and must NOT touch teamB's wait.
        await notifier.NotifyCardChangedAsync(dto, CancellationToken.None);

        wokeIds.ShouldBe([waitOkId]);
    }

    [Fact]
    public async Task Notifier_and_reconciler_terminate_archived_deleted_and_invalid_waits_while_preserving_satisfied_and_cancelled()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var otherTeamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var boardService = new BoardService(db, new NoopNotifier(), new InlinePostCommit(), NullLogger<BoardService>.Instance);
        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);

        var archivedCard = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Unsatisfied archived" }, BoardActor.Workflow(), CancellationToken.None);
        var satisfiedThenArchived = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Done then archived" }, BoardActor.Workflow(), CancellationToken.None);
        await boardService.SetCardStatusAsync(teamId, satisfiedThenArchived.Card.Id, BoardCardStatus.Done, null, BoardActor.Workflow(), CancellationToken.None);
        var invalidCondCard = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Invalid waitFor card" }, BoardActor.Workflow(), CancellationToken.None);

        var runArchivedId = Guid.NewGuid();
        var runSatisfiedId = Guid.NewGuid();
        var runInvalidId = Guid.NewGuid();
        var runCancelledId = Guid.NewGuid();
        var runCrossTeamId = Guid.NewGuid();

        db.WorkflowRun.AddRange(
            new WorkflowRun { Id = runArchivedId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now },
            new WorkflowRun { Id = runSatisfiedId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now },
            new WorkflowRun { Id = runInvalidId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now },
            new WorkflowRun { Id = runCancelledId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Cancelled, CreatedDate = now },
            new WorkflowRun { Id = runCrossTeamId, TeamId = otherTeamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now });

        var waitArchivedId = Guid.NewGuid();
        var waitSatisfiedId = Guid.NewGuid();
        var waitInvalidId = Guid.NewGuid();
        var waitCancelledId = Guid.NewGuid();
        var waitCrossTeamId = Guid.NewGuid();

        db.WorkflowRunWait.AddRange(
            new WorkflowRunWait { Id = waitArchivedId, RunId = runArchivedId, NodeId = "w", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = archivedCard.Card.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = now.AddMinutes(-5) },
            new WorkflowRunWait { Id = waitSatisfiedId, RunId = runSatisfiedId, NodeId = "w", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = satisfiedThenArchived.Card.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Done"}""", CreatedAt = now.AddMinutes(-4) },
            new WorkflowRunWait { Id = waitInvalidId, RunId = runInvalidId, NodeId = "w", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = invalidCondCard.Card.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"999"}""", CreatedAt = now.AddMinutes(-6) },
            new WorkflowRunWait { Id = waitCancelledId, RunId = runCancelledId, NodeId = "w", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = archivedCard.Card.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = now.AddMinutes(-3) },
            new WorkflowRunWait { Id = waitCrossTeamId, RunId = runCrossTeamId, NodeId = "w", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = archivedCard.Card.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = now.AddMinutes(-2) });
        await db.SaveChangesAsync();

        // Archive both cards (with NoopNotifier so we exercise the reconciler fallback path directly!).
        await boardService.ArchiveCardAsync(teamId, archivedCard.Card.Id, "Drop", BoardActor.User(userId), CancellationToken.None);
        await boardService.ArchiveCardAsync(teamId, satisfiedThenArchived.Card.Id, "Done cleanup", BoardActor.User(userId), CancellationToken.None);

        var resume = new CapturingResumeService(db);
        var reconciler = new StuckRunReconcilerService(db, null!, resume, null!, null!, null!, NullLogger<StuckRunReconcilerService>.Instance);

        var recovered = await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None);
        // Should recover: waitSatisfiedId (success), waitInvalidId (invalid_wait_condition), waitArchivedId (archived), waitCrossTeamId (card_not_found for otherTeam).
        // Must NOT touch waitCancelledId (Cancelled run).
        recovered.ShouldBe(4);
        resume.WaitResumes.Count.ShouldBe(4);

        var satisfiedPayload = JsonDocument.Parse(resume.WaitResumes.Single(r => r.WaitId == waitSatisfiedId).PayloadJson!).RootElement;
        BoardCardWaitPayload.TryReadTerminalError(satisfiedPayload, out _).ShouldBeFalse();
        satisfiedPayload.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
        satisfiedPayload.GetProperty("status").GetString().ShouldBe("Done");

        var archivedPayload = JsonDocument.Parse(resume.WaitResumes.Single(r => r.WaitId == waitArchivedId).PayloadJson!).RootElement;
        BoardCardWaitPayload.TryReadTerminalError(archivedPayload, out var archivedErr).ShouldBeTrue();
        archivedErr.ShouldContain("archived");

        var invalidPayload = JsonDocument.Parse(resume.WaitResumes.Single(r => r.WaitId == waitInvalidId).PayloadJson!).RootElement;
        BoardCardWaitPayload.TryReadTerminalError(invalidPayload, out var invalidErr).ShouldBeTrue();
        invalidErr.ShouldContain("999");

        var crossTeamPayload = JsonDocument.Parse(resume.WaitResumes.Single(r => r.WaitId == waitCrossTeamId).PayloadJson!).RootElement;
        BoardCardWaitPayload.TryReadTerminalError(crossTeamPayload, out var crossTeamErr).ShouldBeTrue();
        crossTeamErr.ShouldContain("no longer exists");

        resume.WaitResumes.Any(r => r.WaitId == waitCancelledId).ShouldBeFalse("Cancelled runs must never be woken");

        // Second sweep is strictly idempotent (0 recovered).
        (await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public async Task Notifier_wakes_unsatisfied_waits_with_terminal_error_on_archive_and_board_delete_while_preserving_satisfied()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var resume = new CapturingResumeService(db);
        var notifier = new BoardCardWaitNotifier(db, new Lazy<IWorkflowResumeService>(() => resume), NullLogger<BoardCardWaitNotifier>.Instance);
        var boardService = new BoardService(db, notifier, new InlinePostCommit(), NullLogger<BoardService>.Instance);

        var group = await boardService.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boardService.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);

        var cardArchive = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Archive me" }, BoardActor.Workflow(), CancellationToken.None);
        var cardDelete = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Delete board" }, BoardActor.Workflow(), CancellationToken.None);
        var cardDoneBeforeDelete = await boardService.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Already done" }, BoardActor.Workflow(), CancellationToken.None);
        await boardService.SetCardStatusAsync(teamId, cardDoneBeforeDelete.Card.Id, BoardCardStatus.Done, null, BoardActor.Workflow(), CancellationToken.None);

        var runArch = Guid.NewGuid();
        var runDel = Guid.NewGuid();
        var runDone = Guid.NewGuid();
        var runCanc = Guid.NewGuid();

        db.WorkflowRun.AddRange(
            new WorkflowRun { Id = runArch, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now },
            new WorkflowRun { Id = runDel, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now },
            new WorkflowRun { Id = runDone, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now },
            new WorkflowRun { Id = runCanc, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Cancelled, CreatedDate = now });

        var wArch = Guid.NewGuid();
        var wDel = Guid.NewGuid();
        var wDone = Guid.NewGuid();
        var wCanc = Guid.NewGuid();

        db.WorkflowRunWait.AddRange(
            new WorkflowRunWait { Id = wArch, RunId = runArch, NodeId = "w", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = cardArchive.Card.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = now },
            new WorkflowRunWait { Id = wDel, RunId = runDel, NodeId = "w", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = cardDelete.Card.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = now },
            new WorkflowRunWait { Id = wDone, RunId = runDone, NodeId = "w", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = cardDoneBeforeDelete.Card.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Done"}""", CreatedAt = now },
            new WorkflowRunWait { Id = wCanc, RunId = runCanc, NodeId = "w", IterationKey = "", WaitKind = WorkflowWaitKinds.BoardCard, Token = cardDelete.Card.Id.ToString(), Status = WorkflowWaitStatuses.Pending, PayloadJson = """{"waitFor":"Delivered"}""", CreatedAt = now });
        await db.SaveChangesAsync();

        // 1. Archiving cardArchive wakes wArch with terminal failure.
        await boardService.ArchiveCardAsync(teamId, cardArchive.Card.Id, "Dropped", BoardActor.User(userId), CancellationToken.None);
        resume.WaitResumes.Count.ShouldBe(1);
        var archEl = JsonDocument.Parse(resume.WaitResumes.Single(r => r.WaitId == wArch).PayloadJson!).RootElement;
        BoardCardWaitPayload.TryReadTerminalError(archEl, out var archMsg).ShouldBeTrue();
        archMsg.ShouldContain("archived");

        // 2. Deleting board wakes wDel with terminal failure, wDone with success (already Done!), and ignores wCanc.
        await boardService.DeleteBoardAsync(teamId, board.Id, userId, CancellationToken.None);
        resume.WaitResumes.Count.ShouldBe(3);

        var delEl = JsonDocument.Parse(resume.WaitResumes.Single(r => r.WaitId == wDel).PayloadJson!).RootElement;
        BoardCardWaitPayload.TryReadTerminalError(delEl, out var delMsg).ShouldBeTrue();
        delMsg.ShouldContain("board was deleted");

        var doneEl = JsonDocument.Parse(resume.WaitResumes.Single(r => r.WaitId == wDone).PayloadJson!).RootElement;
        BoardCardWaitPayload.TryReadTerminalError(doneEl, out _).ShouldBeFalse();
        doneEl.GetProperty("status").GetString().ShouldBe("Done");

        resume.WaitResumes.Any(r => r.WaitId == wCanc).ShouldBeFalse();

        // Duplicate live notification must be a no-op (all waits already resolved).
        await notifier.NotifyBoardsDeletedAsync(teamId, [board.Id], "board_deleted", CancellationToken.None);
        resume.WaitResumes.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Bounded_wait_deadline_semantics_hold_across_notifier_timeout_resume_and_rework()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var resume = new CapturingResumeService(db);
        var notifier = new BoardCardWaitNotifier(db, new Lazy<IWorkflowResumeService>(() => resume), NullLogger<BoardCardWaitNotifier>.Instance);
        var boards = new BoardService(db, notifier, new InlinePostCommit(), NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boards, notifier, new InlinePostCommit(), NullLogger<BoardDispatchService>.Instance);
        var waitNode = new BoardWaitCardNode(boards);

        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);

        // Case 1: Delivery happens AFTER deadline while the scheduled timeout job is delayed ->
        // BoardCardWaitNotifier must NOT return timedOut=false (it resolves via ResumeByDeadlineAsync with timedOut=true).
        var lateCard = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Late delivery", Labels = ["be"] }, BoardActor.Workflow(), CancellationToken.None);
        var pastDeadline = now.AddMinutes(-5);
        var lateRunId = Guid.NewGuid();
        var lateWaitId = Guid.NewGuid();
        db.WorkflowRun.Add(new WorkflowRun { Id = lateRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now.AddMinutes(-10) });
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = lateWaitId,
            RunId = lateRunId,
            NodeId = "wait",
            IterationKey = "",
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = lateCard.Card.Id.ToString(),
            Status = WorkflowWaitStatuses.Pending,
            WakeAt = pastDeadline,
            PayloadJson = JsonSerializer.Serialize(new { waitFor = "Delivered", deadlineAt = pastDeadline }),
            CreatedAt = now.AddMinutes(-10),
        });
        await db.SaveChangesAsync();

        var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput { ClientInstanceId = "w1", Labels = ["be"], Scope = BoardDispatchScope.TeamPool }, CancellationToken.None);
        await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput { LeaseToken = claim.LeaseToken, Summary = "Delivered late" }, CancellationToken.None);

        resume.WaitResumes.Any(r => r.WaitId == lateWaitId).ShouldBeFalse("late delivery after deadline must never wake as timedOut=false");
        var lateDeadlineResume = resume.DeadlineResumes.Single(r => r.WaitId == lateWaitId);
        using (var doc = JsonDocument.Parse(lateDeadlineResume.PayloadJson))
        {
            doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeTrue();
        }

        // Case 2: Timeout already persisted before late delivery; worker later executes BoardWaitCardNode ->
        // live rehydration compares DeliveredAt against persisted deadlineAt and keeps timedOut=true!
        var timeoutMarker = JsonSerializer.SerializeToElement(new
        {
            cardId = lateCard.Card.Id,
            waitFor = "Delivered",
            timedOut = true,
            deadlineAt = pastDeadline,
        });
        var lateNodeRes = await waitNode.RunAsync(BuildWaitContext(teamId, lateCard.Card.Id, "Delivered", timeoutMarker), CancellationToken.None);
        lateNodeRes.Status.ShouldBe(NodeStatus.Success);
        lateNodeRes.Outputs["timedOut"].GetBoolean().ShouldBeTrue("post-deadline delivery must NOT flip a persisted timeout back to timedOut=false");
        lateNodeRes.Outputs["status"].GetString().ShouldBe("PendingReview");

        // Case 3: Manual PendingReview transition BEFORE deadline (even if later marked Done after deadline) -> timedOut=false;
        // whereas if reworked to PendingDispatch and moved back to PendingReview AFTER deadline -> timedOut=true!
        var prCard = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "PR card" }, BoardActor.Workflow(), CancellationToken.None);
        await boards.SetCardStatusAsync(teamId, prCard.Card.Id, BoardCardStatus.PendingReview, "Manual review", BoardActor.User(userId), CancellationToken.None);
        var prEvents = await db.BoardCardEvent.Where(e => e.CardId == prCard.Card.Id && e.EventType == "StatusChanged").ToListAsync();
        prEvents.Single().CreatedDate = pastDeadline.AddMinutes(-2);
        await db.SaveChangesAsync();

        var detailBefore = await boards.GetCardDetailAsync(teamId, prCard.Card.Id, CancellationToken.None);
        var satisfiedBefore = BoardCardWaitEvaluator.ResolveSatisfiedAt(detailBefore!.Card, detailBefore.Timeline, BoardCardWaitCondition.PendingReview);
        BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedBefore, pastDeadline).ShouldBeTrue("entered PendingReview before deadline");

        // Rework back to PendingDispatch at deadline-1m, then enter PendingReview again AFTER deadline -> must be timedOut!
        await boards.SetCardStatusAsync(teamId, prCard.Card.Id, BoardCardStatus.PendingDispatch, "Rework", BoardActor.User(userId), CancellationToken.None);
        var reworkEv = (await db.BoardCardEvent.Where(e => e.CardId == prCard.Card.Id && e.EventType == "StatusChanged").ToListAsync())
            .OrderByDescending(e => e.CreatedDate)
            .First();
        reworkEv.CreatedDate = pastDeadline.AddMinutes(-1);
        await db.SaveChangesAsync();

        await boards.SetCardStatusAsync(teamId, prCard.Card.Id, BoardCardStatus.PendingReview, "Second review after deadline", BoardActor.User(userId), CancellationToken.None);
        var detailAfterRework = await boards.GetCardDetailAsync(teamId, prCard.Card.Id, CancellationToken.None);
        var satisfiedAfterRework = BoardCardWaitEvaluator.ResolveSatisfiedAt(detailAfterRework!.Card, detailAfterRework.Timeline, BoardCardWaitCondition.PendingReview);
        BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAfterRework, pastDeadline).ShouldBeFalse("rework reset prior streak and re-entry happened after deadline");

        // Case 4: Entered PendingReview before deadline, then promoted to Done AFTER deadline -> PendingReview wait was STILL satisfied before deadline!
        var promotedCard = await boards.CreateCardAsync(teamId, new CreateBoardCardInput { BoardId = board.Id, Title = "Promoted card" }, BoardActor.Workflow(), CancellationToken.None);
        await boards.SetCardStatusAsync(teamId, promotedCard.Card.Id, BoardCardStatus.PendingReview, "Review before deadline", BoardActor.User(userId), CancellationToken.None);
        var promotedReviewEv = await db.BoardCardEvent.Where(e => e.CardId == promotedCard.Card.Id && e.EventType == "StatusChanged").SingleAsync();
        promotedReviewEv.CreatedDate = pastDeadline.AddMinutes(-2);
        await db.SaveChangesAsync();

        await boards.SetCardStatusAsync(teamId, promotedCard.Card.Id, BoardCardStatus.Done, "Done after deadline", BoardActor.User(userId), CancellationToken.None);
        var detailPromoted = await boards.GetCardDetailAsync(teamId, promotedCard.Card.Id, CancellationToken.None);
        var satisfiedPromoted = BoardCardWaitEvaluator.ResolveSatisfiedAt(detailPromoted!.Card, detailPromoted.Timeline, BoardCardWaitCondition.PendingReview);
        BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedPromoted, pastDeadline).ShouldBeTrue("entered PendingReview before deadline and never regressed");
        var satisfiedPromotedDone = BoardCardWaitEvaluator.ResolveSatisfiedAt(detailPromoted.Card, detailPromoted.Timeline, BoardCardWaitCondition.Done);
        BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedPromotedDone, pastDeadline).ShouldBeFalse("Done was only reached after deadline");
    }

    [Fact]
    public async Task Delayed_delivery_callback_after_rework_does_not_wake_new_wait_created_for_next_round()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var resume = new CapturingResumeService(db);
        var notifier = new BoardCardWaitNotifier(db, new Lazy<IWorkflowResumeService>(() => resume), NullLogger<BoardCardWaitNotifier>.Instance);
        var deferredPostCommit = new QueuedPostCommit();
        var boards = new BoardService(db, notifier, deferredPostCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boards, notifier, deferredPostCommit, NullLogger<BoardDispatchService>.Instance);

        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);
        var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Rework concurrency test",
            Labels = ["backend"],
        }, BoardActor.Workflow(), CancellationToken.None);

        // 1. Round 1 claim & deliver -> capture delayed post-commit callback WITHOUT running it yet!
        var claim1 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "worker-1",
            Labels = ["backend"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        claim1.ShouldNotBeNull();

        await dispatch.DeliverLeaseAsync(teamId, userId, claim1!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim1.LeaseToken,
            Summary = "Round 1 stale summary",
            PrUrl = "https://github.com/acme/repo/pull/1001",
        }, CancellationToken.None);
        var staleRound1Callbacks = deferredPostCommit.Drain();
        staleRound1Callbacks.Count.ShouldBe(1);

        // 2. Rework back to PendingDispatch (clears DeliveredAt / PrUrl / DeliverySummary).
        await boards.SetCardStatusAsync(teamId, created.Card.Id, BoardCardStatus.PendingDispatch, "Needs changes", BoardActor.User(userId), CancellationToken.None);
        deferredPostCommit.Drain();

        // 3. New workflow parks a fresh board.wait_card wait (both bounded and unbounded) for Round 2.
        var waitNode = new BoardWaitCardNode(boards);
        var parkedBounded = await waitNode.RunAsync(BuildWaitContext(teamId, created.Card.Id, "Delivered"), CancellationToken.None);
        parkedBounded.Status.ShouldBe(NodeStatus.Suspended);

        var newRunId = Guid.NewGuid();
        var newWaitId = Guid.NewGuid();
        var newBoundedRunId = Guid.NewGuid();
        var newBoundedWaitId = Guid.NewGuid();
        db.WorkflowRun.AddRange(
            new WorkflowRun { Id = newRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now },
            new WorkflowRun { Id = newBoundedRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = now });
        db.WorkflowRunWait.AddRange(
            new WorkflowRunWait
            {
                Id = newWaitId,
                RunId = newRunId,
                NodeId = "wait_round2",
                IterationKey = "",
                WaitKind = WorkflowWaitKinds.BoardCard,
                Token = created.Card.Id.ToString(),
                Status = WorkflowWaitStatuses.Pending,
                PayloadJson = parkedBounded.SuspendUntil!.Payload.GetRawText(),
                CreatedAt = now,
            },
            new WorkflowRunWait
            {
                Id = newBoundedWaitId,
                RunId = newBoundedRunId,
                NodeId = "wait_round2_bounded",
                IterationKey = "",
                WaitKind = WorkflowWaitKinds.BoardCard,
                Token = created.Card.Id.ToString(),
                Status = WorkflowWaitStatuses.Pending,
                WakeAt = now.AddMinutes(10),
                PayloadJson = parkedBounded.SuspendUntil!.Payload.GetRawText(),
                CreatedAt = now,
            });
        await db.SaveChangesAsync();

        // 4. Fire the delayed Round 1 delivery callback -> new waits MUST remain Pending!
        foreach (var cb in staleRound1Callbacks)
            await cb(CancellationToken.None);

        resume.WaitResumes.ShouldBeEmpty();
        resume.DeadlineResumes.ShouldBeEmpty();
        (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == newWaitId)).Status.ShouldBe(WorkflowWaitStatuses.Pending);
        (await db.WorkflowRunWait.AsNoTracking().SingleAsync(w => w.Id == newBoundedWaitId)).Status.ShouldBe(WorkflowWaitStatuses.Pending);

        // 5. Round 2 claim & deliver -> firing Round 2 notification wakes both new waits with Round 2 PR & summary!
        var claim2 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "worker-2",
            Labels = ["backend"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        await dispatch.DeliverLeaseAsync(teamId, userId, claim2!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim2.LeaseToken,
            Summary = "Round 2 fresh summary",
            PrUrl = "https://github.com/acme/repo/pull/1002",
        }, CancellationToken.None);
        foreach (var cb in deferredPostCommit.Drain())
            await cb(CancellationToken.None);

        resume.WaitResumes.Count.ShouldBe(2);
        foreach (var woke in resume.WaitResumes)
        {
            using var doc = JsonDocument.Parse(woke.PayloadJson!);
            doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
            doc.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/1002");
            doc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("Round 2 fresh summary");
        }
    }

    [Fact]
    public async Task Post_deadline_rework_preserves_pre_deadline_satisfaction_across_evaluator_timeout_node_and_reconciler()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var deadline = now - StuckRunReconcilerService.BoardCardDeadlineLostAfter - TimeSpan.FromMinutes(3);

        var postCommit = new InlinePostCommit();
        var boards = new BoardService(db, new NoopNotifier(), postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boards, new NoopNotifier(), postCommit, NullLogger<BoardDispatchService>.Instance);
        var waitNode = new BoardWaitCardNode(boards);

        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);
        var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Delivered before deadline then reworked after deadline",
            Labels = ["be"],
        }, BoardActor.Workflow(), CancellationToken.None);

        // 09:59 — Delivered BEFORE deadline (notification lost).
        var claim = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "worker-1",
            Labels = ["be"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        await dispatch.DeliverLeaseAsync(teamId, userId, claim!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim.LeaseToken,
            Summary = "Delivered at 09:59",
            PrUrl = "https://github.com/acme/repo/pull/959",
        }, CancellationToken.None);

        var deliveredEvent = await db.BoardCardEvent.SingleAsync(e => e.CardId == created.Card.Id && e.EventType == "Delivered");
        deliveredEvent.CreatedDate = deadline.AddMinutes(-1);
        await db.SaveChangesAsync();

        // 10:01 — Card reworked to PendingDispatch AFTER deadline (live status is now PendingDispatch and DeliveredAt is null).
        await boards.SetCardStatusAsync(teamId, created.Card.Id, BoardCardStatus.PendingDispatch, "Post-deadline rework", BoardActor.User(userId), CancellationToken.None);
        var reworkEvent = await db.BoardCardEvent.SingleAsync(e => e.CardId == created.Card.Id && e.EventType == "StatusChanged");
        reworkEvent.CreatedDate = deadline.AddMinutes(1);
        await db.SaveChangesAsync();

        // 1. Evaluator reconstructs state AT deadline -> satisfied at 09:59 (timedOut=false).
        var detail = await boards.GetCardDetailAsync(teamId, created.Card.Id, CancellationToken.None);
        detail!.Card.Status.ShouldBe(BoardCardStatus.PendingDispatch);
        detail.Card.DeliveredAt.ShouldBeNull();
        var satisfiedAt = BoardCardWaitEvaluator.ResolveSatisfiedAt(detail.Card, detail.Timeline, BoardCardWaitCondition.Delivered, deadline);
        BoardCardWaitEvaluator.IsSatisfiedBeforeDeadline(satisfiedAt, deadline).ShouldBeTrue("rework after deadline must not erase pre-deadline delivery");

        // 2. Timeout resume through BoardWaitCardNode preserves timedOut=false AND Round 1 status/prUrl/deliverySummary!
        var timeoutPayload = JsonSerializer.SerializeToElement(new
        {
            cardId = created.Card.Id,
            waitFor = "Delivered",
            timedOut = true,
            deadlineAt = deadline,
        });
        var nodeRes = await waitNode.RunAsync(BuildWaitContext(teamId, created.Card.Id, "Delivered", timeoutPayload), CancellationToken.None);
        nodeRes.Status.ShouldBe(NodeStatus.Success);
        nodeRes.Outputs["timedOut"].GetBoolean().ShouldBeFalse();
        nodeRes.Outputs["status"].GetString().ShouldBe("PendingReview");
        nodeRes.Outputs["prUrl"].GetString().ShouldBe("https://github.com/acme/repo/pull/959");
        nodeRes.Outputs["deliverySummary"].GetString().ShouldBe("Delivered at 09:59");
        nodeRes.Outputs["card"].GetProperty("status").GetString().ShouldBe("PendingReview");
        nodeRes.Outputs["card"].GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/959");
        nodeRes.Outputs["card"].GetProperty("deliverySummary").GetString().ShouldBe("Delivered at 09:59");

        // 3. Reconciler sweep wakes the wait with timedOut=false AND Round 1 status/prUrl/deliverySummary!
        var runId = Guid.NewGuid();
        var waitId = Guid.NewGuid();
        db.WorkflowRun.Add(new WorkflowRun { Id = runId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = deadline.AddMinutes(-10) });
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = waitId,
            RunId = runId,
            NodeId = "wait",
            IterationKey = "",
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = created.Card.Id.ToString(),
            Status = WorkflowWaitStatuses.Pending,
            WakeAt = deadline,
            PayloadJson = JsonSerializer.Serialize(new { cardId = created.Card.Id, waitFor = "Delivered", deadlineAt = deadline }),
            CreatedAt = deadline.AddMinutes(-10),
        });
        await db.SaveChangesAsync();

        var resume = new CapturingResumeService(db);
        var reconciler = new StuckRunReconcilerService(db, null!, resume, null!, null!, null!, NullLogger<StuckRunReconcilerService>.Instance);
        (await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None)).ShouldBe(1);
        resume.WaitResumes.Count.ShouldBe(1);
        resume.WaitResumes[0].WaitId.ShouldBe(waitId);
        resume.DeadlineResumes.ShouldBeEmpty();
        using (var recDoc = JsonDocument.Parse(resume.WaitResumes[0].PayloadJson!))
        {
            recDoc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
            recDoc.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
            recDoc.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/959");
            recDoc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("Delivered at 09:59");
            recDoc.RootElement.GetProperty("card").GetProperty("status").GetString().ShouldBe("PendingReview");
            recDoc.RootElement.GetProperty("card").GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/959");
            recDoc.RootElement.GetProperty("card").GetProperty("deliverySummary").GetString().ShouldBe("Delivered at 09:59");
        }

        // 4. Notifier path ALSO reconstructs Round 1 status/prUrl/deliverySummary while live card is PendingDispatch!
        var notifierRunId = Guid.NewGuid();
        var notifierWaitId = Guid.NewGuid();
        db.WorkflowRun.Add(new WorkflowRun { Id = notifierRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = deadline.AddMinutes(-10) });
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = notifierWaitId,
            RunId = notifierRunId,
            NodeId = "wait",
            IterationKey = "",
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = created.Card.Id.ToString(),
            Status = WorkflowWaitStatuses.Pending,
            WakeAt = deadline,
            PayloadJson = JsonSerializer.Serialize(new { cardId = created.Card.Id, waitFor = "Delivered", deadlineAt = deadline }),
            CreatedAt = deadline.AddMinutes(-10),
        });
        await db.SaveChangesAsync();

        var notifierResume = new CapturingResumeService(db);
        var notifier = new BoardCardWaitNotifier(db, new Lazy<IWorkflowResumeService>(() => notifierResume), NullLogger<BoardCardWaitNotifier>.Instance);
        await notifier.NotifyCardChangedAsync(detail.Card, CancellationToken.None);
        notifierResume.WaitResumes.Count.ShouldBe(1);
        using (var nDoc = JsonDocument.Parse(notifierResume.WaitResumes[0].PayloadJson!))
        {
            nDoc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
            nDoc.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
            nDoc.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/959");
            nDoc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("Delivered at 09:59");
        }

        // 5. Post-deadline SECOND delivery (10:01:30 PR B + Summary B) must NOT overwrite Round 1 on any of the 3 recovery paths,
        //    while a concurrent Round 2 wait parked after rework receives PR B + Summary B!
        var reworkSeq = (await boards.GetCardAsync(teamId, created.Card.Id, CancellationToken.None))!.LatestEventSequence;

        var claim2 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "worker-2",
            Labels = ["be"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        var delivery2 = await dispatch.DeliverLeaseAsync(teamId, userId, claim2!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim2.LeaseToken,
            Summary = "Second delivery at 10:01:30",
            PrUrl = "https://github.com/acme/repo/pull/1002",
        }, CancellationToken.None);
        var deliveredEvent2 = await db.BoardCardEvent
            .Where(e => e.CardId == created.Card.Id && e.EventType == "Delivered")
            .OrderByDescending(e => e.Sequence)
            .FirstAsync();
        deliveredEvent2.CreatedDate = deadline.AddSeconds(90);
        await db.SaveChangesAsync();

        // 5a. BoardWaitCardNode timeout resume still returns Round 1 PR A + Summary A (never PR B).
        var nodeResAfterSecondDelivery = await waitNode.RunAsync(BuildWaitContext(teamId, created.Card.Id, "Delivered", timeoutPayload), CancellationToken.None);
        nodeResAfterSecondDelivery.Status.ShouldBe(NodeStatus.Success);
        nodeResAfterSecondDelivery.Outputs["timedOut"].GetBoolean().ShouldBeFalse();
        nodeResAfterSecondDelivery.Outputs["status"].GetString().ShouldBe("PendingReview");
        nodeResAfterSecondDelivery.Outputs["prUrl"].GetString().ShouldBe("https://github.com/acme/repo/pull/959");
        nodeResAfterSecondDelivery.Outputs["deliverySummary"].GetString().ShouldBe("Delivered at 09:59");
        nodeResAfterSecondDelivery.Outputs["card"].GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/959");
        nodeResAfterSecondDelivery.Outputs["card"].GetProperty("deliverySummary").GetString().ShouldBe("Delivered at 09:59");

        // 5b. Reconciler still wakes a Round 1 wait with PR A + Summary A (never PR B).
        var rec2RunId = Guid.NewGuid();
        var rec2WaitId = Guid.NewGuid();
        db.WorkflowRun.Add(new WorkflowRun { Id = rec2RunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = deadline.AddMinutes(-10) });
        db.WorkflowRunWait.Add(new WorkflowRunWait
        {
            Id = rec2WaitId,
            RunId = rec2RunId,
            NodeId = "wait",
            IterationKey = "",
            WaitKind = WorkflowWaitKinds.BoardCard,
            Token = created.Card.Id.ToString(),
            Status = WorkflowWaitStatuses.Pending,
            WakeAt = deadline,
            PayloadJson = JsonSerializer.Serialize(new { cardId = created.Card.Id, waitFor = "Delivered", deadlineAt = deadline }),
            CreatedAt = deadline.AddMinutes(-10),
        });
        await db.SaveChangesAsync();

        var rec2Resume = new CapturingResumeService(db);
        var reconciler2 = new StuckRunReconcilerService(db, null!, rec2Resume, null!, null!, null!, NullLogger<StuckRunReconcilerService>.Instance);
        (await reconciler2.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None)).ShouldBe(1);
        rec2Resume.WaitResumes.Count.ShouldBe(1);
        using (var r2Doc = JsonDocument.Parse(rec2Resume.WaitResumes[0].PayloadJson!))
        {
            r2Doc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
            r2Doc.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
            r2Doc.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/959");
            r2Doc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("Delivered at 09:59");
            r2Doc.RootElement.GetProperty("card").GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/959");
        }

        // 5c. Notifier handles BOTH a Round 1 wait (deadline 10:00 -> PR A) AND a Round 2 wait (parked after rework -> PR B) accurately in one pass!
        var nRound1Run = Guid.NewGuid();
        var nRound1Wait = Guid.NewGuid();
        var nRound2Run = Guid.NewGuid();
        var nRound2Wait = Guid.NewGuid();
        db.WorkflowRun.AddRange(
            new WorkflowRun { Id = nRound1Run, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = deadline.AddMinutes(-10) },
            new WorkflowRun { Id = nRound2Run, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = deadline.AddMinutes(1) });
        db.WorkflowRunWait.AddRange(
            new WorkflowRunWait
            {
                Id = nRound1Wait,
                RunId = nRound1Run,
                NodeId = "wait",
                IterationKey = "",
                WaitKind = WorkflowWaitKinds.BoardCard,
                Token = created.Card.Id.ToString(),
                Status = WorkflowWaitStatuses.Pending,
                WakeAt = deadline,
                PayloadJson = JsonSerializer.Serialize(new { cardId = created.Card.Id, waitFor = "Delivered", deadlineAt = deadline }),
                CreatedAt = deadline.AddMinutes(-10),
            },
            new WorkflowRunWait
            {
                Id = nRound2Wait,
                RunId = nRound2Run,
                NodeId = "wait",
                IterationKey = "",
                WaitKind = WorkflowWaitKinds.BoardCard,
                Token = created.Card.Id.ToString(),
                Status = WorkflowWaitStatuses.Pending,
                WakeAt = deadline.AddMinutes(30),
                PayloadJson = JsonSerializer.Serialize(new { cardId = created.Card.Id, waitFor = "Delivered", deadlineAt = deadline.AddMinutes(30), parkedAtEventSequence = reworkSeq }),
                CreatedAt = deadline.AddMinutes(1),
            });
        await db.SaveChangesAsync();

        var nBothResume = new CapturingResumeService(db);
        var notifierBoth = new BoardCardWaitNotifier(db, new Lazy<IWorkflowResumeService>(() => nBothResume), NullLogger<BoardCardWaitNotifier>.Instance);
        await notifierBoth.NotifyCardChangedAsync(delivery2.Card, CancellationToken.None);
        nBothResume.WaitResumes.Count.ShouldBe(2);

        using (var r1Payload = JsonDocument.Parse(nBothResume.WaitResumes.Single(x => x.WaitId == nRound1Wait).PayloadJson!))
        {
            r1Payload.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
            r1Payload.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
            r1Payload.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/959");
            r1Payload.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("Delivered at 09:59");
        }
        using (var r2Payload = JsonDocument.Parse(nBothResume.WaitResumes.Single(x => x.WaitId == nRound2Wait).PayloadJson!))
        {
            r2Payload.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
            r2Payload.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
            r2Payload.RootElement.GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/1002");
            r2Payload.RootElement.GetProperty("deliverySummary").GetString().ShouldBe("Second delivery at 10:01:30");
        }
    }

    [Fact]
    public async Task Post_deadline_pr_url_update_without_rework_preserves_matched_delivery_pr_across_notifier_timeout_and_reconciler()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var deadline = now - StuckRunReconcilerService.BoardCardDeadlineLostAfter - TimeSpan.FromMinutes(3);

        var postCommit = new InlinePostCommit();
        var boards = new BoardService(db, new NoopNotifier(), postCommit, NullLogger<BoardService>.Instance);
        var dispatch = new BoardDispatchService(db, boards, new NoopNotifier(), postCommit, NullLogger<BoardDispatchService>.Instance);
        var waitNode = new BoardWaitCardNode(boards);

        var group = await boards.CreateGroupAsync(teamId, new CreateBoardGroupInput { Name = "G" }, userId, CancellationToken.None);
        var board = await boards.CreateBoardAsync(teamId, new CreateBoardInput { GroupId = group.Id, Name = "B" }, userId, CancellationToken.None);

        // Case 1: 09:59 Agent delivers PR A (notification lost), 10:00 deadline, 10:01 board.update_card changes PR URL to PR B (no rework, no second delivery).
        var cardWithPr = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Post-deadline PR URL edit",
            Labels = ["be"],
        }, BoardActor.Workflow(), CancellationToken.None);

        var claim1 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "worker-pr-a",
            AgentName = "Agent Alpha",
            Labels = ["be"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        var delivered1 = await dispatch.DeliverLeaseAsync(teamId, userId, claim1!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim1.LeaseToken,
            Summary = "Delivered PR A at 09:59",
            PrUrl = "https://github.com/acme/repo/pull/101",
        }, CancellationToken.None);
        var deliveredEv1 = await db.BoardCardEvent.SingleAsync(e => e.CardId == cardWithPr.Card.Id && e.EventType == "Delivered");
        deliveredEv1.CreatedDate = deadline.AddMinutes(-1);
        await db.SaveChangesAsync();

        var updatedCard1 = await boards.UpdateCardAsync(teamId, cardWithPr.Card.Id, new UpdateBoardCardInput
        {
            PrUrl = "https://github.com/acme/repo/pull/202",
        }, BoardActor.Workflow(), CancellationToken.None);
        updatedCard1.Status.ShouldBe(BoardCardStatus.PendingReview);
        updatedCard1.PrUrl.ShouldBe("https://github.com/acme/repo/pull/202");
        var updatedEv1 = await db.BoardCardEvent.SingleAsync(e => e.CardId == cardWithPr.Card.Id && e.EventType == "Updated");
        updatedEv1.CreatedDate = deadline.AddMinutes(1);
        await db.SaveChangesAsync();

        // Case 2: 09:59 Agent delivers WITHOUT a PR URL (null), 10:00 deadline, 10:01 board.update_card sets PR URL to PR C -> must stay null.
        var cardWithoutPr = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Post-deadline PR URL added after null delivery",
            Labels = ["fe"],
        }, BoardActor.Workflow(), CancellationToken.None);

        var claim2 = await dispatch.ClaimLeaseAsync(teamId, userId, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = "worker-null-pr",
            AgentName = "Agent Beta",
            Labels = ["fe"],
            Scope = BoardDispatchScope.TeamPool,
        }, CancellationToken.None);
        await dispatch.DeliverLeaseAsync(teamId, userId, claim2!.Lease.Id, new DeliverBoardCardLeaseInput
        {
            LeaseToken = claim2.LeaseToken,
            Summary = "Delivered without PR at 09:59",
            PrUrl = null,
        }, CancellationToken.None);
        var deliveredEv2 = await db.BoardCardEvent.SingleAsync(e => e.CardId == cardWithoutPr.Card.Id && e.EventType == "Delivered");
        deliveredEv2.CreatedDate = deadline.AddMinutes(-1);
        await db.SaveChangesAsync();

        var updatedCard2 = await boards.UpdateCardAsync(teamId, cardWithoutPr.Card.Id, new UpdateBoardCardInput
        {
            PrUrl = "https://github.com/acme/repo/pull/303",
        }, BoardActor.Workflow(), CancellationToken.None);
        updatedCard2.PrUrl.ShouldBe("https://github.com/acme/repo/pull/303");

        // Case 3: 09:59 Status-only move to PendingReview with PR D (no Delivered event), 10:00 deadline, 10:01 board.update_card sets PR E -> must preserve PR D.
        var statusOnlyCard = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = board.Id,
            Title = "Status-only PendingReview before post-deadline PR edit",
            PrUrl = "https://github.com/acme/repo/pull/404",
        }, BoardActor.Workflow(), CancellationToken.None);
        await boards.SetCardStatusAsync(teamId, statusOnlyCard.Card.Id, BoardCardStatus.PendingReview, "Manual review", BoardActor.User(userId), CancellationToken.None);
        var statusEv3 = await db.BoardCardEvent.SingleAsync(e => e.CardId == statusOnlyCard.Card.Id && e.EventType == "StatusChanged");
        statusEv3.CreatedDate = deadline.AddMinutes(-1);
        await db.SaveChangesAsync();

        var updatedCard3 = await boards.UpdateCardAsync(teamId, statusOnlyCard.Card.Id, new UpdateBoardCardInput
        {
            PrUrl = "https://github.com/acme/repo/pull/505",
        }, BoardActor.Workflow(), CancellationToken.None);
        updatedCard3.PrUrl.ShouldBe("https://github.com/acme/repo/pull/505");

        async Task VerifyAllThreePathsAsync(Guid cardId, BoardCardDto liveCard, string waitFor, string? expectedPrUrl, string? expectedSummary)
        {
            // Path 1: BoardWaitCardNode timeout resume.
            var timeoutPayload = JsonSerializer.SerializeToElement(new
            {
                cardId,
                waitFor,
                timedOut = true,
                deadlineAt = deadline,
            });
            var nodeRes = await waitNode.RunAsync(BuildWaitContext(teamId, cardId, waitFor, timeoutPayload), CancellationToken.None);
            nodeRes.Status.ShouldBe(NodeStatus.Success);
            nodeRes.Outputs["timedOut"].GetBoolean().ShouldBeFalse();
            nodeRes.Outputs["status"].GetString().ShouldBe("PendingReview");
            if (expectedPrUrl == null)
            {
                nodeRes.Outputs["prUrl"].ValueKind.ShouldBe(JsonValueKind.Null);
                nodeRes.Outputs["card"].GetProperty("prUrl").ValueKind.ShouldBe(JsonValueKind.Null);
            }
            else
            {
                nodeRes.Outputs["prUrl"].GetString().ShouldBe(expectedPrUrl);
                nodeRes.Outputs["card"].GetProperty("prUrl").GetString().ShouldBe(expectedPrUrl);
            }
            if (expectedSummary != null)
            {
                nodeRes.Outputs["deliverySummary"].GetString().ShouldBe(expectedSummary);
                nodeRes.Outputs["card"].GetProperty("deliverySummary").GetString().ShouldBe(expectedSummary);
            }

            // Path 2: BoardCardWaitNotifier (e.g. delayed delivery callback firing after post-deadline board.update_card).
            var notifierRunId = Guid.NewGuid();
            var notifierWaitId = Guid.NewGuid();
            db.WorkflowRun.Add(new WorkflowRun { Id = notifierRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = deadline.AddMinutes(-10) });
            db.WorkflowRunWait.Add(new WorkflowRunWait
            {
                Id = notifierWaitId,
                RunId = notifierRunId,
                NodeId = "wait",
                IterationKey = "",
                WaitKind = WorkflowWaitKinds.BoardCard,
                Token = cardId.ToString(),
                Status = WorkflowWaitStatuses.Pending,
                WakeAt = deadline,
                PayloadJson = JsonSerializer.Serialize(new { cardId, waitFor, deadlineAt = deadline }),
                CreatedAt = deadline.AddMinutes(-10),
            });
            await db.SaveChangesAsync();

            var notifierResume = new CapturingResumeService(db);
            var notifier = new BoardCardWaitNotifier(db, new Lazy<IWorkflowResumeService>(() => notifierResume), NullLogger<BoardCardWaitNotifier>.Instance);
            await notifier.NotifyCardChangedAsync(liveCard, CancellationToken.None);
            notifierResume.WaitResumes.Count.ShouldBe(1);
            using (var nDoc = JsonDocument.Parse(notifierResume.WaitResumes[0].PayloadJson!))
            {
                nDoc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
                nDoc.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
                if (expectedPrUrl == null)
                {
                    nDoc.RootElement.GetProperty("prUrl").ValueKind.ShouldBe(JsonValueKind.Null);
                    nDoc.RootElement.GetProperty("card").GetProperty("prUrl").ValueKind.ShouldBe(JsonValueKind.Null);
                }
                else
                {
                    nDoc.RootElement.GetProperty("prUrl").GetString().ShouldBe(expectedPrUrl);
                    nDoc.RootElement.GetProperty("card").GetProperty("prUrl").GetString().ShouldBe(expectedPrUrl);
                }
                if (expectedSummary != null)
                {
                    nDoc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe(expectedSummary);
                    nDoc.RootElement.GetProperty("card").GetProperty("deliverySummary").GetString().ShouldBe(expectedSummary);
                }
            }

            // Path 3: StuckRunReconcilerService background sweep.
            var recRunId = Guid.NewGuid();
            var recWaitId = Guid.NewGuid();
            db.WorkflowRun.Add(new WorkflowRun { Id = recRunId, TeamId = teamId, RunRequestId = Guid.NewGuid(), SourceType = WorkflowRunSourceTypes.Manual, Status = WorkflowRunStatus.Suspended, CreatedDate = deadline.AddMinutes(-10) });
            db.WorkflowRunWait.Add(new WorkflowRunWait
            {
                Id = recWaitId,
                RunId = recRunId,
                NodeId = "wait",
                IterationKey = "",
                WaitKind = WorkflowWaitKinds.BoardCard,
                Token = cardId.ToString(),
                Status = WorkflowWaitStatuses.Pending,
                WakeAt = deadline,
                PayloadJson = JsonSerializer.Serialize(new { cardId, waitFor, deadlineAt = deadline }),
                CreatedAt = deadline.AddMinutes(-10),
            });
            await db.SaveChangesAsync();

            var recResume = new CapturingResumeService(db);
            var reconciler = new StuckRunReconcilerService(db, null!, recResume, null!, null!, null!, NullLogger<StuckRunReconcilerService>.Instance);
            (await reconciler.RecoverStrandedBoardCardWaitsAsync(CancellationToken.None)).ShouldBe(1);
            recResume.WaitResumes.Count.ShouldBe(1);
            recResume.DeadlineResumes.ShouldBeEmpty();
            using (var rDoc = JsonDocument.Parse(recResume.WaitResumes[0].PayloadJson!))
            {
                rDoc.RootElement.GetProperty("timedOut").GetBoolean().ShouldBeFalse();
                rDoc.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
                if (expectedPrUrl == null)
                {
                    rDoc.RootElement.GetProperty("prUrl").ValueKind.ShouldBe(JsonValueKind.Null);
                    rDoc.RootElement.GetProperty("card").GetProperty("prUrl").ValueKind.ShouldBe(JsonValueKind.Null);
                }
                else
                {
                    rDoc.RootElement.GetProperty("prUrl").GetString().ShouldBe(expectedPrUrl);
                    rDoc.RootElement.GetProperty("card").GetProperty("prUrl").GetString().ShouldBe(expectedPrUrl);
                }
                if (expectedSummary != null)
                {
                    rDoc.RootElement.GetProperty("deliverySummary").GetString().ShouldBe(expectedSummary);
                    rDoc.RootElement.GetProperty("card").GetProperty("deliverySummary").GetString().ShouldBe(expectedSummary);
                }
            }
        }

        await VerifyAllThreePathsAsync(cardWithPr.Card.Id, delivered1.Card, "Delivered", "https://github.com/acme/repo/pull/101", "Delivered PR A at 09:59");
        await VerifyAllThreePathsAsync(cardWithoutPr.Card.Id, updatedCard2, "Delivered", null, "Delivered without PR at 09:59");
        await VerifyAllThreePathsAsync(statusOnlyCard.Card.Id, updatedCard3, "PendingReview", "https://github.com/acme/repo/pull/404", null);
    }

    private sealed class QueuedPostCommit : IPostCommitActions
    {
        private readonly List<Func<CancellationToken, Task>> _callbacks = new();
        public Task RunAfterCommitAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken = default)
        {
            _callbacks.Add(action);
            return Task.CompletedTask;
        }
        public List<Func<CancellationToken, Task>> Drain()
        {
            var copy = _callbacks.ToList();
            _callbacks.Clear();
            return copy;
        }
        public Task RunAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int CreateCheckpoint() => _callbacks.Count;
        public void RollbackTo(int checkpoint)
        {
            if (checkpoint < _callbacks.Count) _callbacks.RemoveRange(checkpoint, _callbacks.Count - checkpoint);
        }
    }

    private sealed class FlakyResumeService : IWorkflowResumeService
    {
        private readonly Guid _throwForWaitId;
        private readonly List<Guid> _wokeIds;

        public FlakyResumeService(Guid throwForWaitId, List<Guid> wokeIds)
        {
            _throwForWaitId = throwForWaitId;
            _wokeIds = wokeIds;
        }

        public Task<bool> ResumeWaitAsync(Guid runId, Guid waitId, string? resumePayloadJson, CancellationToken cancellationToken)
        {
            if (waitId == _throwForWaitId) throw new InvalidOperationException("Simulated transient failure");
            _wokeIds.Add(waitId);
            return Task.FromResult(true);
        }

        public Task<bool> ResumeByDeadlineAsync(Guid waitId, string timeoutPayloadJson, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> ResumeOnWaitCompletionAsync(Guid runId, Guid waitId, string resumePayloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> ResumeByCallbackTokenAsync(string token, string bodyJson, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ActionResumeResult> ResumeByActionTokenAsync(string token, string actionKey, Guid actorUserId, string? comment, IReadOnlyDictionary<string, JsonElement>? values, Guid teamId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoopNotifier : IBoardCardWaitNotifier
    {
        public Task NotifyCardChangedAsync(BoardCardDto card, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyCardArchivedAsync(BoardCardDto card, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyBoardsDeletedAsync(Guid teamId, IReadOnlyList<Guid> boardIds, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static void AssertJsonElementsEqual(JsonElement expected, JsonElement actual, string path = "$")
    {
        actual.ValueKind.ShouldBe(expected.ValueKind, $"Mismatch at {path}: expected {expected.ValueKind} ({expected}), actual {actual.ValueKind} ({actual})");

        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                var expProps = expected.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                var actProps = actual.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                actProps.Keys.OrderBy(k => k).ShouldBe(expProps.Keys.OrderBy(k => k), $"Property keys differ at {path}");
                foreach (var (name, val) in expProps)
                    AssertJsonElementsEqual(val, actProps[name], $"{path}.{name}");
                break;
            case JsonValueKind.Array:
                var expItems = expected.EnumerateArray().ToList();
                var actItems = actual.EnumerateArray().ToList();
                actItems.Count.ShouldBe(expItems.Count, $"Array length differs at {path}");
                for (var i = 0; i < expItems.Count; i++)
                    AssertJsonElementsEqual(expItems[i], actItems[i], $"{path}[{i}]");
                break;
            default:
                actual.GetRawText().ShouldBe(expected.GetRawText(), $"Value differs at {path}");
                break;
        }
    }
}
