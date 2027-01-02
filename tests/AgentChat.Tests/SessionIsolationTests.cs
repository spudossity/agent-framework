using System.Net;
using System.Text.Json;
using AgentChat;
using AgentSdk.Sessions;
using Microsoft.AspNetCore.TestHost;

namespace AgentChat.Tests;

public sealed class SessionIsolationTests
{
    private const string ChatId = "shared-chat-id";

    // C5
    [Fact]
    public void C5_same_chat_id_from_two_emails_gives_two_session_keys()
    {
        var alice = SessionMapping.KeyFor("orchestrator", Chat.Alice, ChatId);
        var bob = SessionMapping.KeyFor("orchestrator", Chat.Bob, ChatId);

        Assert.NotEqual(alice, bob);
        Assert.NotEqual(alice.UserId, bob.UserId);
        Assert.Equal(ChatId, alice.SessionId);
        Assert.Equal(ChatId, bob.SessionId);
    }

    // C5
    [Fact]
    public void C5_user_id_is_lowercase_hex_sha256_of_the_trimmed_lowercased_email()
    {
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("alice@example.test"u8)).ToLowerInvariant();

        Assert.Equal(expected, SessionMapping.UserIdFor("  Alice@Example.TEST "));
        Assert.Matches("^[0-9a-f]{64}$", SessionMapping.UserIdFor(Chat.Alice));
        Assert.True(SessionIds.IsValid(SessionMapping.UserIdFor(Chat.Alice)));
    }

    // C5
    [Fact]
    public async Task C5_two_emails_cannot_read_each_others_session_in_the_store()
    {
        var store = new InMemorySessionStore();
        var aliceKey = SessionMapping.KeyFor("orchestrator", Chat.Alice, ChatId);
        var bobKey = SessionMapping.KeyFor("orchestrator", Chat.Bob, ChatId);
        await store.AppendAsync(new SessionAppendRequest
        {
            Key = aliceKey,
            ExpectedVersion = 0,
            IdempotencyKey = Guid.NewGuid(),
            Messages = [JsonSerializer.SerializeToElement(new { role = "user", content = "alice secret" })],
        });

        var bobView = await store.LoadAsync(bobKey, 40, 64 * 1024);
        var aliceView = await store.LoadAsync(aliceKey, 40, 64 * 1024);

        Assert.Empty(bobView.Messages);
        Assert.Single(aliceView.Messages);
    }

    // C13
    [Fact]
    public async Task C13_same_chat_id_sent_as_two_emails_returns_only_each_emails_own_session()
    {
        var backend = new SessionBackedBackend(new InMemorySessionStore());
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();

        Assert.Equal("prior=[]", await Reply(client, Chat.Alice, "alice-1"));
        Assert.Equal("prior=[]", await Reply(client, Chat.Bob, "bob-1"));
        Assert.Equal("prior=[alice-1]", await Reply(client, Chat.Alice, "alice-2"));
        Assert.Equal("prior=[bob-1]", await Reply(client, Chat.Bob, "bob-2"));
        Assert.Equal("prior=[alice-1|alice-2]", await Reply(client, Chat.Alice, "alice-3"));
    }

    // C13: a write or continue by the other email does not change or extend the first email's session.
    [Fact]
    public async Task C13_a_write_by_the_other_email_does_not_extend_the_first_session()
    {
        var store = new InMemorySessionStore();
        var backend = new SessionBackedBackend(store);
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();
        await Reply(client, Chat.Alice, "alice-1");
        var aliceKey = SessionMapping.KeyFor("orchestrator", Chat.Alice, ChatId);
        var before = await store.LoadAsync(aliceKey, 40, 64 * 1024);

        await Reply(client, Chat.Bob, "bob-writes");
        await Reply(client, Chat.Bob, "bob-continues");

        var after = await store.LoadAsync(aliceKey, 40, 64 * 1024);
        Assert.Equal(before.Version, after.Version);
        Assert.Single(after.Messages);
        Assert.Equal("alice-1", after.Messages[0].GetProperty("content").GetString());
        Assert.Equal(2, backend.Requests.Select(r => r.UserId).Distinct().Count());
        Assert.All(backend.Requests, r => Assert.Equal(ChatId, r.SessionId));
    }

    // C13: a disallowed email never reaches the session store.
    [Fact]
    public async Task C13_a_disallowed_email_cannot_touch_an_existing_chat_id()
    {
        var backend = new SessionBackedBackend(new InMemorySessionStore());
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();
        await Reply(client, Chat.Alice, "alice-1");

        var response = await client.SendAsync(Chat.Post(Chat.Key, Chat.Mallory, ChatId, Chat.Body("steal")));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Single(backend.Requests);
    }

    private static async Task<string> Reply(HttpClient client, string email, string text)
    {
        var response = await client.SendAsync(Chat.Post(Chat.Key, email, ChatId, Chat.Body(text)));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()!;
    }
}
