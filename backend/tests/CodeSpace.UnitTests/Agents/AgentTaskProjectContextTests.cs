using System.Text.Json;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Messages.Agents;
using Shouldly;

namespace CodeSpace.UnitTests.Agents;

public sealed class AgentTaskProjectContextTests
{
    [Fact]
    public void Null_project_context_is_omitted_from_task_json()
    {
        var task = new AgentTask
        {
            Goal = "Implement feature",
            Harness = "codex-cli",
            ProjectContext = null
        };

        var json = JsonSerializer.Serialize(task, AgentJson.Options);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.TryGetProperty("projectContext", out _).ShouldBeFalse();

        var wsFrame = WsEnvelope.Create("ClaimAck", "req-1", new ClaimAck(null, null, task));
        wsFrame.Payload.GetProperty("task").TryGetProperty("projectContext", out _).ShouldBeFalse();
    }

    [Fact]
    public void Build_sets_code_delivery_mode_when_repository_present_and_analysis_when_absent()
    {
        var projectId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var codeContext = AgentTaskProjectContext.Build(
            projectId: projectId,
            projectSlug: "  core-api  ",
            projectName: " Core API ",
            projectDescription: " Backend service ",
            repositoryId: repoId,
            repositoryName: " repo ",
            repositoryFullPath: " acme/repo ",
            repositoryWebUrl: " https://github.com/acme/repo ",
            defaultBranch: " main ",
            sourceType: " jira ",
            sourceId: " PROJ-1 ",
            sourceUrl: " https://jira.example.com/browse/PROJ-1 ");

        codeContext.DeliveryMode.ShouldBe("Code");
        codeContext.ProjectId.ShouldBe(projectId);
        codeContext.ProjectSlug.ShouldBe("core-api");
        codeContext.ProjectName.ShouldBe("Core API");
        codeContext.ProjectDescription.ShouldBe("Backend service");
        codeContext.RepositoryName.ShouldBe("repo");
        codeContext.RepositoryFullPath.ShouldBe("acme/repo");
        codeContext.RepositoryWebUrl.ShouldBe("https://github.com/acme/repo");
        codeContext.DefaultBranch.ShouldBe("main");
        codeContext.SourceType.ShouldBe("jira");
        codeContext.SourceId.ShouldBe("PROJ-1");
        codeContext.SourceUrl.ShouldBe("https://jira.example.com/browse/PROJ-1");

        var analysisContext = AgentTaskProjectContext.Build(
            projectId: projectId,
            projectSlug: "core-api",
            projectName: "Core API",
            projectDescription: "   ",
            repositoryId: null,
            sourceType: "  ",
            sourceId: null,
            sourceUrl: "");

        analysisContext.DeliveryMode.ShouldBe("Analysis");
        analysisContext.ProjectId.ShouldBe(projectId);
        analysisContext.ProjectDescription.ShouldBeNull();
        analysisContext.RepositoryName.ShouldBeNull();
        analysisContext.RepositoryFullPath.ShouldBeNull();
        analysisContext.RepositoryWebUrl.ShouldBeNull();
        analysisContext.DefaultBranch.ShouldBeNull();
        analysisContext.SourceType.ShouldBeNull();
        analysisContext.SourceUrl.ShouldBeNull();

        var emptyIdsContext = AgentTaskProjectContext.Build(
            projectId: Guid.Empty,
            repositoryId: Guid.Empty);
        emptyIdsContext.ProjectId.ShouldBeNull();
        emptyIdsContext.DeliveryMode.ShouldBe("Analysis");
    }

    [Fact]
    public void Build_truncates_project_description_to_500_characters()
    {
        AgentTaskProjectContext.MaxDescriptionLength.ShouldBe(500);

        var rawDescription = "   " + new string('a', 498) + "bcdefghij   ";
        var context = AgentTaskProjectContext.Build(projectDescription: rawDescription);

        context.ProjectDescription.ShouldNotBeNull();
        context.ProjectDescription.Length.ShouldBe(AgentTaskProjectContext.MaxDescriptionLength);
        context.ProjectDescription.ShouldBe(new string('a', 498) + "bc");

        var exact = new string('x', AgentTaskProjectContext.MaxDescriptionLength);
        AgentTaskProjectContext.Build(projectDescription: $" {exact} ").ProjectDescription.ShouldBe(exact);

        var withSurrogateAtBoundary = new string('a', AgentTaskProjectContext.MaxDescriptionLength - 1) + "🚀tail";
        var truncated = AgentTaskProjectContext.Build(projectDescription: withSurrogateAtBoundary).ProjectDescription;
        truncated.ShouldBe(new string('a', AgentTaskProjectContext.MaxDescriptionLength - 1));
    }

    [Fact]
    public void Legacy_task_json_without_project_context_deserializes_with_null()
    {
        const string legacyJson = """
            {
              "goal": "legacy goal",
              "harness": "codex-cli",
              "autonomy": "Standard"
            }
            """;

        var task = JsonSerializer.Deserialize<AgentTask>(legacyJson, AgentJson.Options);
        task.ShouldNotBeNull();
        task.Goal.ShouldBe("legacy goal");
        task.ProjectContext.ShouldBeNull();
    }

    [Fact]
    public void Project_context_round_trips_through_claim_ack_json()
    {
        var projectId = Guid.NewGuid();
        var context = AgentTaskProjectContext.Build(
            projectId: projectId,
            projectSlug: "solar",
            projectName: "Solar",
            projectDescription: "Main platform",
            repositoryId: Guid.NewGuid(),
            repositoryName: "codespace",
            repositoryFullPath: "acme/codespace",
            repositoryWebUrl: "https://github.com/acme/codespace",
            defaultBranch: "main",
            sourceType: "webhook",
            sourceId: "req-42",
            sourceUrl: "https://example.com/req/42");
        var task = new AgentTask
        {
            Goal = "Ship PR",
            Harness = "codex-cli",
            ProjectContext = context
        };

        var frame = WsEnvelope.Create("ClaimAck", "req-1", new ClaimAck(null, null, task));
        var json = JsonSerializer.Serialize(frame.Payload, WsEnvelope.JsonOptions);
        var decoded = JsonSerializer.Deserialize<ClaimAck>(json, WsEnvelope.JsonOptions);

        decoded.ShouldNotBeNull();
        decoded.Task.ShouldNotBeNull();
        decoded.Task.ProjectContext.ShouldBe(context);
    }
}
