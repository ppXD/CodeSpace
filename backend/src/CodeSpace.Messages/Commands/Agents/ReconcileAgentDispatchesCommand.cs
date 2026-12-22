using CodeSpace.Messages.Mediation;

namespace CodeSpace.Messages.Commands.Agents;

public sealed record ReconcileAgentDispatchesCommand : ICommand<int>, INonTransactionalCommand;
