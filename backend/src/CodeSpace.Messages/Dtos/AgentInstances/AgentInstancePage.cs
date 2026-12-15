namespace CodeSpace.Messages.Dtos.AgentInstances;

public sealed record AgentInstancePage<T>(IReadOnlyList<T> Items, string? NextCursor);
