using System.Text.Json;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Authority;
using CodeSpace.Core.Services.Agents.Authority.Exceptions;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

public sealed partial class BoardWp5DispatchIntegrationUnitTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("replaced")]
    [InlineData("non-child")]
    [InlineData("missing-receipt")]
    [InlineData("valid")]
    public async Task Board_ancestry_admission_follows_verified_child_edges_only(string scenario)
    {
        await using var db = CreateDb();
        var teamId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        db.Team.Add(new Team { Id = teamId, Name = "Team", Slug = "team" });
        await SeedMemberAsync(db, teamId, userId);
        var subject = new AgentAuthoritySubject
        {
            UserId = userId, MembershipId = db.TeamMembership.Single().Id, SecurityStamp = db.User.Single().SecurityStamp,
            IssuedRole = TeamRole.Owner, GlobalAdmin = false, Kind = "launcher", Permission = TeamPermissions.RunsLaunch,
        };
        WorkflowRun SeedRun(string sourceType, Guid? parentId, int generation)
        {
            var run = new WorkflowRun
            {
                Id = Guid.NewGuid(), TeamId = teamId, SourceType = sourceType, ParentRunId = parentId,
                Generation = generation, RunRequestId = Guid.NewGuid(), Status = WorkflowRunStatus.Running,
            };
            db.WorkflowRun.Add(run);
            var receipt = new AgentExecutionAuthority
            {
                TeamId = teamId, LogicalRunId = run.Id, ParentRunId = parentId, SourceKind = sourceType,
                Version = ExecutionAuthorityService.ReceiptVersion, PolicyVersion = ExecutionAuthorityService.PolicyVersion,
                DefinitionHash = "fixture", GrantedCeiling = AgentAutonomyLevel.Standard,
                IssuedAt = DateTimeOffset.UtcNow, Subjects = [subject],
            };
            db.WorkflowRunExecutionAuthority.Add(new WorkflowRunExecutionAuthority
            {
                TeamId = teamId, WorkflowRunId = run.Id, ReceiptJson = JsonSerializer.Serialize(receipt, AgentJson.Options),
            });
            return run;
        }

        var root = SeedRun(WorkflowRunSourceTypes.Replay, Guid.NewGuid(), 2);
        var parent = SeedRun(WorkflowRunSourceTypes.ChildWorkflow, root.Id, 1);
        var source = SeedRun(WorkflowRunSourceTypes.ChildWorkflow, parent.Id, 0);
        if (scenario == "missing") parent.ParentRunId = null;
        if (scenario == "replaced") parent.ParentRunId = SeedRun(WorkflowRunSourceTypes.Manual, null, 2).Id;
        if (scenario == "non-child") parent.SourceType = WorkflowRunSourceTypes.Manual;
        if (scenario == "missing-receipt")
            db.WorkflowRunExecutionAuthority.Remove(db.WorkflowRunExecutionAuthority.Local.Single(row => row.WorkflowRunId == parent.Id));
        await db.SaveChangesAsync();
        var authority = new ExecutionAuthorityService(db, new BackgroundSeederUser());
        var task = new AgentTask
        {
            Goal = "Check authority", Harness = "codex-cli",
            BoardWorkflowAncestors = [new(Guid.NewGuid(), Guid.NewGuid(), 99)],
        };
        var admission = new AgentAuthorityAdmission(task, teamId, Guid.NewGuid(), null) { BoardWorkflowSourceId = source.Id };
        if (scenario != "valid")
        {
            var denied = await Should.ThrowAsync<AgentAuthorityDeniedException>(() => authority.AdmitAgentAsync(admission, CancellationToken.None));
            if (scenario == "missing-receipt") denied.Reason.ShouldBe("invalid-board-ancestry");
            return;
        }
        var admitted = await authority.AdmitAgentAsync(admission, CancellationToken.None);
        var snapshot = JsonSerializer.SerializeToElement(admitted, AgentJson.Options);
        snapshot.TryGetProperty("boardWorkflowAncestors", out var ancestors).ShouldBeTrue();
        ancestors.GetArrayLength().ShouldBe(2);
        ancestors[0].GetProperty("runId").GetGuid().ShouldBe(parent.Id);
        ancestors[0].GetProperty("generation").GetInt32().ShouldBe(1);
        ancestors[1].GetProperty("runId").GetGuid().ShouldBe(root.Id);
        ancestors[1].GetProperty("generation").GetInt32().ShouldBe(2);
        var direct = await authority.AdmitAgentAsync(admission with { Task = admitted, BoardWorkflowSourceId = root.Id }, CancellationToken.None);
        direct.BoardWorkflowAncestors.ShouldBeNull();
        var ordinary = await authority.AdmitAgentAsync(admission with { Task = admitted, BoardWorkflowSourceId = null, WorkflowRunId = source.Id }, CancellationToken.None);
        ordinary.BoardWorkflowAncestors.ShouldBeNull();
    }
}
