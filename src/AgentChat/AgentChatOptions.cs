namespace AgentChat;

public sealed class AgentChatOptions
{
    public const string ApiKeyVariable = "AGENT_CHAT_API_KEY";
    public const string AllowedEmailsVariable = "AGENT_CHAT_ALLOWED_EMAILS";
    public const string PortVariable = "AGENT_CHAT_PORT";

    /// <summary>Bearer key Open WebUI sends as OPENAI_API_KEY. Empty means every request is refused (fail closed).</summary>
    public string ApiKey { get; init; } = "";

    /// <summary>Allowed emails, compared trimmed and case-insensitive. Empty means every request gets 403.</summary>
    public IReadOnlySet<string> AllowedEmails { get; init; } = new HashSet<string>();

    /// <summary>Port the chat endpoints are served on. Null skips the local-port check (in-memory test hosts only).</summary>
    public int? Port { get; init; }

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan TaskTimeout { get; init; } = TimeSpan.FromMinutes(2);

    public int MaxRequestBodyBytes { get; init; } = 1024 * 1024;

    public static IReadOnlySet<string> ParseEmails(string? list) =>
        (list ?? "")
            .Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

    public static AgentChatOptions FromEnvironment() => new()
    {
        ApiKey = Environment.GetEnvironmentVariable(ApiKeyVariable) ?? "",
        AllowedEmails = ParseEmails(Environment.GetEnvironmentVariable(AllowedEmailsVariable)),
        Port = int.TryParse(Environment.GetEnvironmentVariable(PortVariable), out var port) ? port : null,
    };
}
