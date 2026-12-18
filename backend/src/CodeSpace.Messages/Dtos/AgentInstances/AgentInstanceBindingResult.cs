using System.Text.Json.Serialization;

namespace CodeSpace.Messages.Dtos.AgentInstances;

// 使用普通类，避免 record 默认的 ToString 输出签发明文。
public sealed class AgentInstanceBindingResult
{
    public Guid InstanceId { get; }
    public bool Created { get; }
    public string LifecycleStatus { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RawToken { get; }

    private AgentInstanceBindingResult(Guid instanceId, bool created, string lifecycleStatus, string? rawToken)
    {
        InstanceId = instanceId;
        Created = created;
        LifecycleStatus = lifecycleStatus;
        RawToken = rawToken;
    }

    public static AgentInstanceBindingResult Existing(Guid instanceId, string lifecycleStatus) =>
        new(instanceId, false, lifecycleStatus, null);

    public static AgentInstanceBindingResult Issued(Guid instanceId, string lifecycleStatus, string rawToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawToken);
        return new(instanceId, true, lifecycleStatus, rawToken);
    }

    public static AgentInstanceBindingResult Rotated(Guid instanceId, string lifecycleStatus, string rawToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawToken);
        return new(instanceId, false, lifecycleStatus, rawToken);
    }
}
