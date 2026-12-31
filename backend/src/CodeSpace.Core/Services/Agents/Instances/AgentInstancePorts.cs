using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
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

public sealed class AgentInstancePorts(CodeSpaceDbContext db, TimeProvider clock, AgentInstanceTrialStore trials,
    BoardDispatchLifecycleService boardDispatches)
    : IScopedDependency, IAgentInstanceAuthVerifier, IAgentInstanceEligibilityReader, IAgentInstancePresenceRecorder
{
    private IQueryable<TeamMembership> Writers => db.TeamMembership.Where(m => m.Team.DeletedDate == null
        && (m.Role == TeamRole.Member || m.Role == TeamRole.Admin || m.Role == TeamRole.Owner)
        && m.User.DeactivatedAt == null && m.User.DeletedDate == null && !m.User.IsBot);

    public async Task<AuthenticatedAgentInstance?> VerifyTokenAsync(string rawToken, CancellationToken cancellationToken)
    {
        if (rawToken is not { Length: 67 } || !rawToken.StartsWith("ai_", StringComparison.Ordinal)) return null;
        var digest = AgentInstanceCredentials.Digest(rawToken);
        var now = clock.GetUtcNow();
        return await (from c in db.AgentInstanceCredential.AsNoTracking()
            join i in db.AgentInstance on new { c.TeamId, Id = c.AgentInstanceId } equals new { i.TeamId, i.Id }
            join m in Writers on new { i.TeamId, i.OwnerUserId } equals new { m.TeamId, OwnerUserId = (Guid?)m.UserId }
            where c.TokenDigest == digest && c.RevokedAt == null && c.IssuedAt <= now && c.ExpiresAt > now
                && i.AgentHostType == AgentHostTypes.Client && i.LifecycleStatus != "Revoked"
            select new AuthenticatedAgentInstance(i.Id, i.TeamId, m.UserId, i.AgentHostType, i.Harness, i.DriverKey,
                i.Os!, i.Model, i.LifecycleStatus, i.AutoAcceptEnabled)).SingleOrDefaultAsync(cancellationToken);
    }

    public Task RecordHeartbeatAsync(AgentInstanceHeartbeatRecord record, CancellationToken cancellationToken)
    {
        if (!AgentInstanceProfileMetadata.TryNormalizeDeviceLabel(record.DeviceLabel, out var deviceLabel))
            throw AgentInstanceException.Invalid();
        if (!AgentInstanceProfileMetadata.TryNormalizeMappedRepositoryIds(record.MappedRepositoryIds, out var mappedRepositoryIds))
            throw AgentInstanceException.Invalid();
        var receivedAt = record.ReceivedAt.ToUniversalTime();
        var reportedCapabilitiesJson = mappedRepositoryIds is null
            ? null
            : AgentInstanceProfileMetadata.SerializeReportedCapabilities(mappedRepositoryIds, receivedAt);
        return db.Database.ExecuteSqlInterpolatedAsync($$"""
            INSERT INTO agent_instance_presence (team_id, agent_instance_id, last_seen_at, device_label, reported_capabilities_jsonb)
            SELECT team_id, id, {{receivedAt}}, {{deviceLabel}}, COALESCE(CAST({{reportedCapabilitiesJson}} AS jsonb), '{}'::jsonb)
            FROM agent_instance
            WHERE team_id = {{record.TeamId}} AND id = {{record.AgentInstanceId}} AND lifecycle_status <> 'Revoked'
              AND EXISTS (SELECT 1 FROM team WHERE id = {{record.TeamId}} AND deleted_date IS NULL)
            FOR SHARE
            ON CONFLICT (agent_instance_id) DO UPDATE
              SET last_seen_at = EXCLUDED.last_seen_at,
                  device_label = COALESCE(EXCLUDED.device_label, agent_instance_presence.device_label),
                  reported_capabilities_jsonb = CASE
                    WHEN CAST({{reportedCapabilitiesJson}} AS jsonb) IS NULL THEN agent_instance_presence.reported_capabilities_jsonb
                    ELSE CAST({{reportedCapabilitiesJson}} AS jsonb)
                  END
            WHERE agent_instance_presence.team_id = EXCLUDED.team_id
              AND (
                agent_instance_presence.last_seen_at < EXCLUDED.last_seen_at
                OR (
                  agent_instance_presence.last_seen_at = EXCLUDED.last_seen_at
                  AND (
                    (EXCLUDED.device_label IS NOT NULL
                      AND agent_instance_presence.device_label IS DISTINCT FROM EXCLUDED.device_label)
                    OR (CAST({{reportedCapabilitiesJson}} AS jsonb) IS NOT NULL
                      AND agent_instance_presence.reported_capabilities_jsonb IS DISTINCT FROM CAST({{reportedCapabilitiesJson}} AS jsonb))
                  )
                )
              )
            """, cancellationToken);
    }

    public async Task<AgentInstanceEligibilityResult> CheckAsync(AgentInstanceEligibilityQuery query,
        CancellationToken cancellationToken)
    {
        var resolution = await trials.ResolveClaimAsync(query, cancellationToken);
        if (resolution.Kind == TrialClaimResolutionKind.Rejected)
            return new(null, resolution.Error ?? "Ineligible");
        if (resolution.Kind == TrialClaimResolutionKind.Miss)
            return await boardDispatches.CheckClaimAsync(query, cancellationToken);

        var trial = resolution.Trial!;
        var instance = resolution.Instance!;

        var task = new AgentTask
        {
            Goal = trial.Prompt,
            DisplayTitle = "执行端试运行",
            RepositoryId = null,
            Harness = instance.Harness,
            AgentHostType = instance.AgentHostType,
            Model = instance.Model
        };
        return new(new DispatchAssignment(AgentDispatchSourceKinds.Trial, trial.ExecutionRequestId, null, null, task, trial.ExpiresAt));
    }
}
