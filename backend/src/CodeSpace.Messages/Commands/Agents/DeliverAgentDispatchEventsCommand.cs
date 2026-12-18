using CodeSpace.Messages.Mediation;

namespace CodeSpace.Messages.Commands.Agents;

public sealed record DeliverAgentDispatchEventsCommand : ICommand<int>, INonTransactionalCommand;
