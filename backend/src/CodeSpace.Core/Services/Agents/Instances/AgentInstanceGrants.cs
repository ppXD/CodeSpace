using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Agents.Instances;

public sealed class AgentInstanceGrants(CodeSpaceDbContext db, AgentInstanceAccess access, TimeProvider clock) : IScopedDependency
{
    public async Task ReplaceGrantsAsync(AgentInstance item, IReadOnlyList<Guid> repositoryIds, CancellationToken ct)
    {
        if (item.TeamId != access.TeamId || item.OwnerUserId != access.UserId) throw AgentInstanceException.Denied();
        if (repositoryIds == null || repositoryIds.Contains(Guid.Empty)) throw AgentInstanceException.Invalid();
        var ids = repositoryIds.Distinct().ToArray();
        if (await db.Repository.CountAsync(r => r.TeamId == item.TeamId && r.DeletedDate == null
            && r.Status == RepositoryStatus.Active && ids.Contains(r.Id), ct) != ids.Length) throw AgentInstanceException.Missing();
        var existing = await db.AgentInstanceRepositoryGrant.Where(g => g.TeamId == item.TeamId && g.AgentInstanceId == item.Id)
            .ToDictionaryAsync(g => g.RepositoryId, ct);
        var now = clock.GetUtcNow();
        foreach (var id in ids)
        {
            if (!existing.Remove(id, out var grant))
            {
                grant = new AgentInstanceRepositoryGrant { TeamId = item.TeamId, AgentInstanceId = item.Id, RepositoryId = id };
                db.AgentInstanceRepositoryGrant.Add(grant);
            }
            else if (grant.RevokedAt == null) continue;
            grant.GrantedAt = now;
            grant.GrantedByUserId = access.UserId;
            grant.RevokedAt = null;
        }
        foreach (var grant in existing.Values) grant.RevokedAt ??= now;
    }
}
