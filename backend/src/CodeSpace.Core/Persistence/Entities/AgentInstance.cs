using CodeSpace.Messages.Agents;

namespace CodeSpace.Core.Persistence.Entities;

public sealed class AgentInstance : IEntity<Guid>, IAuditable
{
    public Guid Id { get; set; }
    public Guid TeamId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public string? HostDeviceKey { get; set; }
    public required string AgentHostType { get; set; }
    public string? Os { get; set; }
    public required string Harness { get; set; }
    public string? Model { get; set; }
    public required string DriverKey { get; set; }
    public string? HostAppId { get; set; }
    public string? HostAppName { get; set; }
    public required string BindingKey { get; set; }
    public string LifecycleStatus { get; set; } = "Active";
    public string? PauseReason { get; set; }
    public bool AutoAcceptEnabled { get; set; }
    public bool RequireLabelMatch { get; set; }
    public int MaxConcurrentRuns { get; set; } = 1;
    public string DispatchScope { get; set; } = AgentInstanceDispatchScopes.OwnerAssignedOnly;
    public string SourceOrigin { get; set; } = AgentInstanceSourceOrigins.Manual;
    public string ProfileSummaryJson { get; set; } = "{}";
    public string DriverConfigJson { get; set; } = "{}";
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedDate { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public Guid LastModifiedBy { get; set; }
}
