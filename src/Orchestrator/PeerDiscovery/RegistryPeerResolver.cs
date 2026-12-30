using System.Text.Json;
using AgentSdk.Contracts;
using AgentSdk.Discovery;
using Microsoft.Extensions.Logging.Abstractions;

namespace Orchestrator.PeerDiscovery;

internal sealed record RegistryAgent
{
    public required string Name { get; init; }
    public required string Namespace { get; init; }
    public required string ServiceName { get; init; }
    public required AgentCard Card { get; init; }
    public required DateTimeOffset LastSeenUtc { get; init; }
    public required bool Healthy { get; init; }
}

public sealed partial class RegistryPeerResolver(
    HttpClient http,
    PeerDiscoveryOptions options,
    IReadOnlyDictionary<string, Uri> staticPeers,
    TimeProvider timeProvider,
    ILogger<RegistryPeerResolver>? logger = null) : IPeerResolver
{
    private readonly Lock _gate = new();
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
                return listed.TryGetValue(peer, out var url) ? new PeerResolution.Found(url, PeerSource.Registry) : Static(peer);
            }
            return _snapshot?.TryGetValue(peer, out var known) == true ? new PeerResolution.Found(known, PeerSource.LastKnownGood) : Static(peer);
        }
    }

    private async Task<Dictionary<string, Uri>?> FetchAsync(Uri registryUrl, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(options.RegistryTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var response = await http.GetAsync(registryUrl.AbsoluteUri.TrimEnd('/') + "/agents", HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
            var agents = await JsonSerializer.DeserializeAsync<RegistryAgent[]>(stream, JsonDefaults.Options, linked.Token);
            if (agents is null)
            {
                return null;
            }
            var listed = new Dictionary<string, Uri>(StringComparer.Ordinal);
            foreach (var agent in agents)
            {
                if (agent is null || agent.Name is null || agent.Card is null)
                {
                    throw new JsonException("malformed registry agent");
                }
                if (!PeerUrl.TryParse(agent.Card.Url, out var url))
                {
                    LogRejectedPeerUrl(logger ?? NullLogger<RegistryPeerResolver>.Instance, agent.Name, agent.Card.Url);
                    continue;
                }
                listed.TryAdd(agent.Name, url);
            }
            return listed;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "skipping registry peer {Peer}: url {Url} is not an http(s) *.svc.cluster.local url")]
    private static partial void LogRejectedPeerUrl(ILogger logger, string peer, string url);

    private PeerResolution Static(string peer) =>
        staticPeers.TryGetValue(peer, out var url) ? new PeerResolution.Found(url, PeerSource.Static) : new PeerResolution.NotFound(peer);
}
