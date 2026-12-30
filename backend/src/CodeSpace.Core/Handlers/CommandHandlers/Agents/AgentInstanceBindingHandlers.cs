using System.Text.RegularExpressions;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CodeSpace.Core.Handlers.CommandHandlers.Agents;

public sealed partial class RegisterAgentInstanceCommandHandler(CodeSpaceDbContext db, AgentInstanceAccess access,
    AgentInstanceCredentials credentials, AgentInstanceGrants grants) : IRequestHandler<RegisterAgentInstanceCommand, AgentInstanceBindingResult>
{
    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    internal static (string Harness, string DriverKey) ResolveHarnessAndDriver(string? rawHarness, string? rawDriverKey)
    {
        var harness = NormalizeIdentifier(rawHarness);
        var driver = rawDriverKey is null
            ? harness switch
            {
                "codex-cli" => "codex",
                "metis-work" => "metis-host",
                _ => harness
            }
            : NormalizeIdentifier(rawDriverKey);
        return (harness, driver);
    }

    private static string NormalizeIdentifier(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 64 || !IdentifierPattern().IsMatch(trimmed))
            throw AgentInstanceException.Invalid();
        return trimmed;
    }

    public async Task<AgentInstanceBindingResult> Handle(RegisterAgentInstanceCommand r, CancellationToken ct)
    {
        await access.RequireWriterAsync(ct);
        if (string.IsNullOrWhiteSpace(r.HostAppId) || r.HostAppId.Length > 128 || string.IsNullOrWhiteSpace(r.HostAppName)
            || r.HostAppName.Length > 128 || string.IsNullOrWhiteSpace(r.BindingKey) || r.BindingKey.Length > 512
            || r.Model?.Length > 128 || r.Os is not ("linux" or "macos" or "windows")) throw AgentInstanceException.Invalid();
        var (harness, driver) = ResolveHarnessAndDriver(r.Harness, r.DriverKey);
        var maxConcurrentRuns = r.MaxConcurrentRuns ?? 1;
        if (maxConcurrentRuns is < AgentInstanceProfileMetadata.MinMaxConcurrentRuns or > AgentInstanceProfileMetadata.MaxMaxConcurrentRuns)
            throw AgentInstanceException.Invalid();
        var sourceOrigin = r.SourceOrigin is null ? AgentInstanceSourceOrigins.Manual : r.SourceOrigin.Trim();
        if (!AgentInstanceSourceOrigins.IsDefined(sourceOrigin))
            throw AgentInstanceException.Invalid();
        var displayName = AgentInstanceProfileMetadata.NormalizeDisplayName(r.DisplayName);
        var description = AgentInstanceProfileMetadata.NormalizeDescription(r.Description);
        var hostDeviceKey = AgentInstanceProfileMetadata.NormalizeHostDeviceKey(r.HostDeviceKey);
        var profileSummaryJson = AgentInstanceProfileMetadata.SerializeSummary(r.CapabilitiesSummary);
        var team = access.TeamId;
        var owner = access.UserId;
        var host = r.HostAppId.Trim();
        var key = r.BindingKey.Trim();
        Task<AgentInstance?> Existing() => db.AgentInstance.AsNoTracking().SingleOrDefaultAsync(i => i.TeamId == team
            && i.OwnerUserId == owner && i.AgentHostType == AgentHostTypes.Client && i.HostAppId == host
            && i.BindingKey == key && i.LifecycleStatus != "Revoked", ct);
        if (await Existing() is { } existing) return AgentInstanceBindingResult.Existing(existing.Id, existing.LifecycleStatus);
        var item = new AgentInstance
        {
            Id = Guid.NewGuid(), TeamId = team, OwnerUserId = owner, HostAppId = host, HostAppName = r.HostAppName.Trim(),
            DisplayName = displayName, Description = description, HostDeviceKey = hostDeviceKey,
            AgentHostType = AgentHostTypes.Client, BindingKey = key, Os = r.Os, Harness = harness, DriverKey = driver,
            Model = r.Model, AutoAcceptEnabled = r.AutoAcceptEnabled,
            RequireLabelMatch = r.RequireLabelMatch, MaxConcurrentRuns = maxConcurrentRuns,
            DispatchScope = AgentInstanceDispatchScopes.OwnerAssignedOnly, SourceOrigin = sourceOrigin,
            ProfileSummaryJson = profileSummaryJson
        };
        db.AgentInstance.Add(item);
        try
        {
            // 先争用绑定唯一键。EF 在当前命令事务中为 SaveChanges 自动创建保存点。
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_agent_instance_client_binding" })
        {
            db.Entry(item).State = EntityState.Detached;
            var winner = await Existing() ?? throw AgentInstanceException.Conflict();
            return AgentInstanceBindingResult.Existing(winner.Id, winner.LifecycleStatus);
        }
        await grants.ReplaceGrantsAsync(item, r.RepositoryIds, ct);
        return AgentInstanceBindingResult.Issued(item.Id, item.LifecycleStatus, await credentials.IssueAsync(item, ct));
    }
}

public sealed class RotateAgentInstanceCredentialCommandHandler(CodeSpaceDbContext db, AgentInstanceAccess access,
    AgentInstanceCredentials credentials) : IRequestHandler<RotateAgentInstanceCredentialCommand, AgentInstanceBindingResult>
{
    public async Task<AgentInstanceBindingResult> Handle(RotateAgentInstanceCredentialCommand r, CancellationToken ct)
    {
        var item = await access.RequireOwnedAsync(r.Id, ct);
        AgentInstanceAccess.EnsureMutable(item, r.Version);
        if (await db.AgentRunDispatch.AnyAsync(d => d.TeamId == item.TeamId && d.AgentInstanceId == item.Id
            && d.DispatchState != AgentDispatchStates.Settled, ct)) throw AgentInstanceException.Conflict("请等待在途任务结束后再轮换凭据。");
        await credentials.RevokeAsync(item, ct);
        item.Version++;
        return AgentInstanceBindingResult.Rotated(item.Id, item.LifecycleStatus, await credentials.IssueAsync(item, ct));
    }
}
