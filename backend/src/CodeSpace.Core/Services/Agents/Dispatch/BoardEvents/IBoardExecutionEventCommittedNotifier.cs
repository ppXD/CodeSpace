namespace CodeSpace.Core.Services.Agents.Dispatch.BoardEvents;

/// <summary>
/// 事件回执、卡片状态和卡片时间线提交后的通知端口。
/// B 侧保持独立编译，A 组的 board.wait_card 通知器通过实现此接口接入。
/// </summary>
public interface IBoardExecutionEventCommittedNotifier
{
    Task NotifyCardChangedAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken);
}
