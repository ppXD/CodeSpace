using System.Text.Json;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Dispatch.Ports;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Shouldly;

namespace CodeSpace.UnitTests.Agents;

public sealed class AgentDispatchProtocolTests
{
    [Fact]
    public void Claim_ack_encodes_task_enums_as_strings()
    {
        var task = new AgentTask
        {
            Goal = "dispatch", Harness = "codex-cli", Autonomy = AgentAutonomyLevel.Trusted,
            OutputReviewMode = ReviewMode.Gate, AssignmentRevision = 7
        };
        var frame = WsEnvelope.Create("ClaimAck", "request-1", new ClaimAck(null, null, task));
        var payload = frame.Payload.GetProperty("task");
        payload.GetProperty("autonomy").GetString().ShouldBe("Trusted");
        payload.GetProperty("outputReviewMode").GetString().ShouldBe("Gate");
        payload.GetProperty("assignmentRevision").ValueKind.ShouldBe(JsonValueKind.String);
        payload.GetProperty("assignmentRevision").GetString().ShouldBe("7");
    }

    [Fact]
    public void Claim_ack_reads_legacy_numeric_assignment_revision()
    {
        const string json = """
            {
              "error": null,
              "lease": null,
              "task": {
                "goal": "dispatch",
                "harness": "codex-cli",
                "assignmentRevision": 7
              }
            }
            """;
        var ack = JsonSerializer.Deserialize<ClaimAck>(json, WsEnvelope.JsonOptions);
        ack.ShouldNotBeNull();
        ack.Task.ShouldNotBeNull();
        ack.Task.AssignmentRevision.ShouldBe(7);
        var rewritten = JsonSerializer.SerializeToElement(ack, WsEnvelope.JsonOptions);
        rewritten.GetProperty("task").GetProperty("assignmentRevision").GetString().ShouldBe("7");
    }

    [Theory]
    [InlineData(AgentHostTypes.Client)]
    [InlineData(AgentHostTypes.BuiltIn)]
    public void Board_events_use_decimal_strings_and_lowercase_hosts(string host)
    {
        var envelope = new BoardExecutionEventEnvelope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2,
            Guid.NewGuid(), host, host == "client" ? Guid.NewGuid() : null, 4, "Delivered", DateTimeOffset.UtcNow,
            "Settled", AgentRunStatus.Succeeded);
        var json = JsonSerializer.SerializeToElement(envelope, JsonSerializerOptions.Web);
        json.GetProperty("assignmentRevision").GetString().ShouldBe("2");
        json.GetProperty("eventSeq").GetString().ShouldBe("4");
        json.GetProperty("agentHostType").GetString().ShouldBe(host);
        json.GetProperty("runStatus").GetString().ShouldBe("Succeeded");
    }

    [Theory]
    [InlineData("Claim")]
    [InlineData("GrantStart")]
    [InlineData("RunProgress")]
    [InlineData("RunCompleted")]
    [InlineData("Heartbeat")]
    [InlineData("Reconcile")]
    public void Frames_preserve_version_request_and_payload(string type)
    {
        var frame = WsEnvelope.Create(type, "request-1", new { agentRunId = Guid.NewGuid() });
        var json = JsonSerializer.SerializeToElement(frame, JsonSerializerOptions.Web);
        json.GetProperty("protocolVersion").GetInt32().ShouldBe(1);
        var received = json.Deserialize<WsEnvelope>(JsonSerializerOptions.Web)!;
        received.Type.ShouldBe(type);
        received.RequestId.ShouldBe(frame.RequestId);
        received.ProtocolVersion.ShouldBe(1);
        JsonElement.DeepEquals(frame.Payload, received.Payload).ShouldBeTrue();
    }

    [Theory]
    [InlineData(ProviderKind.GitHub, "https://github.com/acme/repo/pull/42")]
    [InlineData(ProviderKind.GitLab, "https://gitlab.example.com/acme/repo/-/merge_requests/42")]
    public void Exact_repository_pull_request_urls_are_accepted(ProviderKind provider, string url)
    {
        ValidatePrUrl(RepositoryFor(provider), url).ShouldBeTrue();
    }

    [Theory]
    [InlineData("https://github.com/acme/other/pull/42")]
    [InlineData("https://github.com/acme/repo/issues/42")]
    [InlineData("https://github.com/acme/repo/pull/42/files")]
    [InlineData("https://github.com/acme/repo/pull/042")]
    [InlineData("https://user@github.com/acme/repo/pull/42")]
    [InlineData("https://github.com/acme/repo/pull/0")]
    [InlineData("https://gitlab.example.com/acme/repo/-/merge_requests/42")]
    [InlineData("ftp://github.com/acme/repo/pull/42")]
    public void Non_matching_or_non_canonical_pull_request_urls_are_rejected(string url)
    {
        ValidatePrUrl(RepositoryFor(ProviderKind.GitHub), url).ShouldBeFalse();
    }

    [Theory]
    [InlineData("http://github.com/acme/repo/pull/42")]
    [InlineData("https://github.com/acme/repo/pull/42?diff=split")]
    [InlineData("https://github.com/acme/repo/pull/42#discussion_r1")]
    [InlineData("https://github.com:443/acme/repo/pull/42")]
    public void Repository_match_keeps_legacy_http_and_url_suffix_compatibility(string url)
    {
        ValidatePrUrl(RepositoryFor(ProviderKind.GitHub), url).ShouldBeTrue();
    }

    [Fact]
    public void Missing_pr_url_remains_compatible()
    {
        ValidatePrUrl(RepositoryFor(ProviderKind.GitHub), null).ShouldBeTrue();
        ValidatePrUrl(null, "https://github.com/acme/repo/pull/42").ShouldBeTrue();
        ValidatePrUrl(null, "https://gitlab.example.com/acme/repo/-/merge_requests/42").ShouldBeTrue();
    }

    [Theory]
    [InlineData("https://example.com/anything")]
    [InlineData("https://github.com/acme/repo")]
    [InlineData("https://github.com/acme/repo/issues/42")]
    [InlineData("https://github.com/pull/42")]
    [InlineData("https://github.com/acme/repo/pull/0")]
    [InlineData("https://github.com/acme/repo/pull/42/files")]
    [InlineData("ftp://github.com/acme/repo/pull/42")]
    public void Without_repository_context_only_canonical_pull_request_urls_are_accepted(string url)
    {
        ValidatePrUrl(null, url).ShouldBeFalse();
    }

    [Fact]
    public void Repository_context_rejects_a_url_without_its_repository_id()
    {
        var repository = RepositoryFor(ProviderKind.GitHub);

        AgentDispatchBoardResultRules.TryValidateFirstCompletion(
                AgentRunStatus.Succeeded, Result("https://github.com/acme/repo/pull/42"),
                repository, Guid.NewGuid())
            .ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{"summary":"done","PrUrl":"https://github.com/acme/other/pull/42"}""")]
    [InlineData("""{"summary":"done","Outcome":"blocked"}""")]
    [InlineData("""{"summary":"done","outcome":"completed","OUTCOME":"blocked"}""")]
    [InlineData("""{"summary":"done","prUrl":null,"PrUrl":"https://github.com/acme/repo/pull/42"}""")]
    [InlineData("""{"summary":"done","summary":"different"}""")]
    public void Board_result_rejects_mismatched_or_ambiguous_fields_regardless_of_case(string json)
    {
        using var result = JsonDocument.Parse(json);
        var repository = RepositoryFor(ProviderKind.GitHub);
        AgentDispatchBoardResultRules.TryValidateFirstCompletion(
            AgentRunStatus.Succeeded, result.RootElement, repository, repository.Id).ShouldBeFalse();
    }

    private static bool ValidatePrUrl(Repository? repository, string? prUrl) =>
        AgentDispatchBoardResultRules.TryValidateFirstCompletion(
            AgentRunStatus.Succeeded, Result(prUrl), repository, repository?.Id);

    private static JsonElement Result(string? prUrl) =>
        prUrl == null
            ? JsonSerializer.SerializeToElement(new { summary = "done", outcome = "completed" })
            : JsonSerializer.SerializeToElement(new { summary = "done", outcome = "completed", prUrl });

    private static Repository RepositoryFor(ProviderKind provider)
    {
        var gitHub = provider == ProviderKind.GitHub;
        var host = gitHub ? "https://github.com" : "https://gitlab.example.com";
        return new Repository
        {
            Id = Guid.NewGuid(),
            TeamId = Guid.NewGuid(),
            ProviderInstanceId = Guid.NewGuid(),
            ExternalId = "42",
            NamespacePath = "acme",
            Name = "repo",
            FullPath = "acme/repo",
            WebUrl = $"{host}/acme/repo",
            ProviderInstance = new ProviderInstance
            {
                Id = Guid.NewGuid(),
                TeamId = Guid.NewGuid(),
                Provider = provider,
                DisplayName = provider.ToString(),
                BaseUrl = host
            }
        };
    }
}
