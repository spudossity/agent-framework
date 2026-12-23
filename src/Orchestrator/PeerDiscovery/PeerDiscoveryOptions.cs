using System.Globalization;

namespace Orchestrator.PeerDiscovery;

public sealed record PeerDiscoveryOptions(Uri? RegistryUrl, TimeSpan CacheTtl, TimeSpan RegistryTimeout)
{
    public static PeerDiscoveryOptions FromEnvironment() => new(
        Uri.TryCreate(Environment.GetEnvironmentVariable("AGENT_REGISTRY_URL"), UriKind.Absolute, out var url) ? url : null,
        TimeSpan.FromSeconds(PositiveInt("PEER_CACHE_TTL_SECONDS", 30)),
        TimeSpan.FromSeconds(PositiveInt("PEER_REGISTRY_TIMEOUT_SECONDS", 3)));

    private static int PositiveInt(string variable, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;
}
