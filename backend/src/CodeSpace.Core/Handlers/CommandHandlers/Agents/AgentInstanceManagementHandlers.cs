using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Handlers.CommandHandlers.Agents;

public sealed class AgentInstanceManagementHandlers(CodeSpaceDbContext db, AgentInstanceAccess access,
    AgentInstanceCredentials credentials, AgentInstanceGrants grants, AgentInstanceProjection projection) :
    IRequestHandler<ReplaceAgentInstanceLabelsCommand, AgentInstanceDto>,
    IRequestHandler<ReplaceAgentInstanceGrantsCommand, AgentInstanceDto>,
    IRequestHandler<ChangeAgentInstanceStateCommand, AgentInstanceDto>
{
    private async Task<AgentInstanceDto> SaveAsync(AgentInstance item, CancellationToken ct)
    {
        item.Version++;
        await db.SaveChangesAsync(ct);
        return await projection.GetAsync(item.Id, ct);
    }

    public async Task<AgentInstanceDto> Handle(ReplaceAgentInstanceLabelsCommand r, CancellationToken ct)
    {
        var item = await access.RequireOwnedAsync(r.Id, ct);
        AgentInstanceAccess.EnsureMutable(item, r.Version);
        if (r.Labels == null || r.Labels.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 128)) throw AgentInstanceException.Invalid();
        var desired = r.Labels.Select(s => s.Trim()).ToHashSet(StringComparer.Ordinal);
        var old = await db.AgentInstanceLabel.Where(l => l.TeamId == item.TeamId && l.AgentInstanceId == item.Id).ToListAsync(ct);
        foreach (var row in old) if (!desired.Remove(row.LabelKey)) db.AgentInstanceLabel.Remove(row);
        foreach (var key in desired) db.AgentInstanceLabel.Add(new AgentInstanceLabel
            { TeamId = item.TeamId, AgentInstanceId = item.Id, LabelKey = key });
        return await SaveAsync(item, ct);
    }

    public async Task<AgentInstanceDto> Handle(ReplaceAgentInstanceGrantsCommand r, CancellationToken ct)
    {
        var item = await access.RequireOwnedAsync(r.Id, ct);
        AgentInstanceAccess.EnsureMutable(item, r.Version);
        await grants.ReplaceGrantsAsync(item, r.RepositoryIds, ct);
        return await SaveAsync(item, ct);
    }

    public async Task<AgentInstanceDto> Handle(ChangeAgentInstanceStateCommand r, CancellationToken ct)
    {
        var item = await access.RequireOwnedAsync(r.Id, ct);
        var reason = r.PauseReason ?? "Manual";
        if (r.Action == "pause" && reason is not ("Manual" or "Logout")) throw AgentInstanceException.Invalid();
        var unchanged = r.Action switch
        {
            "pause" => item.LifecycleStatus == "Paused" && (reason == "Logout" || item.PauseReason == reason),
            "resume" => item.LifecycleStatus == "Active",
            "revoke" => item.LifecycleStatus == "Revoked",
            "settings" => item.LifecycleStatus != "Revoked" && item.AutoAcceptEnabled == r.AutoAcceptEnabled,
            _ => false
        };
        if (unchanged && r.Version > 0 && r.Version <= item.Version) return await projection.GetAsync(item.Id, ct);
        AgentInstanceAccess.EnsureMutable(item, r.Version);
        switch (r.Action)
        {
            case "pause":
                item.LifecycleStatus = "Paused";
                item.PauseReason = reason;
                break;
            case "resume":
                item.LifecycleStatus = "Active";
                item.PauseReason = null;
                break;
            case "revoke":
                item.LifecycleStatus = "Revoked";
                item.PauseReason = null;
                await credentials.RevokeAsync(item, ct);
                break;
            case "settings" when r.AutoAcceptEnabled.HasValue:
                item.AutoAcceptEnabled = r.AutoAcceptEnabled.Value;
                break;
            default: throw AgentInstanceException.Invalid();
        }
        return await SaveAsync(item, ct);
    }
}
