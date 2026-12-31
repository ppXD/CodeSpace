using System.Text.Json;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.UnitTests.Agents;

public sealed class BoardDispatchPoolEligibilityTests
{
    private static readonly Guid TeamId = Guid.NewGuid();
    private static readonly Guid BoardId = Guid.NewGuid();
    private static readonly Guid CardId = Guid.NewGuid();
    private static readonly Guid PoolId = Guid.NewGuid();
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly Guid RepoId = Guid.NewGuid();
    private static readonly Guid OtherRepoId = Guid.NewGuid();

    private static AgentInstance CreateInstance(
        string dispatchScope = AgentInstanceDispatchScopes.TeamPool,
        bool requireLabelMatch = false,
        bool autoAcceptEnabled = true,
        string profileSummaryJson = "{}",
        string harness = "codex-cli",
        int maxConcurrentRuns = 2) => new()
    {
        Id = Guid.NewGuid(),
        TeamId = TeamId,
        OwnerUserId = OwnerId,
        AgentHostType = AgentHostTypes.Client,
        Harness = harness,
        DriverKey = "metis-host",
        BindingKey = "k-" + Guid.NewGuid().ToString("N"),
        LifecycleStatus = "Active",
        AutoAcceptEnabled = autoAcceptEnabled,
        RequireLabelMatch = requireLabelMatch,
        MaxConcurrentRuns = maxConcurrentRuns,
        DispatchScope = dispatchScope,
        ProfileSummaryJson = profileSummaryJson,
    };

    private static BoardEligibilityAssignment CreatePoolAssignment(
        DateTimeOffset now,
        string? selectorJson = null,
        Guid? poolId = null,
        Guid? targetUserId = null,
        Guid? targetInstanceId = null) => new(
        Guid.NewGuid(),
        BoardId,
        CardId,
        1,
        AgentDispatchTargetModes.Pool,
        targetUserId,
        targetInstanceId,
        now.AddMinutes(10),
        null,
        null,
        poolId ?? PoolId,
        selectorJson);

    [Fact]
    public void Targets_instance_accepts_well_formed_pool_assignment_only()
    {
        var instance = CreateInstance();
        var now = DateTimeOffset.UtcNow;

        BoardDispatchEligibility.TargetsInstance(CreatePoolAssignment(now), instance).ShouldBeTrue();
        BoardDispatchEligibility.TargetsInstance(
            CreatePoolAssignment(now) with { TargetAgentPoolId = null }, instance).ShouldBeFalse();
        BoardDispatchEligibility.TargetsInstance(
            CreatePoolAssignment(now, targetUserId: OwnerId), instance).ShouldBeFalse();
        BoardDispatchEligibility.TargetsInstance(
            CreatePoolAssignment(now, targetInstanceId: instance.Id), instance).ShouldBeFalse();
    }

    [Fact]
    public void Pool_evaluation_checks_membership_before_scope_labels_capabilities_repo_and_busy()
    {
        var now = DateTimeOffset.UtcNow;
        var instance = CreateInstance(dispatchScope: AgentInstanceDispatchScopes.OwnerAssignedOnly);
        var assignment = CreatePoolAssignment(now, """{"requiredLabels":["backend"],"requiredCapabilities":["skill:git"]}""");
        var card = new BoardEligibilityCard(RepoId, """["frontend"]""", "Card", "Goal", RepositoryVisible: true);
        var state = new BoardEligibilityState(
            instance, assignment, card,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<Guid>(),
            InstanceBusy: true,
            WriterMember: true,
            MemberOfTargetPool: false,
            MappedRepositoryIds: null,
            InstanceCapabilities: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var verdict = BoardDispatchEligibility.Evaluate(state, AgentClaimModes.Auto, now, forClaim: true);
        verdict.Eligible.ShouldBeFalse();
        verdict.Reason.ShouldBe(BoardDispatchEligibility.NotInPool);
    }

    [Fact]
    public void Pool_evaluation_checks_scope_before_labels_capabilities_repo_and_busy()
    {
        var now = DateTimeOffset.UtcNow;
        var instance = CreateInstance(dispatchScope: AgentInstanceDispatchScopes.OwnerAssignedOnly);
        var assignment = CreatePoolAssignment(now, """{"requiredLabels":["backend"],"requiredCapabilities":["skill:git"]}""");
        var card = new BoardEligibilityCard(RepoId, """["frontend"]""", "Card", "Goal", RepositoryVisible: true);
        var state = new BoardEligibilityState(
            instance, assignment, card,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<Guid>(),
            InstanceBusy: true,
            WriterMember: true,
            MemberOfTargetPool: true,
            MappedRepositoryIds: null,
            InstanceCapabilities: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var verdict = BoardDispatchEligibility.Evaluate(state, AgentClaimModes.Auto, now, forClaim: true);
        verdict.Eligible.ShouldBeFalse();
        verdict.Reason.ShouldBe(BoardDispatchEligibility.PoolScopeDisabled);
    }

    [Fact]
    public void Pool_evaluation_merges_card_and_selector_labels_before_capability_repo_and_busy()
    {
        var now = DateTimeOffset.UtcNow;
        var instance = CreateInstance();
        var assignment = CreatePoolAssignment(now, """{"requiredLabels":["backend"],"requiredCapabilities":["skill:git"]}""");
        var card = new BoardEligibilityCard(RepoId, """["frontend"]""", "Card", "Goal", RepositoryVisible: true);
        var state = new BoardEligibilityState(
            instance, assignment, card,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "frontend" },
            new HashSet<Guid>(),
            InstanceBusy: true,
            WriterMember: true,
            MemberOfTargetPool: true,
            MappedRepositoryIds: null,
            InstanceCapabilities: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var verdict = BoardDispatchEligibility.Evaluate(state, AgentClaimModes.Auto, now, forClaim: true);
        verdict.Eligible.ShouldBeFalse();
        verdict.Reason.ShouldBe(BoardDispatchEligibility.LabelMismatch);
    }

    [Theory]
    [InlineData(AgentDispatchTargetModes.Member, true, "[]", null, false, BoardDispatchEligibility.LabelMismatch)]
    [InlineData(AgentDispatchTargetModes.Pool, true, "[]", null, false, BoardDispatchEligibility.LabelMismatch)]
    [InlineData(AgentDispatchTargetModes.Pool, true, "[]", "{}", false, BoardDispatchEligibility.LabelMismatch)]
    [InlineData(AgentDispatchTargetModes.Pool, true, "[]", """{"requiredLabels":["backend"]}""", true, null)]
    [InlineData(AgentDispatchTargetModes.Instance, true, "[]", null, true, null)]
    public void Require_label_match_applies_to_untagged_member_and_pool_dispatches(
        string mode, bool requireLabelMatch, string cardLabelsJson, string? selectorJson,
        bool expectedEligible, string? expectedReason)
    {
        var now = DateTimeOffset.UtcNow;
        var instance = CreateInstance(requireLabelMatch: requireLabelMatch);
        var assignment = mode switch
        {
            AgentDispatchTargetModes.Member => new BoardEligibilityAssignment(
                Guid.NewGuid(), BoardId, CardId, 1, mode, OwnerId, null, now.AddMinutes(5), null, null),
            AgentDispatchTargetModes.Instance => new BoardEligibilityAssignment(
                Guid.NewGuid(), BoardId, CardId, 1, mode, OwnerId, instance.Id, now.AddMinutes(5), null, null),
            _ => CreatePoolAssignment(now, selectorJson),
        };
        var state = new BoardEligibilityState(
            instance,
            assignment,
            new BoardEligibilityCard(null, cardLabelsJson, "Card", "Goal", RepositoryVisible: true),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "backend" },
            new HashSet<Guid>(),
            InstanceBusy: false,
            WriterMember: true,
            MemberOfTargetPool: mode == AgentDispatchTargetModes.Pool);

        var verdict = BoardDispatchEligibility.Evaluate(state, AgentClaimModes.Auto, now, forClaim: false);
        verdict.Eligible.ShouldBe(expectedEligible);
        verdict.Reason.ShouldBe(expectedReason);
    }

    [Theory]
    [InlineData("{}", """{"requiredCapabilities":["git"]}""", false, BoardDispatchEligibility.CapabilityMismatch)]
    [InlineData("""{"skillNames":["Git"],"mcpServerNames":["Linear"]}""", """{"requiredCapabilities":["skill:git","mcp:linear"]}""", true, null)]
    [InlineData("""{"skillNames":["Git"]}""", """{"requiredCapabilities":["mcp:git"]}""", false, BoardDispatchEligibility.CapabilityMismatch)]
    [InlineData("""{"mcpServerNames":["Git"]}""", """{"requiredCapabilities":["skill:git"]}""", false, BoardDispatchEligibility.CapabilityMismatch)]
    [InlineData("""{"mcpServerNames":["Git"]}""", """{"requiredCapabilities":["git"]}""", true, null)]
    [InlineData("""{"skillNames":["Git"]}""", """{"requiredCapabilities":["git"]}""", true, null)]
    [InlineData("""{"skillNames":["Git"]}""", """{"requiredCapabilities":["skill:"]}""", false, BoardDispatchEligibility.CapabilityMismatch)]
    public void Pool_capability_check_supports_optional_prefixes_and_rejects_empty_profile(
        string profileSummaryJson, string selectorJson, bool expectedEligible, string? expectedReason)
    {
        var now = DateTimeOffset.UtcNow;
        var instance = CreateInstance(profileSummaryJson: profileSummaryJson);
        var state = new BoardEligibilityState(
            instance,
            CreatePoolAssignment(now, selectorJson),
            new BoardEligibilityCard(RepoId, "[]", "Card", "Goal", RepositoryVisible: true),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            expectedEligible ? new HashSet<Guid> { RepoId } : new HashSet<Guid>(),
            InstanceBusy: false,
            WriterMember: true,
            MemberOfTargetPool: true,
            MappedRepositoryIds: expectedEligible ? new HashSet<Guid> { RepoId } : null);

        var verdict = BoardDispatchEligibility.Evaluate(state, AgentClaimModes.Auto, now, forClaim: true);
        verdict.Eligible.ShouldBe(expectedEligible);
        verdict.Reason.ShouldBe(expectedReason);
    }

    [Fact]
    public void Pool_evaluation_checks_repository_grant_before_mapped_repository_and_busy()
    {
        var now = DateTimeOffset.UtcNow;
        var instance = CreateInstance(profileSummaryJson: """{"skillNames":["git"]}""");
        var state = new BoardEligibilityState(
            instance,
            CreatePoolAssignment(now, """{"requiredCapabilities":["skill:git"]}"""),
            new BoardEligibilityCard(RepoId, "[]", "Card", "Goal", RepositoryVisible: true),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<Guid>(),
            InstanceBusy: true,
            WriterMember: true,
            MemberOfTargetPool: true,
            MappedRepositoryIds: null);

        var verdict = BoardDispatchEligibility.Evaluate(state, AgentClaimModes.Auto, now, forClaim: true);
        verdict.Eligible.ShouldBeFalse();
        verdict.Reason.ShouldBe(BoardDispatchEligibility.RepositoryNotGranted);
    }

    [Theory]
    [InlineData(AgentDispatchTargetModes.Pool, null, false, BoardDispatchEligibility.RepositoryNotMapped)]
    [InlineData(AgentDispatchTargetModes.Pool, "empty", false, BoardDispatchEligibility.RepositoryNotMapped)]
    [InlineData(AgentDispatchTargetModes.Pool, "other", false, BoardDispatchEligibility.RepositoryNotMapped)]
    [InlineData(AgentDispatchTargetModes.Pool, "match", true, null)]
    [InlineData(AgentDispatchTargetModes.Member, null, true, null)]
    [InlineData(AgentDispatchTargetModes.Member, "empty", false, BoardDispatchEligibility.RepositoryNotMapped)]
    [InlineData(AgentDispatchTargetModes.Member, "other", false, BoardDispatchEligibility.RepositoryNotMapped)]
    [InlineData(AgentDispatchTargetModes.Instance, null, true, null)]
    [InlineData(AgentDispatchTargetModes.Instance, "other", false, BoardDispatchEligibility.RepositoryNotMapped)]
    [InlineData(AgentDispatchTargetModes.Instance, "match", true, null)]
    public void Mapped_repository_rules_are_strict_for_pool_and_compat_for_member_and_instance(
        string mode, string? mappedKind, bool expectedEligible, string? expectedReason)
    {
        var now = DateTimeOffset.UtcNow;
        var instance = CreateInstance();
        IReadOnlySet<Guid>? mapped = mappedKind switch
        {
            null => null,
            "empty" => new HashSet<Guid>(),
            "other" => new HashSet<Guid> { OtherRepoId },
            "match" => new HashSet<Guid> { RepoId },
            _ => throw new ArgumentOutOfRangeException(nameof(mappedKind)),
        };
        var assignment = mode switch
        {
            AgentDispatchTargetModes.Member => new BoardEligibilityAssignment(
                Guid.NewGuid(), BoardId, CardId, 1, mode, OwnerId, null, now.AddMinutes(5), null, null),
            AgentDispatchTargetModes.Instance => new BoardEligibilityAssignment(
                Guid.NewGuid(), BoardId, CardId, 1, mode, OwnerId, instance.Id, now.AddMinutes(5), null, null),
            _ => CreatePoolAssignment(now),
        };
        var state = new BoardEligibilityState(
            instance,
            assignment,
            new BoardEligibilityCard(RepoId, "[]", "Card", "Goal", RepositoryVisible: true),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<Guid> { RepoId },
            InstanceBusy: false,
            WriterMember: true,
            MemberOfTargetPool: mode == AgentDispatchTargetModes.Pool,
            MappedRepositoryIds: mapped);

        var verdict = BoardDispatchEligibility.Evaluate(state, AgentClaimModes.Auto, now, forClaim: true);
        verdict.Eligible.ShouldBe(expectedEligible);
        verdict.Reason.ShouldBe(expectedReason);
    }

    [Fact]
    public void Pool_evaluation_allows_repo_less_card_with_null_mapped_repositories_and_reports_busy_last()
    {
        var now = DateTimeOffset.UtcNow;
        var instance = CreateInstance();
        var assignment = CreatePoolAssignment(now);
        var card = new BoardEligibilityCard(null, "[]", "Card", "Goal", RepositoryVisible: true);

        var freeState = new BoardEligibilityState(
            instance, assignment, card,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<Guid>(),
            InstanceBusy: false,
            WriterMember: true,
            MemberOfTargetPool: true,
            MappedRepositoryIds: null);
        var freeVerdict = BoardDispatchEligibility.Evaluate(freeState, AgentClaimModes.Manual, now, forClaim: true);
        freeVerdict.Eligible.ShouldBeTrue();
        freeVerdict.Reason.ShouldBeNull();
        freeVerdict.Dispatch.ShouldNotBeNull();

        var busyVerdict = BoardDispatchEligibility.Evaluate(freeState with { InstanceBusy = true }, AgentClaimModes.Manual, now, forClaim: true);
        busyVerdict.Eligible.ShouldBeFalse();
        busyVerdict.Reason.ShouldBe(BoardDispatchEligibility.InstanceBusy);
    }

    [Fact]
    public void Compare_least_busy_uses_five_level_deterministic_order()
    {
        var t0 = DateTimeOffset.UtcNow;
        var idA = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var idB = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var idC = Guid.Parse("00000000-0000-0000-0000-000000000003");
        var idD = Guid.Parse("00000000-0000-0000-0000-000000000004");
        var idE = Guid.Parse("00000000-0000-0000-0000-000000000005");
        var idF = Guid.Parse("00000000-0000-0000-0000-000000000006");

        var preferredBusy = new LeastBusyCandidate(idF, "Claude-Code", ActiveCount: 7, MaxConcurrentRuns: 8, t0.AddMinutes(-5));
        var nonPreferredLowRatio = new LeastBusyCandidate(idA, "codex-cli", ActiveCount: 0, MaxConcurrentRuns: 4, t0);
        BoardDispatchEligibility.CompareLeastBusy(preferredBusy, nonPreferredLowRatio, "claude-code").ShouldBeLessThan(0);

        // Ratio via integer cross-multiplication: 4/7 (0.5714) < 2/3 (0.6667) because 4*3=12 < 2*7=14.
        var ratio4Of7 = new LeastBusyCandidate(idB, "codex-cli", ActiveCount: 4, MaxConcurrentRuns: 7, t0);
        var ratio2Of3 = new LeastBusyCandidate(idA, "codex-cli", ActiveCount: 2, MaxConcurrentRuns: 3, t0);
        BoardDispatchEligibility.CompareLeastBusy(ratio4Of7, ratio2Of3, null).ShouldBeLessThan(0);

        // Same ratio (1/2 == 2/4): lower activeCount wins.
        var oneOfTwo = new LeastBusyCandidate(idC, "codex-cli", ActiveCount: 1, MaxConcurrentRuns: 2, t0.AddSeconds(-30));
        var twoOfFour = new LeastBusyCandidate(idB, "codex-cli", ActiveCount: 2, MaxConcurrentRuns: 4, t0);
        BoardDispatchEligibility.CompareLeastBusy(oneOfTwo, twoOfFour, null).ShouldBeLessThan(0);

        // Same ratio & activeCount: newer lastSeenAt wins.
        var newer = new LeastBusyCandidate(idE, "codex-cli", ActiveCount: 1, MaxConcurrentRuns: 2, t0);
        var older = new LeastBusyCandidate(idD, "codex-cli", ActiveCount: 1, MaxConcurrentRuns: 2, t0.AddSeconds(-1));
        BoardDispatchEligibility.CompareLeastBusy(newer, older, null).ShouldBeLessThan(0);

        // Same ratio, activeCount & lastSeenAt: smaller instanceId wins.
        var smallerId = new LeastBusyCandidate(idA, "codex-cli", ActiveCount: 1, MaxConcurrentRuns: 2, t0);
        var largerId = new LeastBusyCandidate(idB, "codex-cli", ActiveCount: 1, MaxConcurrentRuns: 2, t0);
        BoardDispatchEligibility.CompareLeastBusy(smallerId, largerId, null).ShouldBeLessThan(0);

        var sorted = new[] { nonPreferredLowRatio, largerId, older, twoOfFour, ratio2Of3, ratio4Of7, preferredBusy, newer, smallerId }
            .OrderBy(c => c, Comparer<LeastBusyCandidate>.Create((l, r) => BoardDispatchEligibility.CompareLeastBusy(l, r, "claude-code")))
            .Select(c => c.InstanceId)
            .ToArray();

        sorted[0].ShouldBe(idF);
        sorted[1].ShouldBe(idA); // nonPreferredLowRatio (0/4)
    }

    [Fact]
    public void Compare_least_busy_uses_long_cross_multiplication_without_overflow()
    {
        var t0 = DateTimeOffset.UtcNow;
        var a = new LeastBusyCandidate(Guid.NewGuid(), "codex-cli", int.MaxValue - 1, int.MaxValue, t0);
        var b = new LeastBusyCandidate(Guid.NewGuid(), "codex-cli", int.MaxValue, int.MaxValue, t0);
        BoardDispatchEligibility.CompareLeastBusy(a, b, null).ShouldBeLessThan(0);
    }

    [Fact]
    public void Board_dispatch_input_reader_preserves_omitted_strategy_as_null()
    {
        var poolId = Guid.NewGuid();
        var scope = new NodeRunScope
        {
            Trigger = new Dictionary<string, JsonElement>(),
            Sys = new Dictionary<string, JsonElement>(),
        };

        NodeRunContext Build(object selector) => new()
        {
            NodeId = "n1",
            Config = new Dictionary<string, JsonElement>(),
            RawConfig = JsonDocument.Parse("{}").RootElement,
            RawInputs = JsonDocument.Parse("{}").RootElement,
            Inputs = new Dictionary<string, JsonElement>
            {
                ["dispatchMode"] = JsonSerializer.SerializeToElement("Pool"),
                ["targetAgentPoolId"] = JsonSerializer.SerializeToElement(poolId),
                ["dispatchSelector"] = JsonSerializer.SerializeToElement(selector),
            },
            Scope = scope,
            Logger = NullLogger.Instance,
            Observability = NodeObservability.NoOp,
        };

        BoardDispatchInputReader.TryRead(
            Build(new { requiredLabels = new[] { "Backend" }, preferredHarness = "claude-code" }),
            assigneeUserId: null,
            out var omitted,
            out var omittedError).ShouldBeTrue(omittedError);
        omitted.ShouldNotBeNull();
        omitted.DispatchSelector.ShouldNotBeNull();
        omitted.DispatchSelector.Strategy.ShouldBeNull();
        omitted.DispatchSelector.RequiredLabels.ShouldBe(["backend"]);
        omitted.DispatchSelector.PreferredHarness.ShouldBe("claude-code");

        BoardDispatchInputReader.TryRead(
            Build(new { strategy = "least_busy", requiredLabels = new[] { "frontend" } }),
            assigneeUserId: null,
            out var explicitStrategy,
            out var explicitError).ShouldBeTrue(explicitError);
        explicitStrategy!.DispatchSelector!.Strategy.ShouldBe(AgentPoolRoutingStrategies.LeastBusy);

        BoardDispatchInputReader.TryRead(
            Build(new { strategy = "bogus" }),
            assigneeUserId: null,
            out _,
            out var invalidError).ShouldBeFalse();
        invalidError.ShouldNotBeNull();
    }
}
