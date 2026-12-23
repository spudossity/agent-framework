extern alias ClusterMetaHost;
extern alias McpGatewayHost;
extern alias OrchestratorHost;
extern alias SpecialistHost;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Model;
using AgentSdk.Temporal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Temporalio.Client;
using Temporalio.Testing;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace VerticalSlice.Tests;

internal sealed record Seen(string Path, string? Traceparent, string? TraceId, string Body, string? Authorization = null);

internal sealed class TraceCapture
{
    public ConcurrentQueue<Seen> Requests { get; } = new();
}

internal sealed class CaptureStartupFilter(TraceCapture capture) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            context.Request.EnableBuffering();
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
            var body = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;
            await nextMiddleware(context);
            capture.Requests.Enqueue(new Seen(
                context.Request.Path,
                context.Request.Headers["traceparent"].FirstOrDefault(),
                Activity.Current?.TraceId.ToHexString(),
                body,
                context.Request.Headers.Authorization.FirstOrDefault()));
        });
        next(app);
    };
}

internal sealed class ScriptedModel(Func<IReadOnlyList<JsonElement>, ModelTurnResult> script) : IModelClient
{
    public ConcurrentQueue<IReadOnlyList<JsonElement>> Calls { get; } = new();

    public Task<ModelTurnResult> CompleteAsync(
        ModelAlias modelAlias,
        IReadOnlyList<JsonElement> messages,
        IReadOnlyList<JsonElement>? tools = null,
        string? agentName = null,
        int? maxCompletionTokens = null,
        CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(messages);
        return Task.FromResult(script(messages));
    }
}

internal sealed class ServiceHost<TProgram>(Action<IWebHostBuilder>? configure = null) : WebApplicationFactory<TProgram>
    where TProgram : class
{
    public TraceCapture Capture { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting(WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        builder.ConfigureLogging(logging => logging.ClearProviders());
        builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(new CaptureStartupFilter(Capture)));
        configure?.Invoke(builder);
    }

    public Uri StartAndGetAddress()
    {
        UseKestrel();
        StartServer();
        var addresses = Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        return new Uri(addresses.First());
    }
}

internal sealed class Upstream : IAsyncDisposable
{
    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private readonly WebApplication _app;

    private Upstream(WebApplication app, Uri address)
    {
        _app = app;
        Address = address;
    }

    public Uri Address { get; }

    public int Port => Address.Port;

    public ConcurrentQueue<(string Path, string? Authorization, string? Traceparent)> Requests { get; } = new();

    public static async Task<Upstream> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        var port = FreePort();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}", $"http://127.0.0.2:{port}");
        var app = builder.Build();
        Upstream? self = null;
        app.Use(async (context, next) =>
        {
            self!.Requests.Enqueue((context.Request.Path, context.Request.Headers.Authorization.FirstOrDefault(), context.Request.Headers["traceparent"].FirstOrDefault()));
            await next(context);
        });
        app.MapGet("/ok", () => Results.Text("hello from upstream", "text/plain"));
        app.MapGet("/other", () => Results.Text("other"));
        app.MapGet("/big", () => Results.Text(new string('x', 70 * 1024), "text/plain"));
        app.MapGet("/redirect", () => Results.Redirect("http://169.254.169.254/metadata/instance"));
        app.MapGet("/slow", async (HttpContext context) =>
        {
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync("start", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        });
        app.MapGet("/flaky", (HttpContext context) =>
        {
            var count = self!.Requests.Count(r => r.Path == "/flaky");
            return count < 2 ? Results.StatusCode(503) : Results.Text("recovered");
        });
        await app.StartAsync();
        self = new Upstream(app, new Uri(app.Urls.First(u => u.Contains("127.0.0.1", StringComparison.Ordinal))));
        return self;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

internal static class Slice
{
    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static ModelTurnResult Final(string text) => new() { Text = text, Output = JsonSerializer.SerializeToElement(new { text }), InputTokens = 3, OutputTokens = 2 };

    public static ModelTurnResult Tool(string id, string tool, string args) => new()
    {
        ToolCalls = [new ToolCall { CallId = id, Tool = tool, Arguments = Json(args) }],
        InputTokens = 3,
        OutputTokens = 2,
    };

    public static bool HasToolResult(IReadOnlyList<JsonElement> messages, string callId) =>
        messages.Any(m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("tool_call_id").GetString() == callId);

    public static async Task<AgentTaskResult> SendAsync(HttpClient client, AgentTaskRequest request, string? traceparent = null)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tasks/send",
            ["params"] = JsonNode.Parse(JsonDefaults.Serialize(request)),
        };
        AgentTaskResult result = AgentTaskResult.Running(request.TaskId);
        using var parent = traceparent is null ? null : new Activity("client").SetParentId(traceparent).Start();
        for (var i = 0; i < 200; i++)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/a2a")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            using var response = await client.SendAsync(message);
            var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.False(root.TryGetProperty("error", out var error), root.GetRawText());
            result = JsonDefaults.Deserialize<AgentTaskResult>(root.GetProperty("result"));
            if (result.IsTerminal)
            {
                return result;
            }
            body["method"] = "tasks/get";
            body["params"] = new JsonObject { ["task_id"] = request.TaskId.ToString() };
            await Task.Delay(100);
        }
        return result;
    }
}
