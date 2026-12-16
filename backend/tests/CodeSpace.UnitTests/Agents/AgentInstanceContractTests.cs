using System.Text.Json;
using System.Text.Json.Serialization;
using CodeSpace.Core.Handlers.CommandHandlers.Agents;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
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
            "metis-work", AgentRunStatus.Succeeded, AgentDispatchStates.Settled, AgentDispatchSourceKinds.BoardCard,
            [new AgentInstanceRunEventDto(1, AgentDispatchEventKinds.Delivered, now)]);
        var page = JsonSerializer.SerializeToElement(new AgentInstancePage<AgentInstanceRunDto>([run], null), Web);
        page.GetProperty("nextCursor").ValueKind.ShouldBe(JsonValueKind.Null);
        var row = page.GetProperty("items")[0];
        OnlyFields(row, "agentRunId", "createdAt", "displayName", "agentHostType", "harness", "status",
            "dispatchState", "sourceKind", "events");
        row.GetProperty("status").GetString().ShouldBe("Succeeded");
        row.GetProperty("sourceKind").GetString().ShouldBe("BoardCard");
        OnlyFields(row.GetProperty("events")[0], "eventSeq", "eventKind", "createdAt");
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
    [InlineData("agent_instance_state_conflict", FailureKind.Conflict)]
    public void Management_errors_use_the_global_failure_classification(string code, FailureKind expected) =>
        AgentInstanceErrorCodes.KindFor(code).ShouldBe(expected);

    [Theory]
    [InlineData("codex-cli", null, "codex-cli", "codex")]
    [InlineData("  codex-cli  ", null, "codex-cli", "codex")]
    [InlineData("metis-work", null, "metis-work", "metis-host")]
    [InlineData(" metis-work ", null, "metis-work", "metis-host")]
    [InlineData("claude-code", null, "claude-code", "claude-code")]
    [InlineData("custom-agent", null, "custom-agent", "custom-agent")]
    [InlineData(" 0_custom.agent-1 ", null, "0_custom.agent-1", "0_custom.agent-1")]
    [InlineData("custom-agent", " custom_driver.v1 ", "custom-agent", "custom_driver.v1")]
    [InlineData("metis-work", "custom-host", "metis-work", "custom-host")]
    public void Resolve_harness_and_driver_normalizes_valid_values(string rawHarness, string? rawDriverKey,
        string expectedHarness, string expectedDriverKey)
    {
        var (harness, driverKey) = RegisterAgentInstanceCommandHandler.ResolveHarnessAndDriver(rawHarness, rawDriverKey);
        harness.ShouldBe(expectedHarness);
        driverKey.ShouldBe(expectedDriverKey);
    }

    [Fact]
    public void Resolve_harness_and_driver_accepts_max_length_64_and_rejects_65()
    {
        var max = new string('a', 64);
        var (harness, driverKey) = RegisterAgentInstanceCommandHandler.ResolveHarnessAndDriver(max, null);
        harness.ShouldBe(max);
        driverKey.ShouldBe(max);

        var over = new string('a', 65);
        Should.Throw<AgentInstanceException>(() => RegisterAgentInstanceCommandHandler.ResolveHarnessAndDriver(over, null))
            .Kind.ShouldBe(FailureKind.Invalid);
        Should.Throw<AgentInstanceException>(() => RegisterAgentInstanceCommandHandler.ResolveHarnessAndDriver("custom-agent", over))
            .Kind.ShouldBe(FailureKind.Invalid);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("CustomAgent", null)]
    [InlineData("custom agent", null)]
    [InlineData("custom/agent", null)]
    [InlineData("-leading-dash", null)]
    [InlineData(".leading-dot", null)]
    [InlineData("_leading-underscore", null)]
    [InlineData("custom-agent", "")]
    [InlineData("custom-agent", "   ")]
    [InlineData("custom-agent", "UpperCase")]
    [InlineData("custom-agent", "has space")]
    [InlineData("custom-agent", "has/slash")]
    [InlineData("custom-agent", "-bad")]
    public void Resolve_harness_and_driver_rejects_invalid_format(string rawHarness, string? rawDriverKey)
    {
        var ex = Should.Throw<AgentInstanceException>(() =>
            RegisterAgentInstanceCommandHandler.ResolveHarnessAndDriver(rawHarness, rawDriverKey));
        ex.Kind.ShouldBe(FailureKind.Invalid);
        ex.Code.ShouldBe(FailureCodes.InvalidRequest);
    }

    [Fact]
    public void Register_command_deserializes_optional_driver_key()
    {
        var withoutDriver = JsonSerializer.Deserialize<RegisterAgentInstanceCommand>(
            """{"hostAppId":"metis","hostAppName":"Metis","bindingKey":"k1","os":"macos","harness":"metis-work","repositoryIds":[]}""",
            Web).ShouldNotBeNull();
        withoutDriver.DriverKey.ShouldBeNull();

        var withDriver = JsonSerializer.Deserialize<RegisterAgentInstanceCommand>(
            """{"hostAppId":"metis","hostAppName":"Metis","bindingKey":"k1","os":"macos","harness":"custom-agent","driverKey":"custom-driver","repositoryIds":[]}""",
            Web).ShouldNotBeNull();
        withDriver.DriverKey.ShouldBe("custom-driver");
    }

    [Fact]
    public void Trial_store_preserves_deterministic_trial_id_and_rejects_when_full()
    {
        var store = new AgentInstanceTrialStore();
        var teamId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
        var requestId = Guid.NewGuid();

        var first = store.Enqueue(teamId, instanceId, "hello", requestId, now);
        first.Created.ShouldBeTrue();
        first.Trial.ExecutionRequestId.ShouldBe(requestId);
        first.Trial.TrialId.ShouldBe(requestId);

        var replay = store.Enqueue(teamId, instanceId, "hello", requestId, now.AddSeconds(10));
        replay.Created.ShouldBeFalse();
        replay.Trial.ExecutionRequestId.ShouldBe(requestId);
        replay.Trial.TrialId.ShouldBe(requestId);

        Should.Throw<AgentInstanceException>(() =>
            store.Enqueue(teamId, instanceId, "different", requestId, now.AddSeconds(10)))
            .Kind.ShouldBe(FailureKind.Conflict);

        for (var i = 1; i < 500; i++)
            store.Enqueue(teamId, instanceId, $"p-{i}", Guid.NewGuid(), now).Created.ShouldBeTrue();

        // At capacity with unexpired entries: must reject instead of silently evicting active records.
        Should.Throw<AgentInstanceException>(() =>
            store.Enqueue(teamId, instanceId, "overflow", Guid.NewGuid(), now.AddMinutes(1)))
            .Kind.ShouldBe(FailureKind.Conflict);
        store.TryGet(teamId, instanceId, requestId, now.AddMinutes(1)).ShouldNotBeNull();

        // Once expired, pruning frees capacity and allows new trials.
        var afterExpiry = store.Enqueue(teamId, instanceId, "fresh", Guid.NewGuid(), now.AddMinutes(6));
        afterExpiry.Created.ShouldBeTrue();
    }

    [Fact]
    public void Trial_store_claimed_trials_do_not_exhaust_pending_capacity_and_keep_idempotency()
    {
        var store = new AgentInstanceTrialStore();
        var teamId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);

        var firstId = Guid.NewGuid();
        for (var i = 0; i < 600; i++)
        {
            var id = i == 0 ? firstId : Guid.NewGuid();
            var enqueued = store.Enqueue(teamId, instanceId, $"trial-{i}", id, now);
            enqueued.Created.ShouldBeTrue();
            store.MarkClaimed(id, now).ShouldBeTrue();
            // Claimed trial is no longer claimable via TryGet.
            store.TryGet(teamId, instanceId, id, now).ShouldBeNull();
        }

        // 600 claimed trials within TTL must NOT block new pending trials.
        var next = store.Enqueue(teamId, instanceId, "next-pending", Guid.NewGuid(), now.AddSeconds(5));
        next.Created.ShouldBeTrue();

        // Claimed trial still validates idempotent retries and rejects mismatched params.
        var found = store.TryFindAndValidate(teamId, instanceId, "trial-0", firstId, now.AddSeconds(5), out var alreadyClaimed);
        found.ShouldNotBeNull();
        alreadyClaimed.ShouldBeTrue();

        var replayed = store.Enqueue(teamId, instanceId, "trial-0", firstId, now.AddSeconds(5));
        replayed.Created.ShouldBeFalse();
        replayed.AlreadyClaimed.ShouldBeTrue();

        Should.Throw<AgentInstanceException>(() =>
            store.TryFindAndValidate(teamId, instanceId, "wrong-prompt", firstId, now.AddSeconds(5), out _))
            .Kind.ShouldBe(FailureKind.Conflict);
    }
}
