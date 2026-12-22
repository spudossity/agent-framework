namespace McpGateway.Security;

public sealed record CallerIdentity(string Username, string Namespace, string ServiceAccount)
{
    private const string Prefix = "system:serviceaccount:";

    public static CallerIdentity? TryParse(string? username)
    {
        if (username is null || !username.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }
        var parts = username[Prefix.Length..].Split(':');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            return null;
        }
        return new CallerIdentity(username, parts[0], parts[1]);
    }
}

public sealed record TokenReviewResult(CallerIdentity? Identity)
{
    public static readonly TokenReviewResult Unauthenticated = new((CallerIdentity?)null);

    public bool Authenticated => Identity is not null;
}

public interface ITokenReviewer
{
    Task<TokenReviewResult> ReviewAsync(string bearerToken, CancellationToken cancellationToken);
}
