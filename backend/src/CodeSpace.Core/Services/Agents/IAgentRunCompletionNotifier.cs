using CodeSpace.Core.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeSpace.Core.Services.Agents;

/// <summary>
/// Notified when an agent run reaches a terminal state, so a subscriber can react out-of-band from
/// whatever started the run. The executor fires this immediately after it lands the terminal result;
/// the agent layer stays decoupled from the trigger — a workflow's <c>agent.run</c> node today, a
/// future direct / standalone API run tomorrow.
///
/// The sole production subscriber resumes the workflow node parked on the run (the workflow-layer impl).
/// Implementations MUST be best-effort + idempotent: the run is already committed terminal, so a failure
/// here must not throw back into the executor (that would mask the completed result), and a duplicate
/// notification (a re-claimed Hangfire job, a manual re-run) must not double-resume.
/// </summary>
public interface IAgentRunCompletionNotifier
{
    Task NotifyCompletedAsync(Guid agentRunId, CancellationToken cancellationToken);
}

/// <summary>
/// 单个 AgentRun 终态消费者。由 <see cref="CompositeAgentRunCompletionNotifier"/> 聚合分发并相互异常隔离，
/// 使工作流恢复、看板内置派工同步等订阅方解耦。
/// </summary>
public interface IAgentRunCompletionConsumer
{
    Task NotifyCompletedAsync(Guid agentRunId, CancellationToken cancellationToken);
}

public sealed class CompositeAgentRunCompletionNotifier : IAgentRunCompletionNotifier, IScopedDependency
{
    private readonly IReadOnlyList<IAgentRunCompletionConsumer> _consumers;
    private readonly ILogger<CompositeAgentRunCompletionNotifier> _logger;

    public CompositeAgentRunCompletionNotifier(
        IEnumerable<IAgentRunCompletionConsumer> consumers,
        ILogger<CompositeAgentRunCompletionNotifier> logger)
    {
        _consumers = consumers?.ToArray() ?? Array.Empty<IAgentRunCompletionConsumer>();
        _logger = logger;
    }

    public async Task NotifyCompletedAsync(Guid agentRunId, CancellationToken cancellationToken)
    {
        foreach (var consumer in _consumers)
        {
            try
            {
                await consumer.NotifyCompletedAsync(agentRunId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "AgentRun {AgentRunId} 终态通知消费者 {ConsumerType} 执行失败，已隔离继续执行其余消费者",
                    agentRunId,
                    consumer.GetType().Name);
            }
        }
    }
}
