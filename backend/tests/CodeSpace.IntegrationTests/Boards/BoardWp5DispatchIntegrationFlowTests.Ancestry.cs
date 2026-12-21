using System.Text.Json;
using System.Text.Json.Nodes;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Authority;
using CodeSpace.Core.Services.Agents.Authority.Exceptions;
using CodeSpace.Core.Services.Workflows;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Core.Services.Workflows.Lifecycle;
using CodeSpace.IntegrationTests.Workflows.Infrastructure;
using CodeSpace.Messages.Commands.Workflows;
using CodeSpace.Messages.Dtos.Workflows;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Workflows;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.IntegrationTests.Boards;

public sealed partial class BoardWp5DispatchIntegrationFlowTests
{
    [Theory]
    [InlineData(false, WorkflowRunStatus.Failure)]
    [InlineData(false, WorkflowRunStatus.Cancelled)]
    [InlineData(true, WorkflowRunStatus.Failure)]
    [InlineData(true, WorkflowRunStatus.Cancelled)]
    public async Task Nested_board_dispatch_cannot_revive_when_an_ancestor_continues(bool continueRoot, WorkflowRunStatus terminal)
    {
        var chain = await DispatchFromGrandchildAsync();
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var targetId = continueRoot ? chain.RootId : chain.ParentId;
        if (continueRoot)
            await db.WorkflowRun.Where(row => row.Id == chain.ParentId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, WorkflowRunStatus.Success));
        var records = scope.Resolve<IRunRecordLogger>();
        var empty = new Dictionary<string, JsonElement>();
        await records.NodeStartedAsync(targetId, "end", "", empty, empty, CancellationToken.None);
        if (terminal == WorkflowRunStatus.Failure)
            await records.NodeFailedAsync(targetId, "end", "", "Stopped", TimeSpan.Zero, CancellationToken.None);
        await db.WorkflowRun.Where(row => row.Id == targetId).ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, terminal));
        (await scope.Resolve<IWorkflowService>().ContinueRunAsync(targetId, chain.TeamId, CancellationToken.None)).ShouldBeTrue();
        (await db.WorkflowRun.AsNoTracking().SingleAsync(row => row.Id == targetId)).Generation.ShouldBe(1);
        (await db.WorkflowRun.AsNoTracking().SingleAsync(row => row.Id == chain.SourceId)).Status.ShouldBe(WorkflowRunStatus.Success);
        var denied = await Should.ThrowAsync<AgentAuthorityDeniedException>(() => scope.Resolve<IAgentRunService>()
            .ClaimOwnershipAsync(chain.AgentId, CancellationToken.None));
        denied.Reason.ShouldBe("workflow-generation-mismatch");
        (await db.AgentRun.AsNoTracking().SingleAsync(row => row.Id == chain.AgentId)).Status.ShouldBe(AgentRunStatus.Queued);
    }

    [Fact]
    public async Task Nested_board_dispatch_allows_same_generation_success_but_rechecks_after_claim()
    {
        var chain = await DispatchFromGrandchildAsync();
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await db.WorkflowRun.Where(row => row.Id == chain.ParentId || row.Id == chain.RootId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, WorkflowRunStatus.Success));
        (await scope.Resolve<IAgentRunService>().ClaimOwnershipAsync(chain.AgentId, CancellationToken.None)).ShouldNotBeNull();
        await db.WorkflowRun.Where(row => row.Id == chain.RootId).ExecuteUpdateAsync(update => update.SetProperty(row => row.Generation, 1));
        var denied = await Should.ThrowAsync<AgentAuthorityDeniedException>(() => scope.Resolve<ExecutionAuthorityService>()
            .EnsureAgentActionAsync(chain.AgentId, chain.TeamId, CancellationToken.None));
        denied.Reason.ShouldBe("workflow-generation-mismatch");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("short")]
    [InlineData("reversed")]
    [InlineData("foreign")]
    [InlineData("missing-generation")]
    public async Task Nested_board_dispatch_refuses_an_incomplete_or_mismatched_snapshot(string scenario)
    {
        var chain = await DispatchFromGrandchildAsync();
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var run = await db.AgentRun.SingleAsync(row => row.Id == chain.AgentId);
        var task = JsonNode.Parse(run.TaskJson)!.AsObject();
        var ancestors = task["boardWorkflowAncestors"].ShouldNotBeNull().AsArray();
        switch (scenario)
        {
            case "missing": task.Remove("boardWorkflowAncestors"); break;
            case "short": ancestors.RemoveAt(1); break;
            case "reversed": task["boardWorkflowAncestors"] = new JsonArray(ancestors[1]!.DeepClone(), ancestors[0]!.DeepClone()); break;
            case "foreign": ancestors[1]!["teamId"] = Guid.NewGuid(); break;
            case "missing-generation": ancestors[1]!.AsObject().Remove("generation"); break;
        }
        run.TaskJson = task.ToJsonString();
        await db.SaveChangesAsync();
        await Should.ThrowAsync<AgentAuthorityDeniedException>(() => scope.Resolve<IAgentRunService>()
            .ClaimOwnershipAsync(chain.AgentId, CancellationToken.None));
    }

    [Theory]
    [InlineData(false, WorkflowRunStatus.Cancelled)]
    [InlineData(false, WorkflowRunStatus.Failure)]
    [InlineData(true, WorkflowRunStatus.Cancelled)]
    [InlineData(true, WorkflowRunStatus.Failure)]
    public async Task Nested_board_dispatch_denies_when_ancestor_is_directly_terminal(bool failRoot, WorkflowRunStatus terminal)
    {
        var chain = await DispatchFromGrandchildAsync();
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var targetId = failRoot ? chain.RootId : chain.ParentId;
        if (failRoot)
            await db.WorkflowRun.Where(row => row.Id == chain.ParentId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, WorkflowRunStatus.Success));
        await db.WorkflowRun.Where(row => row.Id == targetId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, terminal));

        var denied = await Should.ThrowAsync<AgentAuthorityDeniedException>(() => scope.Resolve<IAgentRunService>()
            .ClaimOwnershipAsync(chain.AgentId, CancellationToken.None));
        denied.Reason.ShouldBe("parent-terminal");
        (await db.AgentRun.AsNoTracking().SingleAsync(row => row.Id == chain.AgentId)).Status.ShouldBe(AgentRunStatus.Queued);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Orphaned_grandchild_cannot_admit_board_dispatch_after_ancestor_continues(bool continueRoot)
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var definitionId = await SeedDefinitionAsync(teamId, ownerId);
        using var author = _fixture.BeginScopeAs(ownerId, teamId);
        Task<Guid> PublishAsync(WorkflowDefinition definition) => author.Resolve<IMediator>().Send(new CreateWorkflowCommand
        {
            Name = $"orphan-nested-{Guid.NewGuid():N}", Definition = definition, Activations = [], Enabled = true,
        });
        var minimal = WorkflowsTestSeed.MinimalDefinition();
        var workflowId = await PublishAsync(minimal);
        var dispatch = new NodeDefinition
        {
            Id = "issue", TypeKey = "board.create_card", Config = WorkflowsTestSeed.EmptyJson(),
            Inputs = JsonSerializer.SerializeToElement(new
            {
                boardId, title = "Orphan task", splitMode = "single", dispatchMode = "Builtin", agentDefinitionId = definitionId,
            }),
        };
        var leafWorkflowId = await PublishAsync(minimal with
        {
            Nodes = [minimal.Nodes.First(), dispatch, minimal.Nodes.Last()],
            Edges = [new() { From = "start", To = "issue" }, new() { From = "issue", To = "end" }],
        });
        var rootId = await WorkflowsTestSeed.SeedAdmittedManualRunAsync(_fixture, workflowId, teamId);
        using var staging = _fixture.BeginScope();
        var db = staging.Resolve<CodeSpaceDbContext>();
        async Task<Guid> StageAsync(Guid parentId, Guid childWorkflowId)
        {
            var parent = await db.WorkflowRun.AsNoTracking().SingleAsync(row => row.Id == parentId);
            return await staging.Resolve<ISubworkflowService>().StageChildRunAsync(parent, childWorkflowId, null,
                new SealedPayload("{}", null), CancellationToken.None);
        }
        var parentId = await StageAsync(rootId, workflowId);
        var sourceId = await StageAsync(parentId, leafWorkflowId);
        // Simulate an ancestor failing and continuing while the grandchild is still running (before async child cancel lands).
        var targetId = continueRoot ? rootId : parentId;
        await db.WorkflowRun.Where(row => row.Id == targetId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.Status, WorkflowRunStatus.Pending)
                .SetProperty(row => row.Generation, 1));
        await db.WorkflowRun.Where(row => row.Id == sourceId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, WorkflowRunStatus.Enqueued));

        using var txScope = _fixture.BeginScope();
        var txDb = txScope.Resolve<CodeSpaceDbContext>();
        await using var tx = await txDb.Database.BeginTransactionAsync();
        var authority = txScope.Resolve<ExecutionAuthorityService>();
        var admission = new AgentAuthorityAdmission(
            new CodeSpace.Messages.Agents.AgentTask { Goal = "Orphan task", Harness = "codex-cli", BoardCardId = Guid.NewGuid(), ExecutionRequestId = Guid.NewGuid() },
            teamId,
            Guid.NewGuid(),
            null)
        {
            BoardWorkflowSourceId = sourceId,
        };
        var denied = await Should.ThrowAsync<AgentAuthorityDeniedException>(() => authority.AdmitAgentAsync(admission, CancellationToken.None));
        denied.Reason.ShouldBe("workflow-generation-mismatch");
        await tx.RollbackAsync();

        using var engine = _fixture.BeginScope();
        await engine.Resolve<IWorkflowEngine>().ExecuteRunAsync(sourceId, CancellationToken.None);
        var source = await db.WorkflowRun.AsNoTracking().SingleAsync(row => row.Id == sourceId);
        source.Status.ShouldBe(WorkflowRunStatus.Failure);
        (await db.AgentRun.AsNoTracking().CountAsync(row => row.TeamId == teamId)).ShouldBe(0);
    }

    private sealed record BoardRunChain(Guid TeamId, Guid RootId, Guid ParentId, Guid SourceId, Guid AgentId);

    private async Task<BoardRunChain> DispatchFromGrandchildAsync()
    {
        var (teamId, ownerId, boardId, _) = await SeedTeamBoardAndRepoAsync(BoardCompletionPolicy.OnDelivery);
        var definitionId = await SeedDefinitionAsync(teamId, ownerId);
        using var author = _fixture.BeginScopeAs(ownerId, teamId);
        Task<Guid> PublishAsync(WorkflowDefinition definition) => author.Resolve<IMediator>().Send(new CreateWorkflowCommand
        {
            Name = $"nested-board-{Guid.NewGuid():N}", Definition = definition, Activations = [], Enabled = true,
        });
        var minimal = WorkflowsTestSeed.MinimalDefinition();
        var workflowId = await PublishAsync(minimal);
        var dispatch = new NodeDefinition
        {
            Id = "issue", TypeKey = "board.create_card", Config = WorkflowsTestSeed.EmptyJson(),
            Inputs = JsonSerializer.SerializeToElement(new
            {
                boardId, title = "Nested task", splitMode = "single", dispatchMode = "Builtin", agentDefinitionId = definitionId,
            }),
        };
        var leafWorkflowId = await PublishAsync(minimal with
        {
            Nodes = [minimal.Nodes.First(), dispatch, minimal.Nodes.Last()],
            Edges = [new() { From = "start", To = "issue" }, new() { From = "issue", To = "end" }],
        });
        var rootId = await WorkflowsTestSeed.SeedAdmittedManualRunAsync(_fixture, workflowId, teamId);
        using var staging = _fixture.BeginScope();
        var db = staging.Resolve<CodeSpaceDbContext>();
        async Task<Guid> StageAsync(Guid parentId, Guid childWorkflowId)
        {
            var parent = await db.WorkflowRun.AsNoTracking().SingleAsync(row => row.Id == parentId);
            return await staging.Resolve<ISubworkflowService>().StageChildRunAsync(parent, childWorkflowId, null,
                new SealedPayload("{}", null), CancellationToken.None);
        }
        var parentId = await StageAsync(rootId, workflowId);
        var sourceId = await StageAsync(parentId, leafWorkflowId);
        await db.WorkflowRun.Where(row => row.Id == sourceId).ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, WorkflowRunStatus.Enqueued));
        using var engine = _fixture.BeginScope();
        await engine.Resolve<IWorkflowEngine>().ExecuteRunAsync(sourceId, CancellationToken.None);
        var source = await db.WorkflowRun.AsNoTracking().SingleAsync(row => row.Id == sourceId);
        source.Status.ShouldBe(WorkflowRunStatus.Success, source.Error);
        var agent = await db.AgentRun.AsNoTracking().SingleAsync(row => row.TeamId == teamId);
        agent.Status.ShouldBe(AgentRunStatus.Queued);
        return new BoardRunChain(teamId, rootId, parentId, sourceId, agent.Id);
    }
}
