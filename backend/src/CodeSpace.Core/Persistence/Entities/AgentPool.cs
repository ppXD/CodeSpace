using CodeSpace.Messages.Agents;

namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentPool : IEntity<Guid>, IAuditable
{
    public Guid Id { get; set; }
    public Guid TeamId { get; set; }
    public required string Name { get; set; }
    public required string Slug { get; set; }
    public string? Description { get; set; }
    public string RoutingStrategy { get; set; } = AgentPoolRoutingStrategies.LeastBusy;
    public string DefaultSelectorJson { get; set; } = "{}";
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedDate { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public Guid LastModifiedBy { get; set; }
    public DateTimeOffset? DeletedDate { get; set; }
}
