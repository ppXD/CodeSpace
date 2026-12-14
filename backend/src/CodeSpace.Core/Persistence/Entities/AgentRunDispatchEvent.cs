namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentRunDispatchEvent
{
    public Guid AgentRunId { get; set; }
    public long EventSeq { get; set; }
    public required string EventKind { get; set; }
    public Guid? ReportId { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public required bool RequiresDelivery { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
}
