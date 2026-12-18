using System.Runtime.CompilerServices;
using CodeSpace.Core.Authorization;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Messages.Dtos.Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Tails a board card's append-only timeline by polling <c>board_card_event</c> beyond the caller's
/// monotonic <c>Sequence</c> cursor using a fresh short-lived <see cref="CodeSpaceDbContext"/> per poll
/// (never pinning a request-scoped DbContext or connection across the SSE stream's lifetime).
/// Mirrors <c>RunRecordStreamer</c>: re-verifies <see cref="ITeamStandingCheck"/> after reading rows
/// so no row committed after membership/session revocation is ever yielded, backs off poll cadence
/// when a card has no active lease, and emits periodic <c>null</c> keepalive signals so long-lived
/// open card drawers stay alive through reverse proxies.
/// </summary>
public sealed class BoardCardEventStreamer : IBoardCardEventStreamer, IScopedDependency
{
    private const int ActivePollIntervalMs = 400;
    private const int IdlePollIntervalMs = 1500;
    private const int DefaultKeepaliveIntervalMs = 20_000;
    private const int BatchCap = 200;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeSpan _activePollInterval;
    private readonly TimeSpan _idlePollInterval;
    private readonly TimeSpan _keepaliveInterval;

    public BoardCardEventStreamer(IServiceScopeFactory scopeFactory)
        : this(
            scopeFactory,
            TimeSpan.FromMilliseconds(ActivePollIntervalMs),
            TimeSpan.FromMilliseconds(IdlePollIntervalMs),
            TimeSpan.FromMilliseconds(DefaultKeepaliveIntervalMs))
    {
    }

    internal BoardCardEventStreamer(IServiceScopeFactory scopeFactory, TimeSpan pollInterval, TimeSpan keepaliveInterval)
        : this(scopeFactory, pollInterval, pollInterval, keepaliveInterval)
    {
    }

    private BoardCardEventStreamer(
        IServiceScopeFactory scopeFactory,
        TimeSpan activePollInterval,
        TimeSpan idlePollInterval,
        TimeSpan keepaliveInterval)
    {
        _scopeFactory = scopeFactory;
        _activePollInterval = activePollInterval;
        _idlePollInterval = idlePollInterval;
        _keepaliveInterval = keepaliveInterval;
    }

    public async Task<IAsyncEnumerable<BoardCardEventDto?>?> OpenTailAsync(
        Guid teamId,
        Guid cardId,
        long afterSequence,
        CancellationToken cancellationToken)
    {
        bool initiallyActive;
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            var hasActiveLease = await LoadCardActiveLeaseStateAsync(db, teamId, cardId, cancellationToken).ConfigureAwait(false);
            if (!hasActiveLease.HasValue) return null;
            initiallyActive = hasActiveLease.Value;
        }

        return TailInternalAsync(teamId, cardId, Math.Max(0, afterSequence), initiallyActive, cancellationToken);
    }

    private async IAsyncEnumerable<BoardCardEventDto?> TailInternalAsync(
        Guid teamId,
        Guid cardId,
        long afterSequence,
        bool initiallyActive,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var cursor = afterSequence;
        var hasActiveLease = initiallyActive;
        var lastActivityUtc = DateTimeOffset.UtcNow;

        while (!cancellationToken.IsCancellationRequested)
        {
            var dueKeepalive = (DateTimeOffset.UtcNow - lastActivityUtc) >= _keepaliveInterval;
            var poll = await LoadAfterAsync(teamId, cardId, cursor, verifyOnEmpty: dueKeepalive, cancellationToken).ConfigureAwait(false);
            if (poll == null) yield break;

            if (poll.HasActiveLease.HasValue)
                hasActiveLease = poll.HasActiveLease.Value;

            if (poll.Events.Count > 0)
            {
                foreach (var ev in poll.Events)
                {
                    if (ev.Sequence > cursor) cursor = ev.Sequence;
                    lastActivityUtc = DateTimeOffset.UtcNow;
                    yield return ev;
                }

                // Drain backlogs immediately without waiting for the poll interval.
                if (poll.Events.Count >= BatchCap) continue;
            }
            else if (dueKeepalive)
            {
                lastActivityUtc = DateTimeOffset.UtcNow;
                yield return null;
            }

            var delay = hasActiveLease || poll.Events.Count > 0 ? _activePollInterval : _idlePollInterval;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record PollResult(IReadOnlyList<BoardCardEventDto> Events, bool? HasActiveLease);

    private async Task<PollResult?> LoadAfterAsync(
        Guid teamId,
        Guid cardId,
        long cursor,
        bool verifyOnEmpty,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var standing = scope.ServiceProvider.GetRequiredService<ITeamStandingCheck>();
        var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();

        var batch = await db.BoardCardEvent.AsNoTracking()
            .Where(e => e.TeamId == teamId && e.CardId == cardId && e.Sequence > cursor)
            .OrderBy(e => e.Sequence)
            .Take(BatchCap)
            .Select(e => new BoardCardEventDto
            {
                Id = e.Id,
                CardId = e.CardId,
                Sequence = e.Sequence,
                EventType = e.EventType,
                ActorType = e.ActorType,
                ActorId = e.ActorId,
                ActorNameSnapshot = e.ActorNameSnapshot,
                BodyMd = e.BodyMd,
                PayloadJson = e.PayloadJson,
                CreatedDate = e.CreatedDate,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (batch.Count == 0 && !verifyOnEmpty)
            return standing.WithinTokenLifetime() ? new PollResult(batch, null) : null;

        // Re-check caller standing AFTER the read (matching RunRecordStreamer) so every yielded
        // row was committed before a moment the caller still held valid team standing, and stop
        // cleanly if the card/board/group was deleted while the drawer stayed open.
        if (!await standing.HoldsAsync(teamId, cancellationToken).ConfigureAwait(false))
            return null;

        var hasActiveLease = await LoadCardActiveLeaseStateAsync(db, teamId, cardId, cancellationToken).ConfigureAwait(false);
        if (!hasActiveLease.HasValue)
            return null;

        return new PollResult(batch, hasActiveLease.Value);
    }

    private static async Task<bool?> LoadCardActiveLeaseStateAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        Guid cardId,
        CancellationToken cancellationToken)
    {
        var row = await (
                from c in db.BoardCard.AsNoTracking()
                join b in db.Board.AsNoTracking() on c.BoardId equals b.Id
                join g in db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                where c.Id == cardId && c.TeamId == teamId && c.DeletedDate == null && b.DeletedDate == null && g.DeletedDate == null
                select new { HasActiveLease = c.ActiveLeaseId != null })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return row?.HasActiveLease;
    }
}
