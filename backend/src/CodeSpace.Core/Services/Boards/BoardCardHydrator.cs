using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Dtos.Boards;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Shared projection from <see cref="BoardCard"/> entities to full <see cref="BoardCardDto"/> objects
/// (including repository path, assignee name, and active lease details). Used by both
/// <see cref="BoardService"/> and <c>StuckRunReconcilerService</c> so recovered wait payloads carry the
/// exact same fields as live notifications and immediate node returns.
/// </summary>
internal static class BoardCardHydrator
{
    internal static async Task<IReadOnlyList<BoardCardDto>> HydrateAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        IReadOnlyList<BoardCard> cards,
        CancellationToken cancellationToken)
    {
        if (cards.Count == 0) return Array.Empty<BoardCardDto>();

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
                DeliveredAt = c.DeliveredAt,
                CompletedAt = c.CompletedAt,
                ArchivedAt = c.ArchivedAt,
                CreatedDate = c.CreatedDate,
                LastModifiedDate = c.LastModifiedDate,
            };
        }).ToList();
    }
}
