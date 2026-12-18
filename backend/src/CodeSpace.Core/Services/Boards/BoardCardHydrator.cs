using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Dtos.Boards;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Shared projection from <see cref="BoardCard"/> entities to full <see cref="BoardCardDto"/> objects
/// (including repository path, assignee name, active lease details, latest agent identity, and
/// latest event sequence). Used by both <see cref="BoardService"/> and <c>StuckRunReconcilerService</c>
/// so recovered wait payloads carry the exact same fields as live notifications and immediate node returns.
/// </summary>
internal static class BoardCardHydrator
{
    private sealed class CardLastAgentRow
    {
        public Guid CardId { get; set; }
        public string AgentName { get; set; } = string.Empty;
    }

    private sealed class CardLatestSeqRow
    {
        public Guid CardId { get; set; }
        public long MaxSequence { get; set; }
    }

    internal static async Task<IReadOnlyList<BoardCardDto>> HydrateAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        IReadOnlyList<BoardCard> cards,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, long>? precomputedLatestEventSeq = null)
    {
        if (cards.Count == 0) return Array.Empty<BoardCardDto>();

        var cardIds = cards.Select(c => c.Id).Distinct().ToArray();
        var repoIds = cards.Where(c => c.RepositoryId.HasValue).Select(c => c.RepositoryId!.Value).Distinct().ToList();
        var userIds = cards.Where(c => c.AssigneeUserId.HasValue).Select(c => c.AssigneeUserId!.Value).Distinct().ToList();
        var leaseIds = cards.Where(c => c.ActiveLeaseId.HasValue).Select(c => c.ActiveLeaseId!.Value).Distinct().ToList();

        var leases = leaseIds.Count == 0
            ? new Dictionary<Guid, BoardCardLease>()
            : await db.BoardCardLease.AsNoTracking()
                .Where(l => l.TeamId == teamId && leaseIds.Contains(l.Id))
                .ToDictionaryAsync(l => l.Id, cancellationToken).ConfigureAwait(false);

        foreach (var lease in leases.Values)
        {
            if (!userIds.Contains(lease.OwnerUserId)) userIds.Add(lease.OwnerUserId);
        }

        // Resolve latest agent identity for cards without an active lease so PendingReview / Done cards
        // retain the bot attribution of the agent that worked on them. On Postgres, DISTINCT ON returns
        // at most one row per card using idx_board_card_lease_card instead of loading full history.
        var cardsWithoutActiveLease = cards.Where(c => !c.ActiveLeaseId.HasValue).Select(c => c.Id).Distinct().ToArray();
        var lastAgentByCard = await LoadLastAgentByCardAsync(db, teamId, cardsWithoutActiveLease, cancellationToken).ConfigureAwait(false);

        // Single batch aggregation for unread watermark tracking on the board list. When the caller already
        // projected LatestEventSequence in the same SQL snapshot as the BoardCard row (e.g. GetCardAsync for
        // board.wait_card parking), preserve that snapshot value instead of running a separate second query.
        Dictionary<Guid, long> latestEventSeqByCard;
        if (precomputedLatestEventSeq != null)
        {
            latestEventSeqByCard = new Dictionary<Guid, long>(cardIds.Length);
            var missingCardIds = new List<Guid>();
            foreach (var id in cardIds)
            {
                if (precomputedLatestEventSeq.TryGetValue(id, out var seq))
                    latestEventSeqByCard[id] = seq;
                else
                    missingCardIds.Add(id);
            }
            if (missingCardIds.Count > 0)
            {
                var loaded = await LoadLatestEventSeqByCardAsync(db, teamId, missingCardIds.ToArray(), cancellationToken).ConfigureAwait(false);
                foreach (var (id, seq) in loaded)
                    latestEventSeqByCard[id] = seq;
            }
        }
        else
        {
            latestEventSeqByCard = await LoadLatestEventSeqByCardAsync(db, teamId, cardIds, cancellationToken).ConfigureAwait(false);
        }

        var repos = repoIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Repository.AsNoTracking()
                .Where(r => r.TeamId == teamId && repoIds.Contains(r.Id) && r.DeletedDate == null)
                .ToDictionaryAsync(r => r.Id, r => r.FullPath, cancellationToken).ConfigureAwait(false);

        var users = userIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.User.AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Name, cancellationToken).ConfigureAwait(false);

        return cards.Select(c =>
        {
            BoardCardLeaseDto? activeLeaseDto = null;
            if (c.ActiveLeaseId.HasValue && leases.TryGetValue(c.ActiveLeaseId.Value, out var lease))
            {
                activeLeaseDto = new BoardCardLeaseDto
                {
                    Id = lease.Id,
                    CardId = lease.CardId,
                    AgentName = lease.AgentName,
                    OwnerUserId = lease.OwnerUserId,
                    OwnerUserName = users.GetValueOrDefault(lease.OwnerUserId),
                    ClientInstanceId = lease.ClientInstanceId,
                    Status = lease.Status,
                    LeasedAt = lease.LeasedAt,
                    HeartbeatAt = lease.HeartbeatAt,
                    ExpiresAt = lease.ExpiresAt,
                    ClosedAt = lease.ClosedAt,
                    CloseReason = lease.CloseReason,
                };
            }

            var lastAgentName = activeLeaseDto != null
                ? (activeLeaseDto.AgentName ?? activeLeaseDto.ClientInstanceId)
                : lastAgentByCard.GetValueOrDefault(c.Id);

            return new BoardCardDto
            {
                Id = c.Id,
                TeamId = c.TeamId,
                BoardId = c.BoardId,
                CardNumber = c.CardNumber,
                Title = c.Title,
                DescriptionMd = c.DescriptionMd,
                Status = c.Status,
                CompletionPolicy = c.CompletionPolicy,
                Labels = BoardCardStateMachine.ParseLabels(c.LabelsJson),
                SourceType = c.SourceType,
                SourceId = c.SourceId,
                SourceUrl = c.SourceUrl,
                SplitBatchId = c.SplitBatchId,
                RepositoryId = c.RepositoryId,
                RepositoryFullPath = c.RepositoryId.HasValue ? repos.GetValueOrDefault(c.RepositoryId.Value) : null,
                PrUrl = c.PrUrl,
                DeliverySummary = c.DeliverySummary,
                AssigneeUserId = c.AssigneeUserId,
                AssigneeUserName = c.AssigneeUserId.HasValue ? users.GetValueOrDefault(c.AssigneeUserId.Value) : null,
                ActiveLeaseId = c.ActiveLeaseId,
                ActiveLease = activeLeaseDto,
                LastAgentName = lastAgentName,
                LatestEventSequence = latestEventSeqByCard.GetValueOrDefault(c.Id),
                DeliveredAt = c.DeliveredAt,
                CompletedAt = c.CompletedAt,
                ArchivedAt = c.ArchivedAt,
                CreatedDate = c.CreatedDate,
                LastModifiedDate = c.LastModifiedDate,
            };
        }).ToList();
    }

    private static async Task<Dictionary<Guid, string>> LoadLastAgentByCardAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        Guid[] cardIds,
        CancellationToken cancellationToken)
    {
        if (cardIds.Length == 0) return new Dictionary<Guid, string>();

        if (db.Database.IsNpgsql())
        {
            const string sql = """
                SELECT DISTINCT ON (l.card_id)
                       l.card_id AS card_id,
                       COALESCE(l.agent_name, l.client_instance_id) AS agent_name
                FROM board_card_lease l
                WHERE l.team_id = @teamId
                  AND l.card_id = ANY(@cardIds)
                ORDER BY l.card_id, l.leased_at DESC, l.heartbeat_at DESC
                """;
            var rows = await db.Database
                .SqlQueryRaw<CardLastAgentRow>(sql,
                    new NpgsqlParameter("teamId", teamId),
                    new NpgsqlParameter("cardIds", cardIds))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return rows.ToDictionary(r => r.CardId, r => r.AgentName);
        }

        var list = await db.BoardCardLease.AsNoTracking()
            .Where(l => l.TeamId == teamId && cardIds.Contains(l.CardId))
            .OrderByDescending(l => l.LeasedAt)
            .ThenByDescending(l => l.HeartbeatAt)
            .Select(l => new { l.CardId, l.AgentName, l.ClientInstanceId })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return list
            .GroupBy(l => l.CardId)
            .ToDictionary(g => g.Key, g => g.First().AgentName ?? g.First().ClientInstanceId);
    }

    private static async Task<Dictionary<Guid, long>> LoadLatestEventSeqByCardAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        Guid[] cardIds,
        CancellationToken cancellationToken)
    {
        if (cardIds.Length == 0) return new Dictionary<Guid, long>();

        if (db.Database.IsNpgsql())
        {
            const string sql = """
                SELECT u.cid AS card_id, e.sequence AS max_sequence
                FROM unnest(@cardIds) AS u(cid)
                CROSS JOIN LATERAL (
                    SELECT ev.sequence
                    FROM board_card_event ev
                    WHERE ev.card_id = u.cid
                      AND ev.team_id = @teamId
                    ORDER BY ev.sequence DESC
                    LIMIT 1
                ) e
                """;
            var rows = await db.Database
                .SqlQueryRaw<CardLatestSeqRow>(sql,
                    new NpgsqlParameter("teamId", teamId),
                    new NpgsqlParameter("cardIds", cardIds))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return rows.ToDictionary(r => r.CardId, r => r.MaxSequence);
        }

        return await db.BoardCardEvent.AsNoTracking()
            .Where(e => e.TeamId == teamId && cardIds.Contains(e.CardId))
            .GroupBy(e => e.CardId)
            .Select(g => new { CardId = g.Key, MaxSequence = g.Max(e => e.Sequence) })
            .ToDictionaryAsync(x => x.CardId, x => x.MaxSequence, cancellationToken)
            .ConfigureAwait(false);
    }
}
