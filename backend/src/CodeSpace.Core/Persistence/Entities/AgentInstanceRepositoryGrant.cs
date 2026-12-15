namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentInstanceRepositoryGrant
{
    public Guid TeamId { get; set; }
    public Guid AgentInstanceId { get; set; }
    public Guid RepositoryId { get; set; }
    public Guid GrantedByUserId { get; set; }
    public DateTimeOffset GrantedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
