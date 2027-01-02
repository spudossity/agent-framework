using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentChat;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentChat.Tests;

internal static class Chat
{
    public const string Key = "test-key";
    public const string Alice = "alice@example.test";
    public const string Bob = "bob@example.test";
    public const string Mallory = "mallory@example.test";

    public static AgentChatOptions Options(int? port = null) => new()
    {
        ApiKey = Key,
        AllowedEmails = AgentChatOptions.ParseEmails($"{Alice}, {Bob}"),
        Port = port,
        PollInterval = TimeSpan.FromMilliseconds(5),
        TaskTimeout = TimeSpan.FromSeconds(5),
    };

    public static async Task<WebApplication> StartAsync(ITaskBackend backend, AgentChatOptions? options = null)
    {
        options ??= Options();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.UseAgentChatPortIsolation(options);
        app.MapAgentChat(options, backend);
        await app.StartAsync();
        return app;
    }

    public static HttpRequestMessage Post(string? key, string? email, string? chatId, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        Headers(request, key, email, chatId);
        return request;
    }

    public static void Headers(HttpRequestMessage request, string? key, string? email, string? chatId)
    {
        if (key is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        if (email is not null)
        {
            request.Headers.Add(SessionMapping.EmailHeader, email);
        }
        if (chatId is not null)
        {
            request.Headers.Add(SessionMapping.ChatIdHeader, chatId);
        }
    }

    public static object Body(string text, string model = "orchestrator", bool stream = false) => new
    {
        model,
        stream,
        messages = new[] { new { role = "user", content = text } },
    };
}

/// <summary>Stands in for the Temporal workflow: same session key rules, same load-then-append order.</summary>
internal sealed class SessionBackedBackend(ISessionStore store) : ITaskBackend
{
    public ConcurrentBag<AgentTaskRequest> Requests { get; } = [];

    public async Task<AgentTaskResult> SendAsync(AgentTaskRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        var key = new SessionKey("orchestrator", request.UserId!, request.SessionId!);
        var snapshot = await store.LoadAsync(key, 40, 64 * 1024, cancellationToken);
        var prior = snapshot.Messages.Select(m => m.GetProperty("content").GetString()).ToList();
        var text = request.Input.GetProperty("text").GetString()!;
        await store.AppendAsync(new SessionAppendRequest
        {
            Key = key,
            ExpectedVersion = snapshot.Version,
            IdempotencyKey = request.TaskId,
            Messages = [JsonSerializer.SerializeToElement(new { role = "user", content = text })],
        }, cancellationToken);
        var reply = "prior=[" + string.Join("|", prior) + "]";
        return new AgentTaskResult
        {
            TaskId = request.TaskId,
            Status = TaskStatus.Completed,
            Output = JsonSerializer.SerializeToElement(new { text = reply }),
        };
    }

    public Task<AgentTaskResult?> GetAsync(Guid taskId, CancellationToken cancellationToken = default) => Task.FromResult<AgentTaskResult?>(null);

    public Task<AgentTaskResult?> CancelAsync(Guid taskId, CancellationToken cancellationToken = default) => Task.FromResult<AgentTaskResult?>(null);

    public Task<bool> ReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
}

internal sealed class ScriptedBackend(Func<AgentTaskRequest, AgentTaskResult> send, Func<Guid, AgentTaskResult?>? get = null) : ITaskBackend
{
    public int Sends { get; private set; }

    public Task<AgentTaskResult> SendAsync(AgentTaskRequest request, CancellationToken cancellationToken = default)
    {
        Sends++;
        return Task.FromResult(send(request));
    }

    public Task<AgentTaskResult?> GetAsync(Guid taskId, CancellationToken cancellationToken = default) => Task.FromResult(get?.Invoke(taskId));

    public Task<AgentTaskResult?> CancelAsync(Guid taskId, CancellationToken cancellationToken = default) => Task.FromResult<AgentTaskResult?>(null);

    public Task<bool> ReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

    public static AgentTaskResult Completed(AgentTaskRequest request, string text) => new()
    {
        TaskId = request.TaskId,
        Status = TaskStatus.Completed,
        Output = JsonSerializer.SerializeToElement(new { text }),
    };
}
