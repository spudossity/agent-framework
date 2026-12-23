using System.Globalization;

namespace Orchestrator.PeerDiscovery;

public sealed record PeerDiscoveryOptions(Uri? RegistryUrl, TimeSpan CacheTtl, TimeSpan RegistryTimeout)
{
    internal static bool AllowLoopbackRegistryForTests { get; set; }

    public static PeerDiscoveryOptions FromEnvironment() => new(
        ParseRegistryUrl(Environment.GetEnvironmentVariable("AGENT_REGISTRY_URL")),
        TimeSpan.FromSeconds(PositiveInt("PEER_CACHE_TTL_SECONDS", 30)),
        TimeSpan.FromSeconds(PositiveInt("PEER_REGISTRY_TIMEOUT_SECONDS", 3)));

    private static Uri? ParseRegistryUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (Uri.TryCreate(value, UriKind.Absolute, out var url)
            && url.Scheme is "http" or "https"
            && (url.Host.EndsWith(".svc.cluster.local", StringComparison.OrdinalIgnoreCase)
                || (AllowLoopbackRegistryForTests && url.IsLoopback)))
        {
            return url;
        }
        throw new InvalidOperationException($"AGENT_REGISTRY_URL must be an absolute http(s) URL whose host ends in .svc.cluster.local, got '{value}'");
    }

    private static int PositiveInt(string variable, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;
}
