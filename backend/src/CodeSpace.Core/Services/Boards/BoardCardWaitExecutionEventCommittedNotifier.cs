using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Services.Agents.Dispatch.BoardEvents;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// 将 WP5 看板事件回写接收器（<c>BoardExecutionEventSink</c>）的提交后通知桥接到
/// <see cref="IBoardCardWaitNotifier"/>，在交付落库后即时唤醒等待该卡片的 <c>board.wait_card</c> 工作流。
/// </summary>
public sealed class BoardCardWaitExecutionEventCommittedNotifier : IBoardExecutionEventCommittedNotifier, IScopedDependency
{
    private readonly IBoardService _boardService;
    private readonly IBoardCardWaitNotifier _waitNotifier;

    public BoardCardWaitExecutionEventCommittedNotifier(
        IBoardService boardService,
        IBoardCardWaitNotifier waitNotifier)
    {
        _boardService = boardService;
        _waitNotifier = waitNotifier;
    }

    public async Task NotifyCardChangedAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken)
    {
        var card = await _boardService.GetCardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);
        if (card == null) return;
        await _waitNotifier.NotifyCardChangedAsync(card, cancellationToken).ConfigureAwait(false);
    }
}
