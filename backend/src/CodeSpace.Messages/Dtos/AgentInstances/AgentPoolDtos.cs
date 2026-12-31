using System.Text.Json.Serialization;
using CodeSpace.Messages.Agents;

namespace CodeSpace.Messages.Dtos.AgentInstances;

public sealed record AgentPoolSummaryDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Slug { get; init; }
    public string? Description { get; init; }
    public required string RoutingStrategy { get; init; }
    public BoardDispatchSelector? DefaultSelector { get; init; }
    public required int MemberCount { get; init; }
    public required int EffectiveMemberCount { get; init; }
    public required int OnlineAutoMemberCount { get; init; }
    public int TotalSlots { get; init; }
    public int ActiveRunCount { get; init; }
    public required long Version { get; init; }
    public required DateTimeOffset CreatedDate { get; init; }
    public required DateTimeOffset LastModifiedDate { get; init; }
}

public sealed record AgentPoolMemberDto
{
    public required Guid AgentInstanceId { get; init; }
    public required string DisplayName { get; init; }
    public required string AgentHostType { get; init; }
    public required string Harness { get; init; }
    public string? Model { get; init; }
    public required string LifecycleStatus { get; init; }
    public required bool AutoAcceptEnabled { get; init; }
    public required string DispatchScope { get; init; }
    public required string ConnectionStatus { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
    public required int MaxConcurrentRuns { get; init; }
    public required int ActiveRunCount { get; init; }
    public required int Weight { get; init; }
    public required bool EffectiveInPool { get; init; }
    public required bool AutoDispatchEligible { get; init; }
    public string? IneligibleReason { get; init; }

    // 未授权时省略集合；空数组表示有权查看且没有标签。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Labels { get; init; }

    public Guid? OwnerUserId { get; init; }
    public string? OwnerName { get; init; }
    public required DateTimeOffset AddedAt { get; init; }
}

public sealed record AgentPoolDetailDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Slug { get; init; }
    public string? Description { get; init; }
    public required string RoutingStrategy { get; init; }
    public BoardDispatchSelector? DefaultSelector { get; init; }
    public required int MemberCount { get; init; }
    public required int EffectiveMemberCount { get; init; }
    public required int OnlineAutoMemberCount { get; init; }
    public required long Version { get; init; }
    public required DateTimeOffset CreatedDate { get; init; }
    public required DateTimeOffset LastModifiedDate { get; init; }
    public IReadOnlyList<AgentPoolMemberDto> Members { get; init; } = [];
}

public sealed record AgentPoolMemberInput(Guid AgentInstanceId, int? Weight = null);
