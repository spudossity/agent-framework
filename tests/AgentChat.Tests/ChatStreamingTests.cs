using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;

namespace AgentChat.Tests;

public sealed class ChatStreamingTests
{
    // C8: the reply is sent as SSE after the run completes (the task API returns the finished result, not tokens).
    [Fact]
    public async Task C8_stream_is_event_stream_in_order_and_ends_with_done()
    {
        var text = new string('x', 50) + "é😀 tail";
        var backend = new ScriptedBackend(r => ScriptedBackend.Completed(r, text));
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, "chat-1", Chat.Body("hi", model: "orchestrator", stream: true)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.EndsWith("data: [DONE]\n\n", raw);

        var events = raw.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("data: [DONE]", events[^1]);
        var chunks = events[..^1].Select(e =>
        {
            Assert.StartsWith("data: ", e);
            return JsonDocument.Parse(e["data: ".Length..]).RootElement;
        }).ToList();

        Assert.All(chunks, c =>
        {
            Assert.Equal("chat.completion.chunk", c.GetProperty("object").GetString());
            Assert.Equal("orchestrator", c.GetProperty("model").GetString());
        });
        var first = chunks[0].GetProperty("choices")[0];
        Assert.Equal("assistant", first.GetProperty("delta").GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("finish_reason").ValueKind);

        var last = chunks[^1].GetProperty("choices")[0];
        Assert.Equal("stop", last.GetProperty("finish_reason").GetString());

        var content = chunks[1..^1].Select(c => c.GetProperty("choices")[0].GetProperty("delta").GetProperty("content").GetString()).ToList();
        Assert.True(content.Count > 1, "content is split into several chunks");
        Assert.Equal(text, string.Concat(content));
    }

    [Fact]
    public async Task Empty_reply_still_streams_role_stop_and_done()
    {
        var backend = new ScriptedBackend(r => ScriptedBackend.Completed(r, ""));
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, "chat-1", Chat.Body("hi", stream: true)));

        var events = (await response.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, events.Length);
        Assert.Equal("data: [DONE]", events[^1]);
    }

    [Fact]
    public async Task Non_stream_request_returns_one_json_completion()
    {
        var backend = new ScriptedBackend(r => ScriptedBackend.Completed(r, "hello"));
        await using var app = await Chat.StartAsync(backend);
        using var client = app.GetTestClient();

        var response = await client.SendAsync(Chat.Post(Chat.Key, Chat.Alice, "chat-1", Chat.Body("hi")));

        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.StartsWith("chatcmpl-", json.RootElement.GetProperty("id").GetString());
        Assert.Equal("orchestrator", json.RootElement.GetProperty("model").GetString());
        var message = json.RootElement.GetProperty("choices")[0].GetProperty("message");
        Assert.Equal("assistant", message.GetProperty("role").GetString());
        Assert.Equal("hello", message.GetProperty("content").GetString());
    }
}
