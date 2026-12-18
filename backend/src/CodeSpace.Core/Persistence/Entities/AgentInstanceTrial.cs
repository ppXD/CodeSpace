namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentInstanceTrial
{
    public Guid ExecutionRequestId { get; init; }
    public Guid TeamId { get; init; }
    public Guid AgentInstanceId { get; init; }
    public required string Prompt { get; init; }
    public byte[]? RequestFingerprint { get; init; }
    public int PushCount { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
}
