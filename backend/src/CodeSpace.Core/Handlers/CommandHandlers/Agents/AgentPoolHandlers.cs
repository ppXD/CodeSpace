using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Queries.Agents;
using MediatR;

namespace CodeSpace.Core.Handlers.CommandHandlers.Agents;

public sealed class AgentPoolHandlers(AgentPoolService pools) :
    IRequestHandler<ListAgentPoolsQuery, IReadOnlyList<AgentPoolSummaryDto>>,
    IRequestHandler<GetAgentPoolQuery, AgentPoolDetailDto>,
    IRequestHandler<CreateAgentPoolCommand, AgentPoolDetailDto>,
    IRequestHandler<UpdateAgentPoolCommand, AgentPoolDetailDto>,
    IRequestHandler<DeleteAgentPoolCommand, Unit>,
    IRequestHandler<ReplaceAgentPoolMembersCommand, AgentPoolDetailDto>
{
    public Task<IReadOnlyList<AgentPoolSummaryDto>> Handle(ListAgentPoolsQuery request, CancellationToken ct) =>
        pools.ListAsync(ct);

    public Task<AgentPoolDetailDto> Handle(GetAgentPoolQuery request, CancellationToken ct) =>
        pools.GetAsync(request.Id, ct);

    public Task<AgentPoolDetailDto> Handle(CreateAgentPoolCommand request, CancellationToken ct) =>
        pools.CreateAsync(request, ct);

    public Task<AgentPoolDetailDto> Handle(UpdateAgentPoolCommand request, CancellationToken ct) =>
        pools.UpdateAsync(request, ct);

    public async Task<Unit> Handle(DeleteAgentPoolCommand request, CancellationToken ct)
    {
        await pools.DeleteAsync(request.Id, ct);
        return Unit.Value;
    }

    public Task<AgentPoolDetailDto> Handle(ReplaceAgentPoolMembersCommand request, CancellationToken ct) =>
        pools.ReplaceMembersAsync(request, ct);
}
