using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Authority.Exceptions;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Eval;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Core.Services.Workflows.Lifecycle;
using CodeSpace.IntegrationTests.Workflows.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Commands.Workflows;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Dtos.Workflows;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Boards;

public sealed partial class BoardWp5DispatchIntegrationFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Definition_worker_after_workflow_success_rechecks_permissions_before_launch(bool revoke)
    {
        if (OperatingSystem.IsWindows()) return;
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var definitionId = await SeedDefinitionAsync(teamId, ownerId);
        var requestId = Guid.NewGuid();
        var minimal = WorkflowsTestSeed.MinimalDefinition();
        var dispatch = new NodeDefinition
        {
            Id = "issue", TypeKey = "board.create_card", Config = WorkflowsTestSeed.EmptyJson(),
            Inputs = JsonSerializer.SerializeToElement(new
            {
                boardId, title = "Independent task", splitMode = "single", dispatchMode = "Builtin",
                agentDefinitionId = definitionId, executionRequestId = requestId,
            }),
        };
        using var author = _fixture.BeginScopeAs(ownerId, teamId);
        var workflowId = await author.Resolve<IMediator>().Send(new CreateWorkflowCommand
        {
            Name = $"wp5-dispatch-{Guid.NewGuid():N}", Activations = [], Enabled = true,
            Definition = minimal with
            {
                Nodes = [minimal.Nodes.First(), dispatch, minimal.Nodes.Last()],
                Edges = [new() { From = "start", To = "issue" }, new() { From = "issue", To = "end" }],
            },
        });
        var sourceId = await WorkflowsTestSeed.SeedAdmittedManualRunAsync(_fixture, workflowId, teamId);
        using (var engine = _fixture.BeginScope())
            await engine.Resolve<IWorkflowEngine>().ExecuteRunAsync(sourceId, CancellationToken.None);

        using var verify = _fixture.BeginScope();
        var db = verify.Resolve<CodeSpaceDbContext>();
        var source = await db.WorkflowRun.AsNoTracking().SingleAsync(row => row.Id == sourceId);
        source.Status.ShouldBe(WorkflowRunStatus.Success, source.Error);
        var queued = await db.AgentRun.AsNoTracking().SingleAsync(row => row.TeamId == teamId);
        queued.Status.ShouldBe(AgentRunStatus.Queued);
        if (revoke)
            await db.TeamMembership.Where(row => row.TeamId == teamId && row.UserId == ownerId).ExecuteDeleteAsync();

        using (var worker = _fixture.BeginScope(builder => builder.RegisterInstance(
            new AgentHarnessRegistry([new BoardWorkerHarness()])).As<IAgentHarnessRegistry>()))
            await worker.Resolve<IAgentRunExecutor>().ExecuteAsync(queued.Id, CancellationToken.None);

        var run = await db.AgentRun.AsNoTracking().SingleAsync(row => row.Id == queued.Id);
        var result = JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options).ShouldNotBeNull();
        if (revoke)
        {
            result.ExitReason.ShouldBe("authority-denied");
            run.Status.ShouldBe(AgentRunStatus.Failed);
            run.StartedAt.ShouldBeNull();
            return;
        }
        run.Status.ShouldBe(AgentRunStatus.Succeeded, run.Error);
        result.Summary.ShouldBe("board-worker-complete");
        run.WorkflowRunId.ShouldBeNull();
        await verify.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);
        var card = await db.BoardCard.AsNoTracking().SingleAsync(row => row.BoardId == boardId);
        card.Status.ShouldBe(BoardCardStatus.Done);
        var input = new DispatchBoardCardInput { TargetMode = "Builtin", AgentDefinitionId = definitionId, ExecutionRequestId = requestId };
        var replay = await verify.Resolve<IBoardCardDispatchService>().DispatchCardAsync(
            teamId, card.Id, input, BoardActor.Workflow(sourceId), CancellationToken.None);
        replay.AgentRunId.ShouldBe(run.Id);
        var error = await Should.ThrowAsync<BoardException>(() => verify.Resolve<IBoardCardDispatchService>().DispatchCardAsync(
            teamId, card.Id, input, BoardActor.Workflow(Guid.NewGuid()), CancellationToken.None));
        error.Kind.ShouldBe(FailureKind.Conflict);
    }

    private sealed class BoardWorkerHarness(Action? beforeLaunch = null) : IAgentHarness
    {
        public string Kind => "codex-cli";
        public string Version => "test";
        public IReadOnlyList<string> Models => ["private-model"];
        public SandboxSpec BuildInvocation(AgentTask task)
        {
            beforeLaunch?.Invoke();
            return new SandboxSpec
            {
                Command = "/bin/sh", Args = ["-c", "echo board-worker-complete"],
                WorkingDirectory = task.WorkspaceDirectory, TimeoutSeconds = 30,
            };
        }
        public IReadOnlyList<AgentEvent> ParseEvents(string rawLine) =>
            [new AgentEvent { Kind = AgentEventKind.AssistantMessage, Text = rawLine.Trim() }];
        public IAgentEventFolder CreateFolder() => new TestEventFolder((fold, exitCode) => new AgentRunResult
        {
            Status = exitCode == 0 ? AgentRunStatus.Succeeded : AgentRunStatus.Failed,
            Summary = fold.LastText, ExitReason = "completed",
        });
    }

    private async Task<(Guid SourceId, Guid WorkflowId, BoardCardDto Card)> SeedWorkflowDispatchAsync()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var definitionId = await SeedDefinitionAsync(teamId, ownerId);
        using var author = _fixture.BeginScopeAs(ownerId, teamId);
        var workflowId = await author.Resolve<IMediator>().Send(new CreateWorkflowCommand
        {
            Name = $"wp5-source-{Guid.NewGuid():N}", Definition = WorkflowsTestSeed.MinimalDefinition(),
            Activations = [], Enabled = true,
        });
        var sourceId = await WorkflowsTestSeed.SeedAdmittedManualRunAsync(_fixture, workflowId, teamId);
        using var worker = _fixture.BeginScope();
        var result = await worker.Resolve<IBoardCardDispatchService>().CreateAndDispatchCardsAsync(teamId,
            new CreateBoardCardInput { BoardId = boardId, Title = "Check authority", SplitMode = "single" },
            new DispatchBoardCardInput { TargetMode = "Builtin", AgentDefinitionId = definitionId },
            BoardActor.Workflow(sourceId), CancellationToken.None);
        return (sourceId, workflowId, result.Created.Card);
    }

    [Theory]
    [InlineData(WorkflowRunStatus.Cancelled, 0, AgentRunStatus.Cancelled, "parent-terminal")]
    [InlineData(WorkflowRunStatus.Failure, 0, AgentRunStatus.Cancelled, "parent-terminal")]
    [InlineData(WorkflowRunStatus.Success, 0, AgentRunStatus.Succeeded, "completed")]
    [InlineData(WorkflowRunStatus.Success, 1, AgentRunStatus.Failed, "authority-denied")]
    public async Task Definition_worker_rechecks_source_after_claim_before_sandbox(
        WorkflowRunStatus status, int generation, AgentRunStatus expected, string exitReason)
    {
        if (OperatingSystem.IsWindows()) return;
        var (sourceId, _, card) = await SeedWorkflowDispatchAsync();
        var runId = card.CurrentAgentRunId.ShouldNotBeNull();
        using var verify = _fixture.BeginScope();
        var db = verify.Resolve<CodeSpaceDbContext>();
        var harness = new BoardWorkerHarness(() =>
        {
            db.AgentRun.AsNoTracking().Single(row => row.Id == runId).Status.ShouldBe(AgentRunStatus.Running);
            db.WorkflowRun.Where(row => row.Id == sourceId).ExecuteUpdate(update => update
                .SetProperty(row => row.Status, status).SetProperty(row => row.Generation, generation));
        });
        using var worker = _fixture.BeginScope(builder => builder.RegisterInstance(
            new AgentHarnessRegistry([harness])).As<IAgentHarnessRegistry>());
        await worker.Resolve<IAgentRunExecutor>().ExecuteAsync(runId, CancellationToken.None);
        var run = await db.AgentRun.AsNoTracking().SingleAsync(row => row.Id == runId);
        run.StartedAt.ShouldNotBeNull();
        run.Status.ShouldBe(expected, run.Error);
        if (expected != AgentRunStatus.Succeeded) run.RunnerHandleJson.ShouldBeNull();
        JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options)!.ExitReason.ShouldBe(exitReason);
    }

    [Theory]
    [InlineData(WorkflowRunStatus.Cancelled)]
    [InlineData(WorkflowRunStatus.Failure)]
    public async Task Definition_continue_does_not_authorize_previous_generation(WorkflowRunStatus status)
    {
        var (sourceId, _, card) = await SeedWorkflowDispatchAsync();
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var records = scope.Resolve<IRunRecordLogger>();
        var empty = new Dictionary<string, JsonElement>();
        await records.NodeStartedAsync(sourceId, "end", "", empty, empty, CancellationToken.None);
        if (status == WorkflowRunStatus.Failure)
            await records.NodeFailedAsync(sourceId, "end", "", "Failed", TimeSpan.Zero, CancellationToken.None);
        await db.WorkflowRun.Where(row => row.Id == sourceId).ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, status));
        (await scope.Resolve<IWorkflowService>().ContinueRunAsync(sourceId, card.TeamId, CancellationToken.None)).ShouldBeTrue();
        var revived = await db.WorkflowRun.AsNoTracking().SingleAsync(row => row.Id == sourceId);
        revived.Generation.ShouldBe(1);
        var error = await Should.ThrowAsync<AgentAuthorityDeniedException>(() => scope.Resolve<IAgentRunService>()
            .ClaimOwnershipAsync(card.CurrentAgentRunId.ShouldNotBeNull(), CancellationToken.None));
        error.Reason.ShouldBe("workflow-generation-mismatch");
    }

    [Fact]
    public async Task Definition_only_current_walk_can_dispatch_in_revived_generation()
    {
        var (sourceId, _, card) = await SeedWorkflowDispatchAsync();
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await db.WorkflowRun.Where(row => row.Id == sourceId).ExecuteUpdateAsync(update => update.SetProperty(row => row.Generation, 1));
        var create = new CreateBoardCardInput { BoardId = card.BoardId, Title = "New generation", SplitMode = "single" };
        var input = new DispatchBoardCardInput { TargetMode = "Builtin", AgentDefinitionId = card.AgentDefinitionId };
        Task<CreateAndDispatchBoardCardsResult> DispatchAsync() => scope.Resolve<IBoardCardDispatchService>()
            .CreateAndDispatchCardsAsync(card.TeamId, create, input, BoardActor.Workflow(sourceId), CancellationToken.None);
        using (RunGenerationFence.Claim(sourceId, 0))
            await Should.ThrowAsync<RunSupersededException>(DispatchAsync);
        using var current = RunGenerationFence.Claim(sourceId, 1);
        var runId = (await DispatchAsync()).Created.Card.CurrentAgentRunId.ShouldNotBeNull();
        (await scope.Resolve<IAgentRunService>().ClaimOwnershipAsync(runId, CancellationToken.None)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Definition_claim_rejects_unverifiable_generation_even_on_first_walk()
    {
        var (_, _, card) = await SeedWorkflowDispatchAsync();
        var runId = card.CurrentAgentRunId.ShouldNotBeNull();
        using var scope = _fixture.BeginScope();
        await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE agent_run SET task_jsonb = task_jsonb - 'boardWorkflowGeneration' WHERE id = {runId}");
        var error = await Should.ThrowAsync<AgentAuthorityDeniedException>(() => scope.Resolve<IAgentRunService>()
            .ClaimOwnershipAsync(runId, CancellationToken.None));
        error.Reason.ShouldBe("workflow-generation-mismatch");
    }

    [Theory]
    [InlineData(WorkflowRunStatus.Failure)]
    [InlineData(WorkflowRunStatus.Cancelled)]
    [InlineData(WorkflowRunStatus.Success)]
    public async Task Definition_claim_rejects_failed_cancelled_or_mismatched_workflow_source(WorkflowRunStatus status)
    {
        var (sourceId, workflowId, card) = await SeedWorkflowDispatchAsync();
        var teamId = card.TeamId;
        using var worker = _fixture.BeginScope();
        var db = worker.Resolve<CodeSpaceDbContext>();
        await db.WorkflowRun.Where(row => row.Id == sourceId).ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, status));
        if (status == WorkflowRunStatus.Success)
        {
            var differentSource = await WorkflowsTestSeed.SeedAdmittedManualRunAsync(_fixture, workflowId, teamId);
            await db.BoardCardEvent.Where(row => row.CardId == card.Id && row.EventType == "Dispatched")
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ActorId, differentSource));
        }
        using var claimant = _fixture.BeginScope();
        var error = await Should.ThrowAsync<AgentAuthorityDeniedException>(() => claimant.Resolve<IAgentRunService>()
            .ClaimOwnershipAsync(card.CurrentAgentRunId.ShouldNotBeNull(), CancellationToken.None));
        error.Reason.ShouldBe(status == WorkflowRunStatus.Success ? "receipt-mismatch" : "workflow-terminal");
    }

    [Fact]
    public async Task Definition_workflow_dispatch_uses_verified_run_authority_without_an_http_user()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var definitionId = await SeedDefinitionAsync(teamId, ownerId);
        using var author = _fixture.BeginScopeAs(ownerId, teamId);
        var workflowId = await author.Resolve<IMediator>().Send(new CreateWorkflowCommand
        {
            Name = $"wp5-agent-{Guid.NewGuid():N}", Definition = WorkflowsTestSeed.MinimalDefinition(),
            Activations = [], Enabled = true,
        });
        var workflowRunId = await WorkflowsTestSeed.SeedManualRunAsync(_fixture, workflowId, teamId);
        var input = new DispatchBoardCardInput { TargetMode = "Builtin", AgentDefinitionId = definitionId };
        var create = new CreateBoardCardInput { BoardId = boardId, Title = "Workflow task", SplitMode = "single" };
        using var worker = _fixture.BeginScope();
        var result = await worker.Resolve<IBoardCardDispatchService>().CreateAndDispatchCardsAsync(
            teamId, create, input, BoardActor.Workflow(workflowRunId), CancellationToken.None);
        result.Created.Card.AgentDefinitionId.ShouldBe(definitionId);
        var run = await worker.Resolve<CodeSpaceDbContext>().AgentRun.AsNoTracking()
            .SingleAsync(row => row.Id == result.Created.Card.CurrentAgentRunId);
        run.WorkflowRunId.ShouldBeNull();
        var task = JsonSerializer.Deserialize<AgentTask>(run.TaskJson, AgentJson.Options).ShouldNotBeNull();
        task.ExecutionAuthority?.LogicalRunId.ShouldBe(workflowRunId);
        task.BoardWorkflowGeneration.ShouldBe(0);
        var copy = await author.Resolve<IAgentRunService>().CreateAsync(task, teamId, null, null, cancellationToken: CancellationToken.None);
        JsonSerializer.Deserialize<AgentTask>(copy.TaskJson, AgentJson.Options)!.BoardWorkflowGeneration.ShouldBeNull();
        using var background = _fixture.BeginScope();
        await Should.ThrowAsync<AgentAuthorityDeniedException>(() => background.Resolve<IAgentRunService>()
            .CreateAsync(task, teamId, null, null, cancellationToken: CancellationToken.None));

        using var invalid = _fixture.BeginScopeAs(ownerId, teamId);
        await Should.ThrowAsync<BoardException>(() => invalid.Resolve<IBoardCardDispatchService>().CreateAndDispatchCardsAsync(
            teamId, create with { Title = "Invalid workflow" }, input, BoardActor.Workflow(Guid.NewGuid()), CancellationToken.None));
        using var verify = _fixture.BeginScope();
        (await verify.Resolve<CodeSpaceDbContext>().BoardCard.CountAsync(row => row.BoardId == boardId)).ShouldBe(1);

        var foreign = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var otherAgent = await SeedDefinitionAsync(foreign.TeamId, foreign.OwnerId);
        using var other = _fixture.BeginScopeAs(foreign.OwnerId, foreign.TeamId);
        var denied = await Should.ThrowAsync<BoardException>(() => other.Resolve<IBoardCardDispatchService>()
            .CreateAndDispatchCardsAsync(foreign.TeamId, create with { BoardId = foreign.BoardId },
                input with { AgentDefinitionId = otherAgent }, BoardActor.Workflow(workflowRunId), CancellationToken.None));
        denied.Kind.ShouldBe(FailureKind.Conflict);
        (await verify.Resolve<CodeSpaceDbContext>().AgentRun.AnyAsync(row => row.TeamId == foreign.TeamId)).ShouldBeFalse();
        (await verify.Resolve<CodeSpaceDbContext>().BoardCard.AnyAsync(row => row.BoardId == foreign.BoardId)).ShouldBeFalse();
    }

    [Fact]
    public async Task Definition_cannot_replace_a_closed_inline_request_but_can_be_selected_on_explicit_redispatch()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var card = await CreateCardAsync(teamId, ownerId, boardId, "Inline", [], null);
        var command = new DispatchBoardCardCommand
        {
            CardId = card.Id, TargetMode = "Builtin", ExecutionRequestId = Guid.NewGuid(),
        };
        var first = await DispatchAsync(teamId, ownerId, command);
        first.Card.AgentDefinitionId.ShouldBeNull();
        first.Card.AgentDefinitionName.ShouldBeNull();
        var selected = command with { AgentDefinitionId = await SeedDefinitionAsync(teamId, ownerId) };
        await AssertDefinitionConflictAsync(teamId, ownerId, selected);
        await FinishDefinitionRunAsync(first.AgentRunId.ShouldNotBeNull(), AgentRunStatus.Failed);
        (await DispatchAsync(teamId, ownerId, command)).AgentRunId.ShouldBe(first.AgentRunId);
        await AssertDefinitionConflictAsync(teamId, ownerId, selected);
        var next = await DispatchAsync(teamId, ownerId, selected with { ExecutionRequestId = Guid.NewGuid() });
        next.AssignmentRevision.ShouldBe(2);
        next.Card.AgentDefinitionName.ShouldBe("Analyst");
        next.AgentRunId.ShouldNotBe(first.AgentRunId);
    }

    [Fact]
    public async Task Definition_dispatch_freezes_configuration_and_replays_after_edit_and_deletion()
    {
        var (teamId, ownerId, boardId, repoId) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var card = await CreateCardAsync(teamId, ownerId, boardId, "Title", [], null, repoId, "Card goal");
        var definitionId = await SeedDefinitionAsync(teamId, ownerId);
        var command = new DispatchBoardCardCommand
        {
            CardId = card.Id, TargetMode = "Builtin", AgentDefinitionId = definitionId,
            ExecutionRequestId = Guid.NewGuid(), CommitSha = "abcdef1234567890abcdef1234567890abcdef12",
            AcceptanceCriteria = "Run tests", DispatchTimeoutSeconds = 600,
        };
        var first = await DispatchAsync(teamId, ownerId, command);
        first.Card.AgentDefinitionId.ShouldBe(definitionId);
        first.Card.AgentDefinitionName.ShouldBe("Analyst");
        var runId = first.AgentRunId.ShouldNotBeNull();
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var run = await db.AgentRun.SingleAsync(row => row.Id == runId);
            run.AgentDefinitionId.ShouldBe(definitionId);
            var task = JsonSerializer.Deserialize<AgentTask>(run.TaskJson, AgentJson.Options).ShouldNotBeNull();
            task.Goal.ShouldBe("Card goal");
            task.DisplayTitle.ShouldBe("Title");
            task.RepositoryId.ShouldBe(repoId);
            task.Workspace?.Primary?.PinnedSha.ShouldBe(command.CommitSha);
            task.AcceptanceCriteria.ShouldBe(command.AcceptanceCriteria);
            task.AgentDefinitionId.ShouldBe(definitionId);
            task.SystemPrompt.ShouldBe("private-prompt");
            task.Model.ShouldBe("private-model");
            task.Tools.ShouldNotBeNull().Single().ShouldBe("private-tool");
            task.Skills.ShouldNotBeNull().Single().Body.ShouldBe("private-skill");
            var definition = await db.AgentDefinition.SingleAsync(row => row.Id == definitionId);
            definition.Name = "Changed";
            definition.SystemPrompt = "Changed";
            definition.Model = "Changed";
            await db.SaveChangesAsync();
        }

        var replay = await DispatchAsync(teamId, ownerId, command);
        replay.AgentRunId.ShouldBe(runId);
        replay.Card.AgentDefinitionName.ShouldBe("Analyst");
        await AssertDefinitionConflictAsync(teamId, ownerId, command with { AgentDefinitionId = Guid.NewGuid() });
        await AssertDefinitionConflictAsync(teamId, ownerId, command with { AgentDefinitionId = null });
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            (await db.AgentDefinition.SingleAsync(row => row.Id == definitionId)).DeletedDate = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        (await DispatchAsync(teamId, ownerId, command)).AgentRunId.ShouldBe(runId);
        await FinishDefinitionRunAsync(runId, AgentRunStatus.Succeeded);
        var closed = await DispatchAsync(teamId, ownerId, command);
        closed.AgentRunId.ShouldBe(runId);
        closed.Card.CurrentExecutionRequestId.ShouldBeNull();
        closed.Card.AgentDefinitionName.ShouldBe("Analyst");
        await AssertDefinitionConflictAsync(teamId, ownerId, command with { AgentDefinitionId = Guid.NewGuid() });
        await AssertDefinitionConflictAsync(teamId, ownerId, command with { AgentDefinitionId = null });

        using var verify = _fixture.BeginScope();
        var boards = verify.Resolve<IBoardService>();
        var list = await boards.ListCardsAsync(teamId, new ListBoardCardsFilter { BoardId = boardId }, CancellationToken.None);
        list.Single().AgentDefinitionName.ShouldBe("Analyst");
        var detail = (await boards.GetCardDetailAsync(teamId, card.Id, CancellationToken.None)).ShouldNotBeNull();
        detail.Card.AgentDefinitionId.ShouldBe(definitionId);
        detail.Card.AgentDefinitionName.ShouldBe("Analyst");
        JsonSerializer.Serialize(detail, AgentJson.Options).ShouldNotContain("private-");
        var stats = (await verify.Resolve<IAgentStatsService>().ComputeAsync(teamId, null, CancellationToken.None)).Agents.Single();
        stats.AgentDefinitionId.ShouldBe(definitionId);
        stats.Succeeded.ShouldBe(1);
        var stored = await verify.Resolve<CodeSpaceDbContext>().AgentRun.SingleAsync(row => row.TeamId == teamId);
        stored.TaskJson.ShouldContain("private-prompt");
    }

    [Fact]
    public async Task Definition_redispatch_does_not_project_previous_agent_onto_pending_member()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var card = await CreateCardAsync(teamId, ownerId, boardId, "Retry", [], null);
        var command = new DispatchBoardCardCommand
        {
            CardId = card.Id, TargetMode = "Builtin", AgentDefinitionId = await SeedDefinitionAsync(teamId, ownerId),
            ExecutionRequestId = Guid.NewGuid(),
        };
        var first = await DispatchAsync(teamId, ownerId, command);
        await FinishDefinitionRunAsync(first.AgentRunId.ShouldNotBeNull(), AgentRunStatus.Failed);
        var second = await DispatchAsync(teamId, ownerId, new DispatchBoardCardCommand
        {
            CardId = card.Id, TargetMode = "Member", TargetUserId = ownerId,
        });
        second.AssignmentRevision.ShouldBe(2);
        second.Card.AgentDefinitionId.ShouldBeNull();
        second.Card.AgentDefinitionName.ShouldBeNull();
        (await DispatchAsync(teamId, ownerId, command)).AgentRunId.ShouldBe(first.AgentRunId);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("deleted")]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("model")]
    [InlineData("harness")]
    [InlineData("Member")]
    [InlineData("Instance")]
    public async Task Definition_invalid_selection_rolls_back_without_dispatch(string scenario)
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var card = await CreateCardAsync(teamId, ownerId, boardId, "Invalid", [], null);
        var definitionTeam = scenario == "foreign"
            ? (await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery)).TeamId : teamId;
        var definitionId = scenario switch
        {
            "empty" => Guid.Empty,
            "missing" => Guid.NewGuid(),
            _ => await SeedDefinitionAsync(definitionTeam, ownerId, scenario == "deleted"),
        };
        var command = new DispatchBoardCardCommand
        {
            CardId = card.Id, TargetMode = scenario is "Member" or "Instance" ? scenario : "Builtin",
            TargetUserId = scenario == "Member" ? ownerId : null,
            AgentDefinitionId = definitionId, ExecutionRequestId = Guid.NewGuid(),
            Harness = scenario == "harness" ? "codex-cli" : null, Model = scenario == "model" ? "other" : null,
        };
        var error = await Should.ThrowAsync<BoardException>(() => DispatchAsync(teamId, ownerId, command));
        error.Kind.ShouldBe(FailureKind.Invalid);
        error.Message.ShouldNotContain("private-");
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        (await db.BoardCard.SingleAsync(row => row.Id == card.Id)).AssignmentRevision.ShouldBe(0);
        (await db.AgentDispatchBoardAssignment.AnyAsync(row => row.CardId == card.Id)).ShouldBeFalse();
        (await db.AgentRun.AnyAsync(row => row.TeamId == teamId)).ShouldBeFalse();
    }

    private async Task<Guid> SeedDefinitionAsync(Guid teamId, Guid ownerId, bool deleted = false)
    {
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var definition = new AgentDefinition
        {
            Id = Guid.NewGuid(), TeamId = teamId, Name = "Analyst", Slug = "analyst", SystemPrompt = "private-prompt",
            Model = "private-model", ToolsJson = "[\"private-tool\"]", CreatedBy = ownerId, LastModifiedBy = ownerId,
            DeletedDate = deleted ? DateTimeOffset.UtcNow : null,
        };
        var skill = new SkillDefinition
        {
            Id = Guid.NewGuid(), TeamId = teamId, Name = "Review", Slug = "review", Body = "private-skill",
            CreatedBy = ownerId, LastModifiedBy = ownerId,
        };
        db.AgentDefinition.Add(definition);
        db.SkillDefinition.Add(skill);
        db.AgentSkillBinding.Add(new AgentSkillBinding
        {
            Id = Guid.NewGuid(), AgentDefinitionId = definition.Id, SkillDefinitionId = skill.Id,
            CreatedBy = ownerId, CreatedDate = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return definition.Id;
    }

    private async Task<DispatchBoardCardResult> DispatchAsync(Guid teamId, Guid ownerId, DispatchBoardCardCommand command)
    {
        using var scope = _fixture.BeginScopeAs(ownerId, teamId);
        return await scope.Resolve<IMediator>().Send(command);
    }

    private async Task AssertDefinitionConflictAsync(Guid teamId, Guid ownerId, DispatchBoardCardCommand command)
    {
        var error = await Should.ThrowAsync<BoardException>(() => DispatchAsync(teamId, ownerId, command));
        error.Kind.ShouldBe(FailureKind.Conflict);
    }

    private async Task FinishDefinitionRunAsync(Guid runId, AgentRunStatus status)
    {
        using var scope = _fixture.BeginScope();
        var service = scope.Resolve<IAgentRunService>();
        var owner = (await service.ClaimOwnershipAsync(runId, CancellationToken.None)).ShouldNotBeNull();
        await scope.Resolve<IAgentDispatchService>().SyncBuiltInDispatchAsync(runId, CancellationToken.None);
        await service.CompleteAsync(owner, new AgentRunResult { Status = status, Summary = "Finished", ExitReason = "completed" }, CancellationToken.None);
        await scope.Resolve<IAgentRunCompletionNotifier>().NotifyCompletedAsync(runId, CancellationToken.None);
        await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(CancellationToken.None);
    }
}
