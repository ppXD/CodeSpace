using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Messages.Commands.Agents;
using MediatR;

namespace CodeSpace.Core.Handlers.CommandHandlers.Agents;

public sealed class DeliverAgentDispatchEventsCommandHandler(AgentDispatchOutboxService outbox)
    : IRequestHandler<DeliverAgentDispatchEventsCommand, int>
{
    public Task<int> Handle(DeliverAgentDispatchEventsCommand request, CancellationToken cancellationToken) =>
        outbox.DeliverPendingBoardEventsAsync(cancellationToken);
}
