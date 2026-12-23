namespace AgentSdk.Discovery;

public enum PeerSource
{
    Cache,
    Registry,
    LastKnownGood,
    Static,
}

public abstract record PeerResolution
{
    private protected PeerResolution()
    {
    }

    public sealed record Found(Uri Url, PeerSource Source) : PeerResolution;

    public sealed record NotFound(string Peer) : PeerResolution;
}

public interface IPeerResolver
{
    ValueTask<PeerResolution> ResolveAsync(string peer, CancellationToken cancellationToken = default);
}
