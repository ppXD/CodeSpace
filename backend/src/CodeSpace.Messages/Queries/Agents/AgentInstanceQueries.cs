using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Dtos.AgentInstances;
using MediatR;

namespace CodeSpace.Messages.Queries.Agents;

public sealed record GetAgentInstanceQuery(Guid Id) : IRequest<AgentInstanceDto>, IRequireTeamMembership;

public sealed record ListAgentInstancesQuery : IRequest<AgentInstancePage<AgentInstanceDto>>, IRequireTeamMembership
{
    public string? AgentHostType { get; init; }
    public string? Os { get; init; }
    public string? Harness { get; init; }
    public string? ConnectionStatus { get; init; }
    public string? AcceptanceStatus { get; init; }
    public string? Cursor { get; init; }
}

public sealed record ListAgentInstanceRunsQuery(Guid Id, string? Cursor = null)
    : IRequest<AgentInstancePage<AgentInstanceRunDto>>, IRequireTeamMembership;
