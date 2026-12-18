using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Messages.Commands.Agents;
using MediatR;

namespace CodeSpace.Core.Handlers.CommandHandlers.Agents;

public sealed class ReconcileAgentDispatchesCommandHandler(
    AgentDispatchOutboxService outbox,
    AgentDispatchService dispatch,
    BoardDispatchLifecycleService boardDispatches)
    : IRequestHandler<ReconcileAgentDispatchesCommand, int>
{
    public async Task<int> Handle(ReconcileAgentDispatchesCommand request, CancellationToken cancellationToken)
    {
        var expired = await outbox.SweepExpiredLeasesAsync(cancellationToken);
        var synced = await dispatch.SyncBuiltInDispatchesAsync(cancellationToken);
        var expiredDispatches = await boardDispatches.RecordExpiredDispatchesAsync(cancellationToken);
        return expired.Released + expired.Uncertain + synced + expiredDispatches;
    }
}
