using AgentSdk.Contracts;

namespace AgentRegistry;

public sealed record DiscoveredService(string Namespace, string Name, Uri CardUri, string ResourceVersion)
{
    public string Key => $"{Namespace}/{Name}";
}

public sealed record RegisteredAgent(
    string Name,
    string Namespace,
    string ServiceName,
    AgentCard Card,
    DateTimeOffset LastSeenUtc,
    bool Healthy);

public enum ServiceWatchEventType
{
    Added,
    Modified,
    Deleted,
    Gone,
}

public sealed record ServiceWatchEvent(ServiceWatchEventType Type, DiscoveredService? Service);

public sealed record ServiceList(IReadOnlyList<DiscoveredService> Services, string ResourceVersion);

public interface IAgentRegistryStore
{
    IReadOnlyList<RegisteredAgent> List(string? skillId = null, string? tag = null, bool includeUnhealthy = false);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Name fixed by the Phase 2 design contract")]
    RegisteredAgent? Get(string name);

    void Upsert(string serviceKey, RegisteredAgent agent);

    void MarkUnhealthy(string serviceKey, DateTimeOffset checkedAtUtc);

    void Remove(string serviceKey);

    bool HasInitialSync { get; }

    void MarkInitialSyncComplete();
}

public interface IKubernetesServiceWatcher
{
    Task<ServiceList> ListAsync(string labelSelector, CancellationToken cancellationToken);

    IAsyncEnumerable<ServiceWatchEvent> WatchAsync(string labelSelector, string resourceVersion, CancellationToken cancellationToken);
}

public interface IAgentCardFetcher
{
    Task<AgentCard?> FetchAsync(Uri cardUri, CancellationToken cancellationToken);
}
