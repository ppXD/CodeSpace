using CodeSpace.Core.DependencyInjection;

namespace CodeSpace.Core.Services.Agents.Instances;

public sealed record PendingAgentInstanceTrial(
    Guid ExecutionRequestId,
    Guid TrialId,
    Guid TeamId,
    Guid AgentInstanceId,
    string Prompt,
    DateTimeOffset ExpiresAt);

public sealed record TrialEnqueueResult(PendingAgentInstanceTrial Trial, bool Created, bool AlreadyClaimed = false);

public sealed class AgentInstanceTrialStore : ISingletonDependency
{
    private const int MaxPendingEntries = 500;
    private const int MaxClaimedEntries = 5000;
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, PendingAgentInstanceTrial> _pending = new();
    private readonly Dictionary<Guid, PendingAgentInstanceTrial> _claimed = new();

    public PendingAgentInstanceTrial? TryFindAndValidate(Guid teamId, Guid agentInstanceId, string prompt,
        Guid executionRequestId, DateTimeOffset now, out bool alreadyClaimed)
    {
        lock (_gate)
        {
            PruneExpired(now);
            if (_pending.TryGetValue(executionRequestId, out var pending))
            {
                EnsureMatchingParams(pending, teamId, agentInstanceId, prompt);
                alreadyClaimed = false;
                return pending;
            }
            if (_claimed.TryGetValue(executionRequestId, out var claimed))
            {
                EnsureMatchingParams(claimed, teamId, agentInstanceId, prompt);
                alreadyClaimed = true;
                return claimed;
            }
            alreadyClaimed = false;
            return null;
        }
    }

    public TrialEnqueueResult Enqueue(Guid teamId, Guid agentInstanceId, string prompt, Guid? requestId,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            PruneExpired(now);
            var executionRequestId = requestId is { } id && id != Guid.Empty ? id : Guid.NewGuid();
            if (_pending.TryGetValue(executionRequestId, out var existing))
            {
                EnsureMatchingParams(existing, teamId, agentInstanceId, prompt);
                return new(existing, false);
            }
            if (_claimed.TryGetValue(executionRequestId, out var claimed))
            {
                EnsureMatchingParams(claimed, teamId, agentInstanceId, prompt);
                return new(claimed, false, AlreadyClaimed: true);
            }

            if (_pending.Count >= MaxPendingEntries)
                throw AgentInstanceException.Conflict("当前试运行队列已满，请稍后再试。");

            var created = new PendingAgentInstanceTrial(
                executionRequestId,
                executionRequestId,
                teamId,
                agentInstanceId,
                prompt,
                now.Add(DefaultTtl));
            _pending[executionRequestId] = created;
            return new(created, true);
        }
    }

    public bool MarkClaimed(Guid executionRequestId, DateTimeOffset now)
    {
        lock (_gate)
        {
            PruneExpired(now);
            if (!_pending.Remove(executionRequestId, out var trial)) return false;
            if (trial.ExpiresAt > now)
            {
                if (_claimed.Count >= MaxClaimedEntries) EvictOldestClaimed();
                _claimed[executionRequestId] = trial;
            }
            return true;
        }
    }

    public bool TryRemove(Guid executionRequestId)
    {
        lock (_gate) return _pending.Remove(executionRequestId);
    }

    public PendingAgentInstanceTrial? TryGet(Guid teamId, Guid agentInstanceId, Guid executionRequestId,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(executionRequestId, out var trial)) return null;
            if (trial.ExpiresAt <= now)
            {
                _pending.Remove(executionRequestId);
                return null;
            }
            return trial.TeamId == teamId && trial.AgentInstanceId == agentInstanceId ? trial : null;
        }
    }

    private static void EnsureMatchingParams(PendingAgentInstanceTrial existing, Guid teamId, Guid agentInstanceId,
        string prompt)
    {
        if (existing.TeamId != teamId || existing.AgentInstanceId != agentInstanceId
            || !string.Equals(existing.Prompt, prompt, StringComparison.Ordinal))
            throw AgentInstanceException.Conflict("重复的试运行请求参数不一致。");
    }

    private void PruneExpired(DateTimeOffset now)
    {
        PruneExpired(_pending, now);
        PruneExpired(_claimed, now);
    }

    private static void PruneExpired(Dictionary<Guid, PendingAgentInstanceTrial> map, DateTimeOffset now)
    {
        List<Guid>? expired = null;
        foreach (var pair in map)
        {
            if (pair.Value.ExpiresAt <= now)
                (expired ??= []).Add(pair.Key);
        }
        if (expired == null) return;
        foreach (var key in expired) map.Remove(key);
    }

    private void EvictOldestClaimed()
    {
        Guid oldestKey = default;
        var oldestExpiry = DateTimeOffset.MaxValue;
        var found = false;
        foreach (var pair in _claimed)
        {
            if (!found || pair.Value.ExpiresAt < oldestExpiry)
            {
                oldestKey = pair.Key;
                oldestExpiry = pair.Value.ExpiresAt;
                found = true;
            }
        }
        if (found) _claimed.Remove(oldestKey);
    }
}
