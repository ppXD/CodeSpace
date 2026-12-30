using System.Text.Json.Serialization;
using CodeSpace.Messages.Agents;

namespace CodeSpace.Messages.Dtos.AgentInstances;

public sealed record AgentInstanceCapabilitiesSummary
{
    public IReadOnlyList<string> SkillNames { get; init; } = [];
    public IReadOnlyList<string> McpServerNames { get; init; } = [];
}

public sealed record AgentInstanceDto
{
    public required Guid Id { get; init; }
    public required string DisplayName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostDeviceKey { get; init; }

    public string? DeviceLabel { get; init; }
    public required string AgentHostType { get; init; }
    public string? Os { get; init; }
    public required string Harness { get; init; }
    public string? Model { get; init; }
    public required string LifecycleStatus { get; init; }
    public string? PauseReason { get; init; }
    public required bool AutoAcceptEnabled { get; init; }
    public bool RequireLabelMatch { get; init; }
    public int MaxConcurrentRuns { get; init; } = 1;
    public string DispatchScope { get; init; } = AgentInstanceDispatchScopes.OwnerAssignedOnly;
    public string SourceOrigin { get; init; } = AgentInstanceSourceOrigins.Manual;
    public int ActiveRunCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentInstanceCapabilitiesSummary? CapabilitiesSummary { get; init; }

    public DateTimeOffset? LastSeenAt { get; init; }
    public required string ConnectionStatus { get; init; }
    public required string AcceptanceStatus { get; init; }

    // 未授权时省略集合；空数组表示有权查看且没有记录。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Labels { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? RepositoryIds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? MappedRepositoryIds { get; init; }

    public IReadOnlyList<string> AllowedActions { get; init; } = [];
    public required long Version { get; init; }
}
