using System.Collections.Concurrent;
using CodeSpace.Core.Constants;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Services.Jobs;
using Microsoft.Extensions.Logging;

namespace CodeSpace.Core.Services.Agents.Dispatch;

/// <summary>
/// 事务提交后的安全即时投递触发器：保留 <c>agent_run_dispatch_event</c> 持久化与分钟级定时兜底，
/// 同时在有待投递看板事件落库后 best-effort 入队控制面队列，消除 60 秒轮询延迟。
/// </summary>
public sealed class AgentDispatchOutboxTrigger(
    ICodeSpaceBackgroundJobClient jobs,
    ILogger<AgentDispatchOutboxTrigger> logger) : IScopedDependency
{
    private static readonly ConcurrentDictionary<Guid, long> LastProgressTriggerTick = new();
    private const long ProgressThrottleMs = 1_000;
    private const int MaxThrottleEntries = 4_096;

    public void TryTriggerAfterCommit(Guid agentRunId, bool isProgressOnly)
    {
        if (isProgressOnly && !ShouldTriggerProgress(agentRunId))
            return;

        try
        {
            jobs.Enqueue<AgentDispatchOutboxService>(
                service => service.DeliverPendingBoardEventsAsync(CancellationToken.None),
                HangfireConstants.DefaultQueue);
        }
        catch (Exception error)
        {
            logger.LogWarning(
                error,
                "看板派发 Outbox 即时触发入队失败，将由分钟级定时任务兜底：run {AgentRunId}",
                agentRunId);
        }
    }

    private static bool ShouldTriggerProgress(Guid agentRunId)
    {
        var now = Environment.TickCount64;
        if (LastProgressTriggerTick.Count > MaxThrottleEntries)
            LastProgressTriggerTick.Clear();

        while (true)
        {
            if (!LastProgressTriggerTick.TryGetValue(agentRunId, out var last))
            {
                if (LastProgressTriggerTick.TryAdd(agentRunId, now)) return true;
                continue;
            }
            if (now - last < ProgressThrottleMs) return false;
            if (LastProgressTriggerTick.TryUpdate(agentRunId, now, last)) return true;
        }
    }
}
