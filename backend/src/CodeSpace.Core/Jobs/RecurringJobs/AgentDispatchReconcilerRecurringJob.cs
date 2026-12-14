using CodeSpace.Core.Services.Agents.Dispatch;
using Hangfire;

namespace CodeSpace.Core.Jobs.RecurringJobs;

public sealed class AgentDispatchReconcilerRecurringJob(IAgentDispatchService dispatch, AgentDispatchOutboxService outbox) : IRecurringJob
{
    public string JobId => nameof(AgentDispatchReconcilerRecurringJob);
    public string CronExpression => Cron.Minutely();

    public async Task Execute()
    {
        await outbox.SweepExpiredLeasesAsync();
        await dispatch.SyncBuiltInDispatchesAsync();
    }
}
