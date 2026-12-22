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
    [Theory]
    [InlineData("commitSha", true)]
    [InlineData("acceptanceCriteria", true)]
    [InlineData("acceptanceCriteria", false)]
    [InlineData("harness", false)]
    [InlineData("model", false)]
    public async Task Dispatch_fields_reject_workflow_secrets_before_writing(string field, bool create)
    {
        await using var db = CreateDb();
        var boards = new BoardService(db, new RecordingNotifier(), new InlinePostCommit(), NullLogger<BoardService>.Instance);
        var dispatch = new RecordingDispatchService();
        INodeRuntime node = create ? new BoardCreateCardNode(boards, dispatch) : new BoardAssignCardNode(boards, dispatch);
        const string secret = "workflow-secret-for-dispatch-test";
        var inputs = new Dictionary<string, object?>
        {
            [create ? "boardId" : "cardId"] = Guid.NewGuid(),
            ["dispatchMode"] = "Builtin",
            [field] = secret,
        };
        if (create) inputs["title"] = "Card";
        var context = BuildNodeContext(Guid.NewGuid(), inputs) with
        {
            PersistenceRedactor = new PersistenceSecretRedactor([secret]),
        };

        var result = await node.RunAsync(context, CancellationToken.None);

        result.Status.ShouldBe(NodeStatus.Failure);
        result.Error.ShouldNotBeNull().ShouldContain(field);
        result.Error!.ShouldNotContain(secret);
        dispatch.CreateDispatches.ShouldBeEmpty();
        dispatch.Dispatches.ShouldBeEmpty();
    }
}
