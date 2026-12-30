using System.Text.Json;
using System.Text.Json.Serialization;
using CodeSpace.Core.Handlers.CommandHandlers.Agents;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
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
            "lifecycleStatus", "pauseReason", "autoAcceptEnabled", "requireLabelMatch",
            "maxConcurrentRuns", "dispatchScope", "sourceOrigin", "activeRunCount", "lastSeenAt",
            "connectionStatus", "acceptanceStatus", "labels", "repositoryIds", "allowedActions", "version");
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
        hidden.TryGetProperty("mappedRepositoryIds", out _).ShouldBeFalse();
        hidden.GetProperty("allowedActions").GetArrayLength().ShouldBe(0);
        var empty = JsonSerializer.SerializeToElement(Device() with { RepositoryIds = [], Labels = [], MappedRepositoryIds = [] }, Web);
        empty.GetProperty("repositoryIds").GetArrayLength().ShouldBe(0);
        empty.GetProperty("labels").GetArrayLength().ShouldBe(0);
        empty.GetProperty("mappedRepositoryIds").GetArrayLength().ShouldBe(0);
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
    [InlineData("agent_instance_trial_request_expired", FailureKind.Conflict)]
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
    public void Profile_metadata_serializes_non_sensitive_summary_and_rejects_invalid_values()
    {
        var dto = Device() with
        {
            Description = "Frontend specialist",
            HostDeviceKey = "macbook-1",
            RequireLabelMatch = true,
            CapabilitiesSummary = new AgentInstanceCapabilitiesSummary
            {
                SkillNames = ["react-best-practices", "ui-ux"],
                McpServerNames = ["figma"],
            },
        };
        var json = JsonSerializer.SerializeToElement(dto, Web);
        OnlyFields(json, "id", "displayName", "description", "hostDeviceKey", "deviceLabel",
            "agentHostType", "os", "harness", "model", "lifecycleStatus", "pauseReason",
            "autoAcceptEnabled", "requireLabelMatch", "maxConcurrentRuns", "dispatchScope",
            "sourceOrigin", "activeRunCount", "capabilitiesSummary", "lastSeenAt",
            "connectionStatus", "acceptanceStatus", "allowedActions", "version");
        json.GetProperty("requireLabelMatch").GetBoolean().ShouldBeTrue();
        json.GetProperty("description").GetString().ShouldBe("Frontend specialist");
        json.GetProperty("hostDeviceKey").GetString().ShouldBe("macbook-1");

        AgentInstanceProfileMetadata.NormalizeDisplayName("   ").ShouldBeNull();
        AgentInstanceProfileMetadata.NormalizeDisplayName("  Reviewer  ").ShouldBe("Reviewer");
        Should.Throw<AgentInstanceException>(() =>
            AgentInstanceProfileMetadata.NormalizeDisplayName(new string('x', AgentInstanceProfileMetadata.MaxDisplayNameLength + 1)))
            .Kind.ShouldBe(FailureKind.Invalid);
        Should.Throw<AgentInstanceException>(() =>
            AgentInstanceProfileMetadata.NormalizeDescription("bad\0desc"))
            .Kind.ShouldBe(FailureKind.Invalid);

        var serialized = AgentInstanceProfileMetadata.SerializeSummary(new AgentInstanceCapabilitiesSummary
        {
            SkillNames = ["  alpha  ", "alpha", "beta"],
            McpServerNames = ["mcp-a", "mcp-a"],
        });
        var parsed = AgentInstanceProfileMetadata.ParseSummary(serialized).ShouldNotBeNull();
        parsed.SkillNames.ShouldBe(["alpha", "beta"]);
        parsed.McpServerNames.ShouldBe(["mcp-a"]);
        AgentInstanceProfileMetadata.SummaryEquals(serialized, """{"skillNames": ["alpha", "beta"], "mcpServerNames": ["mcp-a"]}""")
            .ShouldBeTrue();
        AgentInstanceProfileMetadata.SummaryEquals(serialized, """{"skillNames": ["beta", "alpha"], "mcpServerNames": ["mcp-a"]}""")
            .ShouldBeTrue();
        AgentInstanceProfileMetadata.ParseSummary("{}").ShouldBeNull();
        AgentInstanceProfileMetadata.SerializeSummary(new AgentInstanceCapabilitiesSummary { SkillNames = [], McpServerNames = [] })
            .ShouldBe("{}");
        Should.Throw<AgentInstanceException>(() =>
            AgentInstanceProfileMetadata.SerializeSummary(new AgentInstanceCapabilitiesSummary { SkillNames = ["  "] }))
            .Kind.ShouldBe(FailureKind.Invalid);
        Should.Throw<AgentInstanceException>(() =>
            AgentInstanceProfileMetadata.SerializeSummary(new AgentInstanceCapabilitiesSummary
            {
                SkillNames = Enumerable.Range(0, AgentInstanceProfileMetadata.MaxCapabilityItems + 1).Select(i => $"s-{i}").ToArray(),
            }))
            .Kind.ShouldBe(FailureKind.Invalid);
        Should.Throw<AgentInstanceException>(() =>
            AgentInstanceProfileMetadata.SerializeSummary(new AgentInstanceCapabilitiesSummary
            {
                SkillNames = Enumerable.Repeat("dup", AgentInstanceProfileMetadata.MaxCapabilityInputItems + 1).ToArray(),
            }))
            .Kind.ShouldBe(FailureKind.Invalid);
    }

    [Theory]
    [InlineData("Member", true, "[]", false, BoardDispatchEligibility.LabelMismatch)]
    [InlineData("Member", true, "   ", false, BoardDispatchEligibility.LabelMismatch)]
    [InlineData("Member", true, "{not-json", false, BoardDispatchEligibility.LabelMismatch)]
    [InlineData("Member", false, "[]", true, null)]
    [InlineData("Member", true, "[\"frontend\"]", true, null)]
    [InlineData("Member", true, "[\"backend\"]", false, BoardDispatchEligibility.LabelMismatch)]
    [InlineData("Instance", true, "[]", true, null)]
    [InlineData("Instance", true, "[\"backend\"]", false, BoardDispatchEligibility.LabelMismatch)]
    public void Board_dispatch_eligibility_enforces_require_label_match_only_for_untagged_member_dispatch(
        string dispatchMode, bool requireLabelMatch, string cardLabelsJson, bool expectedEligible, string? expectedReason)
    {
        var now = DateTimeOffset.UtcNow;
        var ownerId = Guid.NewGuid();
        var instance = new AgentInstance
        {
            Id = Guid.NewGuid(), TeamId = Guid.NewGuid(), OwnerUserId = ownerId,
            AgentHostType = AgentHostTypes.Client, Harness = "metis-work", DriverKey = "metis-host",
            BindingKey = "k1", LifecycleStatus = "Active", AutoAcceptEnabled = true,
            RequireLabelMatch = requireLabelMatch,
        };
        var assignment = new BoardEligibilityAssignment(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, dispatchMode,
            ownerId, dispatchMode == "Instance" ? instance.Id : null,
            now.AddMinutes(5), null, null);
        var card = new BoardEligibilityCard(null, cardLabelsJson, "Card", "Goal", true);
        var state = new BoardEligibilityState(
            instance, assignment, card,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "frontend" },
            new HashSet<Guid>(), InstanceBusy: false, WriterMember: true);

        var verdict = BoardDispatchEligibility.Evaluate(state, AgentClaimModes.Auto, now, forClaim: false);
        verdict.Eligible.ShouldBe(expectedEligible);
        verdict.Reason.ShouldBe(expectedReason);
    }

    [Fact]
    public void Try_normalize_device_label_handles_null_whitespace_trim_bounds_and_nul()
    {
        AgentInstanceProfileMetadata.TryNormalizeDeviceLabel(null, out var nullValue).ShouldBeTrue();
        nullValue.ShouldBeNull();

        AgentInstanceProfileMetadata.TryNormalizeDeviceLabel("   ", out var blankValue).ShouldBeTrue();
        blankValue.ShouldBeNull();

        AgentInstanceProfileMetadata.TryNormalizeDeviceLabel("  MacBook (12345678)  ", out var trimmed).ShouldBeTrue();
        trimmed.ShouldBe("MacBook (12345678)");

        var max = new string('a', AgentInstanceProfileMetadata.MaxDeviceLabelLength);
        AgentInstanceProfileMetadata.TryNormalizeDeviceLabel(max, out var maxResult).ShouldBeTrue();
        maxResult.ShouldBe(max);

        AgentInstanceProfileMetadata.TryNormalizeDeviceLabel(new string('a', AgentInstanceProfileMetadata.MaxDeviceLabelLength + 1), out var overResult).ShouldBeFalse();
        overResult.ShouldBeNull();

        AgentInstanceProfileMetadata.TryNormalizeDeviceLabel("bad\0label", out var nulResult).ShouldBeFalse();
        nulResult.ShouldBeNull();
    }

    [Fact]
    public void Heartbeat_notice_deserializes_optional_device_label_with_or_without_lease()
    {
        var idle = JsonSerializer.Deserialize<HeartbeatNotice>("{}", WsEnvelope.JsonOptions).ShouldNotBeNull();
        idle.AgentRunId.ShouldBeNull();
        idle.DeviceLabel.ShouldBeNull();

        var idleWithLabel = JsonSerializer.Deserialize<HeartbeatNotice>(
            """{"deviceLabel":"MacBook (deadbeef)"}""", WsEnvelope.JsonOptions).ShouldNotBeNull();
        idleWithLabel.AgentRunId.ShouldBeNull();
        idleWithLabel.LeaseId.ShouldBeNull();
        idleWithLabel.LeaseGeneration.ShouldBeNull();
        idleWithLabel.DeviceLabel.ShouldBe("MacBook (deadbeef)");

        var runId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var withLease = JsonSerializer.Deserialize<HeartbeatNotice>(
            $$$"""{"agentRunId":"{{{runId}}}","leaseId":"{{{leaseId}}}","leaseGeneration":"7","deviceLabel":"MacBook (deadbeef)"}""",
            WsEnvelope.JsonOptions).ShouldNotBeNull();
        withLease.AgentRunId.ShouldBe(runId);
        withLease.LeaseId.ShouldBe(leaseId);
        withLease.LeaseGeneration.ShouldBe(7);
        withLease.DeviceLabel.ShouldBe("MacBook (deadbeef)");
    }

    [Fact]
    public void Parse_mapped_repository_ids_distinguishes_missing_empty_and_valid_values()
    {
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds(null).ShouldBeNull();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds("").ShouldBeNull();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds("{}").ShouldBeNull();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds("{invalid").ShouldBeNull();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds("""{"other":[]}""").ShouldBeNull();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds("""{"mappedRepositoryIds":[]}""").ShouldNotBeNull().ShouldBeEmpty();
        var mappedId = Guid.NewGuid();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds($$$"""{"mappedRepositoryIds":["{{{mappedId}}}","{{{mappedId}}}","{{{Guid.Empty}}}","bad"]}""")
            .ShouldNotBeNull().ShouldBe([mappedId]);
    }
}
