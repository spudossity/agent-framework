namespace AgentSdk.Discovery;

public static class PeerUrl
{
    public static bool TryParse(string? value, out Uri url) =>
        Uri.TryCreate(value, UriKind.Absolute, out url!)
        && url.Scheme is "http" or "https"
        && url.Host.EndsWith(".svc.cluster.local", StringComparison.OrdinalIgnoreCase);
}
