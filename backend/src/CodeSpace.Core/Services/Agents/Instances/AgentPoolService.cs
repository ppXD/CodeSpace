using System.Text.RegularExpressions;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CodeSpace.Core.Services.Agents.Instances;

public sealed partial class AgentPoolService(
    CodeSpaceDbContext db,
    AgentInstanceAccess access,
    TimeProvider clock,
    AgentInstancePresencePolicy presencePolicy,
    BoardDispatchLifecycleService boardDispatches) : IScopedDependency
{
    private const int MaxNameLength = 128;
    private const int MaxDescriptionLength = 500;
    private const int DefaultWeight = 100;
    private const int MinWeight = 1;
    private const int MaxWeight = 1000;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    public async Task<IReadOnlyList<AgentPoolSummaryDto>> ListAsync(CancellationToken ct)
    {
        await access.RoleAsync(ct);
        var teamId = access.TeamId;
        var pools = await db.AgentPool.AsNoTracking()
            .Where(p => p.TeamId == teamId && p.DeletedDate == null)
            .OrderBy(p => p.Name)
            .ThenBy(p => p.Id)
            .ToListAsync(ct);
        if (pools.Count == 0) return [];

        var poolIds = pools.Select(p => p.Id).ToArray();
        var members = await db.AgentPoolMember.AsNoTracking()
            .Where(m => m.TeamId == teamId && poolIds.Contains(m.PoolId))
            .ToListAsync(ct);
        var state = await LoadMemberStateAsync(teamId, members, includeLabels: false, actor: access.UserId, isAdmin: false, ct);
        var membersByPool = members.ToLookup(m => m.PoolId);
        var now = clock.GetUtcNow();

        return pools.Select(pool =>
        {
            var poolMembers = membersByPool[pool.Id];
            var (memberCount, effectiveCount, onlineAutoCount, totalSlots, activeRunCount) = CountEligibility(poolMembers, state, now);
            return new AgentPoolSummaryDto
            {
                Id = pool.Id,
                Name = pool.Name,
                Slug = pool.Slug,
                Description = pool.Description,
                RoutingStrategy = pool.RoutingStrategy,
                DefaultSelector = BoardDispatchSelector.Parse(pool.DefaultSelectorJson),
                MemberCount = memberCount,
                EffectiveMemberCount = effectiveCount,
                OnlineAutoMemberCount = onlineAutoCount,
                TotalSlots = totalSlots,
                ActiveRunCount = activeRunCount,
                Version = pool.Version,
                CreatedDate = pool.CreatedDate,
                LastModifiedDate = pool.LastModifiedDate,
            };
        }).ToArray();
    }

    public async Task<AgentPoolDetailDto> GetAsync(Guid id, CancellationToken ct)
    {
        var role = await access.RoleAsync(ct);
        var teamId = access.TeamId;
        var isAdmin = role is TeamRole.Owner or TeamRole.Admin;
        var pool = await db.AgentPool.AsNoTracking()
            .SingleOrDefaultAsync(p => p.TeamId == teamId && p.Id == id && p.DeletedDate == null, ct)
            ?? throw AgentInstanceException.Missing();

        var members = await db.AgentPoolMember.AsNoTracking()
            .Where(m => m.TeamId == teamId && m.PoolId == pool.Id)
            .OrderBy(m => m.CreatedDate)
            .ThenBy(m => m.AgentInstanceId)
            .ToListAsync(ct);
        var state = await LoadMemberStateAsync(teamId, members, includeLabels: true, actor: access.UserId, isAdmin: isAdmin, ct);
        var now = clock.GetUtcNow();

        var memberDtos = new List<AgentPoolMemberDto>(members.Count);
        var effectiveCount = 0;
        var onlineAutoCount = 0;
        foreach (var member in members)
        {
            if (!state.Instances.TryGetValue(member.AgentInstanceId, out var instance)) continue;
            var ownerActive = instance.OwnerUserId is { } ownerId && state.ActiveWriterOwnerIds.Contains(ownerId);
            var ownerName = instance.OwnerUserId is { } nameOwnerId && state.OwnerNames.TryGetValue(nameOwnerId, out var resolvedName)
                ? resolvedName
                : null;
            state.Presence.TryGetValue(instance.Id, out var presence);
            var lastSeenAt = presence?.LastSeenAt;
            var connectionStatus = AgentInstancePresencePolicy.ConnectionStatus(lastSeenAt, now, presencePolicy.Threshold);
            var ineligibleReason = ResolveIneligibleReason(instance, ownerActive);
            var effectiveInPool = ineligibleReason is null;
            var autoDispatchEligible = effectiveInPool
                && connectionStatus == "Online"
                && instance.AutoAcceptEnabled;

            if (effectiveInPool) effectiveCount++;
            if (autoDispatchEligible) onlineAutoCount++;

            var canSeeLabels = isAdmin || instance.OwnerUserId == access.UserId;
            memberDtos.Add(new AgentPoolMemberDto
            {
                AgentInstanceId = instance.Id,
                DisplayName = AgentInstanceProfileMetadata.ResolveDisplayName(
                    instance.DisplayName, instance.AgentHostType, ownerName, instance.HostAppName),
                AgentHostType = instance.AgentHostType,
                Harness = instance.Harness,
                Model = instance.Model,
                LifecycleStatus = instance.LifecycleStatus,
                AutoAcceptEnabled = instance.AutoAcceptEnabled,
                DispatchScope = instance.DispatchScope,
                ConnectionStatus = connectionStatus,
                LastSeenAt = lastSeenAt,
                MaxConcurrentRuns = instance.MaxConcurrentRuns,
                ActiveRunCount = state.ActiveRunCounts.GetValueOrDefault(instance.Id),
                Weight = member.Weight,
                EffectiveInPool = effectiveInPool,
                AutoDispatchEligible = autoDispatchEligible,
                IneligibleReason = ineligibleReason,
                Labels = canSeeLabels ? state.Labels![instance.Id].ToArray() : null,
                OwnerUserId = instance.OwnerUserId,
                OwnerName = ownerName,
                AddedAt = member.CreatedDate,
            });
        }

        return new AgentPoolDetailDto
        {
            Id = pool.Id,
            Name = pool.Name,
            Slug = pool.Slug,
            Description = pool.Description,
            RoutingStrategy = pool.RoutingStrategy,
            DefaultSelector = BoardDispatchSelector.Parse(pool.DefaultSelectorJson),
            MemberCount = memberDtos.Count,
            EffectiveMemberCount = effectiveCount,
            OnlineAutoMemberCount = onlineAutoCount,
            Version = pool.Version,
            CreatedDate = pool.CreatedDate,
            LastModifiedDate = pool.LastModifiedDate,
            Members = memberDtos,
        };
    }

    public async Task<AgentPoolDetailDto> CreateAsync(CreateAgentPoolCommand command, CancellationToken ct)
    {
        await access.RequireWriterAsync(ct);
        var name = NormalizeName(command.Name);
        var slug = NormalizeSlug(command.Slug);
        var description = NormalizeDescription(command.Description);
        var routingStrategy = NormalizeRoutingStrategy(command.RoutingStrategy);
        var normalizedSelector = NormalizeSelector(routingStrategy, command.DefaultSelector);
        var teamId = access.TeamId;

        if (await db.AgentPool.AsNoTracking().AnyAsync(
                p => p.TeamId == teamId && p.Slug == slug && p.DeletedDate == null, ct))
            throw AgentInstanceException.Conflict("同团队下已存在相同的执行端池标识。");

        var pool = new AgentPool
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            Name = name,
            Slug = slug,
            Description = description,
            RoutingStrategy = normalizedSelector.Strategy!,
            DefaultSelectorJson = BoardDispatchSelector.Serialize(normalizedSelector),
            Version = 1,
        };
        db.AgentPool.Add(pool);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_agent_pool_team_slug" })
        {
            db.Entry(pool).State = EntityState.Detached;
            throw AgentInstanceException.Conflict("同团队下已存在相同的执行端池标识。");
        }

        return await GetAsync(pool.Id, ct);
    }

    public async Task<AgentPoolDetailDto> UpdateAsync(UpdateAgentPoolCommand command, CancellationToken ct)
    {
        await access.RequireWriterAsync(ct);
        var hasName = command.Name is not null;
        var hasDescription = command.Description is not null;
        var hasRoutingStrategy = command.RoutingStrategy is not null;
        var hasDefaultSelector = command.DefaultSelector is not null;
        if (!hasName && !hasDescription && !hasRoutingStrategy && !hasDefaultSelector)
            throw AgentInstanceException.Invalid();

        var normalizedName = hasName ? NormalizeName(command.Name) : null;
        var normalizedDescription = hasDescription ? NormalizeDescription(command.Description) : null;
        var normalizedRoutingStrategy = hasRoutingStrategy ? NormalizeRoutingStrategy(command.RoutingStrategy) : null;

        var pool = await LockPoolAsync(access.TeamId, command.Id, forDelete: false, ct)
            ?? throw AgentInstanceException.Missing();
        if (pool.Version != command.Version) throw AgentInstanceException.VersionConflict();

        if (hasName) pool.Name = normalizedName!;
        if (hasDescription) pool.Description = normalizedDescription;
        if (hasRoutingStrategy || hasDefaultSelector)
        {
            var baseStrategy = normalizedRoutingStrategy ?? pool.RoutingStrategy;
            var overrideSelector = hasDefaultSelector
                ? command.DefaultSelector
                : BoardDispatchSelector.Parse(pool.DefaultSelectorJson);
            var normalizedSelector = NormalizeSelector(baseStrategy, overrideSelector);
            pool.RoutingStrategy = normalizedSelector.Strategy!;
            pool.DefaultSelectorJson = BoardDispatchSelector.Serialize(normalizedSelector);
        }

        pool.Version++;
        await db.SaveChangesAsync(ct);
        return await GetAsync(pool.Id, ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await access.RequireWriterAsync(ct);
        var pool = await LockPoolAsync(access.TeamId, id, forDelete: true, ct)
            ?? throw AgentInstanceException.Missing();

        var hasOpenAssignment = await db.AgentDispatchBoardAssignment.AsNoTracking().AnyAsync(
            a => a.TeamId == access.TeamId && a.TargetAgentPoolId == pool.Id && a.ClosedAt == null, ct);
        if (hasOpenAssignment)
            throw AgentInstanceException.Conflict("存在未关闭的池派工，无法删除该执行端池。");

        pool.DeletedDate = clock.GetUtcNow();
        pool.Version++;
        await db.SaveChangesAsync(ct);
    }

    public async Task<AgentPoolDetailDto> ReplaceMembersAsync(ReplaceAgentPoolMembersCommand command, CancellationToken ct)
    {
        await access.RequireWriterAsync(ct);
        if (command.Members is null) throw AgentInstanceException.Invalid();

        var desired = new Dictionary<Guid, int>(command.Members.Count);
        foreach (var entry in command.Members)
        {
            if (entry is null || entry.AgentInstanceId == Guid.Empty) throw AgentInstanceException.Invalid();
            var weight = entry.Weight ?? DefaultWeight;
            if (weight is < MinWeight or > MaxWeight) throw AgentInstanceException.Invalid();
            if (!desired.TryAdd(entry.AgentInstanceId, weight)) throw AgentInstanceException.Invalid();
        }

        var teamId = access.TeamId;
        var pool = await LockPoolAsync(teamId, command.Id, forDelete: false, ct)
            ?? throw AgentInstanceException.Missing();
        if (pool.Version != command.Version) throw AgentInstanceException.VersionConflict();

        if (desired.Count > 0)
        {
            var desiredIds = desired.Keys.ToArray();
            var instances = await db.AgentInstance.AsNoTracking()
                .Where(i => i.TeamId == teamId && desiredIds.Contains(i.Id))
                .Select(i => new { i.Id, i.LifecycleStatus })
                .ToListAsync(ct);
            if (instances.Count != desiredIds.Length) throw AgentInstanceException.Missing();
            if (instances.Any(i => i.LifecycleStatus == "Revoked"))
                throw AgentInstanceException.Conflict("已撤销的执行端不能加入执行端池。");
        }

        var existing = await db.AgentPoolMember
            .Where(m => m.TeamId == teamId && m.PoolId == pool.Id)
            .ToListAsync(ct);
        var now = clock.GetUtcNow();
        var actorId = access.UserId;

        foreach (var row in existing)
        {
            if (!desired.Remove(row.AgentInstanceId, out var weight))
            {
                db.AgentPoolMember.Remove(row);
            }
            else if (row.Weight != weight)
            {
                row.Weight = weight;
            }
        }

        foreach (var (instanceId, weight) in desired)
        {
            db.AgentPoolMember.Add(new AgentPoolMember
            {
                TeamId = teamId,
                PoolId = pool.Id,
                AgentInstanceId = instanceId,
                Weight = weight,
                AddedBy = actorId,
                CreatedDate = now,
            });
        }

        pool.Version++;
        await db.SaveChangesAsync(ct);
        return await GetAsync(pool.Id, ct);
    }

    private Task<AgentPool?> LockPoolAsync(Guid teamId, Guid id, bool forDelete, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("执行端池写入需要事务。");
        // DELETE 使用 FOR UPDATE 互斥外键 FOR KEY SHARE 检查，避免并发插入新的 Pool 派工。
        return forDelete
            ? db.AgentPool.FromSql($"SELECT * FROM agent_pool WHERE team_id = {teamId} AND id = {id} AND deleted_date IS NULL FOR UPDATE")
                .SingleOrDefaultAsync(ct)
            : db.AgentPool.FromSql($"SELECT * FROM agent_pool WHERE team_id = {teamId} AND id = {id} AND deleted_date IS NULL FOR NO KEY UPDATE")
                .SingleOrDefaultAsync(ct);
    }

    private async Task<LoadedMemberState> LoadMemberStateAsync(
        Guid teamId,
        IReadOnlyList<AgentPoolMember> members,
        bool includeLabels,
        Guid actor,
        bool isAdmin,
        CancellationToken ct)
    {
        if (members.Count == 0)
            return LoadedMemberState.Empty;

        var instanceIds = members.Select(m => m.AgentInstanceId).Distinct().ToArray();
        var instances = await db.AgentInstance.AsNoTracking()
            .Where(i => i.TeamId == teamId && instanceIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, ct);
        if (instances.Count == 0)
            return LoadedMemberState.Empty;

        var presentInstanceIds = instances.Keys.ToArray();
        var presence = await db.AgentInstancePresence.AsNoTracking()
            .Where(p => p.TeamId == teamId && presentInstanceIds.Contains(p.AgentInstanceId))
            .ToDictionaryAsync(p => p.AgentInstanceId, ct);

        var ownerIds = instances.Values
            .Where(i => i.OwnerUserId.HasValue)
            .Select(i => i.OwnerUserId!.Value)
            .Distinct()
            .ToArray();

        var activeWriterOwnerIds = ownerIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.TeamMembership.AsNoTracking()
                .Where(m => m.TeamId == teamId
                    && ownerIds.Contains(m.UserId)
                    && m.Team.DeletedDate == null
                    && !m.User.IsBot
                    && m.User.DeletedDate == null
                    && m.User.DeactivatedAt == null
                    && (m.Role == TeamRole.Member || m.Role == TeamRole.Admin || m.Role == TeamRole.Owner))
                .Select(m => m.UserId)
                .ToListAsync(ct)).ToHashSet();

        var ownerNames = includeLabels && ownerIds.Length > 0
            ? await db.User.AsNoTracking()
                .Where(u => ownerIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Name, ct)
            : new Dictionary<Guid, string>();

        var activeRunCounts = await boardDispatches.CountActiveDispatchesBatchAsync(teamId, presentInstanceIds, ct);

        ILookup<Guid, string>? labels = null;
        if (includeLabels)
        {
            var visibleIds = instances.Values
                .Where(i => isAdmin || i.OwnerUserId == actor)
                .Select(i => i.Id)
                .ToArray();
            labels = visibleIds.Length == 0
                ? Enumerable.Empty<(Guid Id, string Key)>().ToLookup(x => x.Id, x => x.Key)
                : (await db.AgentInstanceLabel.AsNoTracking()
                    .Where(l => l.TeamId == teamId && visibleIds.Contains(l.AgentInstanceId))
                    .OrderBy(l => l.LabelKey)
                    .Select(l => new { l.AgentInstanceId, l.LabelKey })
                    .ToListAsync(ct))
                    .ToLookup(l => l.AgentInstanceId, l => l.LabelKey);
        }

        return new LoadedMemberState(instances, presence, activeWriterOwnerIds, ownerNames, activeRunCounts, labels);
    }

    private (int MemberCount, int EffectiveCount, int OnlineAutoCount, int TotalSlots, int ActiveRunCount) CountEligibility(
        IEnumerable<AgentPoolMember> members,
        LoadedMemberState state,
        DateTimeOffset now)
    {
        var memberCount = 0;
        var effectiveCount = 0;
        var onlineAutoCount = 0;
        var totalSlots = 0;
        var activeRunCount = 0;
        foreach (var member in members)
        {
            if (!state.Instances.TryGetValue(member.AgentInstanceId, out var instance)) continue;
            memberCount++;
            var ownerActive = instance.OwnerUserId is { } ownerId && state.ActiveWriterOwnerIds.Contains(ownerId);
            if (ResolveIneligibleReason(instance, ownerActive) is not null) continue;
            effectiveCount++;
            totalSlots += instance.MaxConcurrentRuns;
            activeRunCount += state.ActiveRunCounts.GetValueOrDefault(instance.Id);
            var lastSeenAt = state.Presence.TryGetValue(instance.Id, out var presence) ? presence.LastSeenAt : (DateTimeOffset?)null;
            if (instance.AutoAcceptEnabled
                && AgentInstancePresencePolicy.ConnectionStatus(lastSeenAt, now, presencePolicy.Threshold) == "Online")
                onlineAutoCount++;
        }
        return (memberCount, effectiveCount, onlineAutoCount, totalSlots, activeRunCount);
    }

    private static string? ResolveIneligibleReason(AgentInstance instance, bool ownerIsActiveWriter)
    {
        if (instance.LifecycleStatus == "Paused") return "Paused";
        if (instance.LifecycleStatus != "Active") return instance.LifecycleStatus;
        if (instance.DispatchScope != AgentInstanceDispatchScopes.TeamPool) return "PoolScopeDisabled";
        if (!ownerIsActiveWriter) return "OwnerInactive";
        return null;
    }

    private static string NormalizeName(string? value)
    {
        var normalized = AgentInstanceProfileMetadata.NormalizeOptionalText(value, MaxNameLength);
        return normalized ?? throw AgentInstanceException.Invalid();
    }

    private static string NormalizeSlug(string? value)
    {
        if (value is null || value.Contains('\0')) throw AgentInstanceException.Invalid();
        var trimmed = value.Trim();
        if (!SlugPattern().IsMatch(trimmed)) throw AgentInstanceException.Invalid();
        return trimmed;
    }

    private static string? NormalizeDescription(string? value) =>
        AgentInstanceProfileMetadata.NormalizeOptionalText(value, MaxDescriptionLength);

    private static string NormalizeRoutingStrategy(string? value)
    {
        if (value is null) return AgentPoolRoutingStrategies.LeastBusy;
        if (value.Contains('\0')) throw AgentInstanceException.Invalid();
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return AgentPoolRoutingStrategies.LeastBusy;
        if (!AgentPoolRoutingStrategies.IsDefined(trimmed)) throw AgentInstanceException.Invalid();
        return trimmed;
    }

    private static BoardDispatchSelector NormalizeSelector(string routingStrategy, BoardDispatchSelector? selector)
    {
        var normalized = BoardDispatchSelector.NormalizeAndValidate(
            new BoardDispatchSelector { Strategy = routingStrategy },
            selector,
            out var error);
        if (error is not null || normalized is null) throw AgentInstanceException.Invalid();
        return normalized;
    }

    private sealed record LoadedMemberState(
        IReadOnlyDictionary<Guid, AgentInstance> Instances,
        IReadOnlyDictionary<Guid, AgentInstancePresence> Presence,
        IReadOnlySet<Guid> ActiveWriterOwnerIds,
        IReadOnlyDictionary<Guid, string> OwnerNames,
        IReadOnlyDictionary<Guid, int> ActiveRunCounts,
        ILookup<Guid, string>? Labels)
    {
        public static readonly LoadedMemberState Empty = new(
            new Dictionary<Guid, AgentInstance>(),
            new Dictionary<Guid, AgentInstancePresence>(),
            new HashSet<Guid>(),
            new Dictionary<Guid, string>(),
            new Dictionary<Guid, int>(),
            Enumerable.Empty<(Guid Id, string Key)>().ToLookup(x => x.Id, x => x.Key));
    }
}
