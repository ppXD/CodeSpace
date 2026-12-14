using System.Text.Json;
using System.Text.Json.Serialization;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Messages.Enums;
using static System.Text.Json.Serialization.JsonNumberHandling;

namespace CodeSpace.Core.Services.Agents.Dispatch.Ports;

public sealed record BoardExecutionEventEnvelope(Guid ExecutionRequestId, Guid BoardId, Guid CardId,
    [property: JsonNumberHandling(WriteAsString | AllowReadingFromString)] long AssignmentRevision,
    Guid AgentRunId, string AgentHostType, Guid? AgentInstanceId,
    [property: JsonNumberHandling(WriteAsString | AllowReadingFromString)] long EventSeq,
    string EventKind, DateTimeOffset CreatedAt, string DispatchState,
    [property: JsonConverter(typeof(JsonStringEnumConverter<AgentRunStatus>))] AgentRunStatus RunStatus,
    BoardProgress? Progress = null, JsonElement? Result = null, int SchemaVersion = 1);

public sealed record BoardProgress(string Message);
public sealed record BoardEventDeliveryResult(bool Delivered);

public interface IBoardExecutionEventSink
{
    Task<BoardEventDeliveryResult> DeliverAsync(BoardExecutionEventEnvelope envelope, CancellationToken cancellationToken);
}

internal sealed class UnavailableBoardSink : IScopedDependency, IBoardExecutionEventSink
{
    public Task<BoardEventDeliveryResult> DeliverAsync(BoardExecutionEventEnvelope envelope, CancellationToken cancellationToken) =>
        Task.FromResult(new BoardEventDeliveryResult(false));
}
