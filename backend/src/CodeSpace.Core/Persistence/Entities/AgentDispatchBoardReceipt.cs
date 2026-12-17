namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentDispatchBoardReceipt
{
    public Guid AgentRunId { get; set; }
    public long EventSeq { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public required string Outcome { get; set; }
}
