using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Mediation;

namespace CodeSpace.Messages.Commands.Agents;

public sealed record RegisterAgentInstanceCommand : ICommand<AgentInstanceBindingResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
    public required string HostAppId { get; init; }
    public required string HostAppName { get; init; }
    public required string BindingKey { get; init; }
    public required string Os { get; init; }
    public required string Harness { get; init; }
    public string? DriverKey { get; init; }
    public string? Model { get; init; }
    public string? DisplayName { get; init; }
    public string? Description { get; init; }
    public string? HostDeviceKey { get; init; }
    public bool RequireLabelMatch { get; init; }
    public int? MaxConcurrentRuns { get; init; }
    public string? SourceOrigin { get; init; }
    public AgentInstanceCapabilitiesSummary? CapabilitiesSummary { get; init; }
    public required IReadOnlyList<Guid> RepositoryIds { get; init; }
    public bool AutoAcceptEnabled { get; init; }
    public override string ToString() => nameof(RegisterAgentInstanceCommand);
}

public sealed record RotateAgentInstanceCredentialCommand(Guid Id, long Version)
    : ICommand<AgentInstanceBindingResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
}

public sealed record ReplaceAgentInstanceLabelsCommand(Guid Id, long Version, IReadOnlyList<string> Labels)
    : ICommand<AgentInstanceDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
}

public sealed record ReplaceAgentInstanceGrantsCommand(Guid Id, long Version, IReadOnlyList<Guid> RepositoryIds)
    : ICommand<AgentInstanceDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
}

public sealed record ChangeAgentInstanceStateCommand(Guid Id, long Version, string Action,
    string? PauseReason = null, bool? AutoAcceptEnabled = null, string? Model = null,
    string? DisplayName = null, string? Description = null, string? HostDeviceKey = null,
    bool? RequireLabelMatch = null, AgentInstanceCapabilitiesSummary? CapabilitiesSummary = null,
    int? MaxConcurrentRuns = null, string? DispatchScope = null)
    : ICommand<AgentInstanceDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
}

public sealed record SubmitAgentInstanceTrialCommand(Guid Id, string? Prompt = null, Guid? RequestId = null)
    : ICommand<AgentInstanceTrialResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
}

public sealed record RequestAgentRunCancelCommand(Guid Id, Guid AgentRunId)
    : ICommand<AgentDispatchControlResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.RunsControl;
}

public sealed record ForceReleaseAgentRunCommand(Guid Id, Guid AgentRunId, string Reason)
    : ICommand<AgentDispatchControlResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.RunsControl;
}
