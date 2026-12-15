namespace CodeSpace.Messages.Dtos.AgentInstances;

// Notified 只表示已发送工作通知，不代表执行端已领取或启动。
public sealed record AgentInstanceTrialResult(
    Guid ExecutionRequestId, Guid AgentRunId, string DispatchState, bool Notified)
{
    // 由命令事务提交后的通知回调填充，不能在提交前确认推送。
    public bool Notified { get; set; } = Notified;
}
