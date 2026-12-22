namespace AgentSdk.Sessions;

public interface ISessionStore
{
    Task<SessionSnapshot> LoadAsync(
        SessionKey key,
        int maxMessages,
        int maxBytes,
        CancellationToken cancellationToken = default);

    Task<SessionAppendResult> AppendAsync(
        SessionAppendRequest request,
        CancellationToken cancellationToken = default);
}
