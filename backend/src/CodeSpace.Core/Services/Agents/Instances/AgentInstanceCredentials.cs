using System.Security.Cryptography;
using System.Text;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CodeSpace.Core.Services.Agents.Instances;

public sealed class AgentInstanceCredentials(CodeSpaceDbContext db, TimeProvider clock, IConfiguration config) : IScopedDependency
{
    internal static byte[] Digest(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public async Task<string> IssueAsync(AgentInstance item, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null || item.LifecycleStatus == "Revoked") throw AgentInstanceException.Conflict();
        var now = clock.GetUtcNow();
        var token = "ai_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        db.AgentInstanceCredential.Add(new AgentInstanceCredential
        {
            Id = Guid.NewGuid(), AgentInstanceId = item.Id, TeamId = item.TeamId, TokenDigest = Digest(token),
            IssuedAt = now, ExpiresAt = now.AddDays(config.GetValue("AgentInstances:CredentialDays", 90))
        });
        await db.SaveChangesAsync(ct);
        return token;
    }

    public Task RevokeAsync(AgentInstance item, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.AgentInstanceCredential.Where(c => c.TeamId == item.TeamId && c.AgentInstanceId == item.Id && c.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAt, now), ct);
    }
}
