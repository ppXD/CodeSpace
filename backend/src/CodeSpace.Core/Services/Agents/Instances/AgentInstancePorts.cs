using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CodeSpace.Core.Services.Agents.Instances;

public sealed class AgentInstancePresencePolicy(IConfiguration configuration) : IScopedDependency
{
    public TimeSpan Threshold { get; } = configuration.GetValue("AgentInstances:OfflineThreshold", AgentRunLiveness.LeaseDuration);

    public static string ConnectionStatus(DateTimeOffset? lastSeenAt, DateTimeOffset now, TimeSpan threshold) =>
        lastSeenAt == null ? "NeverConnected" : now - lastSeenAt.Value > threshold ? "Offline" : "Online";
}

public sealed record AgentInstanceAssignment(Guid TargetId, Guid OwnerId, Guid RepositoryId,
    IReadOnlyList<string> Labels, DispatchAssignment Assignment, Guid? QueuedRunId = null);

public interface IAgentInstanceAssignmentReader
{
    Task<AgentInstanceAssignment?> ReadAsync(Guid teamId, Guid executionRequestId, CancellationToken ct);
}

public sealed class AgentInstancePorts(CodeSpaceDbContext db, TimeProvider clock, IAgentInstanceAssignmentReader reader)
    : IScopedDependency, IAgentInstanceAuthVerifier, IAgentInstanceEligibilityReader, IAgentInstancePresenceRecorder
{
    private IQueryable<Guid> Writers(Guid team) => db.TeamMembership.Where(m => m.TeamId == team
        && (m.Role == TeamRole.Member || m.Role == TeamRole.Admin || m.Role == TeamRole.Owner)
        && m.User.DeactivatedAt == null && m.User.DeletedDate == null && !m.User.IsBot).Select(m => m.UserId);

    public async Task<AuthenticatedAgentInstance?> VerifyTokenAsync(string rawToken, CancellationToken cancellationToken)
    {
        if (rawToken is not { Length: 67 } || !rawToken.StartsWith("ai_", StringComparison.Ordinal)) return null;
        var digest = AgentInstanceCredentials.Digest(rawToken);
        var now = clock.GetUtcNow();
        return await (from c in db.AgentInstanceCredential.AsNoTracking()
            join i in db.AgentInstance on new { c.TeamId, Id = c.AgentInstanceId } equals new { i.TeamId, i.Id }
            join m in db.TeamMembership on new { i.TeamId, i.OwnerUserId } equals new { m.TeamId, OwnerUserId = (Guid?)m.UserId }
            where c.TokenDigest == digest && c.RevokedAt == null && c.IssuedAt <= now && c.ExpiresAt > now
                && i.AgentHostType == AgentHostTypes.Client && i.LifecycleStatus != "Revoked"
                && (m.Role == TeamRole.Member || m.Role == TeamRole.Admin || m.Role == TeamRole.Owner)
                && !m.User.IsBot && m.User.DeletedDate == null && m.User.DeactivatedAt == null
            select new AuthenticatedAgentInstance(i.Id, i.TeamId, m.UserId, i.AgentHostType, i.Harness, i.DriverKey,
                i.Os!, i.Model, i.LifecycleStatus, i.AutoAcceptEnabled)).SingleOrDefaultAsync(cancellationToken);
    }

    public Task RecordHeartbeatAsync(AgentInstanceHeartbeatRecord record, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO agent_instance_presence (team_id, agent_instance_id, last_seen_at)
            SELECT team_id, id, {record.ReceivedAt.ToUniversalTime()} FROM agent_instance
            WHERE team_id = {record.TeamId} AND id = {record.AgentInstanceId} AND lifecycle_status <> 'Revoked'
            FOR SHARE
            ON CONFLICT (agent_instance_id) DO UPDATE SET last_seen_at = EXCLUDED.last_seen_at
            WHERE agent_instance_presence.team_id = EXCLUDED.team_id
              AND agent_instance_presence.last_seen_at < EXCLUDED.last_seen_at
            """, cancellationToken);

    public async Task<AgentInstanceEligibilityResult> CheckAsync(AgentInstanceEligibilityQuery query, CancellationToken cancellationToken)
    {
        var a = query.Instance;
        var deny = new AgentInstanceEligibilityResult(null, "Ineligible");
        if (!a.CanClaim || query.Mode is not (AgentClaimModes.Auto or AgentClaimModes.Manual)) return deny;
        var item = await AgentInstanceAccess.LockAsync(db, a.TeamId, a.AgentInstanceId, cancellationToken);
        if (item == null || item.OwnerUserId != a.OwnerUserId || item.LifecycleStatus != "Active"
            || item.Harness != a.Harness || item.AgentHostType != a.AgentHostType || item.DriverKey != a.DriverKey
            || (query.Mode == AgentClaimModes.Auto && !item.AutoAcceptEnabled)
            || !await Writers(a.TeamId).ContainsAsync(a.OwnerUserId, cancellationToken)) return deny;
        var source = await reader.ReadAsync(a.TeamId, query.ExecutionRequestId, cancellationToken);
        if (source == null || source.TargetId != item.Id || source.OwnerId != a.OwnerUserId
            || source.Assignment.Task.RepositoryId != source.RepositoryId || source.Assignment.DispatchDeadlineAt <= clock.GetUtcNow()
            || !await db.AgentInstanceRepositoryGrant.AnyAsync(g => g.TeamId == a.TeamId && g.AgentInstanceId == item.Id
                && g.RepositoryId == source.RepositoryId && g.RevokedAt == null && db.Repository.Any(r => r.Id == g.RepositoryId
                    && r.TeamId == g.TeamId && r.DeletedDate == null && r.Status == RepositoryStatus.Active), cancellationToken)) return deny;
        if (source.Labels.Count != 0)
        {
            var labels = await db.AgentInstanceLabel.Where(l => l.TeamId == a.TeamId && l.AgentInstanceId == item.Id)
                .Select(l => l.LabelKey).ToListAsync(cancellationToken);
            if (source.Labels.Except(labels, StringComparer.Ordinal).Any()) return deny;
        }
        return new(source.Assignment) { QueuedRunId = source.QueuedRunId };
    }
}
