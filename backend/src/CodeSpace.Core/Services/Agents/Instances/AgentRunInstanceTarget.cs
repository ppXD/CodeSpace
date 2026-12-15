using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Agents;

using CodeSpace.Messages.Failures;

namespace CodeSpace.Core.Services.Agents.Instances;

// 调用方只指定身份。显示名、版本和运行环境由服务端从同一团队的实例读取。
public sealed record AgentRunInstanceTarget(Guid AgentInstanceId, Guid? OwnerUserId);

public interface IExternalAgentRunService
{
    Task<AgentRun> CreateExternalAsync(AgentTask task, Guid teamId, AgentRunInstanceTarget target,
        CancellationToken cancellationToken = default);
}

public sealed class AgentInstanceUnavailableException : InvalidOperationException, IFailure
{
    // 目标查询包含团队和归属条件，未命中时不透露其他团队的实例是否存在。
    public FailureKind Kind => FailureKind.NotFound;
    public string Code => FailureCodes.NotFound;

    public AgentInstanceUnavailableException() : base("执行端不存在或当前不可接单。") { }
}
