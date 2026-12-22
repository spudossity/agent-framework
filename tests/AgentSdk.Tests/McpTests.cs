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

    public static HttpClient CreateHttpClient(Func<CancellationToken, Task<string?>>? tokenProvider = null, string? tokenPath = null)
    {
        var handler = new ProjectedTokenHandler(tokenProvider, tokenPath) { InnerHandler = new HttpClientHandler() };
        return new HttpClient(handler);
    }

    public McpToolClient CreateClient(ToolPolicy? policy = null, Func<CancellationToken, Task<string?>>? tokenProvider = null, string? tokenPath = null) =>
        new(new Dictionary<string, Uri> { ["search"] = Endpoint }, policy ?? TestData.Policy, "orchestrator", CreateHttpClient(tokenProvider, tokenPath));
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
