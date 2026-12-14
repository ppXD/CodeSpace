using CodeSpace.Messages.Commands.Agents;
using Hangfire;
using MediatR;

namespace CodeSpace.Core.Jobs.RecurringJobs;

public sealed class AgentDispatchOutboxRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => nameof(AgentDispatchOutboxRecurringJob);
    public string CronExpression => Cron.Minutely();
    public Task Execute() => mediator.Send(new DeliverAgentDispatchEventsCommand());
}
