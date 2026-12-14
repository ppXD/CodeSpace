using System.Text.Json;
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
            Goal = "dispatch", Harness = "codex-cli", Autonomy = AgentAutonomyLevel.Trusted, OutputReviewMode = ReviewMode.Gate
        };
        var frame = WsEnvelope.Create("ClaimAck", "request-1", new ClaimAck(null, null, task));
        var payload = frame.Payload.GetProperty("task");
        payload.GetProperty("autonomy").GetString().ShouldBe("Trusted");
        payload.GetProperty("outputReviewMode").GetString().ShouldBe("Gate");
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
}
