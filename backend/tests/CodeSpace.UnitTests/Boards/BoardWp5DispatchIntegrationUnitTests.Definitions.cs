using System.Text.Json;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Messages.Agents;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

public sealed partial class BoardWp5DispatchIntegrationUnitTests
{
    [Fact]
    public void Inline_task_preserves_legacy_definition_fields_in_fingerprint_input()
    {
        var task = new AgentTask { Goal = "Work", Harness = "codex-cli" };
        var assignment = new DispatchAssignment(AgentDispatchSourceKinds.BoardCard, Guid.NewGuid(),
            Guid.NewGuid(), 1, task, DateTimeOffset.UtcNow);
        var command = new SubmitBuiltInDispatchCommand(Guid.NewGuid(), Guid.NewGuid(), assignment);
        var json = JsonSerializer.SerializeToElement(command, AgentJson.Options);
        json.TryGetProperty("workflowRunId", out _).ShouldBeFalse();
        var taskJson = json.GetProperty("assignment").GetProperty("task");
        taskJson.GetProperty("agentDefinitionId").ValueKind.ShouldBe(JsonValueKind.Null);
        taskJson.TryGetProperty("agentDefinitionName", out _).ShouldBeFalse();
    }

    [Fact]
    public void Workflow_authority_cannot_be_supplied_by_dispatch_json()
    {
        var json = JsonSerializer.SerializeToElement(new
        {
            teamId = Guid.NewGuid(), executionRequestId = Guid.NewGuid(), workflowRunId = Guid.NewGuid(),
            assignment = new DispatchAssignment(AgentDispatchSourceKinds.BoardCard, Guid.NewGuid(), Guid.NewGuid(), 1,
                new AgentTask { Goal = "Work", Harness = "codex-cli", AgentDefinitionId = Guid.NewGuid() }, DateTimeOffset.UtcNow),
        }, AgentJson.Options);
        var command = json.Deserialize<SubmitBuiltInDispatchCommand>(AgentJson.Options).ShouldNotBeNull();
        command.WorkflowRunId.ShouldBeNull();
    }

    [Theory]
    [InlineData("{\"agentDefinitionName\":\"Frozen\",\"systemPrompt\":\"private\"}", "Frozen")]
    [InlineData("{}", null)]
    [InlineData("{\"agentDefinitionName\":[]}", null)]
    public async Task Definition_projection_uses_only_the_current_revision_snapshot(string json, string? expectedName)
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var card = new BoardCard
        {
            Id = Guid.NewGuid(), TeamId = teamId, Title = "Work", DispatchManaged = true,
            AssignmentRevision = 1, DispatchMode = AgentDispatchTargetModes.Builtin,
        };
        var run = new AgentRun
        {
            Id = Guid.NewGuid(), TeamId = teamId, AgentDefinitionId = Guid.NewGuid(),
            Harness = "codex-cli", TaskJson = json,
        };
        db.AgentRun.Add(run);
        db.AgentRunDispatch.Add(new AgentRunDispatch
        {
            TeamId = teamId, AgentRunId = run.Id, AgentHostType = AgentHostTypes.BuiltIn,
            SourceKind = AgentDispatchSourceKinds.BoardCard, SourceId = card.Id, AssignmentRevision = 1,
            RequestFingerprint = [1], DispatchState = AgentDispatchStates.Settled,
        });
        await db.SaveChangesAsync();

        var current = (await BoardCardHydrator.HydrateAsync(db, teamId, [card], CancellationToken.None)).Single();
        current.AgentDefinitionId.ShouldBe(run.AgentDefinitionId);
        current.AgentDefinitionName.ShouldBe(expectedName);
        JsonSerializer.Serialize(current).ShouldNotContain("private");
        card.AssignmentRevision++;
        var pending = (await BoardCardHydrator.HydrateAsync(db, teamId, [card], CancellationToken.None)).Single();
        pending.AgentDefinitionId.ShouldBeNull();
        pending.AgentDefinitionName.ShouldBeNull();
    }

    [Fact]
    public async Task Definition_projection_prefers_higher_assignment_revision_when_timestamps_tie()
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var card = new BoardCard
        {
            Id = Guid.NewGuid(), TeamId = teamId, Title = "Work", DispatchManaged = true,
            AssignmentRevision = 2, DispatchMode = AgentDispatchTargetModes.Builtin,
        };
        var sharedCreatedAt = new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
        var olderRun = new AgentRun
        {
            Id = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), TeamId = teamId,
            AgentDefinitionId = Guid.NewGuid(), Harness = "codex-cli",
            TaskJson = "{\"agentDefinitionName\":\"Old agent\"}",
            AgentInstanceSnapshotJson = "{\"displayName\":\"Old runner\"}",
        };
        var currentRun = new AgentRun
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), TeamId = teamId,
            AgentDefinitionId = Guid.NewGuid(), Harness = "codex-cli",
            TaskJson = "{\"agentDefinitionName\":\"Current agent\"}",
            AgentInstanceSnapshotJson = "{\"displayName\":\"Current runner\"}",
        };
        db.AgentRun.AddRange(olderRun, currentRun);
        db.AgentRunDispatch.AddRange(
            new AgentRunDispatch
            {
                TeamId = teamId, AgentRunId = olderRun.Id, AgentHostType = AgentHostTypes.BuiltIn,
                SourceKind = AgentDispatchSourceKinds.BoardCard, SourceId = card.Id, AssignmentRevision = 1,
                RequestFingerprint = [1], DispatchState = AgentDispatchStates.Settled, CreatedAt = sharedCreatedAt,
            },
            new AgentRunDispatch
            {
                TeamId = teamId, AgentRunId = currentRun.Id, AgentHostType = AgentHostTypes.BuiltIn,
                SourceKind = AgentDispatchSourceKinds.BoardCard, SourceId = card.Id, AssignmentRevision = 2,
                RequestFingerprint = [2], DispatchState = AgentDispatchStates.Settled, CreatedAt = sharedCreatedAt,
            });
        await db.SaveChangesAsync();

        var hydrated = (await BoardCardHydrator.HydrateAsync(db, teamId, [card], CancellationToken.None)).Single();
        hydrated.AgentDefinitionId.ShouldBe(currentRun.AgentDefinitionId);
        hydrated.AgentDefinitionName.ShouldBe("Current agent");
        hydrated.LastAgentName.ShouldBe("Current runner");
    }
}
