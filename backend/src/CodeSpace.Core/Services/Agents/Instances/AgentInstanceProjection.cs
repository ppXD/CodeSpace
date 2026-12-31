using System.Globalization;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Queries.Agents;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Agents.Instances;

internal static class InstanceCursor
{
    public const int Size = 50;
    public static string Format(DateTimeOffset time, Guid id) => FormattableString.Invariant($"{time.UtcTicks}.{id:N}");
    public static (DateTimeOffset Time, Guid Id) Parse(string value)
    {
        var parts = value.Split('.');
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTimeOffset.MaxValue.Ticks || !Guid.TryParseExact(parts[1], "N", out var id)) throw AgentInstanceException.Invalid();
        return (new DateTimeOffset(ticks, TimeSpan.Zero), id);
    }
}

public sealed class AgentInstanceProjection(CodeSpaceDbContext db, AgentInstanceAccess access,
    TimeProvider clock, AgentInstancePresencePolicy policy) : IScopedDependency
{
    public async Task<AgentInstanceDto> GetAsync(Guid id, CancellationToken ct) =>
        (await PageAsync(new(), id, ct)).Items.SingleOrDefault() ?? throw AgentInstanceException.Missing();

    public async Task<AgentInstancePage<AgentInstanceDto>> PageAsync(ListAgentInstancesQuery filter, Guid? id, CancellationToken ct)
    {
        var role = await access.RoleAsync(ct);
        var team = access.TeamId;
        var actor = access.UserId;
        var admin = role is TeamRole.Owner or TeamRole.Admin;
        var threshold = clock.GetUtcNow() - policy.Threshold;
        var items = db.AgentInstance.AsNoTracking().Where(i => i.TeamId == team);
        if (id.HasValue) items = items.Where(i => i.Id == id);
        if (filter.AgentHostType != null) items = items.Where(i => i.AgentHostType == filter.AgentHostType);
        if (filter.Os != null) items = items.Where(i => i.Os == filter.Os);
        if (filter.Harness != null) items = items.Where(i => i.Harness == filter.Harness);
        if (filter.Cursor != null)
        {
            var (time, key) = InstanceCursor.Parse(filter.Cursor);
            items = items.Where(i => i.CreatedDate < time || i.CreatedDate == time && i.Id.CompareTo(key) > 0);
        }
        var activeDispatches = db.AgentRunDispatch.AsNoTracking()
            .Where(d => d.TeamId == team && d.LeaseGeneration > 0
                && (d.DispatchState == AgentDispatchStates.Leased
                    || d.DispatchState == AgentDispatchStates.StartGranted
                    || d.DispatchState == AgentDispatchStates.Started
                    || d.DispatchState == AgentDispatchStates.Uncertain));
        var query = from i in items
            join u in db.User on i.OwnerUserId equals (Guid?)u.Id into users
            from u in users.DefaultIfEmpty()
            join p in db.AgentInstancePresence.Where(p => p.TeamId == team) on i.Id equals p.AgentInstanceId into observations
            from p in observations.DefaultIfEmpty()
            let activeRunCount = activeDispatches.Count(d => d.AgentInstanceId == i.Id)
            let hasUncertainRun = activeDispatches.Any(d => d.AgentInstanceId == i.Id && d.DispatchState == AgentDispatchStates.Uncertain)
            select new
            {
                Item = i,
                OwnerName = u == null ? null : u.Name,
                Label = p == null ? null : p.DeviceLabel,
                Seen = p == null ? (DateTimeOffset?)null : p.LastSeenAt,
                ReportedCapabilitiesJson = admin || i.OwnerUserId == actor ? (p == null ? null : p.ReportedCapabilitiesJson) : null,
                Connection = p == null ? "NeverConnected" : p.LastSeenAt < threshold ? "Offline" : "Online",
                ActiveRunCount = activeRunCount,
                // 待领任务不占用租约，但结算前禁止轮换凭据。
                HasUnsettledDispatch = db.AgentRunDispatch.Any(pending => pending.TeamId == team
                    && pending.AgentInstanceId == i.Id && pending.DispatchState != AgentDispatchStates.Settled),
                Acceptance = i.LifecycleStatus != "Active" ? i.LifecycleStatus
                    : hasUncertainRun ? "Uncertain"
                    : activeRunCount >= i.MaxConcurrentRuns ? "Busy"
                    : i.AutoAcceptEnabled ? "Auto" : "Manual"
            };
        if (filter.ConnectionStatus != null) query = query.Where(x => x.Connection == filter.ConnectionStatus);
        if (filter.AcceptanceStatus != null) query = query.Where(x => x.Acceptance == filter.AcceptanceStatus);
        var page = await query.OrderByDescending(x => x.Item.CreatedDate).ThenBy(x => x.Item.Id).Take(InstanceCursor.Size + 1).ToListAsync(ct);
        var rows = page.Take(InstanceCursor.Size).ToArray();
        var visible = rows.Where(x => admin || x.Item.OwnerUserId == actor).Select(x => x.Item.Id).ToArray();
        var labels = visible.Length == 0 ? null : (await db.AgentInstanceLabel.AsNoTracking().Where(l => l.TeamId == team && visible.Contains(l.AgentInstanceId))
            .OrderBy(l => l.LabelKey).ToListAsync(ct)).ToLookup(l => l.AgentInstanceId, l => l.LabelKey);
        var grants = visible.Length == 0 ? null : (await db.AgentInstanceRepositoryGrant.AsNoTracking().Where(g => g.TeamId == team && g.RevokedAt == null
            && visible.Contains(g.AgentInstanceId) && db.Repository.Any(r => r.Id == g.RepositoryId && r.TeamId == team && r.DeletedDate == null))
            .OrderBy(g => g.RepositoryId).ToListAsync(ct)).ToLookup(g => g.AgentInstanceId, g => g.RepositoryId);
        var results = rows.Select(x => new AgentInstanceDto
        {
            Id = x.Item.Id,
            DisplayName = AgentInstanceProfileMetadata.ResolveDisplayName(
                x.Item.DisplayName, x.Item.AgentHostType, x.OwnerName, x.Item.HostAppName),
            Description = x.Item.Description, HostDeviceKey = x.Item.HostDeviceKey,
            DeviceLabel = x.Label ?? x.Item.Id.ToString("N")[^6..],
            AgentHostType = x.Item.AgentHostType, Os = x.Item.Os, Harness = x.Item.Harness, Model = x.Item.Model,
            LifecycleStatus = x.Item.LifecycleStatus, PauseReason = x.Item.PauseReason, AutoAcceptEnabled = x.Item.AutoAcceptEnabled,
            RequireLabelMatch = x.Item.RequireLabelMatch,
            MaxConcurrentRuns = x.Item.MaxConcurrentRuns,
            DispatchScope = x.Item.DispatchScope,
            SourceOrigin = x.Item.SourceOrigin,
            ActiveRunCount = x.ActiveRunCount,
            CapabilitiesSummary = AgentInstanceProfileMetadata.ParseSummary(x.Item.ProfileSummaryJson),
            ConnectionStatus = x.Connection, AcceptanceStatus = x.Acceptance, LastSeenAt = x.Seen, Version = x.Item.Version,
            Labels = visible.Contains(x.Item.Id) ? labels![x.Item.Id].ToArray() : null,
            RepositoryIds = visible.Contains(x.Item.Id) ? grants![x.Item.Id].ToArray() : null,
            MappedRepositoryIds = visible.Contains(x.Item.Id)
                ? AgentInstanceProfileMetadata.ParseMappedRepositoryIds(x.ReportedCapabilitiesJson) is { } mapped
                    ? mapped.Order().ToArray()
                    : null
                : null,
            AllowedActions = access.GetAllowedActions(x.Item, role, x.HasUnsettledDispatch)
        }).ToArray();
        return new(results, page.Count > rows.Length ? InstanceCursor.Format(rows[^1].Item.CreatedDate, rows[^1].Item.Id) : null);
    }
}
