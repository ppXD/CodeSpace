namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentPoolMember
{
    public Guid TeamId { get; set; }
    public Guid PoolId { get; set; }
    public Guid AgentInstanceId { get; set; }
    public int Weight { get; set; } = 100;
    public Guid AddedBy { get; set; }
    public DateTimeOffset CreatedDate { get; set; }
}
