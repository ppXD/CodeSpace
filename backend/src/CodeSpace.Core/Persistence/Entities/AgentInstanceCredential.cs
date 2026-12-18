namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentInstanceCredential : IEntity<Guid>
{
    public Guid Id { get; set; }
    public Guid TeamId { get; set; }
    public Guid AgentInstanceId { get; set; }
    public required byte[] TokenDigest { get; set; }
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
