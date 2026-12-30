using System.ComponentModel;
using System.Text.Json;
using AgentSdk.Contracts;
using DependencySteward;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace DependencySteward.Tests;

internal sealed class FakeGatewayHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeGatewayHost(WebApplication app, Uri address)
    {
        _app = app;
        Address = address;
    }

    public Uri Address { get; }

    public static async Task<FakeGatewayHost> StartAsync(FakeGateway gateway)
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.AddSingleton(gateway);
        builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<FakeGatewayTools>();
        var app = builder.Build();
        app.MapMcp("/mcp");
        await app.StartAsync();
        return new FakeGatewayHost(app, new Uri($"http://127.0.0.1:{port}"));
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

[McpServerToolType]
internal sealed class FakeGatewayTools(FakeGateway gateway)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private async Task<T> Call<T>(string tool, object args)
    {
        var result = await gateway.CallToolAsync("mcp-gateway/" + tool, JsonSerializer.SerializeToElement(args, Options));
        var text = result.Content[0].GetProperty("text").GetString()!;
        return JsonSerializer.Deserialize<T>(text, Options)!;
    }

    [McpServerTool(Name = "github_list_renovate_prs")]
    [Description("fake")]
    public Task<ListRenovatePrsResult> ListRenovatePrs(string? repo = null) =>
        Call<ListRenovatePrsResult>("github_list_renovate_prs", repo is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["repo"] = repo });

    [McpServerTool(Name = "github_get_pr")]
    [Description("fake")]
    public Task<GetPrResult> GetPr(string repo, int pr) => Call<GetPrResult>("github_get_pr", new { repo, pr });

    [McpServerTool(Name = "github_get_file")]
    [Description("fake")]
    public Task<GetFileResult> GetFile(string repo, string path, string? @ref = null) => Call<GetFileResult>("github_get_file", new { repo, path });

    [McpServerTool(Name = "osv_query")]
    [Description("fake")]
    public Task<OsvQueryResult> OsvQuery(string ecosystem, string name, string version) => Call<OsvQueryResult>("osv_query", new { ecosystem, name, version });

    [McpServerTool(Name = "github_comment_pr")]
    [Description("fake")]
    public Task<CommentPrResult> CommentPr(string repo, int pr, string body) => Call<CommentPrResult>("github_comment_pr", new { repo, pr, body });
}
