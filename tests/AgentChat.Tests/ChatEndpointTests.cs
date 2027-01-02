using System.Net;
using System.Text.Json;
using AgentChat;
using AgentSdk.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Http;

namespace AgentChat.Tests;

public sealed class ChatEndpointTests
{
    private static ScriptedBackend Echo() => new(r => ScriptedBackend.Completed(r, "hello"));

    // C4
    [Theory]
    [InlineData(null, Chat.Alice, HttpStatusCode.Unauthorized)]
    [InlineData("wrong", Chat.Alice, HttpStatusCode.Unauthorized)]
    [InlineData(Chat.Key, null, HttpStatusCode.Unauthorized)]
    [InlineData(Chat.Key, "  ", HttpStatusCode.Unauthorized)]
    [InlineData(Chat.Key, Chat.Mallory, HttpStatusCode.Forbidden)]
    public async Task C4_completions_rejects_bad_key_missing_email_and_unlisted_email(string? key, string? email, HttpStatusCode expected)
    {
        var backend = Echo();
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(key, email, "chat-1", Chat.Body("hi")));

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(0, backend.Sends);
    }

    // C4
    [Fact]
    public async Task C4_bad_key_wins_over_missing_email()
    {
        await using var app = await Chat.StartAsync(Echo());
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post("wrong", null, "chat-1", Chat.Body("hi")));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // C4
    [Fact]
    public async Task C4_allowlist_is_trimmed_and_case_insensitive()
    {
        await using var app = await Chat.StartAsync(Echo());
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(Chat.Key, "  ALICE@Example.Test ", "chat-1", Chat.Body("hi")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // C4
    [Fact]
    public async Task C4_empty_configuration_fails_closed()
    {
        var options = new AgentChatOptions();
        await using var app = await Chat.StartAsync(Echo(), options);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post("", Chat.Alice, "chat-1", Chat.Body("hi")));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // C4
    [Fact]
    public async Task C4_models_requires_the_same_auth()
    {
        await using var app = await Chat.StartAsync(Echo());
        using var client = app.GetTestClient();

        var anonymous = await client.GetAsync("/v1/models");
        var request = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        Chat.Headers(request, Chat.Key, Chat.Alice, null);
        var ok = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using var json = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
        Assert.Equal("list", json.RootElement.GetProperty("object").GetString());
        var ids = json.RootElement.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString()).ToArray();
        Assert.Equal(["orchestrator"], ids);
        Assert.All(json.RootElement.GetProperty("data").EnumerateArray(), m =>
        {
            Assert.Equal("model", m.GetProperty("object").GetString());
            Assert.Equal("spudossity", m.GetProperty("owned_by").GetString());
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("has space")]
    [InlineData("a/b")]
    public async Task Invalid_or_missing_chat_id_is_400(string? chatId)
    {
        var backend = Echo();
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, chatId, Chat.Body("hi")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, backend.Sends);
    }

    [Theory]
    [InlineData("specialist")]
    [InlineData("gpt-4")]
    public async Task Unknown_model_is_404_model_not_found(string model)
    {
        var backend = Echo();
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, "chat-1", Chat.Body("hi", model: model)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = json.RootElement.GetProperty("error");
        Assert.Equal("model_not_found", error.GetProperty("code").GetString());
        Assert.Equal("invalid_request_error", error.GetProperty("type").GetString());
        Assert.Equal(0, backend.Sends);
    }

    [Fact]
    public async Task Bad_messages_are_400()
    {
        await using var app = await Chat.StartAsync(Echo());
        using var client = app.GetTestClient();

        foreach (var body in new object[]
        {
            new { model = "orchestrator", messages = Array.Empty<object>() },
            new { model = "orchestrator", messages = new[] { new { role = "assistant", content = "x" } } },
            new { model = "orchestrator", messages = new[] { new { role = "user", content = "  " } } },
        })
        {
            var response = await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, "chat-1", body));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task Only_the_last_user_message_is_the_task_input_and_user_id_is_the_email_hash()
    {
        var body = new
        {
            model = "orchestrator",
            messages = new[]
            {
                new { role = "system", content = "be brief" },
                new { role = "user", content = "first" },
                new { role = "assistant", content = "reply" },
                new { role = "user", content = "second" },
            },
        };
        AgentSdk.Contracts.AgentTaskRequest? seen = null;
        var capturing = new ScriptedBackend(r =>
        {
            seen = r;
            return ScriptedBackend.Completed(r, "ok");
        });
        await using var app = await Chat.StartAsync(capturing);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(Chat.Key, " Alice@Example.Test", "chat-7", body));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(seen);
        Assert.Equal("second", seen.Input.GetProperty("text").GetString());
        Assert.Equal("chat-7", seen.SessionId);
        Assert.Equal(SessionMapping.UserIdFor(Chat.Alice), seen.UserId);
        Assert.DoesNotContain('@', seen.UserId);
        Assert.NotEqual(Guid.Empty, seen.TaskId);
    }

    [Fact]
    public async Task Each_request_gets_a_new_task_id()
    {
        var ids = new List<Guid>();
        var backend = new ScriptedBackend(r =>
        {
            ids.Add(r.TaskId);
            return ScriptedBackend.Completed(r, "ok");
        });
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();

        await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, "chat-1", Chat.Body("a")));
        await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, "chat-1", Chat.Body("b")));

        Assert.Equal(2, ids.Distinct().Count());
    }

    [Fact]
    public async Task Running_task_is_polled_until_it_completes()
    {
        var polls = 0;
        var backend = new ScriptedBackend(
            r => AgentSdk.Contracts.AgentTaskResult.Running(r.TaskId),
            id => ++polls < 3
                ? AgentSdk.Contracts.AgentTaskResult.Running(id)
                : new AgentSdk.Contracts.AgentTaskResult
                {
                    TaskId = id,
                    Status = AgentSdk.Contracts.TaskStatus.Completed,
                    Output = JsonSerializer.SerializeToElement(new { text = "done" }),
                });
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, "chat-1", Chat.Body("hi")));

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("done", json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("chat.completion", json.RootElement.GetProperty("object").GetString());
        Assert.Equal("stop", json.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
    }

    [Fact]
    public async Task Task_that_never_finishes_times_out_with_504()
    {
        var backend = new ScriptedBackend(r => AgentSdk.Contracts.AgentTaskResult.Running(r.TaskId), id => AgentSdk.Contracts.AgentTaskResult.Running(id));
        var options = new AgentChatOptions
        {
            ApiKey = Chat.Key,
            AllowedEmails = AgentChatOptions.ParseEmails(Chat.Alice),
            PollInterval = TimeSpan.FromMilliseconds(5),
            TaskTimeout = TimeSpan.FromMilliseconds(100),
        };
        await using var app = await Chat.StartAsync(backend, options);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, "chat-1", Chat.Body("hi")));

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
    }

    [Fact]
    public async Task Failed_task_is_502()
    {
        var backend = new ScriptedBackend(r => new AgentSdk.Contracts.AgentTaskResult { TaskId = r.TaskId, Status = AgentSdk.Contracts.TaskStatus.Failed });
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, "chat-1", Chat.Body("hi")));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    // The chat port serves only /v1/*; /v1/* is refused on every other port (so A2A on 8080 stays internal).
    [Theory]
    [InlineData(8081, "/v1/models", 8081, true)]
    [InlineData(8081, "/a2a", 8081, false)]
    [InlineData(8081, "/healthz", 8081, false)]
    [InlineData(8081, "/v1/models", 8080, false)]
    [InlineData(8081, "/a2a", 8080, true)]
    public async Task Port_isolation_keeps_chat_and_a2a_apart(int chatPort, string path, int localPort, bool reachesEndpoints)
    {
        var reached = false;
        var middleware = new ApplicationBuilder(new ServiceCollectionProvider());
        middleware.UseAgentChatPortIsolation(new AgentChatOptions { Port = chatPort });
        middleware.Run(_ =>
        {
            reached = true;
            return Task.CompletedTask;
        });
        var pipeline = middleware.Build();
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = localPort;
        context.Request.Path = path;

        await pipeline(context);

        Assert.Equal(reachesEndpoints, reached);
        if (!reachesEndpoints)
        {
            Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
        }
    }

    private sealed class ServiceCollectionProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
