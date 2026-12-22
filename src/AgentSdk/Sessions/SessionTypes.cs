using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentSdk.Sessions;

public static partial class SessionIds
{
    public const string Pattern = @"\A[A-Za-z0-9._-]{1,128}\z";

    public static bool IsValid(string? value) => value is not null && IdPattern().IsMatch(value);

    [GeneratedRegex(Pattern)]
    private static partial Regex IdPattern();
}

public sealed record SessionKey
{
    public SessionKey(string agentName, string userId, string sessionId)
    {
        AgentName = Validate(agentName, nameof(agentName));
        UserId = Validate(userId, nameof(userId));
        SessionId = Validate(sessionId, nameof(sessionId));
    }

    public string AgentName { get; }

    public string UserId { get; }

    public string SessionId { get; }

    private static string Validate(string value, string name) =>
        SessionIds.IsValid(value)
            ? value
            : throw new ArgumentException($"{name} must match {SessionIds.Pattern}", name);
}

public sealed record SessionSnapshot
{
    public required long Version { get; init; }

    public IReadOnlyList<JsonElement> Messages { get; init; } = [];
}

public sealed record SessionAppendRequest
{
    public required SessionKey Key { get; init; }

    public required long ExpectedVersion { get; init; }

    public required Guid IdempotencyKey { get; init; }

    public required IReadOnlyList<JsonElement> Messages { get; init; }

    public TimeSpan? Ttl { get; init; }
}

public sealed record SessionAppendResult
{
    public required long NewVersion { get; init; }

    public required bool Deduplicated { get; init; }
}

public sealed record SessionStoreOptions
{
    public int MaxLoadedMessages { get; set; } = 40;

    public int MaxLoadedBytes { get; set; } = 64 * 1024;

    public int MaxStoredMessages { get; set; } = 200;

    public TimeSpan DefaultTtl { get; set; } = TimeSpan.FromHours(24);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxLoadedMessages, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxLoadedBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxStoredMessages, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(DefaultTtl, TimeSpan.Zero);
    }
}
