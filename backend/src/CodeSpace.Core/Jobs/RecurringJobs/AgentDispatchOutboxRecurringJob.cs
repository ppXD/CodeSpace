using CodeSpace.Core.Services.Agents.Dispatch;
using Hangfire;

namespace CodeSpace.Core.Jobs.RecurringJobs;

public sealed class AgentDispatchOutboxRecurringJob(AgentDispatchOutboxService outbox) : IRecurringJob
{
    public string JobId => nameof(AgentDispatchOutboxRecurringJob);
    public string CronExpression => Cron.Minutely();
    public Task Execute() => outbox.DeliverPendingBoardEventsAsync();
}
