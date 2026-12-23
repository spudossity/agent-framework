using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using AgentSdk.Contracts;
using AgentSdk.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentSdk.Tests;

public sealed class McpFixture : IAsyncLifetime
{
    private WebApplication? _app;

    public List<(string? Authorization, string? Traceparent, string Body)> Seen { get; } = [];

    public Uri Endpoint { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddMcpServer()
            .WithHttpTransport()
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult
            {
                Tools =
                [
                    new Tool { Name = "query", InputSchema = TestData.Json("""{"type":"object"}""") },
                    new Tool { Name = "delete", InputSchema = TestData.Json("""{"type":"object"}""") },
                ],
            }))
            .WithCallToolHandler((context, _) => ValueTask.FromResult(new CallToolResult
            {
                Content = [new TextContentBlock { Text = "ok:" + context.Params?.Name }],
                IsError = context.Params?.Name == "fail",
            }));
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            context.Request.EnableBuffering();
            using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
            var body = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;
            Seen.Add((context.Request.Headers.Authorization.FirstOrDefault(), context.Request.Headers["traceparent"].FirstOrDefault(), body));
            await next(context);
        });
        _app.MapMcp("/mcp");
        await _app.StartAsync();
        Endpoint = new Uri(_app.Urls.First().TrimEnd('/') + "/mcp");
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    public static HttpClient CreateHttpClient(Func<CancellationToken, Task<string?>>? tokenProvider = null, string? tokenPath = null, Uri? gateway = null)
    {
        var handler = new ProjectedTokenHandler(tokenProvider, tokenPath, gateway) { InnerHandler = new HttpClientHandler() };
        return new HttpClient(handler);
    }

    public McpToolClient CreateClient(ToolPolicy? policy = null, Func<CancellationToken, Task<string?>>? tokenProvider = null, string? tokenPath = null) =>
        new(new Dictionary<string, Uri> { ["search"] = Endpoint }, policy ?? TestData.Policy, "orchestrator", CreateHttpClient(tokenProvider, tokenPath, Endpoint));
}

public class McpTests : IClassFixture<McpFixture>
{
    private readonly McpFixture _fixture;

    public McpTests(McpFixture fixture)
    {
        _fixture = fixture;
        _fixture.Seen.Clear();
    }

    [Fact]
    public async Task CallToolPropagatesTraceparent()
    {
        using var capture = new SpanCapture();
        await using var client = _fixture.CreateClient();
        ToolResult result;
        string traceId;
        using (var parent = new Activity("parent").Start())
        {
            result = await client.CallToolAsync("search/query", TestData.Json("""{"q": "x"}"""));
            traceId = parent.TraceId.ToHexString();
        }

        Assert.False(result.IsError);
        Assert.Contains("ok:query", result.Content[0].GetRawText());
        var call = Assert.Single(_fixture.Seen, s => s.Body.Contains("\"tools/call\"", StringComparison.Ordinal));
        Assert.NotNull(call.Traceparent);
        Assert.Equal(traceId, call.Traceparent!.Split('-')[1]);
        var body = JsonDocument.Parse(call.Body).RootElement;
        Assert.Equal(call.Traceparent, body.GetProperty("params").GetProperty("_meta").GetProperty("traceparent").GetString());

        var span = Assert.Single(capture.Spans, s => s.DisplayName == "mcp.tools/call");
        Assert.Equal("search/query", span.GetTagItem("mcp.tool.name"));
        Assert.Equal("orchestrator", span.GetTagItem("agent.name"));
    }

    [Theory]
    [InlineData("search/delete")]
    [InlineData("other/query")]
    public async Task PolicyRejectsBeforeNetwork(string tool)
    {
        await using var client = _fixture.CreateClient();
        await Assert.ThrowsAsync<ToolNotAllowedException>(() => client.CallToolAsync(tool, TestData.Json("{}")));
        Assert.Empty(_fixture.Seen);
    }

    [Fact]
    public async Task ApprovalRequiredFailsClosedBeforeNetwork()
    {
        await using var client = _fixture.CreateClient();
        await Assert.ThrowsAsync<ToolApprovalRequiredException>(() => client.CallToolAsync("search/write", TestData.Json("{}")));
        Assert.Empty(_fixture.Seen);
    }

    [Fact]
    public async Task ListToolsFiltersByPolicy()
    {
        await using var client = _fixture.CreateClient();
        var tools = await client.ListToolsAsync("search");
        Assert.Equal(["query"], tools.Select(t => t.Name));
    }

    [Fact]
    public async Task TokenProviderIsCalledPerRequest()
    {
        var n = 0;
        await using var client = _fixture.CreateClient(tokenProvider: _ => Task.FromResult<string?>("token-" + Interlocked.Increment(ref n)));
        await client.CallToolAsync("search/query", TestData.Json("{}"));
        await client.CallToolAsync("search/query", TestData.Json("{}"));
        var auths = _fixture.Seen.Where(s => s.Body.Contains("tools/call", StringComparison.Ordinal)).Select(s => s.Authorization).ToList();
        Assert.Equal(2, auths.Count); Assert.Equal(2, auths.Distinct().Count()); Assert.All(auths, a => Assert.StartsWith("Bearer token-", a));
    }

    [Fact]
    public async Task TokenPathReadsRotatedFile()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await File.WriteAllTextAsync(path, "old\n");
            await using var client = _fixture.CreateClient(tokenPath: path);
            await client.CallToolAsync("search/query", TestData.Json("{}"));
            await File.WriteAllTextAsync(path, "new\n");
            await client.CallToolAsync("search/query", TestData.Json("{}"));
            var auths = _fixture.Seen.Where(s => s.Body.Contains("tools/call", StringComparison.Ordinal)).Select(s => s.Authorization).ToList();
            Assert.Equal(["Bearer old", "Bearer new"], auths);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task NoAuthorizationWithoutToken()
    {
        await using var client = _fixture.CreateClient(tokenProvider: _ => Task.FromResult<string?>(null));
        await client.CallToolAsync("search/query", TestData.Json("{}"));
        Assert.All(_fixture.Seen, s => Assert.Null(s.Authorization));
    }

    [Fact]
    public async Task TransientConnectFailureDoesNotPoisonServer()
    {
        var calls = 0;
        await using var client = _fixture.CreateClient(tokenProvider: _ =>
            Interlocked.Increment(ref calls) == 1
                ? throw new IOException("transient token read failure")
                : Task.FromResult<string?>("token"));

        await Assert.ThrowsAsync<IOException>(() => client.CallToolAsync("search/query", TestData.Json("{}")));
        var result = await client.CallToolAsync("search/query", TestData.Json("{}"));

        Assert.False(result.IsError);
        Assert.Contains("ok:query", result.Content[0].GetRawText());
    }

    [Fact]
    public async Task DisposeAsyncDisposesTransport()
    {
        var client = _fixture.CreateClient();
        await client.CallToolAsync("search/query", TestData.Json("{}"));
        var transport = (HttpClient)typeof(McpToolClient)
            .GetField("_transport", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(client)!;

        await client.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => transport.GetAsync(_fixture.Endpoint));
    }

    [Fact]
    public async Task MissingTokenFileFailsClosedAfterPolicyCheck()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        await using var client = _fixture.CreateClient(tokenPath: missing);
        await Assert.ThrowsAsync<ToolNotAllowedException>(() => client.CallToolAsync("search/delete", TestData.Json("{}")));
        await Assert.ThrowsAsync<FileNotFoundException>(() => client.CallToolAsync("search/query", TestData.Json("{}")));
    }
}

public sealed class RestartableMcpServer : IAsyncDisposable
{
    private readonly int _port;
    private WebApplication? _app;

    private RestartableMcpServer(int port)
    {
        _port = port;
    }

    public Uri Endpoint { get; private set; } = null!;

    public TaskCompletionSource? Hold { get; set; }

    public static async Task<RestartableMcpServer> StartAsync(int port = 0)
    {
        var server = new RestartableMcpServer(port);
        await server.StartAsync();
        return server;
    }

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(_port == 0 ? "http://127.0.0.1:0" : $"http://127.0.0.1:{_port}");
        builder.Services.AddMcpServer()
            .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateful)
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult
            {
                Tools = [new Tool { Name = "query", InputSchema = TestData.Json("""{"type":"object"}""") }],
            }))
            .WithCallToolHandler((context, _) => ValueTask.FromResult(new CallToolResult
            {
                Content = [new TextContentBlock { Text = "ok:" + context.Params?.Name }],
            }));
        _app = builder.Build();
        _app.Use(async (_, next) =>
        {
            if (Hold is { } hold)
            {
                await hold.Task;
            }
            await next(_);
        });
        _app.MapMcp("/mcp");
        await _app.StartAsync();
        Endpoint = new Uri(_app.Urls.First().TrimEnd('/') + "/mcp");
    }

    public async Task StopAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
            _app = null;
        }
    }

    public async Task RestartAsync()
    {
        await StopAsync();
        var restarted = new RestartableMcpServer(Endpoint.Port);
        await restarted.StartAsync();
        _app = restarted._app;
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}

public class McpSessionTests
{
    private static readonly JsonElement EmptyArgs = TestData.Json("{}");

    private static readonly ToolPolicy Policy = new()
    {
        Agents = new Dictionary<string, AgentToolRules> { ["orchestrator"] = new() { AllowTools = ["search/query", "slow/query"] } },
    };

    private static McpToolClient CreateClient(Dictionary<string, Uri> servers) =>
        new(servers, Policy, "orchestrator", McpFixture.CreateHttpClient());

    private static Dictionary<string, McpClient> CachedClients(McpToolClient client)
    {
        var sessions = (System.Collections.IDictionary)typeof(McpToolClient)
            .GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(client)!;
        return sessions.Keys.Cast<string>().ToDictionary(
            k => k,
            k => (McpClient)sessions[k]!.GetType().GetProperty("Client")!.GetValue(sessions[k])!,
            StringComparer.Ordinal);
    }

    [Fact]
    public async Task CallToolReconnectsAfterServerRestart()
    {
        await using var server = await RestartableMcpServer.StartAsync();
        await using var client = CreateClient(new Dictionary<string, Uri> { ["search"] = server.Endpoint });
        Assert.False((await client.CallToolAsync("search/query", EmptyArgs)).IsError);
        var first = CachedClients(client)["search"];

        await server.StopAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CallToolAsync("search/query", EmptyArgs));
        Assert.Empty(CachedClients(client));
        Assert.True(first.Completion.IsCompleted);

        await server.RestartAsync();
        var result = await client.CallToolAsync("search/query", EmptyArgs);

        Assert.False(result.IsError);
        Assert.Contains("ok:query", result.Content[0].GetRawText());
        Assert.NotSame(first, CachedClients(client)["search"]);
    }

    [Fact]
    public async Task ListToolsReconnectsAfterSessionLost()
    {
        await using var server = await RestartableMcpServer.StartAsync();
        await using var client = CreateClient(new Dictionary<string, Uri> { ["search"] = server.Endpoint });
        Assert.Equal(["query"], (await client.ListToolsAsync("search")).Select(t => t.Name));
        var first = CachedClients(client)["search"];

        await server.RestartAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.ListToolsAsync("search"));
        Assert.Empty(CachedClients(client));
        Assert.True(first.Completion.IsCompleted);

        Assert.Equal(["query"], (await client.ListToolsAsync("search")).Select(t => t.Name));
        Assert.NotSame(first, CachedClients(client)["search"]);
    }

    [Fact]
    public async Task CallerCancellationKeepsCachedSession()
    {
        await using var server = await RestartableMcpServer.StartAsync();
        await using var client = CreateClient(new Dictionary<string, Uri> { ["search"] = server.Endpoint });
        await client.CallToolAsync("search/query", EmptyArgs);
        var first = CachedClients(client)["search"];

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CallToolAsync("search/query", EmptyArgs, cts.Token));

        Assert.Same(first, CachedClients(client)["search"]);
    }

    [Fact]
    public async Task SlowServerConnectDoesNotBlockOtherServers()
    {
        await using var slow = await RestartableMcpServer.StartAsync();
        await using var fast = await RestartableMcpServer.StartAsync();
        await using var client = CreateClient(new Dictionary<string, Uri> { ["slow"] = slow.Endpoint, ["search"] = fast.Endpoint });
        slow.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var slowCall = client.ListToolsAsync("slow");
        try
        {
            var tools = await client.ListToolsAsync("search").WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(["query"], tools.Select(t => t.Name));
            Assert.False(slowCall.IsCompleted);
        }
        finally
        {
            slow.Hold.SetResult();
        }
        Assert.Equal(["query"], (await slowCall).Select(t => t.Name));
    }

    [Fact]
    public async Task DisposeAsyncDisposesAllCachedClients()
    {
        await using var a = await RestartableMcpServer.StartAsync();
        await using var b = await RestartableMcpServer.StartAsync();
        var client = CreateClient(new Dictionary<string, Uri> { ["slow"] = a.Endpoint, ["search"] = b.Endpoint });
        await client.ListToolsAsync("slow");
        await client.ListToolsAsync("search");
        var cached = CachedClients(client).Values.ToList();
        Assert.Equal(2, cached.Count);

        await client.DisposeAsync();

        Assert.Empty(CachedClients(client));
        foreach (var mcp in cached)
        {
            Assert.True(mcp.Completion.IsCompleted);
        }
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ListToolsAsync("search"));
    }
}
