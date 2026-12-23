using System.Text.Json;
using AgentSdk.Contracts;
using AgentSdk.Discovery;

namespace Orchestrator.PeerDiscovery;

internal sealed record RegistryAgent(
    string Name,
    string Namespace,
    string ServiceName,
    AgentCard Card,
    DateTimeOffset LastSeenUtc,
    bool Healthy);

public sealed class RegistryPeerResolver(
    HttpClient http,
    PeerDiscoveryOptions options,
    IReadOnlyDictionary<string, Uri> staticPeers,
    TimeProvider timeProvider) : IPeerResolver
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Uri> _lastKnownGood = new(StringComparer.Ordinal);
    private Dictionary<string, Uri>? _snapshot;
    private long _snapshotAt;

    public async ValueTask<PeerResolution> ResolveAsync(string peer, CancellationToken cancellationToken = default)
    {
        if (options.RegistryUrl is not { } registryUrl)
        {
            return Static(peer);
        }

        lock (_gate)
        {
            if (_snapshot is { } fresh && timeProvider.GetElapsedTime(_snapshotAt) < options.CacheTtl)
            {
                return fresh.TryGetValue(peer, out var cached) ? new PeerResolution.Found(cached, PeerSource.Cache) : Static(peer);
            }
        }

        var listed = await FetchAsync(registryUrl, cancellationToken);
        lock (_gate)
        {
            if (listed is not null)
            {
                _snapshot = listed;
                _snapshotAt = timeProvider.GetTimestamp();
                foreach (var (name, peerUrl) in listed)
                {
                    _lastKnownGood[name] = peerUrl;
                }
                return listed.TryGetValue(peer, out var url) ? new PeerResolution.Found(url, PeerSource.Registry) : Static(peer);
            }
            return _lastKnownGood.TryGetValue(peer, out var known) ? new PeerResolution.Found(known, PeerSource.LastKnownGood) : Static(peer);
        }
    }

    private async Task<Dictionary<string, Uri>?> FetchAsync(Uri registryUrl, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(options.RegistryTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var response = await http.GetAsync(registryUrl.AbsoluteUri.TrimEnd('/') + "/agents", linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            var agents = JsonSerializer.Deserialize<RegistryAgent[]>(await response.Content.ReadAsStreamAsync(linked.Token), JsonDefaults.Options);
            if (agents is null)
            {
                return null;
            }
            var listed = new Dictionary<string, Uri>(StringComparer.Ordinal);
            foreach (var agent in agents)
            {
                if (Uri.TryCreate(agent.Card.Url, UriKind.Absolute, out var url))
                {
                    listed.TryAdd(agent.Name, url);
                }
            }
            return listed;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    private PeerResolution Static(string peer) =>
        staticPeers.TryGetValue(peer, out var url) ? new PeerResolution.Found(url, PeerSource.Static) : new PeerResolution.NotFound(peer);
}
