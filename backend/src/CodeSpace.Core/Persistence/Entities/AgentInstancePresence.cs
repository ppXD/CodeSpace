namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentInstancePresence
{
    public Guid TeamId { get; set; }
    public Guid AgentInstanceId { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public int ProtocolVersion { get; set; } = 1;
    public string? ClientVersion { get; set; }
    public string? DeviceLabel { get; set; }
    public string ReportedCapabilitiesJson { get; set; } = "{}";
}
