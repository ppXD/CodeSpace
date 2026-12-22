namespace CodeSpace.Messages.Dtos.AgentInstances;

public sealed record AgentInstanceTrialResult(Guid ExecutionRequestId, bool Dispatched, DateTimeOffset ExpiresAt);
