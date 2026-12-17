namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentDispatchRequest
{
    public Guid ExecutionRequestId { get; set; }
    public Guid TeamId { get; set; }
    public required string SourceKind { get; set; }
    public Guid SourceId { get; set; }
    public Guid? BoardId { get; set; }
    public byte[]? RequestFingerprint { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
