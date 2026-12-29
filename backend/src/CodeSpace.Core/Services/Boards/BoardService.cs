using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CodeSpace.Core.Services.Boards;

public sealed class BoardService : IBoardService, IScopedDependency
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly CodeSpaceDbContext _db;
    private readonly IBoardCardWaitNotifier _waitNotifier;
    private readonly IPostCommitActions _postCommit;
    private readonly ILogger<BoardService> _logger;

    public BoardService(
        CodeSpaceDbContext db,
        IBoardCardWaitNotifier waitNotifier,
        IPostCommitActions postCommit,
        ILogger<BoardService> logger)
    {
        _db = db;
        _waitNotifier = waitNotifier;
        _postCommit = postCommit;
        _logger = logger;
    }

    // ── Groups ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<BoardGroupSummary>> ListGroupsAsync(Guid teamId, CancellationToken cancellationToken)
    {
        var groups = await _db.BoardGroup.AsNoTracking()
            .Where(g => g.TeamId == teamId && g.DeletedDate == null)
            .OrderBy(g => g.SortOrder).ThenBy(g => g.CreatedDate)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (groups.Count == 0) return Array.Empty<BoardGroupSummary>();

        var groupIds = groups.Select(g => g.Id).ToList();

        var boards = await _db.Board.AsNoTracking()
            .Where(b => b.TeamId == teamId && groupIds.Contains(b.GroupId) && b.DeletedDate == null)
            .Select(b => new { b.Id, b.GroupId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var boardToGroup = boards.ToDictionary(b => b.Id, b => b.GroupId);
        var boardIds = boards.Select(b => b.Id).ToList();

        var cardCounts = boardIds.Count == 0
            ? new List<(Guid BoardId, BoardCardStatus Status, int Count)>()
            : (await _db.BoardCard.AsNoTracking()
                .Where(c => c.TeamId == teamId && boardIds.Contains(c.BoardId) && c.ArchivedAt == null && c.DeletedDate == null)
                .GroupBy(c => new { c.BoardId, c.Status })
                .Select(g => new { g.Key.BoardId, g.Key.Status, Count = g.Count() })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
                .Select(x => (x.BoardId, x.Status, x.Count)).ToList();

        var boardCountByGroup = boards.GroupBy(b => b.GroupId).ToDictionary(g => g.Key, g => g.Count());
        var statusCounts = new Dictionary<(Guid GroupId, BoardCardStatus Status), int>();
        foreach (var (boardId, status, count) in cardCounts)
        {
            if (!boardToGroup.TryGetValue(boardId, out var gid)) continue;
            var key = (gid, status);
            statusCounts[key] = statusCounts.GetValueOrDefault(key) + count;
        }

        return groups.Select(g => new BoardGroupSummary
        {
            Id = g.Id,
            TeamId = g.TeamId,
            Slug = g.Slug,
            Name = g.Name,
            Description = g.Description,
            SortOrder = g.SortOrder,
            BoardCount = boardCountByGroup.GetValueOrDefault(g.Id),
            PendingDispatchCount = statusCounts.GetValueOrDefault((g.Id, BoardCardStatus.PendingDispatch)),
            InProgressCount = statusCounts.GetValueOrDefault((g.Id, BoardCardStatus.InProgress)),
            PendingReviewCount = statusCounts.GetValueOrDefault((g.Id, BoardCardStatus.PendingReview)),
            DoneCount = statusCounts.GetValueOrDefault((g.Id, BoardCardStatus.Done)),
            CreatedDate = g.CreatedDate,
        }).ToList();
    }

    public async Task<BoardGroupDetail?> GetGroupByRefAsync(Guid teamId, string idOrSlug, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idOrSlug)) return null;

        var trimmed = idOrSlug.Trim();
        var group = await _db.BoardGroup.AsNoTracking()
            .FirstOrDefaultAsync(g => g.TeamId == teamId && g.Slug == trimmed && g.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false);

        if (group == null && Guid.TryParse(trimmed, out var id))
        {
            group = await _db.BoardGroup.AsNoTracking()
                .FirstOrDefaultAsync(g => g.TeamId == teamId && g.Id == id && g.DeletedDate == null, cancellationToken)
                .ConfigureAwait(false);
        }

        if (group == null) return null;

        var boards = await ListBoardsAsync(teamId, group.Id, cancellationToken).ConfigureAwait(false);
        var boardIds = boards.Select(b => b.Id).ToList();
        var statusCounts = boardIds.Count == 0
            ? new Dictionary<BoardCardStatus, int>()
            : await _db.BoardCard.AsNoTracking()
                .Where(c => c.TeamId == teamId && boardIds.Contains(c.BoardId) && c.ArchivedAt == null && c.DeletedDate == null)
                .GroupBy(c => c.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Status, x => x.Count, cancellationToken).ConfigureAwait(false);

        var summary = new BoardGroupSummary
        {
            Id = group.Id,
            TeamId = group.TeamId,
            Slug = group.Slug,
            Name = group.Name,
            Description = group.Description,
            SortOrder = group.SortOrder,
            BoardCount = boards.Count,
            PendingDispatchCount = statusCounts.GetValueOrDefault(BoardCardStatus.PendingDispatch),
            InProgressCount = statusCounts.GetValueOrDefault(BoardCardStatus.InProgress),
            PendingReviewCount = statusCounts.GetValueOrDefault(BoardCardStatus.PendingReview),
            DoneCount = statusCounts.GetValueOrDefault(BoardCardStatus.Done),
            CreatedDate = group.CreatedDate,
        };

        return new BoardGroupDetail { Group = summary, Boards = boards };
    }

    public async Task<BoardGroupSummary> CreateGroupAsync(Guid teamId, CreateBoardGroupInput input, Guid actorUserId, CancellationToken cancellationToken)
    {
        var name = ValidateName(input.Name, "Group name");
        var description = TrimOrNull(input.Description);
        var sortOrder = ValidateSortOrder(input.SortOrder);

        for (var attempt = 0; attempt < MaxSlugAllocationAttempts; attempt++)
        {
            var slug = await AllocateUniqueGroupSlugAsync(teamId, name, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;

            var entity = new BoardGroup
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                Slug = slug,
                Name = name,
                Description = description,
                SortOrder = sortOrder,
                CreatedDate = now,
                CreatedBy = actorUserId,
                LastModifiedDate = now,
                LastModifiedBy = actorUserId,
            };

            string? savepoint = null;
            if (_db.Database.CurrentTransaction != null && _db.Database.IsNpgsql())
            {
                savepoint = $"board_group_slug_{attempt}_{Guid.NewGuid():N}";
                await _db.Database.CurrentTransaction.CreateSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                _db.BoardGroup.Add(entity);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.ReleaseSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);

                return new BoardGroupSummary
                {
                    Id = entity.Id,
                    TeamId = entity.TeamId,
                    Slug = entity.Slug,
                    Name = entity.Name,
                    Description = entity.Description,
                    SortOrder = entity.SortOrder,
                    BoardCount = 0,
                    PendingDispatchCount = 0,
                    InProgressCount = 0,
                    PendingReviewCount = 0,
                    DoneCount = 0,
                    CreatedDate = entity.CreatedDate,
                };
            }
            catch (DbUpdateException ex) when (BoardPersistence.IsUniqueConstraintViolation(ex, BoardPersistence.GroupSlugIndexName))
            {
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                _db.DiscardPendingBoardChanges();
                if (attempt + 1 >= MaxSlugAllocationAttempts)
                    throw BoardException.Duplicate("A board group with a conflicting slug was created concurrently; please retry.");
            }
            catch (DbUpdateException)
            {
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                _db.DiscardPendingBoardChanges();
                throw;
            }
        }

        throw BoardException.Duplicate("A board group with a conflicting slug was created concurrently; please retry.");
    }

    public async Task<BoardGroupSummary> UpdateGroupAsync(Guid teamId, Guid groupId, UpdateBoardGroupInput input, Guid actorUserId, CancellationToken cancellationToken)
    {
        if (input.NameProvided && input.Name == null)
            throw BoardException.Invalid("Group name is required.");
        var name = input.NameProvided ? ValidateName(input.Name!, "Group name") : null;
        var description = input.DescriptionProvided ? TrimOrNull(input.Description) : null;
        int? validatedSortOrder = input.SortOrder.HasValue ? ValidateSortOrder(input.SortOrder.Value) : null;

        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql())
        {
            if (!await LockLiveGroupAsync(teamId, groupId, forUpdate: true, cancellationToken).ConfigureAwait(false))
                throw BoardException.NotFound("Board group not found.");
        }

        var group = await _db.BoardGroup
            .FirstOrDefaultAsync(g => g.Id == groupId && g.TeamId == teamId && g.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false)
            ?? throw BoardException.NotFound("Board group not found.");

        var changed = false;
        if (name != null && !string.Equals(group.Name, name, StringComparison.Ordinal))
        {
            group.Name = name;
            changed = true;
        }
        if (input.DescriptionProvided && !string.Equals(group.Description, description, StringComparison.Ordinal))
        {
            group.Description = description;
            changed = true;
        }
        if (validatedSortOrder.HasValue && group.SortOrder != validatedSortOrder.Value)
        {
            group.SortOrder = validatedSortOrder.Value;
            changed = true;
        }

        if (changed)
        {
            group.LastModifiedDate = DateTimeOffset.UtcNow;
            group.LastModifiedBy = actorUserId;
            await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        // Read the summary BEFORE committing while still holding the group FOR NO KEY UPDATE lock so a
        // concurrent DeleteGroupAsync cannot hide the row between save and response hydration.
        var detail = await GetGroupByRefAsync(teamId, group.Id.ToString(), cancellationToken).ConfigureAwait(false);

        if (tx != null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return detail?.Group ?? new BoardGroupSummary
        {
            Id = group.Id,
            TeamId = group.TeamId,
            Slug = group.Slug,
            Name = group.Name,
            Description = group.Description,
            SortOrder = group.SortOrder,
            BoardCount = 0,
            PendingDispatchCount = 0,
            InProgressCount = 0,
            PendingReviewCount = 0,
            DoneCount = 0,
            CreatedDate = group.CreatedDate,
        };
    }

    public async Task DeleteGroupAsync(Guid teamId, Guid groupId, Guid actorUserId, CancellationToken cancellationToken)
    {
        List<Guid> deletedBoardIds;

        // Hold one transaction across parent lock -> child board locks (ORDER BY id ASC) -> card retirement
        // so concurrent CreateBoardAsync / CreateCardAsync serialize cleanly before or after deletion.
        await using (var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null)
        {
            if (_db.Database.IsNpgsql())
            {
                if (!await LockLiveGroupAsync(teamId, groupId, forUpdate: true, cancellationToken).ConfigureAwait(false))
                    throw BoardException.NotFound("Board group not found.");

                await LockLiveGroupBoardsForUpdateAsync(teamId, groupId, cancellationToken).ConfigureAwait(false);
            }

            var group = await _db.BoardGroup
                .FirstOrDefaultAsync(g => g.Id == groupId && g.TeamId == teamId && g.DeletedDate == null, cancellationToken)
                .ConfigureAwait(false)
                ?? throw BoardException.NotFound("Board group not found.");

            var now = DateTimeOffset.UtcNow;
            group.DeletedDate = now;
            group.LastModifiedDate = now;
            group.LastModifiedBy = actorUserId;

            var boards = await _db.Board
                .Where(b => b.GroupId == groupId && b.TeamId == teamId && b.DeletedDate == null)
                .OrderBy(b => b.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            foreach (var board in boards)
            {
                board.DeletedDate = now;
                board.LastModifiedDate = now;
                board.LastModifiedBy = actorUserId;
            }

            deletedBoardIds = boards.Select(b => b.Id).ToList();
            await RetireCardsOnDeletedBoardsAsync(teamId, deletedBoardIds, now, actorUserId, cancellationToken).ConfigureAwait(false);
            await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);

            if (tx != null)
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (deletedBoardIds.Count > 0)
        {
            await _postCommit.RunAfterCommitAsync(
                ct => _waitNotifier.NotifyBoardsDeletedAsync(teamId, deletedBoardIds, "group_deleted", ct),
                cancellationToken).ConfigureAwait(false);
        }
    }

    // ── Boards ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<BoardSummary>> ListBoardsAsync(Guid teamId, Guid? groupId, CancellationToken cancellationToken)
    {
        var query = from b in _db.Board.AsNoTracking()
                    join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                    where b.TeamId == teamId && b.DeletedDate == null && g.DeletedDate == null
                    select new { Board = b, GroupSlug = g.Slug, GroupName = g.Name };

        if (groupId.HasValue)
            query = query.Where(x => x.Board.GroupId == groupId.Value);

        var rows = await query
            .OrderBy(x => x.Board.SortOrder).ThenBy(x => x.Board.CreatedDate).ThenBy(x => x.Board.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (rows.Count == 0) return Array.Empty<BoardSummary>();

        var boardIds = rows.Select(r => r.Board.Id).ToList();
        var projectIds = rows.Where(r => r.Board.ProjectId.HasValue).Select(r => r.Board.ProjectId!.Value).Distinct().ToList();
        var projects = projectIds.Count == 0
            ? new Dictionary<Guid, (string Slug, string Name)>()
            : (await _db.Project.AsNoTracking()
                .Where(p => p.TeamId == teamId && projectIds.Contains(p.Id) && p.DeletedDate == null)
                .Select(p => new { p.Id, p.Slug, p.Name })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToDictionary(p => p.Id, p => (p.Slug, p.Name));

        var counts = await _db.BoardCard.AsNoTracking()
            .Where(c => c.TeamId == teamId && boardIds.Contains(c.BoardId) && c.ArchivedAt == null && c.DeletedDate == null)
            .GroupBy(c => c.BoardId)
            .Select(g => new { BoardId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.BoardId, x => x.Count, cancellationToken).ConfigureAwait(false);

        return rows.Select(r =>
        {
            var hasProject = r.Board.ProjectId.HasValue && projects.TryGetValue(r.Board.ProjectId.Value, out var _);
            var proj = hasProject ? projects[r.Board.ProjectId!.Value] : default;
            return new BoardSummary
            {
                Id = r.Board.Id,
                TeamId = r.Board.TeamId,
                GroupId = r.Board.GroupId,
                GroupSlug = r.GroupSlug,
                GroupName = r.GroupName,
                ProjectId = r.Board.ProjectId,
                ProjectSlug = hasProject ? proj.Slug : null,
                ProjectName = hasProject ? proj.Name : null,
                Slug = r.Board.Slug,
                Name = r.Board.Name,
                Description = r.Board.Description,
                DefaultCompletionPolicy = r.Board.DefaultCompletionPolicy,
                DefaultLeaseTtlSeconds = r.Board.DefaultLeaseTtlSeconds,
                SortOrder = r.Board.SortOrder,
                CardCount = counts.GetValueOrDefault(r.Board.Id),
                CreatedDate = r.Board.CreatedDate,
            };
        }).ToList();
    }

    public async Task<BoardSummary?> GetBoardAsync(Guid teamId, Guid boardId, CancellationToken cancellationToken)
    {
        var row = await (
                from b in _db.Board.AsNoTracking()
                join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                where b.Id == boardId && b.TeamId == teamId && b.DeletedDate == null && g.DeletedDate == null
                select new { Board = b, GroupSlug = g.Slug, GroupName = g.Name })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (row == null) return null;

        var cardCount = await _db.BoardCard.AsNoTracking()
            .CountAsync(c => c.TeamId == teamId && c.BoardId == boardId && c.ArchivedAt == null && c.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false);

        var projectInfo = row.Board.ProjectId.HasValue
            ? await LoadActiveProjectInfoAsync(teamId, row.Board.ProjectId.Value, cancellationToken).ConfigureAwait(false)
            : null;

        return new BoardSummary
        {
            Id = row.Board.Id,
            TeamId = row.Board.TeamId,
            GroupId = row.Board.GroupId,
            GroupSlug = row.GroupSlug,
            GroupName = row.GroupName,
            ProjectId = row.Board.ProjectId,
            ProjectSlug = projectInfo?.Slug,
            ProjectName = projectInfo?.Name,
            Slug = row.Board.Slug,
            Name = row.Board.Name,
            Description = row.Board.Description,
            DefaultCompletionPolicy = row.Board.DefaultCompletionPolicy,
            DefaultLeaseTtlSeconds = row.Board.DefaultLeaseTtlSeconds,
            SortOrder = row.Board.SortOrder,
            CardCount = cardCount,
            CreatedDate = row.Board.CreatedDate,
        };
    }

    public async Task<BoardSummary> CreateBoardAsync(Guid teamId, CreateBoardInput input, Guid actorUserId, CancellationToken cancellationToken)
    {
        var name = ValidateName(input.Name, "Board name");
        var description = TrimOrNull(input.Description);
        var ttl = ValidateLeaseTtl(input.DefaultLeaseTtlSeconds);
        if (!Enum.IsDefined(input.DefaultCompletionPolicy))
            throw BoardException.Invalid("Invalid defaultCompletionPolicy.");
        int? explicitSortOrder = input.SortOrder.HasValue ? ValidateSortOrder(input.SortOrder.Value) : null;
        var projectInfo = input.ProjectId.HasValue
            ? await ValidateProjectRefAsync(teamId, input.ProjectId.Value, cancellationToken).ConfigureAwait(false)
            : null;

        // Hold a FOR NO KEY UPDATE lock on the parent group across board creation so concurrent
        // ReorderBoardsAsync, CreateBoardAsync, SortOrder updates, and DeleteGroupAsync serialize
        // strictly per group in top-down (board_group -> board) lock order.
        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql() && !await LockLiveGroupAsync(teamId, input.GroupId, forUpdate: true, cancellationToken).ConfigureAwait(false))
            throw BoardException.NotFound("Target board group not found.");

        var group = await _db.BoardGroup.AsNoTracking()
            .FirstOrDefaultAsync(g => g.Id == input.GroupId && g.TeamId == teamId && g.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false)
            ?? throw BoardException.NotFound("Target board group not found.");

        int sortOrder;
        if (explicitSortOrder.HasValue)
        {
            sortOrder = explicitSortOrder.Value;
        }
        else
        {
            var maxSortOrder = await _db.Board.AsNoTracking()
                .Where(b => b.GroupId == group.Id && b.TeamId == teamId && b.DeletedDate == null)
                .Select(b => (int?)b.SortOrder)
                .MaxAsync(cancellationToken)
                .ConfigureAwait(false);

            if (!maxSortOrder.HasValue)
            {
                sortOrder = 0;
            }
            else if (maxSortOrder.Value >= BoardInputRules.MaxSortOrder)
            {
                // Defense-in-depth against int overflow or legacy extreme sort orders: renumber
                // live boards in this locked group contiguously 0..N-1 and append at N.
                if (_db.Database.IsNpgsql())
                    await LockLiveGroupBoardsForUpdateAsync(teamId, group.Id, cancellationToken).ConfigureAwait(false);

                var liveBoards = await _db.Board
                    .Where(b => b.GroupId == group.Id && b.TeamId == teamId && b.DeletedDate == null)
                    .OrderBy(b => b.SortOrder).ThenBy(b => b.CreatedDate).ThenBy(b => b.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var compactNow = DateTimeOffset.UtcNow;
                var compactedAny = false;
                for (var i = 0; i < liveBoards.Count; i++)
                {
                    if (liveBoards[i].SortOrder != i)
                    {
                        liveBoards[i].SortOrder = i;
                        liveBoards[i].LastModifiedDate = compactNow;
                        liveBoards[i].LastModifiedBy = actorUserId;
                        compactedAny = true;
                    }
                }
                if (compactedAny)
                    await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                sortOrder = liveBoards.Count;
            }
            else
            {
                sortOrder = maxSortOrder.Value + 1;
            }
        }

        for (var attempt = 0; attempt < MaxSlugAllocationAttempts; attempt++)
        {
            var slug = await AllocateUniqueBoardSlugAsync(group.Id, name, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;

            var board = new Board
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                GroupId = group.Id,
                ProjectId = input.ProjectId,
                Slug = slug,
                Name = name,
                Description = description,
                DefaultCompletionPolicy = input.DefaultCompletionPolicy,
                DefaultLeaseTtlSeconds = ttl,
                NextCardNumber = 1,
                SortOrder = sortOrder,
                CreatedDate = now,
                CreatedBy = actorUserId,
                LastModifiedDate = now,
                LastModifiedBy = actorUserId,
            };

            string? savepoint = null;
            if (_db.Database.CurrentTransaction != null && _db.Database.IsNpgsql())
            {
                savepoint = $"board_slug_{attempt}_{Guid.NewGuid():N}";
                await _db.Database.CurrentTransaction.CreateSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                _db.Board.Add(board);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.ReleaseSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                if (tx != null)
                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

                return new BoardSummary
                {
                    Id = board.Id,
                    TeamId = board.TeamId,
                    GroupId = board.GroupId,
                    GroupSlug = group.Slug,
                    GroupName = group.Name,
                    ProjectId = board.ProjectId,
                    ProjectSlug = projectInfo?.Slug,
                    ProjectName = projectInfo?.Name,
                    Slug = board.Slug,
                    Name = board.Name,
                    Description = board.Description,
                    DefaultCompletionPolicy = board.DefaultCompletionPolicy,
                    DefaultLeaseTtlSeconds = board.DefaultLeaseTtlSeconds,
                    SortOrder = board.SortOrder,
                    CardCount = 0,
                    CreatedDate = board.CreatedDate,
                };
            }
            catch (DbUpdateException ex) when (BoardPersistence.IsUniqueConstraintViolation(ex, BoardPersistence.BoardSlugIndexName))
            {
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                _db.DiscardPendingBoardChanges();
                if (attempt + 1 >= MaxSlugAllocationAttempts)
                    throw BoardException.Duplicate("A board with a conflicting slug was created concurrently; please retry.");
            }
            catch (DbUpdateException)
            {
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                _db.DiscardPendingBoardChanges();
                throw;
            }
        }

        throw BoardException.Duplicate("A board with a conflicting slug was created concurrently; please retry.");
    }

    public async Task<BoardSummary> UpdateBoardAsync(Guid teamId, Guid boardId, UpdateBoardInput input, Guid actorUserId, CancellationToken cancellationToken)
    {
        if (input.NameProvided && input.Name == null)
            throw BoardException.Invalid("Board name is required.");
        var name = input.NameProvided ? ValidateName(input.Name!, "Board name") : null;
        var description = input.DescriptionProvided ? TrimOrNull(input.Description) : null;
        int? validatedLeaseTtl = input.DefaultLeaseTtlSeconds.HasValue
            ? ValidateLeaseTtl(input.DefaultLeaseTtlSeconds.Value)
            : null;
        int? validatedSortOrder = input.SortOrder.HasValue
            ? ValidateSortOrder(input.SortOrder.Value)
            : null;
        if (input.DefaultCompletionPolicy.HasValue && !Enum.IsDefined(input.DefaultCompletionPolicy.Value))
            throw BoardException.Invalid("Invalid defaultCompletionPolicy.");
        if (input.ProjectIdProvided && input.ProjectId.HasValue)
            await ValidateProjectRefAsync(teamId, input.ProjectId.Value, cancellationToken).ConfigureAwait(false);

        // Serialize order-changing updates with CreateBoardAsync / ReorderBoardsAsync via the parent
        // group's FOR NO KEY UPDATE lock; serialize non-order updates against concurrent soft-delete
        // via board_group FOR SHARE -> board FOR NO KEY UPDATE (strict top-down lock order).
        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql())
        {
            var locked = validatedSortOrder.HasValue
                ? await LockLiveBoardWithGroupExclusiveAsync(teamId, boardId, cancellationToken).ConfigureAwait(false)
                : await LockLiveBoardForUpdateAsync(teamId, boardId, cancellationToken).ConfigureAwait(false);
            if (!locked)
                throw BoardException.NotFound("Board not found.");
        }

        var row = await (
                from b in _db.Board
                join g in _db.BoardGroup on b.GroupId equals g.Id
                where b.Id == boardId && b.TeamId == teamId && b.DeletedDate == null && g.DeletedDate == null
                select new { Board = b, GroupSlug = g.Slug, GroupName = g.Name })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false)
            ?? throw BoardException.NotFound("Board not found.");

        var board = row.Board;
        var changed = false;
        if (name != null && !string.Equals(board.Name, name, StringComparison.Ordinal))
        {
            board.Name = name;
            changed = true;
        }
        if (input.DescriptionProvided && !string.Equals(board.Description, description, StringComparison.Ordinal))
        {
            board.Description = description;
            changed = true;
        }
        if (input.DefaultCompletionPolicy.HasValue && board.DefaultCompletionPolicy != input.DefaultCompletionPolicy.Value)
        {
            board.DefaultCompletionPolicy = input.DefaultCompletionPolicy.Value;
            changed = true;
        }
        if (validatedLeaseTtl.HasValue && board.DefaultLeaseTtlSeconds != validatedLeaseTtl.Value)
        {
            board.DefaultLeaseTtlSeconds = validatedLeaseTtl.Value;
            changed = true;
        }
        if (validatedSortOrder.HasValue && board.SortOrder != validatedSortOrder.Value)
        {
            board.SortOrder = validatedSortOrder.Value;
            changed = true;
        }
        if (input.ProjectIdProvided && board.ProjectId != input.ProjectId)
        {
            board.ProjectId = input.ProjectId;
            changed = true;
        }

        if (changed)
        {
            board.LastModifiedDate = DateTimeOffset.UtcNow;
            board.LastModifiedBy = actorUserId;
            await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        var cardCount = await _db.BoardCard.AsNoTracking()
            .CountAsync(c => c.BoardId == board.Id && c.TeamId == teamId && c.DeletedDate == null && c.ArchivedAt == null, cancellationToken)
            .ConfigureAwait(false);

        var projectInfo = board.ProjectId.HasValue
            ? await LoadActiveProjectInfoAsync(teamId, board.ProjectId.Value, cancellationToken).ConfigureAwait(false)
            : null;

        if (tx != null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new BoardSummary
        {
            Id = board.Id,
            TeamId = board.TeamId,
            GroupId = board.GroupId,
            GroupSlug = row.GroupSlug,
            GroupName = row.GroupName,
            ProjectId = board.ProjectId,
            ProjectSlug = projectInfo?.Slug,
            ProjectName = projectInfo?.Name,
            Slug = board.Slug,
            Name = board.Name,
            Description = board.Description,
            DefaultCompletionPolicy = board.DefaultCompletionPolicy,
            DefaultLeaseTtlSeconds = board.DefaultLeaseTtlSeconds,
            SortOrder = board.SortOrder,
            CardCount = cardCount,
            CreatedDate = board.CreatedDate,
        };
    }

    public async Task<IReadOnlyList<BoardSummary>> ReorderBoardsAsync(Guid teamId, Guid groupId, IReadOnlyList<Guid> boardIds, Guid actorUserId, CancellationToken cancellationToken, IReadOnlyList<Guid>? expectedBoardIds = null)
    {
        if (boardIds == null || boardIds.Count == 0)
            throw BoardException.Invalid("boardIds must contain at least one board.");

        var seen = new HashSet<Guid>();
        foreach (var id in boardIds)
        {
            if (id == Guid.Empty)
                throw BoardException.Invalid("boardIds cannot contain an empty GUID.");
            if (!seen.Add(id))
                throw BoardException.Invalid("boardIds cannot contain duplicates.");
        }

        // Hold parent group FOR NO KEY UPDATE -> child boards FOR NO KEY UPDATE (ORDER BY id ASC)
        // matching DeleteGroupAsync and CreateBoardAsync lock order so concurrent creates/reorders/deletes serialize.
        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql())
        {
            if (!await LockLiveGroupAsync(teamId, groupId, forUpdate: true, cancellationToken).ConfigureAwait(false))
                throw BoardException.NotFound("Board group not found.");

            await LockLiveGroupBoardsForUpdateAsync(teamId, groupId, cancellationToken).ConfigureAwait(false);
        }

        var groupExists = await _db.BoardGroup.AsNoTracking()
            .AnyAsync(g => g.Id == groupId && g.TeamId == teamId && g.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false);
        if (!groupExists)
            throw BoardException.NotFound("Board group not found.");

        var liveBoards = await _db.Board
            .Where(b => b.GroupId == groupId && b.TeamId == teamId && b.DeletedDate == null)
            .OrderBy(b => b.SortOrder).ThenBy(b => b.CreatedDate).ThenBy(b => b.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (expectedBoardIds != null)
        {
            var currentOrder = liveBoards.Select(b => b.Id).ToList();
            if (!currentOrder.SequenceEqual(expectedBoardIds))
                throw BoardException.Conflict("Board order changed concurrently. Refresh and try again.");
        }

        var byId = liveBoards.ToDictionary(b => b.Id);
        foreach (var id in boardIds)
        {
            if (!byId.ContainsKey(id))
                throw BoardException.Invalid("All boardIds must belong to the target board group.");
        }

        // Assign contiguous 0..N-1 sort orders: requested boards first, followed by any concurrently added boards.
        var ordered = new List<Board>(liveBoards.Count);
        foreach (var id in boardIds) ordered.Add(byId[id]);
        foreach (var b in liveBoards)
        {
            if (!seen.Contains(b.Id)) ordered.Add(b);
        }

        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].SortOrder != i)
            {
                ordered[i].SortOrder = i;
                ordered[i].LastModifiedDate = now;
                ordered[i].LastModifiedBy = actorUserId;
            }
        }

        await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
        var result = await ListBoardsAsync(teamId, groupId, cancellationToken).ConfigureAwait(false);
        if (tx != null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return result;
    }

    public async Task DeleteBoardAsync(Guid teamId, Guid boardId, Guid actorUserId, CancellationToken cancellationToken)
    {
        // Hold one transaction across parent group (FOR SHARE) -> board (FOR NO KEY UPDATE) -> card retirement
        // so concurrent CreateCardAsync either fails with NotFound or commits first and is retired here.
        await using (var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null)
        {
            if (_db.Database.IsNpgsql() && !await LockLiveBoardForUpdateAsync(teamId, boardId, cancellationToken).ConfigureAwait(false))
                throw BoardException.NotFound("Board not found.");

            var board = await (
                    from b in _db.Board
                    join g in _db.BoardGroup on b.GroupId equals g.Id
                    where b.Id == boardId && b.TeamId == teamId && b.DeletedDate == null && g.DeletedDate == null
                    select b)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false)
                ?? throw BoardException.NotFound("Board not found.");

            var now = DateTimeOffset.UtcNow;
            board.DeletedDate = now;
            board.LastModifiedDate = now;
            board.LastModifiedBy = actorUserId;
            await RetireCardsOnDeletedBoardsAsync(teamId, [board.Id], now, actorUserId, cancellationToken).ConfigureAwait(false);
            await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);

            if (tx != null)
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await _postCommit.RunAfterCommitAsync(
            ct => _waitNotifier.NotifyBoardsDeletedAsync(teamId, [boardId], "board_deleted", ct),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deleting a board (or its group) must take its cards out of circulation: active leases are revoked
    /// so agents stop working on them, and live cards are archived so the dispatcher never hands them out
    /// again. Archive (not delete) keeps the timeline recoverable.
    /// </summary>
    private async Task RetireCardsOnDeletedBoardsAsync(Guid teamId, IReadOnlyList<Guid> boardIds, DateTimeOffset now, Guid actorUserId, CancellationToken cancellationToken)
    {
        if (boardIds.Count == 0) return;

        if (_db.Database.IsNpgsql())
        {
            var boardIdArray = boardIds.ToArray();
            await _db.Database.SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM board_card
                WHERE team_id = {teamId} AND board_id = ANY({boardIdArray}) AND deleted_date IS NULL AND archived_at IS NULL
                ORDER BY id ASC
                FOR NO KEY UPDATE
                """).ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        var cards = await _db.BoardCard
            .Where(c => c.TeamId == teamId && boardIds.Contains(c.BoardId) && c.DeletedDate == null && c.ArchivedAt == null)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (cards.Count == 0) return;

        var actor = BoardActor.User(actorUserId);
        var actorName = await ResolveActorNameAsync(actor, cancellationToken).ConfigureAwait(false);

        foreach (var card in cards)
        {
            await RevokeActiveLeaseIfAnyAsync(card, now, actor, actorName, "Board deleted", cancellationToken).ConfigureAwait(false);
            await CloseUnclaimedWp5DispatchIfAnyAsync(card, now, "BoardDeleted", returnToPending: false, cancellationToken).ConfigureAwait(false);
            card.ArchivedAt = now;
            card.LastModifiedDate = now;
            card.LastModifiedBy = actorUserId;

            _db.BoardCardEvent.Add(new BoardCardEvent
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                CardId = card.Id,
                EventType = "Archived",
                ActorType = actor.Type,
                ActorId = actor.Id,
                ActorNameSnapshot = actorName,
                BodyMd = "Board deleted",
                PayloadJson = "{}",
                CreatedDate = now,
            });
        }
    }

    // ── Cards ──────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<BoardCardDto>> ListCardsAsync(Guid teamId, ListBoardCardsFilter filter, CancellationToken cancellationToken)
    {
        var page = await ListCardsPageAsync(
            teamId,
            filter with { Limit = filter.Limit ?? BoardInputRules.MaxCardPageSize },
            cancellationToken).ConfigureAwait(false);
        return page.Items;
    }

    public async Task<BoardCardPage> ListCardsPageAsync(Guid teamId, ListBoardCardsFilter filter, CancellationToken cancellationToken)
    {
        if (filter.Status.HasValue && !Enum.IsDefined(filter.Status.Value))
            throw BoardException.Invalid("Invalid card status.");

        var take = filter.Limit ?? BoardInputRules.DefaultCardPageSize;
        if (take is < 1 or > BoardInputRules.MaxCardPageSize)
            throw BoardException.Invalid($"limit must be between 1 and {BoardInputRules.MaxCardPageSize}.");

        var cursor = BoardCardCursor.Decode(filter.Cursor);
        var search = BoardInputRules.OptionalText(filter.Search, BoardInputRules.SourceIdMaxLength, "search");

        if (filter.BoardId.HasValue)
        {
            var boardExists = await (
                    from b in _db.Board.AsNoTracking()
                    join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                    where b.Id == filter.BoardId.Value && b.TeamId == teamId && b.DeletedDate == null && g.DeletedDate == null
                    select b.Id)
                .AnyAsync(cancellationToken).ConfigureAwait(false);
            if (!boardExists) throw BoardException.NotFound("Board not found.");
        }

        if (filter.GroupId.HasValue)
        {
            var groupExists = await _db.BoardGroup.AsNoTracking()
                .AnyAsync(g => g.Id == filter.GroupId.Value && g.TeamId == teamId && g.DeletedDate == null, cancellationToken)
                .ConfigureAwait(false);
            if (!groupExists) throw BoardException.NotFound("Board group not found.");
        }

        var query = from c in _db.BoardCard.AsNoTracking()
                    join b in _db.Board.AsNoTracking() on c.BoardId equals b.Id
                    join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                    where c.TeamId == teamId && c.DeletedDate == null && b.DeletedDate == null && g.DeletedDate == null
                    select new { Card = c, GroupId = b.GroupId };

        if (!filter.IncludeArchived)
            query = query.Where(x => x.Card.ArchivedAt == null);

        if (filter.BoardId.HasValue)
            query = query.Where(x => x.Card.BoardId == filter.BoardId.Value);

        if (filter.GroupId.HasValue)
            query = query.Where(x => x.GroupId == filter.GroupId.Value);

        if (filter.Status.HasValue)
            query = query.Where(x => x.Card.Status == filter.Status.Value);

        if (!string.IsNullOrWhiteSpace(filter.SourceId))
        {
            var sourceId = filter.SourceId.Trim();
            query = query.Where(x => x.Card.SourceId == sourceId);
        }

        if (!string.IsNullOrWhiteSpace(filter.PrUrl))
        {
            var prUrl = filter.PrUrl.Trim();
            query = query.Where(x => x.Card.PrUrl == prUrl);
        }

        var cardQuery = query.Select(x => x.Card);
        if (cursor is { } cur)
        {
            // Strictly after cursor under (created_date DESC, id DESC) — matches SessionReadService keyset order.
            cardQuery = cardQuery.Where(c =>
                c.CreatedDate < cur.CreatedDate
                || (c.CreatedDate == cur.CreatedDate && c.Id.CompareTo(cur.Id) < 0));
        }

        var requestedLabels = BoardCardStateMachine.NormalizeLabels(filter.Labels);
        List<BoardCard> rows;

        if (_db.Database.IsNpgsql())
        {
            if (requestedLabels.Count > 0)
            {
                if (filter.MatchAnyLabel && requestedLabels.Count > 1)
                {
                    var labelArray = requestedLabels.ToArray();
                    cardQuery = cardQuery.Where(c => EF.Functions.JsonExistAny(c.LabelsJson, labelArray));
                }
                else
                {
                    // Push down JSONB containment (`labels_jsonb @> requestedLabels`) to Postgres so
                    // idx_board_card_labels_gin (jsonb_path_ops) filters rows before limit & hydration.
                    var requestedLabelsJson = BoardCardStateMachine.SerializeLabels(requestedLabels);
                    cardQuery = cardQuery.Where(c => EF.Functions.JsonContains(c.LabelsJson, requestedLabelsJson));
                }
            }

            if (search != null)
            {
                var likePattern = $"%{EscapeLikePattern(search)}%";
                // Preserve literal case-insensitive substring search across title, #cardNumber, sourceId,
                // and unescaped JSONB label elements inside Postgres BEFORE ordering and keyset pagination.
                var matchingCardIds = filter.BoardId.HasValue
                    ? _db.Database.SqlQuery<Guid>($"""
                        SELECT sc.id AS "Value"
                        FROM board_card sc
                        WHERE sc.team_id = {teamId}
                          AND sc.board_id = {filter.BoardId.Value}
                          AND sc.deleted_date IS NULL
                          AND (
                                sc.title ILIKE {likePattern} ESCAPE '\'
                             OR (sc.source_id IS NOT NULL AND sc.source_id ILIKE {likePattern} ESCAPE '\')
                             OR ('#' || sc.card_number::text) ILIKE {likePattern} ESCAPE '\'
                             OR EXISTS (
                                   SELECT 1
                                   FROM jsonb_array_elements_text(sc.labels_jsonb) AS lbl(val)
                                   WHERE lbl.val ILIKE {likePattern} ESCAPE '\'
                                )
                          )
                        """)
                    : _db.Database.SqlQuery<Guid>($"""
                        SELECT sc.id AS "Value"
                        FROM board_card sc
                        WHERE sc.team_id = {teamId}
                          AND sc.deleted_date IS NULL
                          AND (
                                sc.title ILIKE {likePattern} ESCAPE '\'
                             OR (sc.source_id IS NOT NULL AND sc.source_id ILIKE {likePattern} ESCAPE '\')
                             OR ('#' || sc.card_number::text) ILIKE {likePattern} ESCAPE '\'
                             OR EXISTS (
                                   SELECT 1
                                   FROM jsonb_array_elements_text(sc.labels_jsonb) AS lbl(val)
                                   WHERE lbl.val ILIKE {likePattern} ESCAPE '\'
                                )
                          )
                        """);
                cardQuery = cardQuery.Where(c => matchingCardIds.Contains(c.Id));
            }

            rows = await cardQuery
                .OrderByDescending(c => c.CreatedDate)
                .ThenByDescending(c => c.Id)
                .Take(take + 1)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // InMemory fallback for unit tests where Npgsql JSONB / ILike functions are unavailable.
            var candidates = await cardQuery
                .OrderByDescending(c => c.CreatedDate)
                .ThenByDescending(c => c.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            IEnumerable<BoardCard> filtered = candidates;
            if (requestedLabels.Count > 0)
            {
                filtered = filtered.Where(c =>
                {
                    var cardLabels = BoardCardStateMachine.ParseLabels(c.LabelsJson);
                    return filter.MatchAnyLabel
                        ? requestedLabels.Any(l => cardLabels.Contains(l, StringComparer.OrdinalIgnoreCase))
                        : requestedLabels.All(l => cardLabels.Contains(l, StringComparer.OrdinalIgnoreCase));
                });
            }

            if (search != null)
            {
                filtered = filtered.Where(c =>
                    $"#{c.CardNumber}".Contains(search, StringComparison.OrdinalIgnoreCase)
                    || c.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || (c.SourceId?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                    || BoardCardStateMachine.ParseLabels(c.LabelsJson).Any(l => l.Contains(search, StringComparison.OrdinalIgnoreCase)));
            }

            rows = filtered.Take(take + 1).ToList();
        }

        var hasMore = rows.Count > take;
        var pageRows = hasMore ? rows.GetRange(0, take) : rows;
        var items = await HydrateCardsAsync(teamId, pageRows, cancellationToken).ConfigureAwait(false);
        var nextCursor = hasMore ? new BoardCardCursor(pageRows[^1].CreatedDate, pageRows[^1].Id).Encode() : null;
        var boardLatestEventSequence = filter.BoardId.HasValue
            ? await LoadBoardLatestEventSequenceAsync(teamId, filter.BoardId.Value, cancellationToken).ConfigureAwait(false)
            : (long?)null;

        return new BoardCardPage
        {
            Items = items,
            NextCursor = nextCursor,
            LatestEventSequence = boardLatestEventSequence,
        };
    }

    private async Task<long> LoadBoardLatestEventSequenceAsync(Guid teamId, Guid boardId, CancellationToken cancellationToken)
    {
        if (_db.Database.IsNpgsql())
        {
            var latest = await _db.Database.SqlQuery<long>($"""
                SELECT e.sequence AS "Value"
                FROM board_card_event e
                JOIN board_card c ON c.id = e.card_id
                WHERE e.team_id = {teamId}
                  AND c.team_id = {teamId}
                  AND c.board_id = {boardId}
                  AND c.deleted_date IS NULL
                ORDER BY e.sequence DESC
                LIMIT 1
                """)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return latest.Count > 0 ? latest[0] : 0L;
        }

        return await (
                from e in _db.BoardCardEvent.AsNoTracking()
                join c in _db.BoardCard.AsNoTracking() on e.CardId equals c.Id
                where e.TeamId == teamId && c.TeamId == teamId && c.BoardId == boardId && c.DeletedDate == null
                select (long?)e.Sequence)
            .MaxAsync(cancellationToken)
            .ConfigureAwait(false) ?? 0L;
    }

    public async Task<BoardCardDto?> GetCardAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken)
    {
        // Project the card row AND its latest event sequence in ONE single SQL statement (one PostgreSQL MVCC
        // snapshot) so board.wait_card can never observe an earlier status paired with a newer event sequence
        // committed by a concurrent delivery between two separate queries.
        var row = await (
                from c in _db.BoardCard.AsNoTracking()
                join b in _db.Board.AsNoTracking() on c.BoardId equals b.Id
                join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                where c.Id == cardId && c.TeamId == teamId && c.DeletedDate == null && b.DeletedDate == null && g.DeletedDate == null
                select new
                {
                    Card = c,
                    LatestEventSequence = _db.BoardCardEvent.AsNoTracking()
                        .Where(e => e.TeamId == c.TeamId && e.CardId == c.Id)
                        .OrderByDescending(e => e.Sequence)
                        .Select(e => (long?)e.Sequence)
                        .FirstOrDefault() ?? 0L,
                })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (row == null) return null;
        var hydrated = await HydrateCardsAsync(
            teamId,
            [row.Card],
            cancellationToken,
            new Dictionary<Guid, long> { [row.Card.Id] = row.LatestEventSequence }).ConfigureAwait(false);
        return hydrated[0];
    }

    public async Task<BoardCardDetailDto?> GetCardDetailAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken)
    {
        var card = await GetCardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);
        if (card == null) return null;

        var events = await _db.BoardCardEvent.AsNoTracking()
            .Where(e => e.CardId == cardId && e.TeamId == teamId)
            .OrderBy(e => e.Sequence).ThenBy(e => e.CreatedDate)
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
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return new BoardCardDetailDto { Card = card, Timeline = events };
    }

    public async Task<BoardCardWaitEvaluation?> GetCardForWaitEvaluationAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken)
    {
        var row = await (
                from c in _db.BoardCard.AsNoTracking()
                join b in _db.Board.AsNoTracking() on new { Id = c.BoardId, c.TeamId } equals new { b.Id, b.TeamId } into boards
                from b in boards.DefaultIfEmpty()
                join g in _db.BoardGroup.AsNoTracking() on (b != null ? (Guid?)b.GroupId : null) equals (Guid?)g.Id into groups
                from g in groups.DefaultIfEmpty()
                where c.Id == cardId && c.TeamId == teamId && c.DeletedDate == null
                select new
                {
                    Card = c,
                    HasBoard = b != null && g != null,
                    BoardDeletedAt = b != null ? b.DeletedDate : (DateTimeOffset?)null,
                    GroupDeletedAt = g != null ? g.DeletedDate : (DateTimeOffset?)null,
                    LatestEventSequence = _db.BoardCardEvent.AsNoTracking()
                        .Where(e => e.TeamId == c.TeamId && e.CardId == c.Id)
                        .OrderByDescending(e => e.Sequence)
                        .Select(e => (long?)e.Sequence)
                        .FirstOrDefault() ?? 0L,
                })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row == null) return null;

        var entity = row.Card;
        var boardDeletedAt = row.BoardDeletedAt;
        var groupDeletedAt = row.GroupDeletedAt;
        var boardLive = row.HasBoard && boardDeletedAt == null && groupDeletedAt == null;

        DateTimeOffset? unavailableAt = entity.ArchivedAt;
        if (boardDeletedAt.HasValue && (!unavailableAt.HasValue || boardDeletedAt.Value < unavailableAt.Value))
            unavailableAt = boardDeletedAt.Value;
        if (groupDeletedAt.HasValue && (!unavailableAt.HasValue || groupDeletedAt.Value < unavailableAt.Value))
            unavailableAt = groupDeletedAt.Value;

        var hydrated = await HydrateCardsAsync(
            teamId,
            [entity],
            cancellationToken,
            new Dictionary<Guid, long> { [entity.Id] = row.LatestEventSequence }).ConfigureAwait(false);
        var eventsByCard = await BoardCardWaitEvaluator.LoadTransitionEventsByCardAsync(_db, [cardId], cancellationToken).ConfigureAwait(false);
        var transitionEvents = eventsByCard.TryGetValue(cardId, out var evs)
            ? evs
            : Array.Empty<BoardCardWaitTransitionEvent>();

        return new BoardCardWaitEvaluation
        {
            Card = hydrated[0],
            TransitionEvents = transitionEvents,
            BoardLive = boardLive,
            BoardDeletedAt = boardDeletedAt,
            GroupDeletedAt = groupDeletedAt,
            UnavailableAt = unavailableAt,
        };
    }

    public async Task<CreateBoardCardResult> CreateCardAsync(Guid teamId, CreateBoardCardInput input, BoardActor actor, CancellationToken cancellationToken)
    {
        var title = ValidateTitle(input.Title);
        ValidateDescription(input.DescriptionMd);

        var rawSplitMode = string.IsNullOrWhiteSpace(input.SplitMode) ? "by_label" : input.SplitMode.Trim();
        var isSingleMode = string.Equals(rawSplitMode, "single", StringComparison.OrdinalIgnoreCase);
        if (!isSingleMode && !string.Equals(rawSplitMode, "by_label", StringComparison.OrdinalIgnoreCase))
            throw BoardException.Invalid("splitMode must be 'by_label' or 'single'.");

        if (input.CompletionPolicyOverride.HasValue && !Enum.IsDefined(input.CompletionPolicyOverride.Value))
            throw BoardException.Invalid("Invalid completionPolicyOverride.");

        await ValidateOptionalRefsAsync(teamId, input.RepositoryId, input.AssigneeUserId, cancellationToken).ConfigureAwait(false);

        var normalizedLabels = ValidateLabels(input.Labels);
        var splitByLabel = !isSingleMode && normalizedLabels.Count > 1;
        var requestedLabelGroups = splitByLabel
            ? normalizedLabels.Select(l => (IReadOnlyList<string>)[l]).ToList()
            : new List<IReadOnlyList<string>> { normalizedLabels };

        var sourceType = BoardInputRules.OptionalText(input.SourceType, BoardInputRules.SourceTypeMaxLength, "sourceType");
        var sourceId = BoardInputRules.OptionalText(input.SourceId, BoardInputRules.SourceIdMaxLength, "sourceId");
        var sourceUrl = BoardInputRules.OptionalHttpUrl(input.SourceUrl, "sourceUrl");
        var prUrl = BoardInputRules.OptionalHttpUrl(input.PrUrl, "prUrl");

        var auditUserId = actor.Type == BoardEventActorType.User && actor.Id.HasValue ? actor.Id.Value : SystemUsers.SeederId;
        var actorName = await ResolveActorNameAsync(actor, cancellationToken).ConfigureAwait(false);

        // Always open or join a transaction on Postgres so parent locks (board_group FOR SHARE -> board
        // FOR NO KEY UPDATE) span the live-check, card-number allocation, and card insert atomically.
        // Concurrent DeleteBoardAsync / DeleteGroupAsync therefore serialize cleanly with CreateCardAsync
        // whether sourceId is provided or omitted, and whether called directly or inside an ambient tx.
        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql())
        {
            if (!await LockLiveBoardForUpdateAsync(teamId, input.BoardId, cancellationToken).ConfigureAwait(false))
                throw BoardException.NotFound("Target board not found.");

            // Lock order: board_group -> board -> optional sourceId advisory lock (never inverted).
            if (sourceId != null)
            {
                var lockKey = JsonSerializer.Serialize(new[]
                {
                    teamId.ToString("N"),
                    input.BoardId.ToString("N"),
                    sourceType ?? string.Empty,
                    sourceId,
                });
                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, {SourceDedupeLockSeed}))",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        for (var attempt = 0; attempt < MaxSourceDedupeAttempts; attempt++)
        {
            var board = await (
                    from b in _db.Board
                    join g in _db.BoardGroup on b.GroupId equals g.Id
                    where b.Id == input.BoardId && b.TeamId == teamId && b.DeletedDate == null && g.DeletedDate == null
                    select b)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false)
                ?? throw BoardException.NotFound("Target board not found.");

            // Idempotency by external source: a retried node, a rerun or a concurrent webhook carrying the same
            // (sourceType, sourceId) must not create duplicate cards. Recomputing missing label groups on each
            // attempt guarantees overlapping concurrent splits (e.g. [a,b] vs [a,c]) still top up missing labels.
            IReadOnlyList<BoardCard> existingForSource = Array.Empty<BoardCard>();
            var labelGroups = requestedLabelGroups;
            if (sourceId != null)
            {
                existingForSource = await FindCardsBySourceAsync(teamId, board.Id, sourceType, sourceId, cancellationToken).ConfigureAwait(false);
                if (existingForSource.Count > 0)
                {
                    var existingKeys = existingForSource.Select(c => LabelKey(BoardCardStateMachine.ParseLabels(c.LabelsJson))).ToHashSet(StringComparer.Ordinal);
                    labelGroups = requestedLabelGroups.Where(g => !existingKeys.Contains(LabelKey(g))).ToList();
                    if (labelGroups.Count == 0)
                    {
                        var deduplicated = await DeduplicatedResultAsync(teamId, existingForSource, cancellationToken).ConfigureAwait(false);
                        if (tx != null)
                            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                        return deduplicated;
                    }
                }
            }

            var resolvedProjectId = await ResolveCardProjectIdAsync(
                teamId,
                board,
                input.ProjectId,
                input.RepositoryId,
                cancellationToken).ConfigureAwait(false);

            var policy = input.CompletionPolicyOverride ?? board.DefaultCompletionPolicy;
            var existingSplitBatchId = existingForSource.Select(c => c.SplitBatchId).FirstOrDefault(id => id.HasValue);
            var joinExistingSplitBatch = !isSingleMode && existingSplitBatchId.HasValue && normalizedLabels.Count == 1;
            var isSplitCard = splitByLabel || joinExistingSplitBatch;
            var splitBatchId = isSplitCard
                ? existingSplitBatchId ?? Guid.NewGuid()
                : (Guid?)null;

            var now = DateTimeOffset.UtcNow;

            string? savepoint = null;
            if (sourceId != null && _db.Database.CurrentTransaction != null && _db.Database.IsNpgsql())
            {
                savepoint = $"board_create_dedupe_{attempt}";
                await _db.Database.CurrentTransaction.CreateSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                var nextCardNumber = await AllocateCardNumbersAsync(board, labelGroups.Count, cancellationToken).ConfigureAwait(false);
                var createdEntities = new List<BoardCard>(labelGroups.Count);
                foreach (var cardLabels in labelGroups)
                {
                    var cardNumber = nextCardNumber++;
                    var cardTitle = isSplitCard && cardLabels.Count == 1 ? $"{title} [{cardLabels[0]}]" : title;
                    if (cardTitle.Length > 256) cardTitle = cardTitle[..256];

                    var card = new BoardCard
                    {
                        Id = Guid.NewGuid(),
                        TeamId = teamId,
                        BoardId = board.Id,
                        CardNumber = cardNumber,
                        Title = cardTitle,
                        DescriptionMd = input.DescriptionMd ?? string.Empty,
                        Status = BoardCardStatus.PendingDispatch,
                        CompletionPolicy = policy,
                        LabelsJson = BoardCardStateMachine.SerializeLabels(cardLabels),
                        SourceType = sourceType,
                        SourceId = sourceId,
                        SourceUrl = sourceUrl,
                        SplitBatchId = splitBatchId,
                        ProjectId = resolvedProjectId,
                        RepositoryId = input.RepositoryId,
                        PrUrl = prUrl,
                        AssigneeUserId = input.AssigneeUserId,
                        CreatedDate = now,
                        CreatedBy = auditUserId,
                        LastModifiedDate = now,
                        LastModifiedBy = auditUserId,
                    };

                    _db.BoardCard.Add(card);
                    createdEntities.Add(card);

                    _db.BoardCardEvent.Add(new BoardCardEvent
                    {
                        Id = Guid.NewGuid(),
                        TeamId = teamId,
                        CardId = card.Id,
                        EventType = "Created",
                        ActorType = actor.Type,
                        ActorId = actor.Id,
                        ActorNameSnapshot = actorName,
                        PayloadJson = JsonSerializer.Serialize(new
                        {
                            boardId = board.Id,
                            cardNumber,
                            labels = cardLabels,
                            completionPolicy = policy.ToString(),
                            sourceType = card.SourceType,
                            sourceId = card.SourceId,
                            projectId = card.ProjectId,
                            splitBatchId,
                        }, JsonOptions),
                        CreatedDate = now,
                    });
                }

                board.LastModifiedDate = now;
                board.LastModifiedBy = auditUserId;

                await _db.AssignInMemoryEventSequencesAsync(cancellationToken).ConfigureAwait(false);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.ReleaseSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);

                var dtos = await HydrateCardsAsync(teamId, createdEntities, cancellationToken).ConfigureAwait(false);
                if (existingForSource.Count > 0)
                {
                    // Partial top-up of a split batch: report the whole batch (existing + newly created), in card order.
                    var existingDtos = await HydrateCardsAsync(teamId, existingForSource, cancellationToken).ConfigureAwait(false);
                    dtos = existingDtos.Concat(dtos).OrderBy(c => c.CardNumber).ToList();
                }

                if (tx != null)
                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

                return new CreateBoardCardResult
                {
                    Card = dtos[0],
                    Cards = dtos,
                    SplitBatchId = splitBatchId,
                };
            }
            catch (DbUpdateException ex) when (sourceId != null && BoardPersistence.IsSourceDedupeUniqueViolation(ex))
            {
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);

                // Drop failed inserts so the next attempt starts clean and only tops up genuinely missing label groups.
                _db.DiscardPendingBoardChanges();

                if (attempt + 1 >= MaxSourceDedupeAttempts) throw;
            }
            catch (DbUpdateException)
            {
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                _db.DiscardPendingBoardChanges();
                throw;
            }
        }

        throw BoardException.Conflict("Concurrent card creation conflicted repeatedly; please retry.");
    }

    private async Task<IReadOnlyList<BoardCard>> FindCardsBySourceAsync(Guid teamId, Guid boardId, string? sourceType, string sourceId, CancellationToken cancellationToken)
    {
        var query = _db.BoardCard.AsNoTracking()
            .Where(c => c.TeamId == teamId && c.BoardId == boardId && c.SourceId == sourceId && c.DeletedDate == null);
        query = sourceType == null ? query.Where(c => c.SourceType == null) : query.Where(c => c.SourceType == sourceType);
        return await query.OrderBy(c => c.CardNumber).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<CreateBoardCardResult> DeduplicatedResultAsync(Guid teamId, IReadOnlyList<BoardCard> cards, CancellationToken cancellationToken)
    {
        var dtos = await HydrateCardsAsync(teamId, cards, cancellationToken).ConfigureAwait(false);
        return new CreateBoardCardResult
        {
            Card = dtos[0],
            Cards = dtos,
            SplitBatchId = cards.Select(c => c.SplitBatchId).FirstOrDefault(id => id.HasValue),
            Deduplicated = true,
        };
    }

    private const int MaxSourceDedupeAttempts = 4;
    private const int MaxSlugAllocationAttempts = 8;
    private const long SourceDedupeLockSeed = 259L;

    private static string LabelKey(IEnumerable<string> labels) =>
        BoardCardStateMachine.SerializeLabels(labels);

    private Task<BoardCard?> LoadCardOnLiveBoardAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken) =>
        (from c in _db.BoardCard
         join b in _db.Board on c.BoardId equals b.Id
         join g in _db.BoardGroup on b.GroupId equals g.Id
         where c.Id == cardId && c.TeamId == teamId && c.DeletedDate == null && b.DeletedDate == null && g.DeletedDate == null
         select c)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<BoardCardDto> UpdateCardAsync(Guid teamId, Guid cardId, UpdateBoardCardInput input, BoardActor actor, CancellationToken cancellationToken)
    {
        // Validate and compute every input BEFORE mutating any tracked entity so a validation failure
        // (e.g. invalid prUrl after a valid title) never leaves dirty board changes in a shared DbContext.
        var validatedTitle = input.Title != null ? ValidateTitle(input.Title) : null;
        ValidateDescription(input.DescriptionMd);
        var validatedLabelsJson = input.Labels != null ? BoardCardStateMachine.SerializeLabels(ValidateLabels(input.Labels)) : null;
        if (input.PrUrl != null && input.ClearPrUrl)
            throw BoardException.Invalid("prUrl and clearPrUrl cannot both be provided.");
        if (input.ProjectId.HasValue && input.ClearProject)
            throw BoardException.Invalid("projectId and clearProject cannot both be provided.");
        if (input.RepositoryId.HasValue && input.ClearRepository)
            throw BoardException.Invalid("repositoryId and clearRepository cannot both be provided.");
        var validatedPrUrl = input.PrUrl != null ? BoardInputRules.OptionalHttpUrl(input.PrUrl, "prUrl") : null;
        var projectProvided = input.ProjectId.HasValue || input.ClearProject;
        var repositoryProvided = input.RepositoryId.HasValue || input.ClearRepository;
        var prUrlProvided = input.PrUrl != null || input.ClearPrUrl;

        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql())
            await LockCardForUpdateAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);

        var card = await LoadCardOnLiveBoardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false)
            ?? throw BoardException.NotFound("Board card not found.");
        if (card.ArchivedAt.HasValue)
            throw BoardException.Conflict("Archived cards cannot be modified.");

        // Editing is restricted to cards with no live work so an in-flight dispatch keeps a stable
        // configuration snapshot (task_jsonb already records the dispatched repository/agent settings).
        if (card.ActiveLeaseId.HasValue || card.CurrentAgentRunId.HasValue || card.CurrentExecutionRequestId.HasValue)
            throw BoardException.Conflict("Cards with an active dispatch, run, or lease cannot be modified.");

        await ValidateOptionalRefsAsync(teamId, input.ClearRepository ? null : input.RepositoryId, null, cancellationToken).ConfigureAwait(false);

        var nextRepositoryId = repositoryProvided ? (input.ClearRepository ? null : input.RepositoryId) : card.RepositoryId;
        var repositoryChanged = repositoryProvided && card.RepositoryId != nextRepositoryId;

        var nextProjectId = card.ProjectId;
        var linkValidated = false;
        if (input.ClearProject)
        {
            nextProjectId = null;
        }
        else if (input.ProjectId.HasValue)
        {
            await ValidateProjectRefAsync(teamId, input.ProjectId.Value, cancellationToken).ConfigureAwait(false);
            nextProjectId = input.ProjectId.Value;
        }
        else if (repositoryChanged && !card.ProjectId.HasValue && nextRepositoryId.HasValue)
        {
            var board = await _db.Board.AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == card.BoardId && b.TeamId == teamId && b.DeletedDate == null, cancellationToken)
                .ConfigureAwait(false)
                ?? throw BoardException.NotFound("Board not found.");
            nextProjectId = await ResolveCardProjectIdAsync(teamId, board, null, nextRepositoryId, cancellationToken).ConfigureAwait(false);
            linkValidated = true;
        }

        if (!linkValidated && (projectProvided || repositoryChanged) && nextProjectId.HasValue && nextRepositoryId.HasValue)
        {
            await ValidateProjectRepositoryLinkAsync(teamId, nextProjectId.Value, nextRepositoryId.Value, cancellationToken).ConfigureAwait(false);
        }

        var projectChanged = (projectProvided || repositoryChanged) && card.ProjectId != nextProjectId;
        var nextPrUrl = input.ClearPrUrl ? null : validatedPrUrl;
        var prUrlChanged = prUrlProvided && !string.Equals(card.PrUrl, nextPrUrl, StringComparison.Ordinal);

        var changedFields = new List<string>();
        if (validatedTitle != null && !string.Equals(card.Title, validatedTitle, StringComparison.Ordinal)) changedFields.Add("title");
        if (input.DescriptionMd != null && !string.Equals(card.DescriptionMd, input.DescriptionMd, StringComparison.Ordinal)) changedFields.Add("description");
        if (validatedLabelsJson != null && !string.Equals(card.LabelsJson, validatedLabelsJson, StringComparison.Ordinal)) changedFields.Add("labels");
        if (projectChanged) changedFields.Add("project");
        if (repositoryChanged) changedFields.Add("repository");
        if (prUrlChanged) changedFields.Add("prUrl");

        if (changedFields.Count > 0)
        {
            var now = DateTimeOffset.UtcNow;
            var actorName = await ResolveActorNameAsync(actor, cancellationToken).ConfigureAwait(false);
            var previousProjectId = card.ProjectId;
            var previousRepositoryId = card.RepositoryId;
            var previousPrUrl = card.PrUrl;

            if (validatedTitle != null) card.Title = validatedTitle;
            if (input.DescriptionMd != null) card.DescriptionMd = input.DescriptionMd;
            if (validatedLabelsJson != null) card.LabelsJson = validatedLabelsJson;
            if (projectChanged) card.ProjectId = nextProjectId;
            if (repositoryChanged) card.RepositoryId = nextRepositoryId;
            if (prUrlChanged) card.PrUrl = nextPrUrl;

            card.LastModifiedDate = now;
            if (actor.Type == BoardEventActorType.User && actor.Id.HasValue) card.LastModifiedBy = actor.Id.Value;

            _db.BoardCardEvent.Add(new BoardCardEvent
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                CardId = card.Id,
                EventType = "Updated",
                ActorType = actor.Type,
                ActorId = actor.Id,
                ActorNameSnapshot = actorName,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    fields = changedFields,
                    previousProjectId,
                    projectId = card.ProjectId,
                    previousRepositoryId,
                    repositoryId = card.RepositoryId,
                    previousPrUrl,
                    prUrl = card.PrUrl,
                }, JsonOptions),
                CreatedDate = now,
            });

            await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        var dto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
        if (tx != null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return dto;
    }

    public async Task<BoardCardDto> AssignCardAsync(Guid teamId, Guid cardId, Guid? assigneeUserId, BoardActor actor, CancellationToken cancellationToken)
    {
        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql())
            await LockCardForUpdateAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);

        var card = await LoadCardOnLiveBoardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false)
            ?? throw BoardException.NotFound("Board card not found.");
        if (card.ArchivedAt.HasValue)
            throw BoardException.Conflict("Archived cards cannot be modified.");
        if (card.CurrentExecutionRequestId.HasValue || card.CurrentAgentRunId.HasValue)
            throw BoardException.Conflict("Card has an active WP5 dispatch; close or re-dispatch via the WP5 dispatch entry instead of mutating assignee directly.");

        if (card.ActiveLeaseId.HasValue)
        {
            var activeLease = await _db.BoardCardLease.AsNoTracking()
                .Where(l => l.Id == card.ActiveLeaseId.Value && l.TeamId == teamId && l.Status == BoardLeaseStatus.Active)
                .Select(l => new { l.OwnerUserId })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (activeLease != null && assigneeUserId != activeLease.OwnerUserId)
                throw BoardException.Conflict("Card currently holds an active lease; release or revoke the lease before reassigning.");
        }

        await ValidateOptionalRefsAsync(teamId, null, assigneeUserId, cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var actorName = await ResolveActorNameAsync(actor, cancellationToken).ConfigureAwait(false);

        card.AssigneeUserId = assigneeUserId;
        card.LastModifiedDate = now;
        if (actor.Type == BoardEventActorType.User && actor.Id.HasValue) card.LastModifiedBy = actor.Id.Value;

        _db.BoardCardEvent.Add(new BoardCardEvent
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            CardId = card.Id,
            EventType = "Assigned",
            ActorType = actor.Type,
            ActorId = actor.Id,
            ActorNameSnapshot = actorName,
            PayloadJson = JsonSerializer.Serialize(new { assigneeUserId }, JsonOptions),
            CreatedDate = now,
        });

        await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
        var dto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
        if (tx != null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return dto;
    }

    public async Task<BoardCardEventDto> CommentCardAsync(Guid teamId, Guid cardId, string bodyMd, BoardActor actor, CancellationToken cancellationToken)
    {
        var body = (bodyMd ?? string.Empty).Trim();
        if (body.Length == 0) throw BoardException.Invalid("Comment body cannot be empty.");

        // Serialize per-card timeline inserts behind the card row lock on Postgres so identity-assigned
        // BoardCardEvent.Sequence values commit in strict order for cursor-based SSE streaming.
        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql())
            await LockCardForUpdateAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);

        var exists = await (
                from c in _db.BoardCard.AsNoTracking()
                join b in _db.Board.AsNoTracking() on c.BoardId equals b.Id
                join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                where c.Id == cardId && c.TeamId == teamId && c.DeletedDate == null && b.DeletedDate == null && g.DeletedDate == null
                select c.Id)
            .AnyAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!exists) throw BoardException.NotFound("Board card not found.");

        var now = DateTimeOffset.UtcNow;
        var actorName = await ResolveActorNameAsync(actor, cancellationToken).ConfigureAwait(false);

        var ev = new BoardCardEvent
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            CardId = cardId,
            EventType = "Commented",
            ActorType = actor.Type,
            ActorId = actor.Id,
            ActorNameSnapshot = actorName,
            BodyMd = body,
            PayloadJson = "{}",
            CreatedDate = now,
        };

        _db.BoardCardEvent.Add(ev);
        await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
        if (tx != null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new BoardCardEventDto
        {
            Id = ev.Id,
            CardId = ev.CardId,
            Sequence = ev.Sequence,
            EventType = ev.EventType,
            ActorType = ev.ActorType,
            ActorId = ev.ActorId,
            ActorNameSnapshot = ev.ActorNameSnapshot,
            BodyMd = ev.BodyMd,
            PayloadJson = ev.PayloadJson,
            CreatedDate = ev.CreatedDate,
        };
    }

    public Task<SetBoardCardStatusResult> SetCardStatusAsync(Guid teamId, Guid cardId, BoardCardStatus targetStatus, string? reason, BoardActor actor, CancellationToken cancellationToken) =>
        SetCardStatusAsync(teamId, cardId, targetStatus, reason, actor, expectedPrUrl: null, cancellationToken);

    public async Task<SetBoardCardStatusResult> SetCardStatusAsync(Guid teamId, Guid cardId, BoardCardStatus targetStatus, string? reason, BoardActor actor, string? expectedPrUrl, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(targetStatus))
            throw BoardException.Invalid("Invalid card status.");

        var normalizedExpectedPrUrl = BoardInputRules.OptionalHttpUrl(expectedPrUrl, "expectedPrUrl");

        BoardCardDto dto;
        BoardCardStatus previous;
        bool leaseRevoked;

        await using (var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null)
        {
            if (_db.Database.IsNpgsql())
                await LockCardForUpdateAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);

            var card = await LoadCardOnLiveBoardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false)
                ?? throw BoardException.NotFound("Board card not found.");
            if (card.ArchivedAt.HasValue)
                throw BoardException.Conflict("Archived cards cannot be modified.");

            previous = card.Status;
            var decision = BoardCardStateMachine.EvaluateManualOrWorkflowTransition(card.Status, card.CompletedAt, targetStatus);

            if (decision.Kind == StatusTransitionKind.Rejected)
                throw BoardException.Conflict(decision.ErrorMessage ?? "Invalid card status transition.");

            if (normalizedExpectedPrUrl != null)
            {
                // PR-guarded transition (e.g. automated PR merge workflow after board.list_cards):
                // Validate against the xmin-tracked card BEFORE revoking any lease so a stale merge event
                // cannot complete a reworked card or revoke a rework worker's active lease.
                if (!string.Equals(card.PrUrl, normalizedExpectedPrUrl, StringComparison.Ordinal))
                    throw BoardException.Conflict("Card is no longer bound to the expected PR URL.");

                if (decision.Kind != StatusTransitionKind.AlreadyCompletedNoOp)
                {
                    if (card.ActiveLeaseId.HasValue || card.CurrentAgentRunId.HasValue || card.CurrentExecutionRequestId.HasValue)
                        throw BoardException.Conflict("Card currently holds an active lease and cannot be transitioned by a PR-guarded status update.");
                    if (targetStatus == BoardCardStatus.Done && card.Status != BoardCardStatus.PendingReview)
                        throw BoardException.Conflict("PR-guarded completion requires the card to be in Pending review for the expected PR.");
                }
            }

            if (decision.Kind == StatusTransitionKind.AlreadyCompletedNoOp)
            {
                var existingDto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
                if (tx != null) await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new SetBoardCardStatusResult
                {
                    Card = existingDto,
                    PreviousStatus = previous,
                    AlreadyCompleted = true,
                    LeaseRevoked = false,
                };
            }

            if (decision.Kind == StatusTransitionKind.NoChange)
            {
                var existingDto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
                if (tx != null) await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new SetBoardCardStatusResult
                {
                    Card = existingDto,
                    PreviousStatus = previous,
                    AlreadyCompleted = false,
                    LeaseRevoked = false,
                };
            }

            if (card.CurrentAgentRunId.HasValue)
                throw BoardException.Conflict("Card currently has an active WP5 agent run; cancel or wait for completion before changing status.");

            var now = DateTimeOffset.UtcNow;
            var actorName = await ResolveActorNameAsync(actor, cancellationToken).ConfigureAwait(false);

            // Rule: if the card currently holds an Active lease, revoke it BEFORE applying the status change.
            leaseRevoked = await RevokeActiveLeaseIfAnyAsync(card, now, actor, actorName, reason ?? $"Status changed to {targetStatus}", cancellationToken).ConfigureAwait(false);
            await CloseUnclaimedWp5DispatchIfAnyAsync(card, now, "StatusChanged", returnToPending: targetStatus == BoardCardStatus.PendingDispatch, cancellationToken).ConfigureAwait(false);

            card.Status = targetStatus;
            if (targetStatus == BoardCardStatus.Done && !card.CompletedAt.HasValue)
                card.CompletedAt = now;
            if (targetStatus == BoardCardStatus.PendingDispatch)
            {
                // Sent back for rework: clear the previous delivery and stale PR binding so neither
                // board.wait_card(Delivered) wakes early nor a late merge webhook for the rejected PR
                // matches this card by prUrl and revokes the rework worker's active lease. The prior PR
                // link remains preserved permanently in the card's Delivered timeline event.
                card.DeliveredAt = null;
                card.DeliverySummary = null;
                card.PrUrl = null;
            }
            card.LastModifiedDate = now;
            if (actor.Type == BoardEventActorType.User && actor.Id.HasValue) card.LastModifiedBy = actor.Id.Value;

            _db.BoardCardEvent.Add(new BoardCardEvent
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                CardId = card.Id,
                EventType = targetStatus == BoardCardStatus.Done ? "Completed" : "StatusChanged",
                ActorType = actor.Type,
                ActorId = actor.Id,
                ActorNameSnapshot = actorName,
                BodyMd = TrimOrNull(reason),
                PayloadJson = JsonSerializer.Serialize(new
                {
                    from = previous.ToString(),
                    to = targetStatus.ToString(),
                    leaseRevoked,
                    expectedPrUrl = normalizedExpectedPrUrl,
                    prUrl = card.PrUrl,
                }, JsonOptions),
                CreatedDate = now,
            });

            string? savepoint = null;
            if (_db.Database.CurrentTransaction != null && _db.Database.IsNpgsql())
            {
                savepoint = $"board_status_{Guid.NewGuid():N}";
                await _db.Database.CurrentTransaction.CreateSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await _db.AssignInMemoryEventSequencesAsync(cancellationToken).ConfigureAwait(false);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.ReleaseSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                // Lost a race (concurrent set_status, agent delivery, reaper...). Re-read the committed state:
                // a concurrent completion makes a repeated Done an idempotent no-op (when expectedPrUrl still
                // matches if guarded); anything else is a 409.
                _db.DiscardPendingBoardChanges();
                var freshDto = await GetCardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);
                if (freshDto != null
                    && !freshDto.ArchivedAt.HasValue
                    && targetStatus == BoardCardStatus.Done
                    && (freshDto.Status == BoardCardStatus.Done || freshDto.CompletedAt.HasValue)
                    && (normalizedExpectedPrUrl == null || string.Equals(freshDto.PrUrl, normalizedExpectedPrUrl, StringComparison.Ordinal)))
                {
                    if (tx != null) await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return new SetBoardCardStatusResult
                    {
                        Card = freshDto,
                        PreviousStatus = previous,
                        AlreadyCompleted = true,
                        LeaseRevoked = false,
                    };
                }
                throw BoardException.Conflict(BoardPersistence.ConcurrentModificationMessage);
            }
            catch (DbUpdateException)
            {
                if (savepoint != null)
                    await _db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                _db.DiscardPendingBoardChanges();
                throw;
            }

            dto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
            if (tx != null)
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await _postCommit.RunAfterCommitAsync(ct => _waitNotifier.NotifyCardChangedAsync(dto, ct), cancellationToken).ConfigureAwait(false);

        return new SetBoardCardStatusResult
        {
            Card = dto,
            PreviousStatus = previous,
            AlreadyCompleted = false,
            LeaseRevoked = leaseRevoked,
        };
    }

    public async Task<ConfirmBoardCardReviewResult> ConfirmCardReviewAsync(Guid teamId, Guid cardId, long expectedAssignmentRevision, DateTimeOffset? expectedDeliveredAt, string? reason, BoardActor actor, CancellationToken cancellationToken)
    {
        var normalizedReason = BoardInputRules.OptionalText(reason, 2000, "reason");
        BoardCardDto dto;
        BoardCardStatus previous;
        var alreadyCompleted = false;

        await using (var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null)
        {
            if (_db.Database.IsNpgsql())
                await LockCardForUpdateAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);

            var card = await LoadCardOnLiveBoardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false)
                ?? throw BoardException.NotFound("Board card not found.");
            if (card.ArchivedAt.HasValue)
                throw BoardException.Conflict("Archived cards cannot be confirmed.");
            if (card.ActiveLeaseId.HasValue || card.CurrentAgentRunId.HasValue || card.CurrentExecutionRequestId.HasValue)
                throw BoardException.Conflict("Card still has an active lease, run, or dispatch and cannot be confirmed.");
            ValidateReviewDeliveryVersion(card, expectedAssignmentRevision, expectedDeliveredAt);

            previous = card.Status;
            if (card.Status == BoardCardStatus.Done)
            {
                alreadyCompleted = true;
                dto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
                if (tx != null) await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (card.Status != BoardCardStatus.PendingReview)
                    throw BoardException.Conflict("Only deliveries awaiting review can be confirmed.");

                var now = DateTimeOffset.UtcNow;
                var actorName = await ResolveActorNameAsync(actor, cancellationToken).ConfigureAwait(false);

                card.Status = BoardCardStatus.Done;
                card.CompletedAt ??= now;
                card.LastModifiedDate = now;
                if (actor.Type == BoardEventActorType.User && actor.Id.HasValue) card.LastModifiedBy = actor.Id.Value;

                _db.BoardCardEvent.Add(new BoardCardEvent
                {
                    Id = Guid.NewGuid(),
                    TeamId = teamId,
                    CardId = card.Id,
                    EventType = "Completed",
                    ActorType = actor.Type,
                    ActorId = actor.Id,
                    ActorNameSnapshot = actorName,
                    BodyMd = normalizedReason,
                    PayloadJson = JsonSerializer.Serialize(new
                    {
                        from = previous.ToString(),
                        to = BoardCardStatus.Done.ToString(),
                        assignmentRevision = card.AssignmentRevision,
                        deliveredAt = card.DeliveredAt,
                        deliverySummary = card.DeliverySummary,
                        prUrl = card.PrUrl,
                        reason = normalizedReason,
                    }, JsonOptions),
                    CreatedDate = now,
                });

                await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
                dto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
                if (tx != null) await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // Only a fresh transition wakes waiting workflows; idempotent repeats and rolled-back attempts
        // never push a second notification.
        if (!alreadyCompleted)
            await _postCommit.RunAfterCommitAsync(ct => _waitNotifier.NotifyCardChangedAsync(dto, ct), cancellationToken).ConfigureAwait(false);

        return new ConfirmBoardCardReviewResult
        {
            Card = dto,
            PreviousStatus = previous,
            AlreadyCompleted = alreadyCompleted,
        };
    }

    public async Task<ReturnBoardCardReviewResult> ReturnCardReviewAsync(Guid teamId, Guid cardId, long expectedAssignmentRevision, DateTimeOffset? expectedDeliveredAt, string reason, BoardActor actor, CancellationToken cancellationToken)
    {
        var normalizedReason = BoardInputRules.OptionalText(reason, 2000, "reason");
        if (normalizedReason == null)
            throw BoardException.Invalid("A return reason is required.");

        BoardCardDto dto;
        BoardCardStatus previous;
        var alreadyReturned = false;

        await using (var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null)
        {
            if (_db.Database.IsNpgsql())
                await LockCardForUpdateAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);

            var card = await LoadCardOnLiveBoardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false)
                ?? throw BoardException.NotFound("Board card not found.");
            if (card.ArchivedAt.HasValue)
                throw BoardException.Conflict("Archived cards cannot be returned.");
            if (card.ActiveLeaseId.HasValue || card.CurrentAgentRunId.HasValue || card.CurrentExecutionRequestId.HasValue)
                throw BoardException.Conflict("Card still has an active lease, run, or dispatch and cannot be returned.");
            if (card.AssignmentRevision != expectedAssignmentRevision)
                throw BoardException.Conflict("Card delivery is stale; refresh and review the current delivery.");

            previous = card.Status;
            if (card.Status == BoardCardStatus.PendingDispatch)
            {
                var latestReturn = await _db.BoardCardEvent.AsNoTracking()
                    .Where(e => e.TeamId == teamId && e.CardId == cardId && e.EventType == "ReviewReturned")
                    .OrderByDescending(e => e.Sequence).ThenByDescending(e => e.CreatedDate)
                    .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (latestReturn != null
                    && IsMatchingReturnEvent(latestReturn.PayloadJson, card.AssignmentRevision, expectedDeliveredAt))
                {
                    alreadyReturned = true;
                    dto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
                    if (tx != null) await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    throw BoardException.Conflict("Only deliveries awaiting review can be returned.");
                }
            }
            else
            {
                if (card.Status != BoardCardStatus.PendingReview)
                    throw BoardException.Conflict("Only deliveries awaiting review can be returned.");
                // Mirror ConfirmCardReviewAsync: a caller without a delivery timestamp must not bypass the
                // check for a card that has one (legacy/manual deliveries keep AssignmentRevision at 0).
                if (card.DeliveredAt.HasValue != expectedDeliveredAt.HasValue
                    || (card.DeliveredAt.HasValue && !SameDeliveryInstant(card.DeliveredAt.Value, expectedDeliveredAt!.Value)))
                    throw BoardException.Conflict("Card delivery is stale; refresh and review the current delivery.");

                var now = DateTimeOffset.UtcNow;
                var actorName = await ResolveActorNameAsync(actor, cancellationToken).ConfigureAwait(false);
                var previousDeliveredAt = card.DeliveredAt;
                var previousDeliverySummary = card.DeliverySummary;
                var previousPrUrl = card.PrUrl;

                card.Status = BoardCardStatus.PendingDispatch;
                card.DeliveredAt = null;
                card.DeliverySummary = null;
                card.PrUrl = null;
                // The delivery closed its WP5 dispatch with 'Delivered'; returning it re-opens the card for
                // another revision, so the closed reason must say WHY the card sits in PendingDispatch —
                // board lists have no timeline and read this column to show "returned for re-dispatch".
                card.DispatchClosedAt = now;
                card.DispatchClosedReason = "ReviewReturned";
                card.LastModifiedDate = now;
                if (actor.Type == BoardEventActorType.User && actor.Id.HasValue) card.LastModifiedBy = actor.Id.Value;

                _db.BoardCardEvent.Add(new BoardCardEvent
                {
                    Id = Guid.NewGuid(),
                    TeamId = teamId,
                    CardId = card.Id,
                    EventType = "ReviewReturned",
                    ActorType = actor.Type,
                    ActorId = actor.Id,
                    ActorNameSnapshot = actorName,
                    BodyMd = normalizedReason,
                    PayloadJson = JsonSerializer.Serialize(new
                    {
                        from = previous.ToString(),
                        to = BoardCardStatus.PendingDispatch.ToString(),
                        reason = normalizedReason,
                        assignmentRevision = card.AssignmentRevision,
                        deliveredAt = previousDeliveredAt,
                        deliverySummary = previousDeliverySummary,
                        prUrl = previousPrUrl,
                    }, JsonOptions),
                    CreatedDate = now,
                });

                await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
                dto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
                if (tx != null) await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return new ReturnBoardCardReviewResult
        {
            Card = dto,
            PreviousStatus = previous,
            AlreadyReturned = alreadyReturned,
        };
    }

    private static void ValidateReviewDeliveryVersion(BoardCard card, long expectedAssignmentRevision, DateTimeOffset? expectedDeliveredAt)
    {
        if (card.AssignmentRevision != expectedAssignmentRevision)
            throw BoardException.Conflict("Card delivery is stale; refresh and review the current delivery.");
        // A caller that omits the delivery timestamp must not silently skip the check for a card that
        // HAS one: stale dialogs could otherwise confirm a newer delivery whenever the revision did
        // not move (legacy/manual deliveries keep AssignmentRevision at 0). Both sides must agree.
        if (card.DeliveredAt.HasValue != expectedDeliveredAt.HasValue
            || (card.DeliveredAt.HasValue && !SameDeliveryInstant(card.DeliveredAt.Value, expectedDeliveredAt!.Value)))
            throw BoardException.Conflict("Card delivery is stale; refresh and review the current delivery.");
    }

    private static bool IsMatchingReturnEvent(string? payloadJson, long assignmentRevision, DateTimeOffset? expectedDeliveredAt)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("assignmentRevision", out var revisionProp)) return false;
            long revision;
            if (revisionProp.ValueKind == JsonValueKind.Number && revisionProp.TryGetInt64(out var numeric))
                revision = numeric;
            else if (revisionProp.ValueKind == JsonValueKind.String && long.TryParse(revisionProp.GetString(), out var parsed))
                revision = parsed;
            else
                return false;
            if (revision != assignmentRevision) return false;

            var hasPayloadDeliveredAt = doc.RootElement.TryGetProperty("deliveredAt", out var deliveredProp)
                && deliveredProp.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(deliveredProp.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out _);
            if (!expectedDeliveredAt.HasValue)
            {
                // No timestamp was supplied, so only a return event that also recorded none can match;
                // otherwise a retry without a timestamp would claim an unrelated delivery's return.
                return !hasPayloadDeliveredAt;
            }
            if (!hasPayloadDeliveredAt) return false;
            DateTimeOffset.TryParse(deliveredProp.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var deliveredAt);
            return SameDeliveryInstant(deliveredAt, expectedDeliveredAt.Value);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool SameDeliveryInstant(DateTimeOffset left, DateTimeOffset right) =>
        Math.Abs((left.ToUniversalTime() - right.ToUniversalTime()).Ticks) < TimeSpan.TicksPerMillisecond;

    public async Task<BoardCardDto> ArchiveCardAsync(Guid teamId, Guid cardId, string? reason, BoardActor actor, CancellationToken cancellationToken)
    {
        BoardCardDto dto;
        await using (var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null)
        {
            if (_db.Database.IsNpgsql())
                await LockCardForUpdateAsync(teamId, cardId, cancellationToken).ConfigureAwait(false);

            var card = await LoadCardOnLiveBoardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false)
                ?? throw BoardException.NotFound("Board card not found.");

            if (card.ArchivedAt.HasValue)
            {
                var existingDto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
                if (tx != null) await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return existingDto;
            }

            if (card.CurrentAgentRunId.HasValue)
                throw BoardException.Conflict("Card has an active agent run; cancel the run and wait for settlement before archiving.");

            var now = DateTimeOffset.UtcNow;
            var actorName = await ResolveActorNameAsync(actor, cancellationToken).ConfigureAwait(false);

            await RevokeActiveLeaseIfAnyAsync(card, now, actor, actorName, reason ?? "Card archived", cancellationToken).ConfigureAwait(false);
            await CloseUnclaimedWp5DispatchIfAnyAsync(card, now, "Archived", returnToPending: false, cancellationToken).ConfigureAwait(false);

            card.ArchivedAt = now;
            card.LastModifiedDate = now;
            if (actor.Type == BoardEventActorType.User && actor.Id.HasValue) card.LastModifiedBy = actor.Id.Value;

            _db.BoardCardEvent.Add(new BoardCardEvent
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                CardId = card.Id,
                EventType = "Archived",
                ActorType = actor.Type,
                ActorId = actor.Id,
                ActorNameSnapshot = actorName,
                BodyMd = TrimOrNull(reason),
                PayloadJson = "{}",
                CreatedDate = now,
            });

            await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
            dto = (await HydrateCardsAsync(teamId, [card], cancellationToken).ConfigureAwait(false))[0];
            if (tx != null)
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await _postCommit.RunAfterCommitAsync(ct => _waitNotifier.NotifyCardArchivedAsync(dto, ct), cancellationToken).ConfigureAwait(false);
        return dto;
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Locks a live <see cref="BoardGroup"/> row on PostgreSQL (<c>FOR SHARE</c> for child creates/board deletes,
    /// <c>FOR NO KEY UPDATE</c> for group deletion). Under READ COMMITTED EvalPlanQual, if a concurrent
    /// <see cref="DeleteGroupAsync"/> commits first, the waiting caller re-evaluates <c>deleted_date IS NULL</c>
    /// and observes 0 rows.
    /// </summary>
    private async Task<bool> LockLiveGroupAsync(Guid teamId, Guid groupId, bool forUpdate, CancellationToken cancellationToken)
    {
        var locked = forUpdate
            ? await _db.Database.SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM board_group
                WHERE id = {groupId} AND team_id = {teamId} AND deleted_date IS NULL
                FOR NO KEY UPDATE
                """).ToListAsync(cancellationToken).ConfigureAwait(false)
            : await _db.Database.SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM board_group
                WHERE id = {groupId} AND team_id = {teamId} AND deleted_date IS NULL
                FOR SHARE
                """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return locked.Count > 0;
    }

    /// <summary>
    /// Locks every live <see cref="Board"/> in a group in deterministic <c>ORDER BY id ASC</c> order during
    /// <see cref="DeleteGroupAsync"/> (strictly after locking the parent <c>board_group</c>).
    /// </summary>
    private Task<List<Guid>> LockLiveGroupBoardsForUpdateAsync(Guid teamId, Guid groupId, CancellationToken cancellationToken) =>
        _db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM board
            WHERE group_id = {groupId} AND team_id = {teamId} AND deleted_date IS NULL
            ORDER BY id ASC
            FOR NO KEY UPDATE
            """).ToListAsync(cancellationToken);

    /// <summary>
    /// Locks the parent <see cref="BoardGroup"/> (<c>FOR SHARE</c>) and target <see cref="Board"/>
    /// (<c>FOR NO KEY UPDATE</c>) in top-down order. Using <c>FOR NO KEY UPDATE</c> matches the lock strength
    /// of <see cref="AllocateCardNumbersAsync"/> and soft-delete updates, preventing lock-upgrade deadlocks.
    /// </summary>
    private async Task<bool> LockLiveBoardForUpdateAsync(Guid teamId, Guid boardId, CancellationToken cancellationToken)
    {
        var groupId = await _db.Board.AsNoTracking()
            .Where(b => b.Id == boardId && b.TeamId == teamId && b.DeletedDate == null)
            .Select(b => (Guid?)b.GroupId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (!groupId.HasValue) return false;

        if (!await LockLiveGroupAsync(teamId, groupId.Value, forUpdate: false, cancellationToken).ConfigureAwait(false))
            return false;

        var locked = await _db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM board
            WHERE id = {boardId} AND team_id = {teamId} AND group_id = {groupId.Value} AND deleted_date IS NULL
            FOR NO KEY UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return locked.Count > 0;
    }

    private async Task<bool> LockLiveBoardWithGroupExclusiveAsync(Guid teamId, Guid boardId, CancellationToken cancellationToken)
    {
        var groupId = await _db.Board.AsNoTracking()
            .Where(b => b.Id == boardId && b.TeamId == teamId && b.DeletedDate == null)
            .Select(b => (Guid?)b.GroupId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (!groupId.HasValue) return false;

        if (!await LockLiveGroupAsync(teamId, groupId.Value, forUpdate: true, cancellationToken).ConfigureAwait(false))
            return false;

        var locked = await _db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM board
            WHERE id = {boardId} AND team_id = {teamId} AND group_id = {groupId.Value} AND deleted_date IS NULL
            FOR NO KEY UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return locked.Count > 0;
    }

    private Task LockCardForUpdateAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken) =>
        _db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM board_card
            WHERE id = {cardId} AND team_id = {teamId} AND deleted_date IS NULL
            FOR NO KEY UPDATE
            """).ToListAsync(cancellationToken);

    private static string EscapeLikePattern(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("%", "\\%", StringComparison.Ordinal)
             .Replace("_", "\\_", StringComparison.Ordinal);

    private async Task CloseUnclaimedWp5DispatchIfAnyAsync(
        BoardCard card,
        DateTimeOffset now,
        string reason,
        bool returnToPending,
        CancellationToken cancellationToken)
    {
        if (!card.CurrentExecutionRequestId.HasValue || card.CurrentAgentRunId.HasValue) return;
        var unclaimedRequestId = card.CurrentExecutionRequestId.Value;
        card.CurrentExecutionRequestId = null;
        card.DispatchClosedAt = now;
        card.DispatchClosedReason = reason;
        await BoardDispatchLifecycleService.CloseUnclaimedAssignmentAsync(
            _db, card.TeamId, card.Id, unclaimedRequestId, reason, returnToPending, now, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> RevokeActiveLeaseIfAnyAsync(BoardCard card, DateTimeOffset now, BoardActor actor, string? actorName, string reason, CancellationToken cancellationToken)
    {
        if (!card.ActiveLeaseId.HasValue) return false;

        var lease = await _db.BoardCardLease
            .FirstOrDefaultAsync(l => l.Id == card.ActiveLeaseId.Value && l.Status == BoardLeaseStatus.Active, cancellationToken)
            .ConfigureAwait(false);

        card.ActiveLeaseId = null;
        if (lease == null) return false;

        lease.Status = BoardLeaseStatus.Revoked;
        lease.ClosedAt = now;
        lease.CloseReason = reason;

        _db.BoardCardEvent.Add(new BoardCardEvent
        {
            Id = Guid.NewGuid(),
            TeamId = card.TeamId,
            CardId = card.Id,
            EventType = "LeaseRevoked",
            ActorType = actor.Type,
            ActorId = actor.Id,
            ActorNameSnapshot = actorName,
            BodyMd = reason,
            PayloadJson = JsonSerializer.Serialize(new { leaseId = lease.Id, agentName = lease.AgentName, clientInstanceId = lease.ClientInstanceId }, JsonOptions),
            CreatedDate = now,
        });

        _logger.LogInformation("Revoked active lease {LeaseId} on card {CardId}: {Reason}", lease.Id, card.Id, reason);
        return true;
    }

    internal Task<IReadOnlyList<BoardCardDto>> HydrateCardsAsync(
        Guid teamId,
        IReadOnlyList<BoardCard> cards,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, long>? precomputedLatestEventSeq = null) =>
        BoardCardHydrator.HydrateAsync(_db, teamId, cards, cancellationToken, precomputedLatestEventSeq);

    private sealed record ActiveProjectInfo(Guid Id, string Slug, string Name);

    private async Task<ActiveProjectInfo?> LoadActiveProjectInfoAsync(Guid teamId, Guid projectId, CancellationToken cancellationToken)
    {
        var proj = await _db.Project.AsNoTracking()
            .Where(p => p.Id == projectId && p.TeamId == teamId && p.DeletedDate == null)
            .Select(p => new ActiveProjectInfo(p.Id, p.Slug, p.Name))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return proj;
    }

    private async Task<ActiveProjectInfo> ValidateProjectRefAsync(Guid teamId, Guid projectId, CancellationToken cancellationToken) =>
        await LoadActiveProjectInfoAsync(teamId, projectId, cancellationToken).ConfigureAwait(false)
        ?? throw BoardException.Invalid("Referenced project does not belong to this team or has been deleted.");

    private async Task ValidateProjectRepositoryLinkAsync(Guid teamId, Guid projectId, Guid repositoryId, CancellationToken cancellationToken)
    {
        var linkExists = await (
            from pr in _db.ProjectRepository.AsNoTracking()
            join p in _db.Project.AsNoTracking() on pr.ProjectId equals p.Id
            where pr.TeamId == teamId
                  && pr.ProjectId == projectId
                  && pr.RepositoryId == repositoryId
                  && pr.DeletedDate == null
                  && p.TeamId == teamId
                  && p.DeletedDate == null
            select pr.ProjectId)
            .AnyAsync(cancellationToken)
            .ConfigureAwait(false);

        if (!linkExists)
            throw BoardException.Invalid("Referenced repository is not linked to the specified project in this team.");
    }

    private async Task<Guid?> ResolveCardProjectIdAsync(
        Guid teamId,
        Board board,
        Guid? explicitProjectId,
        Guid? repositoryId,
        CancellationToken cancellationToken)
    {
        Guid? resolvedProjectId;
        if (explicitProjectId.HasValue)
        {
            await ValidateProjectRefAsync(teamId, explicitProjectId.Value, cancellationToken).ConfigureAwait(false);
            resolvedProjectId = explicitProjectId.Value;
        }
        else if (board.ProjectId.HasValue)
        {
            await ValidateProjectRefAsync(teamId, board.ProjectId.Value, cancellationToken).ConfigureAwait(false);
            resolvedProjectId = board.ProjectId.Value;
        }
        else if (repositoryId.HasValue)
        {
            var activeProjectIds = await (
                from pr in _db.ProjectRepository.AsNoTracking()
                join p in _db.Project.AsNoTracking() on pr.ProjectId equals p.Id
                where pr.TeamId == teamId
                      && pr.RepositoryId == repositoryId.Value
                      && pr.DeletedDate == null
                      && p.TeamId == teamId
                      && p.DeletedDate == null
                select pr.ProjectId)
                .Distinct()
                .Take(2)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            resolvedProjectId = activeProjectIds.Count == 1 ? activeProjectIds[0] : null;
        }
        else
        {
            resolvedProjectId = null;
        }

        if (resolvedProjectId.HasValue && repositoryId.HasValue)
            await ValidateProjectRepositoryLinkAsync(teamId, resolvedProjectId.Value, repositoryId.Value, cancellationToken).ConfigureAwait(false);

        return resolvedProjectId;
    }

    private async Task ValidateOptionalRefsAsync(Guid teamId, Guid? repositoryId, Guid? assigneeUserId, CancellationToken cancellationToken)
    {
        if (repositoryId.HasValue)
        {
            var exists = await _db.Repository.AsNoTracking()
                .AnyAsync(r => r.Id == repositoryId.Value && r.TeamId == teamId && r.DeletedDate == null, cancellationToken)
                .ConfigureAwait(false);
            if (!exists) throw BoardException.Invalid("Referenced repository does not belong to this team.");
        }

        if (assigneeUserId.HasValue)
        {
            var user = await _db.User.IgnoreQueryFilters().AsNoTracking()
                .Where(u => u.Id == assigneeUserId.Value)
                .Select(u => new { u.IsBot, u.DeletedDate, u.DeactivatedAt })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (user == null || user.IsBot || user.DeletedDate != null || user.DeactivatedAt != null)
                throw BoardException.Invalid("Assigned user is not an active account.");

            var membership = await _db.TeamMembership.AsNoTracking()
                .Where(m => m.TeamId == teamId && m.UserId == assigneeUserId.Value)
                .Select(m => new { m.Role })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (membership == null)
            {
                var isGlobalAdmin = await IsActiveGlobalAdminAsync(assigneeUserId.Value, cancellationToken).ConfigureAwait(false);
                if (!isGlobalAdmin)
                    throw BoardException.Invalid("Assigned user is not a member of this team.");
            }
            else if (!TeamPermissionMatrix.IsGranted(membership.Role, TeamPermissions.BoardsWrite))
            {
                var isGlobalAdmin = await IsActiveGlobalAdminAsync(assigneeUserId.Value, cancellationToken).ConfigureAwait(false);
                var effectiveRole = isGlobalAdmin ? TeamRole.Owner : membership.Role;
                if (!TeamPermissionMatrix.IsGranted(effectiveRole, TeamPermissions.BoardsWrite))
                    throw BoardException.Invalid("Assigned user does not have permission to claim cards on this board.");
            }
        }
    }

    private Task<bool> IsActiveGlobalAdminAsync(Guid userId, CancellationToken cancellationToken) =>
        (from ru in _db.RoleUser.AsNoTracking()
         join r in _db.Role.AsNoTracking() on ru.RoleId equals r.Id
         join u in _db.User.IgnoreQueryFilters().AsNoTracking() on ru.UserId equals u.Id
         where ru.UserId == userId
             && r.Name == Roles.Admin
             && r.Status
             && !u.IsBot
             && u.DeletedDate == null
             && u.DeactivatedAt == null
         select r.Id)
        .AnyAsync(cancellationToken);

    private async Task<string?> ResolveActorNameAsync(BoardActor actor, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(actor.Name)) return actor.Name;
        if (actor.Type == BoardEventActorType.User && actor.Id.HasValue)
        {
            return await _db.User.AsNoTracking()
                .Where(u => u.Id == actor.Id.Value)
                .Select(u => u.Name)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
        return actor.Type.ToString();
    }

    /// <summary>
    /// Reserves <paramref name="count"/> consecutive card numbers on <paramref name="board"/> and returns the
    /// first one. On Postgres this is a single atomic <c>UPDATE ... RETURNING</c>, so concurrent creators
    /// (parallel workflow branches, simultaneous webhooks) always get disjoint ranges instead of racing a
    /// read-increment-write and colliding on <c>ux_board_card_number</c>.
    /// </summary>
    private async Task<int> AllocateCardNumbersAsync(Board board, int count, CancellationToken cancellationToken)
    {
        if (_db.Database.IsNpgsql())
        {
            var reserved = await _db.Database.SqlQuery<int>($"""
                UPDATE board
                SET next_card_number = next_card_number + {count}
                WHERE id = {board.Id} AND team_id = {board.TeamId} AND deleted_date IS NULL
                RETURNING next_card_number - {count} AS "Value"
                """)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            if (reserved.Count == 0) throw BoardException.NotFound("Target board not found.");
            return reserved[0];
        }

        // Non-Postgres providers (EF InMemory unit tests) have no concurrent writers.
        var first = board.NextCardNumber;
        board.NextCardNumber += count;
        return first;
    }

    private async Task<string> AllocateUniqueGroupSlugAsync(Guid teamId, string name, CancellationToken cancellationToken)
    {
        var baseSlug = BoardCardStateMachine.Slugify(name);
        var candidate = baseSlug;
        var suffix = 2;
        while (await _db.BoardGroup.AsNoTracking().AnyAsync(g => g.TeamId == teamId && g.Slug == candidate && g.DeletedDate == null, cancellationToken).ConfigureAwait(false))
        {
            var suffixStr = "-" + suffix++;
            candidate = (baseSlug.Length + suffixStr.Length > 64 ? baseSlug[..(64 - suffixStr.Length)] : baseSlug) + suffixStr;
        }
        return candidate;
    }

    private async Task<string> AllocateUniqueBoardSlugAsync(Guid groupId, string name, CancellationToken cancellationToken)
    {
        var baseSlug = BoardCardStateMachine.Slugify(name);
        var candidate = baseSlug;
        var suffix = 2;
        while (await _db.Board.AsNoTracking().AnyAsync(b => b.GroupId == groupId && b.Slug == candidate && b.DeletedDate == null, cancellationToken).ConfigureAwait(false))
        {
            var suffixStr = "-" + suffix++;
            candidate = (baseSlug.Length + suffixStr.Length > 64 ? baseSlug[..(64 - suffixStr.Length)] : baseSlug) + suffixStr;
        }
        return candidate;
    }

    private static IReadOnlyList<string> ValidateLabels(IEnumerable<string>? labels)
    {
        var normalized = BoardCardStateMachine.NormalizeLabels(labels);
        if (normalized.Count > BoardInputRules.MaxLabelsPerCard)
            throw BoardException.Invalid($"A card cannot have more than {BoardInputRules.MaxLabelsPerCard} labels.");
        return normalized;
    }

    private static string ValidateName(string? name, string label)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) throw BoardException.Invalid($"{label} is required.");
        if (trimmed.Length > 128) throw BoardException.Invalid($"{label} cannot exceed 128 characters.");
        return trimmed;
    }

    private static string ValidateTitle(string? title)
    {
        var trimmed = (title ?? string.Empty).Trim();
        if (trimmed.Length == 0) throw BoardException.Invalid("Card title is required.");
        if (trimmed.Length > 256) throw BoardException.Invalid("Card title cannot exceed 256 characters.");
        return trimmed;
    }

    private static void ValidateDescription(string? descriptionMd)
    {
        if (descriptionMd != null && descriptionMd.Length > BoardInputRules.CardDescriptionMaxLength)
            throw BoardException.Invalid($"Card description cannot exceed {BoardInputRules.CardDescriptionMaxLength} characters.");
    }

    private static int ValidateLeaseTtl(int ttlSeconds)
    {
        if (ttlSeconds is < 60 or > 86400)
            throw BoardException.Invalid("Default lease TTL must be between 60 and 86400 seconds.");
        return ttlSeconds;
    }

    private static int ValidateSortOrder(int sortOrder)
    {
        if (sortOrder is < BoardInputRules.MinSortOrder or > BoardInputRules.MaxSortOrder)
            throw BoardException.Invalid($"SortOrder must be between {BoardInputRules.MinSortOrder} and {BoardInputRules.MaxSortOrder}.");
        return sortOrder;
    }

    private static string? TrimOrNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
