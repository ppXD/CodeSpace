using System.Collections.Concurrent;
using CodeSpace.Core.DependencyInjection;

namespace CodeSpace.Core.Services.Agents.Instances;

public sealed record PendingAgentInstanceTrial(
    Guid ExecutionRequestId,
    Guid TrialId,
    Guid TeamId,
    Guid AgentInstanceId,
    string Prompt,
    DateTimeOffset ExpiresAt);

public sealed class AgentInstanceTrialStore : ISingletonDependency
{
    private const int MaxEntries = 500;
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Guid, PendingAgentInstanceTrial> _trials = new();

    public PendingAgentInstanceTrial Enqueue(Guid teamId, Guid agentInstanceId, string prompt, Guid? requestId,
        DateTimeOffset now)
    {
        PruneExpired(now);
        var executionRequestId = requestId is { } id && id != Guid.Empty ? id : Guid.NewGuid();
        if (_trials.TryGetValue(executionRequestId, out var existing))
        {
            if (existing.ExpiresAt > now)
            {
                if (existing.TeamId != teamId || existing.AgentInstanceId != agentInstanceId
                    || !string.Equals(existing.Prompt, prompt, StringComparison.Ordinal))
                    throw AgentInstanceException.Conflict("重复的试运行请求参数不一致。");
                return existing;
            }
            _trials.TryRemove(executionRequestId, out _);
        }

        if (_trials.Count >= MaxEntries)
        {
            foreach (var oldest in _trials.Values.OrderBy(item => item.ExpiresAt).Take(_trials.Count - MaxEntries + 1))
                _trials.TryRemove(oldest.ExecutionRequestId, out _);
        }

        var created = new PendingAgentInstanceTrial(
            executionRequestId,
            Guid.NewGuid(),
            teamId,
            agentInstanceId,
            prompt,
            now.Add(DefaultTtl));
        _trials[executionRequestId] = created;
        return created;
    }

    public PendingAgentInstanceTrial? TryGet(Guid teamId, Guid agentInstanceId, Guid executionRequestId,
        DateTimeOffset now)
    {
        if (!_trials.TryGetValue(executionRequestId, out var trial)) return null;
        if (trial.ExpiresAt <= now)
        {
            _trials.TryRemove(executionRequestId, out _);
            return null;
        }
        return trial.TeamId == teamId && trial.AgentInstanceId == agentInstanceId ? trial : null;
    }

    private void PruneExpired(DateTimeOffset now)
    {
        foreach (var pair in _trials)
        {
            if (pair.Value.ExpiresAt <= now)
                _trials.TryRemove(pair.Key, out _);
        }
    }
}
