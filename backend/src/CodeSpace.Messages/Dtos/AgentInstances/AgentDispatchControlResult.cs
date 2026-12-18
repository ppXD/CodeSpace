namespace CodeSpace.Messages.Dtos.AgentInstances;

public sealed record AgentDispatchControlResult(Guid AgentRunId, string Action, string DispatchState);
