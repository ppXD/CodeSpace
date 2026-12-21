using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.Messages.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

public sealed partial class BoardWp5DispatchIntegrationUnitTests
{
    [Fact]
    public void BoardAgentDefinition_both_nodes_offer_the_agent_selector()
    {
        INodeRuntime[] nodes = [new BoardCreateCardNode(null!), new BoardAssignCardNode(null!)];
        foreach (var node in nodes)
        {
            var properties = node.Manifest.InputSchema.GetProperty("properties");
            properties.TryGetProperty("agentDefinitionId", out var field).ShouldBeTrue(node.TypeKey);
            field.GetProperty("format").GetString().ShouldBe("uuid");
            field.GetProperty("x-selector").GetString().ShouldBe("agent");
        }
    }

    [Fact]
    public async Task BoardAgentDefinition_builtin_forwards_bound_and_literal_ids_to_each_dispatch()
    {
        var selected = Guid.NewGuid();
        var request = Guid.NewGuid();
        var dispatch = new RecordingDispatchService();
        var create = new BoardCreateCardNode(null!, dispatch);
        var assign = new BoardAssignCardNode(null!, dispatch);

        var created = await create.RunAsync(AgentContext(new()
        {
            ["dispatchMode"] = "Builtin",
            ["agentDefinitionId"] = "{{trigger.selected}}",
            ["executionRequestId"] = request,
        }, selected: selected), CancellationToken.None);
        created.Status.ShouldBe(NodeStatus.Success);
        var createInput = dispatch.CreateDispatches.Single().DispatchInput;
        createInput.AgentDefinitionId.ShouldBe(selected);
        createInput.ExecutionRequestId.ShouldBe(request);
        createInput.TargetMode.ShouldBe("Builtin");

        var assigned = await assign.RunAsync(AgentContext(new()
        {
            ["dispatchMode"] = "Builtin",
            ["agentDefinitionId"] = selected,
        }), CancellationToken.None);
        assigned.Status.ShouldBe(NodeStatus.Success);
        var assignInput = dispatch.Dispatches.Single().Input;
        assignInput.AgentDefinitionId.ShouldBe(selected);
        assignInput.TargetMode.ShouldBe("Builtin");
    }

    [Fact]
    public async Task BoardAgentDefinition_cleared_selector_keeps_inline_builtin_settings()
    {
        var dispatch = new RecordingDispatchService();
        var result = await new BoardAssignCardNode(null!, dispatch).RunAsync(AgentContext(new()
        {
            ["dispatchMode"] = "Builtin",
            ["agentDefinitionId"] = "",
            ["harness"] = "codex-cli",
            ["model"] = "custom-model",
        }), CancellationToken.None);
        result.Status.ShouldBe(NodeStatus.Success);
        var input = dispatch.Dispatches.Single().Input;
        input.AgentDefinitionId.ShouldBeNull();
        input.Harness.ShouldBe("codex-cli");
        input.Model.ShouldBe("custom-model");
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData(42)]
    [InlineData("{{trigger.missing}}")]
    [InlineData("{{trigger.blank}}")]
    public async Task BoardAgentDefinition_invalid_or_empty_binding_cannot_fall_back_to_inline(object value)
    {
        var context = AgentContext(new() { ["dispatchMode"] = "Builtin", ["agentDefinitionId"] = value });
        await AssertAgentRejectedAsync(context);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "assigneeUserId")]
    [InlineData(null, "targetAgentInstanceId")]
    [InlineData("Member", "assigneeUserId")]
    [InlineData("Instance", "targetAgentInstanceId")]
    [InlineData("Builtin", "harness")]
    [InlineData("Builtin", "model")]
    public async Task BoardAgentDefinition_requires_explicit_builtin_without_overrides(string? mode, string? otherField)
    {
        var inputs = new Dictionary<string, object?> { ["agentDefinitionId"] = Guid.NewGuid() };
        if (mode != null) inputs["dispatchMode"] = mode;
        if (otherField != null) inputs[otherField] = Guid.NewGuid().ToString();
        await AssertAgentRejectedAsync(AgentContext(inputs));
    }

    [Theory]
    [InlineData("{{team.privateId}}")]
    [InlineData("{{trigger.copy}}")]
    public async Task BoardAgentDefinition_secret_reference_or_value_is_never_dispatched_or_echoed(string binding)
    {
        var secret = Guid.NewGuid().ToString();
        var context = AgentContext(new() { ["dispatchMode"] = "Builtin", ["agentDefinitionId"] = binding }, secret);
        await AssertAgentRejectedAsync(context, secret);
    }

    private static NodeRunContext AgentContext(Dictionary<string, object?> inputs, string? secret = null, Guid? selected = null)
    {
        inputs["boardId"] = Guid.NewGuid();
        inputs["title"] = "Task";
        inputs["cardId"] = Guid.NewGuid();
        var context = BuildNodeContext(Guid.NewGuid(), inputs);
        var raw = JsonSerializer.SerializeToElement(inputs);
        var scope = new NodeRunScope
        {
            Sys = context.Scope.Sys,
            Trigger = new Dictionary<string, JsonElement>
            {
                ["blank"] = JsonSerializer.SerializeToElement("  "),
                ["selected"] = JsonSerializer.SerializeToElement(selected),
                ["copy"] = JsonSerializer.SerializeToElement(secret),
            },
            Team = new Dictionary<string, JsonElement> { ["privateId"] = JsonSerializer.SerializeToElement(secret) },
            SecretPaths = new HashSet<string> { "team.privateId" },
        };
        return context with { RawInputs = raw, Scope = scope, Inputs = VariableResolver.ResolveBag(raw, scope) };
    }

    private static async Task AssertAgentRejectedAsync(NodeRunContext context, string? secret = null)
    {
        await using var db = CreateDb();
        var board = new BoardService(db, new RecordingNotifier(), new InlinePostCommit(), NullLogger<BoardService>.Instance);
        var dispatch = new RecordingDispatchService();
        INodeRuntime[] nodes = [new BoardCreateCardNode(board, dispatch), new BoardAssignCardNode(board, dispatch)];
        foreach (var node in nodes)
        {
            var result = await node.RunAsync(context, CancellationToken.None);
            result.Status.ShouldBe(NodeStatus.Failure, node.TypeKey);
            var error = result.Error.ShouldNotBeNull();
            error.ShouldContain("agentDefinitionId");
            if (secret != null)
            {
                error.ShouldContain("secret");
                error.ShouldNotContain(secret);
            }
        }
        dispatch.CreateDispatches.ShouldBeEmpty();
        dispatch.Dispatches.ShouldBeEmpty();
    }
}
