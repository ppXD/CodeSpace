namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentInstanceLabel
{
    public Guid TeamId { get; set; }
    public Guid AgentInstanceId { get; set; }
    public required string LabelKey { get; set; }
}
