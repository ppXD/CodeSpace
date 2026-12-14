using CodeSpace.Messages.Commands.Agents;
using Hangfire;
using MediatR;

namespace CodeSpace.Core.Jobs.RecurringJobs;

public sealed class AgentDispatchReconcilerRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => nameof(AgentDispatchReconcilerRecurringJob);
    public string CronExpression => Cron.Minutely();

    public Task Execute() => mediator.Send(new ReconcileAgentDispatchesCommand());
}
