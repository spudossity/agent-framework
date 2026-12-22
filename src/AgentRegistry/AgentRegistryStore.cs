namespace AgentRegistry;

public sealed class AgentRegistryStore(TimeProvider timeProvider, TimeSpan staleTtl) : IAgentRegistryStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, RegisteredAgent> _byService = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _unhealthySince = new(StringComparer.Ordinal);
    private bool _initialSync;

    public bool HasInitialSync
    {
        get
        {
            lock (_gate)
            {
                return _initialSync;
            }
        }
    }

    public void MarkInitialSyncComplete()
    {
        lock (_gate)
        {
            _initialSync = true;
        }
    }

    public IReadOnlyList<RegisteredAgent> List(string? skillId = null, string? tag = null, bool includeUnhealthy = false)
    {
        lock (_gate)
        {
            Evict();
            return [.. _byService.Values
                .Where(a => includeUnhealthy || a.Healthy)
                .Where(a => skillId is null || a.Card.Skills.Any(s => s.Id == skillId))
                .Where(a => tag is null || a.Card.Skills.Any(s => s.Tags.Contains(tag)))
                .OrderBy(a => a.Name, StringComparer.Ordinal)
                .ThenBy(a => a.Namespace, StringComparer.Ordinal)
                .ThenBy(a => a.ServiceName, StringComparer.Ordinal)];
        }
    }

    public RegisteredAgent? Get(string name)
    {
        lock (_gate)
        {
            Evict();
            return _byService.Values
                .Where(a => a.Name == name)
                .OrderByDescending(a => a.Healthy)
                .ThenByDescending(a => a.LastSeenUtc)
                .FirstOrDefault();
        }
    }

    public void Upsert(string serviceKey, RegisteredAgent agent)
    {
        lock (_gate)
        {
            _byService[serviceKey] = agent;
            if (agent.Healthy)
            {
                _unhealthySince.Remove(serviceKey);
            }
            else
            {
                _unhealthySince.TryAdd(serviceKey, agent.LastSeenUtc);
            }
        }
    }

    public void MarkUnhealthy(string serviceKey, DateTimeOffset checkedAtUtc)
    {
        lock (_gate)
        {
            if (_byService.TryGetValue(serviceKey, out var agent) && agent.Healthy)
            {
                _byService[serviceKey] = agent with { Healthy = false };
                _unhealthySince[serviceKey] = checkedAtUtc;
            }
        }
    }

    public void Remove(string serviceKey)
    {
        lock (_gate)
        {
            _byService.Remove(serviceKey);
            _unhealthySince.Remove(serviceKey);
        }
    }

    private void Evict()
    {
        var now = timeProvider.GetUtcNow();
        foreach (var (key, agent) in _byService.ToArray())
        {
            if (!agent.Healthy && _unhealthySince.TryGetValue(key, out var since) && now - since > staleTtl)
            {
                _byService.Remove(key);
                _unhealthySince.Remove(key);
            }
        }
    }
}
