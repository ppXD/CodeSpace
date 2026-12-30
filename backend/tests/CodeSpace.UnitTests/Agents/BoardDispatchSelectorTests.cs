using CodeSpace.Messages.Agents;
using Shouldly;

namespace CodeSpace.UnitTests.Agents;

public sealed class BoardDispatchSelectorTests
{
    [Fact]
    public void Merge_prefers_override_fields_and_falls_back_to_pool_default()
    {
        var poolDefault = new BoardDispatchSelector
        {
            Strategy = AgentPoolRoutingStrategies.LeastBusy,
            RequiredLabels = ["Backend", "dotnet"],
            PreferredHarness = "claude-code",
            RequiredCapabilities = ["mcp:github"],
        };
        var overrideSelector = new BoardDispatchSelector
        {
            RequiredLabels = ["Frontend"],
            PreferredHarness = "codex-cli",
        };

        var merged = BoardDispatchSelector.NormalizeAndValidate(poolDefault, overrideSelector, out var error);

        error.ShouldBeNull();
        merged.ShouldNotBeNull();
        merged.Strategy.ShouldBe(AgentPoolRoutingStrategies.LeastBusy);
        merged.RequiredLabels.ShouldBe(["frontend"]);
        merged.PreferredHarness.ShouldBe("codex-cli");
        merged.RequiredCapabilities.ShouldBe(["mcp:github"]);
    }

    [Fact]
    public void Merge_allows_empty_override_list_to_clear_pool_default_labels()
    {
        var poolDefault = new BoardDispatchSelector
        {
            RequiredLabels = ["backend"],
        };
        var overrideSelector = new BoardDispatchSelector
        {
            RequiredLabels = [],
        };

        var merged = BoardDispatchSelector.NormalizeAndValidate(poolDefault, overrideSelector, out var error);

        error.ShouldBeNull();
        merged.ShouldNotBeNull();
        merged.Strategy.ShouldBe(AgentPoolRoutingStrategies.LeastBusy);
        merged.RequiredLabels.ShouldBeNull();
    }

    [Fact]
    public void Normalize_trims_lowercases_deduplicates_labels_and_rejects_over_20_items()
    {
        var normalized = BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector
            {
                RequiredLabels = ["  Backend ", "backend", "FRONTEND", "", "   ", "Alpha"],
                RequiredCapabilities = ["  mcp:github ", "MCP:GitHub", "skill:review"],
            },
            out var error);

        error.ShouldBeNull();
        normalized.ShouldNotBeNull();
        normalized.RequiredLabels.ShouldBe(["alpha", "backend", "frontend"]);
        normalized.RequiredCapabilities.ShouldBe(["mcp:github", "skill:review"]);

        var tooManyLabels = Enumerable.Range(0, 21).Select(i => $"label-{i}").ToArray();
        var rejectedLabels = BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector { RequiredLabels = tooManyLabels },
            out var labelError);
        rejectedLabels.ShouldBeNull();
        labelError.ShouldNotBeNullOrWhiteSpace();

        var tooManyCapabilities = Enumerable.Range(0, 21).Select(i => $"cap-{i}").ToArray();
        var rejectedCapabilities = BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector { RequiredCapabilities = tooManyCapabilities },
            out var capError);
        rejectedCapabilities.ShouldBeNull();
        capError.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Validate_rejects_unknown_strategy_or_harness_over_64_chars_or_null_chars()
    {
        BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector { Strategy = "random" },
            out var strategyError).ShouldBeNull();
        strategyError.ShouldNotBeNullOrWhiteSpace();

        BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector { PreferredHarness = new string('a', 65) },
            out var harnessError).ShouldBeNull();
        harnessError.ShouldNotBeNullOrWhiteSpace();

        BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector { PreferredHarness = "codex\0cli" },
            out var harnessNullError).ShouldBeNull();
        harnessNullError.ShouldNotBeNullOrWhiteSpace();

        BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector { RequiredLabels = ["bad\0label"] },
            out var labelNullError).ShouldBeNull();
        labelNullError.ShouldNotBeNullOrWhiteSpace();

        BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector { RequiredLabels = [new string('x', 129)] },
            out var labelLenError).ShouldBeNull();
        labelLenError.ShouldNotBeNullOrWhiteSpace();

        BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector { RequiredCapabilities = ["bad\0cap"] },
            out var capNullError).ShouldBeNull();
        capNullError.ShouldNotBeNullOrWhiteSpace();

        BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector { RequiredCapabilities = [new string('c', 129)] },
            out var capLenError).ShouldBeNull();
        capLenError.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Serialize_returns_null_or_empty_object_consistently_and_roundtrips()
    {
        BoardDispatchSelector.Serialize(null).ShouldBe("{}");
        BoardDispatchSelector.Serialize(new BoardDispatchSelector()).ShouldBe("{}");
        BoardDispatchSelector.Parse(null).ShouldBeNull();
        BoardDispatchSelector.Parse("").ShouldBeNull();
        BoardDispatchSelector.Parse("{}").ShouldBeNull();

        var selector = BoardDispatchSelector.NormalizeAndValidate(
            null,
            new BoardDispatchSelector
            {
                Strategy = AgentPoolRoutingStrategies.LeastBusy,
                RequiredLabels = ["frontend", "typescript"],
                PreferredHarness = "codex-cli",
                RequiredCapabilities = ["mcp:github"],
            },
            out var error);
        error.ShouldBeNull();

        var json = BoardDispatchSelector.Serialize(selector);
        var parsed = BoardDispatchSelector.Parse(json);

        parsed.ShouldNotBeNull();
        parsed.Strategy.ShouldBe(AgentPoolRoutingStrategies.LeastBusy);
        parsed.RequiredLabels.ShouldBe(["frontend", "typescript"]);
        parsed.PreferredHarness.ShouldBe("codex-cli");
        parsed.RequiredCapabilities.ShouldBe(["mcp:github"]);
    }

    [Fact]
    public void Constants_define_expected_values()
    {
        AgentDispatchTargetModes.Pool.ShouldBe("Pool");
        AgentDispatchTargetModes.IsDefined(AgentDispatchTargetModes.Pool).ShouldBeTrue();
        AgentDispatchTargetModes.IsDefined("Unknown").ShouldBeFalse();

        AgentInstanceDispatchScopes.IsDefined(AgentInstanceDispatchScopes.OwnerAssignedOnly).ShouldBeTrue();
        AgentInstanceDispatchScopes.IsDefined(AgentInstanceDispatchScopes.TeamPool).ShouldBeTrue();
        AgentInstanceDispatchScopes.IsDefined("Global").ShouldBeFalse();

        AgentInstanceSourceOrigins.Manual.ShouldBe("manual");
        AgentInstanceSourceOrigins.MetisBot.ShouldBe("metis_bot");
        AgentInstanceSourceOrigins.Cloud.ShouldBe("cloud");
        AgentInstanceSourceOrigins.IsDefined("manual").ShouldBeTrue();
        AgentInstanceSourceOrigins.IsDefined("metis_bot").ShouldBeTrue();
        AgentInstanceSourceOrigins.IsDefined("cloud").ShouldBeTrue();
        AgentInstanceSourceOrigins.IsDefined("other").ShouldBeFalse();

        AgentPoolRoutingStrategies.LeastBusy.ShouldBe("least_busy");
        AgentPoolRoutingStrategies.IsDefined("least_busy").ShouldBeTrue();
        AgentPoolRoutingStrategies.IsDefined("round_robin").ShouldBeFalse();
    }
}
