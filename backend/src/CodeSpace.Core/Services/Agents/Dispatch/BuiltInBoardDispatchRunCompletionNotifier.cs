using CodeSpace.Core.DependencyInjection;

namespace CodeSpace.Core.Services.Agents.Dispatch;

/// <summary>
/// 内置执行端运行到达终态后的即时同步消费者：立即结算对应的 <c>agent_run_dispatch</c> 并触发看板 Outbox 投递。
/// </summary>
public sealed class BuiltInBoardDispatchRunCompletionNotifier(IAgentDispatchService dispatchService)
    : IAgentRunCompletionConsumer, IScopedDependency
{
    public Task NotifyCompletedAsync(Guid agentRunId, CancellationToken cancellationToken) =>
        dispatchService.SyncBuiltInDispatchAsync(agentRunId, cancellationToken);
}
