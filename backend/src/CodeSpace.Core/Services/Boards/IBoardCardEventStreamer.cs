using CodeSpace.Core.DependencyInjection;
using CodeSpace.Messages.Dtos.Boards;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Live SSE tail for a single board card's append-only timeline (<c>board_card_event</c>).
/// Returns <c>null</c> before headers are written if the card does not exist under the active team
/// (or its board/group was deleted). Inside the stream, yields <see cref="BoardCardEventDto"/>
/// entries as they commit beyond <c>afterSequence</c>, and periodic <c>null</c> keepalive pings
/// while idle. Terminates cleanly when the caller loses team standing, their token expires,
/// the card/board/group is deleted, or the request is cancelled.
/// </summary>
public interface IBoardCardEventStreamer : IScopedDependency
{
    Task<IAsyncEnumerable<BoardCardEventDto?>?> OpenTailAsync(
        Guid teamId,
        Guid cardId,
        long afterSequence,
        CancellationToken cancellationToken);
}
