using System.Text.Json;
using System.Text.Json.Serialization;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using Shouldly;

namespace CodeSpace.UnitTests.Agents;

public sealed class AgentInstanceContractTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static AgentInstanceDto Device() => new()
    {
        Id = Guid.NewGuid(), DisplayName = "成员·MetisWork", AgentHostType = AgentHostTypes.Client,
        Os = "macos", Harness = "metis-work", LifecycleStatus = "Active", AutoAcceptEnabled = false,
        ConnectionStatus = "NeverConnected", AcceptanceStatus = "Manual", Version = 1
    };

    private static void OnlyFields(JsonElement value, params string[] fields) =>
        value.EnumerateObject().Select(p => p.Name).Order().ShouldBe(fields.Order());

    [Fact]
    public void Management_dto_never_serializes_secrets()
    {
        var device = Device() with { Labels = ["web"], RepositoryIds = [Guid.NewGuid()], AllowedActions = ["pause"] };
        var page = JsonSerializer.SerializeToElement(new AgentInstancePage<AgentInstanceDto>([device], "cursor"), Web);
        OnlyFields(page, "items", "nextCursor");
        page.GetProperty("nextCursor").GetString().ShouldBe("cursor");
        var item = page.GetProperty("items")[0];
        OnlyFields(item, "id", "displayName", "deviceLabel", "agentHostType", "os", "harness", "model",
            "lifecycleStatus", "pauseReason", "autoAcceptEnabled", "lastSeenAt", "connectionStatus",
            "acceptanceStatus", "labels", "repositoryIds", "allowedActions", "version");
        item.GetRawText().ShouldBe(JsonSerializer.Serialize(device, Web));
        item.GetProperty("lastSeenAt").ValueKind.ShouldBe(JsonValueKind.Null);
        item.GetProperty("autoAcceptEnabled").GetBoolean().ShouldBeFalse();
        item.GetProperty("version").GetInt64().ShouldBe(1L);
        item.GetProperty("connectionStatus").GetString().ShouldBe("NeverConnected");
    }

    [Fact]
    public void Hidden_grants_are_distinct_from_an_empty_grant_list()
    {
        var hidden = JsonSerializer.SerializeToElement(Device(), Web);
        hidden.TryGetProperty("repositoryIds", out _).ShouldBeFalse();
        hidden.TryGetProperty("labels", out _).ShouldBeFalse();
        hidden.GetProperty("allowedActions").GetArrayLength().ShouldBe(0);
        var empty = JsonSerializer.SerializeToElement(Device() with { RepositoryIds = [], Labels = [] }, Web);
        empty.GetProperty("repositoryIds").GetArrayLength().ShouldBe(0);
        empty.GetProperty("labels").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public void Registration_replay_omits_secret_and_issuance_does_not_log_it()
    {
        var id = Guid.NewGuid();
        const string sample = "test-only-value";
        var issued = AgentInstanceBindingResult.Issued(id, "Active", sample);
        var response = JsonSerializer.SerializeToElement(issued, Web);
        OnlyFields(response, "instanceId", "created", "lifecycleStatus", "rawToken");
        response.GetProperty("rawToken").GetString().ShouldBe(sample);
        response.GetProperty("created").GetBoolean().ShouldBeTrue();
        issued.ToString().ShouldNotContain(sample);
        var replay = JsonSerializer.SerializeToElement(AgentInstanceBindingResult.Existing(id, "Paused"), Web);
        OnlyFields(replay, "instanceId", "created", "lifecycleStatus");
        replay.GetProperty("instanceId").GetGuid().ShouldBe(id);
        replay.GetProperty("created").GetBoolean().ShouldBeFalse();
        replay.GetProperty("lifecycleStatus").GetString().ShouldBe("Paused");
    }

    [Fact]
    public void Rotation_issues_a_value_without_creating_an_instance()
    {
        var rotated = AgentInstanceBindingResult.Rotated(Guid.NewGuid(), "Paused", "test-only-value");
        var json = JsonSerializer.SerializeToElement(rotated, Web);
        json.GetProperty("created").GetBoolean().ShouldBeFalse();
        json.GetProperty("rawToken").GetString().ShouldBe("test-only-value");
        rotated.ToString().ShouldNotContain("test-only-value");
    }

    [Fact]
    public void History_exposes_only_snapshot_summary_and_public_event_fields()
    {
        var now = DateTimeOffset.UtcNow;
        var run = new AgentInstanceRunDto(Guid.NewGuid(), now, "原名称", AgentHostTypes.Client,
            "metis-work", AgentRunStatus.Succeeded, AgentDispatchStates.Settled, AgentDispatchSourceKinds.Trial,
            [new AgentInstanceRunEventDto(1, AgentDispatchEventKinds.Delivered, now)]);
        var page = JsonSerializer.SerializeToElement(new AgentInstancePage<AgentInstanceRunDto>([run], null), Web);
        page.GetProperty("nextCursor").ValueKind.ShouldBe(JsonValueKind.Null);
        var row = page.GetProperty("items")[0];
        OnlyFields(row, "agentRunId", "createdAt", "displayName", "agentHostType", "harness", "status",
            "dispatchState", "sourceKind", "events");
        row.GetProperty("status").GetString().ShouldBe("Succeeded");
        row.GetProperty("sourceKind").GetString().ShouldBe("Trial");
        OnlyFields(row.GetProperty("events")[0], "eventSeq", "eventKind", "createdAt");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Trial_notification_is_not_a_start_receipt(bool notified)
    {
        var trial = new AgentInstanceTrialResult(Guid.NewGuid(), Guid.NewGuid(), AgentDispatchStates.Queued, notified);
        var json = JsonSerializer.SerializeToElement(trial, Web);
        OnlyFields(json, "executionRequestId", "agentRunId", "dispatchState", "notified");
        json.GetProperty("dispatchState").GetString().ShouldBe("Queued");
        json.GetProperty("notified").GetBoolean().ShouldBe(notified);
    }

    [Fact]
    public void Unavailable_target_does_not_disclose_instance_existence()
    {
        IFailure failure = new AgentInstanceUnavailableException();
        failure.Kind.ShouldBe(FailureKind.NotFound);
        failure.Code.ShouldBe(FailureCodes.NotFound);
    }

    [Theory]
    [InlineData("invalid_request", FailureKind.Invalid)]
    [InlineData("unauthorized", FailureKind.Unauthenticated)]
    [InlineData("forbidden", FailureKind.Forbidden)]
    [InlineData("not_found", FailureKind.NotFound)]
    [InlineData("agent_instance_version_conflict", FailureKind.Conflict)]
    [InlineData("agent_instance_idempotency_conflict", FailureKind.Conflict)]
    [InlineData("agent_instance_state_conflict", FailureKind.Conflict)]
    public void Management_errors_use_the_global_failure_classification(string code, FailureKind expected) =>
        AgentInstanceErrorCodes.KindFor(code).ShouldBe(expected);
}
