using System.Text.Json;
using CodeSpace.Messages.Agents;
using Shouldly;

namespace CodeSpace.UnitTests.Agents;

[Trait("Category", "Unit")]
public class AgentHostTypesTests
{
    [Theory]
    [InlineData("builtin", true)]
    [InlineData("BuiltIn", false)]
    [InlineData("builtin ", false)]
    [InlineData("client", false)]
    [InlineData("cloud", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void Builtin_requires_an_exact_match(string? value, bool expected) =>
        AgentHostTypes.IsBuiltIn(value).ShouldBe(expected);

    [Theory]
    [InlineData(null, "builtin")]
    [InlineData("", "builtin")]
    [InlineData("  ", "builtin")]
    [InlineData(AgentHostTypes.BuiltIn, "builtin")]
    [InlineData("  client  ", AgentHostTypes.Client)]
    [InlineData(AgentHostTypes.Cloud, "cloud")]
    [InlineData("1.custom-host_v2", "1.custom-host_v2")]
    public void Only_absent_values_default_to_builtin(string? raw, string expected) =>
        AgentHostTypes.NormalizeOrDefault(raw).ShouldBe(expected);

    [Theory]
    [InlineData("BuiltIn")]
    [InlineData("CLIENT")]
    [InlineData("bad host")]
    [InlineData("-leading")]
    [InlineData("a/b")]
    public void Invalid_host_does_not_fall_back_to_builtin(string raw) =>
        Should.Throw<ArgumentException>(() => AgentHostTypes.NormalizeOrDefault(raw));

    [Fact]
    public void Format_checks_the_entire_value_and_database_length_limit()
    {
        AgentHostTypes.IsValidFormat(null).ShouldBeFalse();
        AgentHostTypes.IsValidFormat("builtin\n").ShouldBeFalse();
        AgentHostTypes.IsValidFormat(new string('a', 64)).ShouldBeTrue();
        Should.Throw<ArgumentException>(() => AgentHostTypes.NormalizeOrDefault(new string('a', 65)));
    }

    [Fact]
    public void Task_omits_unset_host_but_preserves_explicit_builtin()
    {
        var task = new AgentTask { Goal = "goal", Harness = "codex-cli" };
        JsonSerializer.SerializeToElement(task).TryGetProperty("AgentHostType", out _).ShouldBeFalse();
        JsonSerializer.SerializeToElement(task with { AgentHostType = "builtin" })
            .GetProperty("AgentHostType").GetString().ShouldBe("builtin");
    }
}
