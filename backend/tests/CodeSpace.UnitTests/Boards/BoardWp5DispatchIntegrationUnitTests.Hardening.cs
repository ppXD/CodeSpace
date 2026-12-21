using System.Text.Json;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Messages.Enums;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

public sealed partial class BoardWp5DispatchIntegrationUnitTests
{
    [Fact]
    public void Wait_evaluator_ignores_history_only_delivered_events_before_and_after_deadline()
    {
        var baseTime = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);
        var deadline = baseTime.AddMinutes(10);
        var historyOnlyPayload = JsonSerializer.Serialize(new
        {
            historyOnly = true,
            resultingStatus = nameof(BoardCardStatus.Done),
            prUrl = "https://github.com/example/repo/pull/1",
        });
        var events = new[]
        {
            new BoardCardWaitTransitionEvent("Delivered", historyOnlyPayload, baseTime.AddMinutes(2), 1, "stale delivery"),
            new BoardCardWaitTransitionEvent("Delivered", historyOnlyPayload, deadline.AddMinutes(2), 2, "late stale delivery"),
        };

        var match = BoardCardWaitEvaluator.Evaluate(
            BoardCardStatus.PendingDispatch,
            deliveredAt: null,
            completedAt: null,
            lastModifiedDate: deadline.AddMinutes(2),
            events: events,
            condition: BoardCardWaitCondition.Delivered,
            deadlineAt: deadline,
            afterEventSequence: 0);

        match.ShouldBeNull();
    }
}
