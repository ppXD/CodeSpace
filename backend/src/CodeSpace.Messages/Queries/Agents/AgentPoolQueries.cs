using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Dtos.AgentInstances;
using MediatR;

namespace CodeSpace.Messages.Queries.Agents;

public sealed record ListAgentPoolsQuery : IRequest<IReadOnlyList<AgentPoolSummaryDto>>, IRequireTeamMembership;

public sealed record GetAgentPoolQuery(Guid Id) : IRequest<AgentPoolDetailDto>, IRequireTeamMembership;
