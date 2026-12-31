using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Agents;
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

    private sealed class CardLastWp5RunRow
    {
        public Guid CardId { get; set; }
        public Guid AgentRunId { get; set; }
        public long? AssignmentRevision { get; set; }
        public Guid? AgentDefinitionId { get; set; }
        public string? AgentDefinitionName { get; set; }
        public Guid? AgentInstanceId { get; set; }
        public string AgentHostType { get; set; } = string.Empty;
        public string? AgentInstanceSnapshotJson { get; set; }
        public string? DispatchHarness { get; set; }
        public string? DispatchModel { get; set; }
    }

    private sealed record SnapshotNames(string? DisplayName, string? AgentDefinitionName);

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task<IReadOnlyList<BoardCardDto>> HydrateAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        IReadOnlyList<BoardCard> cards,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, long>? precomputedLatestEventSeq = null)
    {
        if (cards.Count == 0) return Array.Empty<BoardCardDto>();

        var cardIds = cards.Select(c => c.Id).Distinct().ToArray();
        var projectIds = cards.Where(c => c.ProjectId.HasValue).Select(c => c.ProjectId!.Value).Distinct().ToList();
        var repoIds = cards.Where(c => c.RepositoryId.HasValue).Select(c => c.RepositoryId!.Value).Distinct().ToList();
        var userIds = cards.Where(c => c.AssigneeUserId.HasValue).Select(c => c.AssigneeUserId!.Value).Distinct().ToList();
        foreach (var targetUserId in cards.Where(c => c.TargetAssigneeUserId.HasValue).Select(c => c.TargetAssigneeUserId!.Value))
        {
            if (!userIds.Contains(targetUserId)) userIds.Add(targetUserId);
        }
        var leaseIds = cards.Where(c => c.ActiveLeaseId.HasValue).Select(c => c.ActiveLeaseId!.Value).Distinct().ToList();
        var instanceIds = cards.Where(c => c.TargetAgentInstanceId.HasValue).Select(c => c.TargetAgentInstanceId!.Value).Distinct().ToList();
        var poolIds = cards.Where(c => c.TargetAgentPoolId.HasValue).Select(c => c.TargetAgentPoolId!.Value).Distinct().ToList();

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

        var wp5CardsWithoutActiveLease = cards
            .Where(c => c.DispatchManaged && !c.ActiveLeaseId.HasValue)
            .Select(c => c.Id)
            .Distinct()
            .ToArray();
        var lastWp5RunByCard = await LoadLastWp5RunByCardAsync(db, teamId, wp5CardsWithoutActiveLease, cancellationToken).ConfigureAwait(false);
        foreach (var run in lastWp5RunByCard.Values)
        {
            if (run.AgentInstanceId.HasValue && !instanceIds.Contains(run.AgentInstanceId.Value))
                instanceIds.Add(run.AgentInstanceId.Value);
        }

        var instances = instanceIds.Count == 0
            ? new Dictionary<Guid, (string? DisplayName, Guid? OwnerUserId, string? HostAppName, string Harness)>()
            : (await db.AgentInstance.AsNoTracking()
                .Where(i => i.TeamId == teamId && instanceIds.Contains(i.Id))
                .Select(i => new { i.Id, i.DisplayName, i.OwnerUserId, i.HostAppName, i.Harness })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToDictionary(i => i.Id, i => (i.DisplayName, i.OwnerUserId, i.HostAppName, i.Harness));

        foreach (var instance in instances.Values)
        {
            if (instance.OwnerUserId.HasValue && !userIds.Contains(instance.OwnerUserId.Value))
                userIds.Add(instance.OwnerUserId.Value);
        }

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

        var projects = projectIds.Count == 0
            ? new Dictionary<Guid, (string Slug, string Name)>()
            : (await db.Project.AsNoTracking()
                .Where(p => p.TeamId == teamId && projectIds.Contains(p.Id) && p.DeletedDate == null)
                .Select(p => new { p.Id, p.Slug, p.Name })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToDictionary(p => p.Id, p => (p.Slug, p.Name));

        var repos = repoIds.Count == 0
            ? new Dictionary<Guid, (string FullPath, string DefaultBranch)>()
            : (await db.Repository.AsNoTracking()
                .Where(r => r.TeamId == teamId && repoIds.Contains(r.Id) && r.DeletedDate == null)
                .Select(r => new { r.Id, r.FullPath, r.DefaultBranch })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToDictionary(r => r.Id, r => (r.FullPath, r.DefaultBranch));

        var pools = poolIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.AgentPool.AsNoTracking()
                .Where(p => p.TeamId == teamId && poolIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken).ConfigureAwait(false);

        var users = userIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.User.AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Name, cancellationToken).ConfigureAwait(false);

        string? ResolveInstanceDisplayName(Guid instanceId)
        {
            if (!instances.TryGetValue(instanceId, out var instance)) return null;
            if (!string.IsNullOrWhiteSpace(instance.DisplayName)) return instance.DisplayName;
            var ownerName = instance.OwnerUserId.HasValue
                ? users.GetValueOrDefault(instance.OwnerUserId.Value)
                : null;
            var appName = !string.IsNullOrWhiteSpace(instance.HostAppName) ? instance.HostAppName : instance.Harness;
            return $"{(string.IsNullOrWhiteSpace(ownerName) ? "成员" : ownerName)}·{appName}";
        }

        string? ResolveWp5LastAgentName(Guid cardId)
        {
            if (!lastWp5RunByCard.TryGetValue(cardId, out var run)) return null;
            var snapshotName = TryReadSnapshotNames(run.AgentInstanceSnapshotJson)?.DisplayName;
            if (!string.IsNullOrWhiteSpace(snapshotName)) return snapshotName.Trim();
            if (run.AgentInstanceId.HasValue)
            {
                var instanceName = ResolveInstanceDisplayName(run.AgentInstanceId.Value);
                if (!string.IsNullOrWhiteSpace(instanceName)) return instanceName;
            }
            return run.AgentHostType switch
            {
                AgentHostTypes.BuiltIn => "内置执行端",
                AgentHostTypes.Cloud => "云端执行端",
                _ => "执行端",
            };
        }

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
                : (c.DispatchManaged
                    ? ResolveWp5LastAgentName(c.Id) ?? lastAgentByCard.GetValueOrDefault(c.Id)
                    : lastAgentByCard.GetValueOrDefault(c.Id));

            var matchingRun = lastWp5RunByCard.TryGetValue(c.Id, out var latest)
                && latest.AssignmentRevision == c.AssignmentRevision
                ? latest : null;

            var definitionRun = c.DispatchMode == AgentDispatchTargetModes.Builtin
                && matchingRun != null && matchingRun.AgentDefinitionId.HasValue
                ? matchingRun : null;
            // A Custom executor is Builtin without an agent definition: its harness/model are operator input,
            // so expose them to prefill the re-dispatch dialog. Agent-definition runs resolve theirs instead.
            var customRun = c.DispatchMode == AgentDispatchTargetModes.Builtin
                && matchingRun != null && !matchingRun.AgentDefinitionId.HasValue
                ? matchingRun : null;

            var hasProject = c.ProjectId.HasValue && projects.TryGetValue(c.ProjectId.Value, out var projectInfo);
            var hasRepo = c.RepositoryId.HasValue && repos.TryGetValue(c.RepositoryId.Value, out var repoInfo);
            projectInfo = hasProject ? projects[c.ProjectId!.Value] : default;
            repoInfo = hasRepo ? repos[c.RepositoryId!.Value] : default;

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
                ProjectId = c.ProjectId,
                ProjectSlug = hasProject ? projectInfo.Slug : null,
                ProjectName = hasProject ? projectInfo.Name : null,
                RepositoryId = c.RepositoryId,
                RepositoryFullPath = hasRepo ? repoInfo.FullPath : null,
                RepositoryDefaultBranch = hasRepo ? repoInfo.DefaultBranch : null,
                ProducedBranch = c.ProducedBranch,
                ChangedFilesCount = c.ChangedFilesCount,
                PrUrl = c.PrUrl,
                DeliverySummary = c.DeliverySummary,
                AssigneeUserId = c.AssigneeUserId,
                AssigneeUserName = c.AssigneeUserId.HasValue ? users.GetValueOrDefault(c.AssigneeUserId.Value) : null,
                ActiveLeaseId = c.ActiveLeaseId,
                ActiveLease = activeLeaseDto,
                DispatchManaged = c.DispatchManaged,
                CurrentExecutionRequestId = c.CurrentExecutionRequestId,
                AssignmentRevision = c.AssignmentRevision,
                DispatchMode = c.DispatchMode,
                AgentDefinitionId = definitionRun?.AgentDefinitionId,
                AgentDefinitionName = definitionRun?.AgentDefinitionName,
                TargetAgentInstanceId = c.TargetAgentInstanceId,
                TargetAgentInstanceName = c.TargetAgentInstanceId.HasValue
                    ? ResolveInstanceDisplayName(c.TargetAgentInstanceId.Value)
                    : null,
                TargetAgentPoolId = c.TargetAgentPoolId,
                TargetAgentPoolName = c.TargetAgentPoolId.HasValue
                    ? pools.GetValueOrDefault(c.TargetAgentPoolId.Value)
                    : null,
                DispatchSelector = BoardDispatchSelector.Parse(c.DispatchSelectorJson),
                TargetAssigneeUserId = c.TargetAssigneeUserId,
                TargetAssigneeUserName = c.TargetAssigneeUserId.HasValue
                    ? users.GetValueOrDefault(c.TargetAssigneeUserId.Value)
                    : null,
                DispatchDeadlineAt = c.DispatchDeadlineAt,
                DispatchClosedAt = c.DispatchClosedAt,
                DispatchClosedReason = c.DispatchClosedReason,
                DispatchHarness = customRun?.DispatchHarness,
                DispatchModel = customRun?.DispatchModel,
                CurrentAgentRunId = c.CurrentAgentRunId,
                LastAgentRunId = matchingRun?.AgentRunId,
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

    private static async Task<Dictionary<Guid, CardLastWp5RunRow>> LoadLastWp5RunByCardAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        Guid[] cardIds,
        CancellationToken cancellationToken)
    {
        if (cardIds.Length == 0) return new Dictionary<Guid, CardLastWp5RunRow>();

        if (db.Database.IsNpgsql())
        {
            const string sql = """
                SELECT DISTINCT ON (d.source_id)
                       d.source_id AS card_id,
                       d.agent_run_id,
                       d.assignment_revision,
                       r.agent_definition_id,
                       CASE WHEN jsonb_typeof(r.task_jsonb -> 'agentDefinitionName') = 'string'
                            THEN r.task_jsonb ->> 'agentDefinitionName' END AS agent_definition_name,
                       COALESCE(r.agent_instance_id, d.agent_instance_id) AS agent_instance_id,
                       r.agent_host_type AS agent_host_type,
                       r.agent_instance_snapshot_jsonb::text AS agent_instance_snapshot_json,
                       r.harness AS dispatch_harness,
                       CASE WHEN jsonb_typeof(r.task_jsonb -> 'model') = 'string'
                            THEN r.task_jsonb ->> 'model' END AS dispatch_model
                FROM agent_run_dispatch d
                JOIN agent_run r ON r.id = d.agent_run_id AND r.team_id = d.team_id
                WHERE d.team_id = @teamId
                  AND d.source_kind = @sourceKind
                  AND d.source_id = ANY(@cardIds)
                ORDER BY d.source_id, d.assignment_revision DESC NULLS LAST, d.created_at DESC, d.agent_run_id DESC
                """;
            var rows = await db.Database
                .SqlQueryRaw<CardLastWp5RunRow>(sql,
                    new NpgsqlParameter("teamId", teamId),
                    new NpgsqlParameter("sourceKind", AgentDispatchSourceKinds.BoardCard),
                    new NpgsqlParameter("cardIds", cardIds))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return rows.ToDictionary(r => r.CardId, r => r);
        }

        var list = await (from d in db.AgentRunDispatch.AsNoTracking()
            join r in db.AgentRun.AsNoTracking() on d.AgentRunId equals r.Id
            where d.TeamId == teamId
                && r.TeamId == teamId
                && d.SourceKind == AgentDispatchSourceKinds.BoardCard
                && cardIds.Contains(d.SourceId)
            orderby d.AssignmentRevision descending, d.CreatedAt descending, d.AgentRunId descending
            select new CardLastWp5RunRow
            {
                CardId = d.SourceId,
                AgentRunId = d.AgentRunId,
                AssignmentRevision = d.AssignmentRevision,
                AgentDefinitionId = r.AgentDefinitionId,
                AgentDefinitionName = r.AgentDefinitionId.HasValue ? ReadDefinitionName(r.TaskJson) : null,
                AgentInstanceId = r.AgentInstanceId ?? d.AgentInstanceId,
                AgentHostType = r.AgentHostType,
                AgentInstanceSnapshotJson = r.AgentInstanceSnapshotJson,
                DispatchHarness = r.Harness,
                DispatchModel = ReadTaskModel(r.TaskJson),
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return list
            .GroupBy(r => r.CardId)
            .ToDictionary(g => g.Key, g => g.First());
    }

    private static string? ReadDefinitionName(string taskJson) => TryReadSnapshotNames(taskJson)?.AgentDefinitionName;

    private static string? ReadTaskModel(string taskJson)
    {
        if (string.IsNullOrWhiteSpace(taskJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(taskJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("model", out var model)
                || model.ValueKind != JsonValueKind.String)
                return null;
            var value = model.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SnapshotNames? TryReadSnapshotNames(string? snapshotJson)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson)) return null;
        try
        {
            return JsonSerializer.Deserialize<SnapshotNames>(snapshotJson, SnapshotJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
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
