using System.Security.Cryptography;
using System.Text;
using AgentSdk.Sessions;

namespace AgentChat;

public static class SessionMapping
{
    public const string EmailHeader = "X-OpenWebUI-User-Email";
    public const string ChatIdHeader = "X-OpenWebUI-Chat-Id";

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    /// <summary>Lowercase hex SHA-256 of the trimmed, lowercased email. Emails contain '@', which SessionIds rejects.</summary>
    public static string UserIdFor(string email) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeEmail(email))));

    public static bool TryGetSessionId(string? chatId, out string sessionId)
    {
        sessionId = chatId ?? "";
        return SessionIds.IsValid(chatId);
    }

    public static SessionKey KeyFor(string agentName, string email, string chatId) =>
        new(agentName, UserIdFor(email), chatId);
}
