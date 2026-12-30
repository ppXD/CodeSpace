using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Mediation;
using MediatR;

namespace CodeSpace.Messages.Commands.Agents;

public sealed record CreateAgentPoolCommand : ICommand<AgentPoolDetailDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
    public required string Name { get; init; }
    public required string Slug { get; init; }
    public string? Description { get; init; }
    public string? RoutingStrategy { get; init; }
    public BoardDispatchSelector? DefaultSelector { get; init; }
}

public sealed record UpdateAgentPoolCommand : ICommand<AgentPoolDetailDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
    public required Guid Id { get; init; }
    public required long Version { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string? RoutingStrategy { get; init; }
    public BoardDispatchSelector? DefaultSelector { get; init; }
}

public sealed record DeleteAgentPoolCommand(Guid Id) : ICommand<Unit>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
}

public sealed record ReplaceAgentPoolMembersCommand(
    Guid Id,
    long Version,
    IReadOnlyList<AgentPoolMemberInput> Members)
    : ICommand<AgentPoolDetailDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
}
