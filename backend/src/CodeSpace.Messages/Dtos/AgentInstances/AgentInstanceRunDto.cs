using System.Text.Json.Serialization;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Messages.Dtos.AgentInstances;

public sealed record AgentInstanceRunDto(
    Guid AgentRunId,
    DateTimeOffset CreatedAt,
    string DisplayName,
    string AgentHostType,
    string Harness,
    AgentRunStatus Status,
    string DispatchState,
    string SourceKind,
    IReadOnlyList<AgentInstanceRunEventDto> Events);

public sealed record AgentInstanceRunEventDto(
    long EventSeq,
    string EventKind,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null);
