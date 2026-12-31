using System.Text.Json;
using System.Text.Json.Serialization;
using CodeSpace.Messages.Enums;
using static System.Text.Json.Serialization.JsonNumberHandling;

namespace CodeSpace.Messages.Agents;

public sealed record WsEnvelope(string Type, string RequestId, int ProtocolVersion, JsonElement Payload)
{
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    // 仅在进程内合并同一看板请求的实时推送、认证重放和心跳补推，不改变 v1 消息。
    [JsonIgnore]
    public Guid? BoardNotificationId { get; private init; }

    public static WsEnvelope BoardWorkAvailable(Guid executionRequestId) =>
        Create("WorkAvailable", Guid.NewGuid().ToString(), new WorkAvailableNotice(executionRequestId))
            with { BoardNotificationId = executionRequestId };

    public static WsEnvelope Create(string type, string requestId, object payload) =>
        new(type, requestId, 1, JsonSerializer.SerializeToElement(payload, JsonOptions));
}

public sealed record WorkAvailableNotice(Guid ExecutionRequestId);
public record ClaimRequest(Guid ExecutionRequestId, Guid ClaimRequestId, string Mode);
public record LeaseReference(Guid AgentRunId, Guid LeaseId,
    [property: JsonNumberHandling(WriteAsString | AllowReadingFromString)] long LeaseGeneration);
public sealed record DispatchLease(Guid AgentRunId, Guid LeaseId, long LeaseGeneration, DateTimeOffset LeaseExpiresAt)
    : LeaseReference(AgentRunId, LeaseId, LeaseGeneration);
public record ClaimAck(string? Error, DispatchLease? Lease, AgentTask? Task);
public record GrantStartRequest(Guid AgentRunId, Guid LeaseId, long LeaseGeneration)
    : LeaseReference(AgentRunId, LeaseId, LeaseGeneration);
public record StartGrantedAck(string? Error, DateTimeOffset? StartGrantedAt);
public record ReleaseBeforeStartRequest(Guid AgentRunId, Guid LeaseId, long LeaseGeneration, string Reason)
    : LeaseReference(AgentRunId, LeaseId, LeaseGeneration);
public record RunStartedNotice(Guid AgentRunId, Guid LeaseId, long LeaseGeneration, string ExternalSessionRef)
    : LeaseReference(AgentRunId, LeaseId, LeaseGeneration);
public record RunProgressNotice(Guid AgentRunId, Guid LeaseId, long LeaseGeneration, Guid ReportId, string Message)
    : LeaseReference(AgentRunId, LeaseId, LeaseGeneration);
public record RunProgressAck(string? Error, Guid ReportId,
    [property: JsonNumberHandling(WriteAsString | AllowReadingFromString)] long? EventSeq);
public record RunCompletedNotice(Guid AgentRunId, Guid LeaseId, long LeaseGeneration,
    [property: JsonConverter(typeof(JsonStringEnumConverter<AgentRunStatus>)), JsonRequired] AgentRunStatus Status,
    JsonElement Result) : LeaseReference(AgentRunId, LeaseId, LeaseGeneration);
public record RunCompletedAck(string? Error);
public sealed record HeartbeatNotice(Guid? AgentRunId = null, Guid? LeaseId = null,
    [property: JsonNumberHandling(WriteAsString | AllowReadingFromString)] long? LeaseGeneration = null,
    string? DeviceLabel = null,
    IReadOnlyList<Guid>? MappedRepositoryIds = null);
public sealed record HeartbeatAck(string? Error, DateTimeOffset ServerTime, DateTimeOffset? LeaseExpiresAt);
public record ReconcileRequest(Guid AgentRunId, string? ExternalSessionRef);
public record ReconcileAck(string? Error, DispatchLease? Lease);
public record OpenPullRequestRequest(Guid AgentRunId, Guid LeaseId, long LeaseGeneration,
    string SourceBranch, string Title, string? TargetBranch = null, string? Body = null, bool Draft = false)
    : LeaseReference(AgentRunId, LeaseId, LeaseGeneration);
public record OpenPullRequestAck(string? Error, string? PrUrl = null, int? Number = null,
    bool Reused = false, string? TargetBranch = null);
public sealed record CancelRequestedNotice(Guid AgentRunId);
