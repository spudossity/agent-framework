extern alias McpGatewayHost;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using McpGatewayHost::McpGateway;
using McpGatewayHost::McpGateway.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace VerticalSlice.Tests;

public class StewardGatewayPolicyTests
{
    public const string Steward = "system:serviceaccount:dependency-steward-dev:dependency-steward";

    private const string Policy = """
        {"agents":{
          "system:serviceaccount:specialist-dev:specialist":{"allow_tools":["mcp-gateway/http_get"],"require_approval":[]},
          "system:serviceaccount:dependency-steward-dev:dependency-steward":{"allow_tools":["mcp-gateway/github_list_renovate_prs","mcp-gateway/github_get_pr","mcp-gateway/github_get_file","mcp-gateway/osv_query","mcp-gateway/github_comment_pr"],"require_approval":[]}
        }}
        """;

    internal sealed class Host : IDisposable
    {
        private readonly string _policyPath = Path.Combine(Path.GetTempPath(), $"tool-policy-{Guid.NewGuid():N}.json");
        private readonly ServiceHost<McpGatewayHost::Program> _host;
        private readonly Dictionary<string, string?> _env = new();

        public FakeUpstream Http { get; } = new();

        public FakeTokenReviewer Reviewer { get; } = new();

        public Host(bool configured = true)
        {
            foreach (var (name, value) in new[]
            {
                (StewardUpstream.AppIdVariable, "6360557"),
                (StewardUpstream.InstallationIdVariable, "196498888"),
                (StewardUpstream.PrivateKeyVariable, StewardHarness.PrivateKey),
            })
            {
                _env[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, configured ? value : null);
            }
            File.WriteAllText(_policyPath, Policy);
            _env["TOOL_POLICY_PATH"] = Environment.GetEnvironmentVariable("TOOL_POLICY_PATH");
            Environment.SetEnvironmentVariable("TOOL_POLICY_PATH", _policyPath);
            Reviewer.Tokens["steward"] = Steward;
            Reviewer.Tokens["specialist"] = GatewayFixture.Specialist;
            var upstream = new StewardUpstream(TimeProvider.System, Http, configured ? "6360557" : null, configured ? "196498888" : null, configured ? StewardHarness.PrivateKey : null);
            var harness = new StewardHarness(configured);
            Http.Respond = harness.Default;
            harness.Dispose();
            _host = new ServiceHost<McpGatewayHost::Program>(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<ITokenReviewer>();
                services.AddSingleton<ITokenReviewer>(Reviewer);
                services.RemoveAll<StewardUpstream>();
                services.AddSingleton(upstream);
            }));
        }

        public HttpClient Client => _host.CreateClient();

        public IServiceProvider Services => _host.Services;

        public void Dispose()
        {
            _host.Dispose();
            File.Delete(_policyPath);
            foreach (var (name, value) in _env)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    internal static HttpRequestMessage Rpc(string body, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return request;
    }

    internal static string Call(string tool, string arguments = "{}") =>
        "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + arguments + "}}";

    internal static JsonElement ToolPayload(string response)
    {
        var json = response.Contains("data:", StringComparison.Ordinal)
            ? response.Split('\n').First(l => l.StartsWith("data:", StringComparison.Ordinal))[5..]
            : response;
        using var doc = JsonDocument.Parse(json);
        var text = doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public static TheoryData<string, string> StewardTools => new()
    {
        { "github_list_renovate_prs", "{}" },
        { "github_get_pr", """{"repo":"spudossity/gitops","pr":1}""" },
        { "github_get_file", """{"repo":"spudossity/gitops","path":"mirror/images.yaml"}""" },
        { "osv_query", """{"ecosystem":"npm","name":"a","version":"1"}""" },
        { "github_comment_pr", """{"repo":"spudossity/gitops","pr":1,"body":"note"}""" },
    };

    [Theory]
    [MemberData(nameof(StewardTools))]
    public async Task StewardCanCallEachTool(string tool, string arguments)
    {
        using var host = new Host();
        var response = await host.Client.SendAsync(Rpc(Call(tool, arguments), "steward"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = ToolPayload(await response.Content.ReadAsStringAsync());
        Assert.True(payload.TryGetProperty("error", out var error), payload.GetRawText());
        Assert.NotEqual("github app not configured", error.ValueKind == JsonValueKind.String ? error.GetString() : null);
    }

    [Theory]
    [MemberData(nameof(StewardTools))]
    public async Task SpecialistIsDeniedEachStewardToolWith403(string tool, string arguments)
    {
        using var host = new Host();
        var response = await host.Client.SendAsync(Rpc(Call(tool, arguments), "specialist"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(host.Http.Requests);
    }

    [Fact]
    public async Task StewardIsDeniedHttpGet()
    {
        using var host = new Host();
        var response = await host.Client.SendAsync(Rpc(Call("http_get", """{"url":"https://example.invalid/"}"""), "steward"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(StewardTools))]
    public async Task MissingTokenIsRejectedWith401(string tool, string arguments)
    {
        using var host = new Host();
        var response = await host.Client.SendAsync(Rpc(Call(tool, arguments), null));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(host.Http.Requests);
    }

    [Fact]
    public async Task StewardListResultUsesSnakeCaseAndHidesToken()
    {
        using var host = new Host();
        var response = await host.Client.SendAsync(Rpc(Call("github_list_renovate_prs"), "steward"));
        var text = await response.Content.ReadAsStringAsync();
        var payload = ToolPayload(text);
        Assert.True(payload.TryGetProperty("pulls", out _), payload.GetRawText());
        Assert.DoesNotContain(StewardHarness.Token1, text);
    }

    [Fact]
    public async Task UnconfiguredGatewayStillServesAndStewardToolsReportNotConfigured()
    {
        using var host = new Host(configured: false);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/healthz")).StatusCode);
        var response = await host.Client.SendAsync(Rpc(Call("github_get_pr", """{"repo":"spudossity/gitops","pr":1}"""), "steward"));
        Assert.Equal("github app not configured", ToolPayload(await response.Content.ReadAsStringAsync()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task CallToolPolicyFilterIsRegistered()
    {
        using var host = new Host();
        _ = host.Client;
        var options = host.Services.GetRequiredService<IOptions<McpServerOptions>>().Value;
        Assert.Contains(ToolPolicyCallToolFilter.EnforcePolicy, options.Filters.Request.CallToolFilters ?? []);
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"http_get","name":"github_comment_pr","arguments":{"repo":"spudossity/gitops","pr":1,"body":"x"}}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"github_comment_pr","name":"http_get","arguments":{"url":"https://example.invalid/"}}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"na\u006de":"github_comment_pr","name":"http_get","arguments":{}}}""")]
    public async Task DuplicateNameKeysAreRejectedWith400(string body)
    {
        using var host = new Host();
        foreach (var token in new[] { "specialist", "steward" })
        {
            var response = await host.Client.SendAsync(Rpc(body, token));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("invalid_json", await response.Content.ReadAsStringAsync());
        }
        Assert.Empty(host.Http.Requests);
    }

    public static TheoryData<string> DuplicateEnvelopeBodies =>
    [
        Call("http_get").Replace("\"name\":\"http_get\"", "\"name\":\"http_get\",\"name\":\"github_comment_pr\""),
        Call("http_get").Replace("\"name\":\"http_get\"", "\"name\":\"http_get\",\"Name\":\"github_comment_pr\""),
        Call("http_get").Replace("\"name\":\"http_get\"", "\"Name\":\"github_comment_pr\",\"NAME\":\"http_get\""),
        Call("http_get").Replace("\"method\":\"tools/call\"", "\"method\":\"tools/call\",\"method\":\"tools/list\""),
        Call("http_get").Replace("\"method\":\"tools/call\"", "\"method\":\"tools/list\",\"Method\":\"tools/call\""),
        Call("http_get").Replace("\"params\":{", "\"params\":{\"name\":\"github_comment_pr\"},\"params\":{"),
        Call("http_get").Replace("\"params\":{", "\"params\":{\"name\":\"github_comment_pr\"},\"Params\":{"),
    ];

    [Theory]
    [MemberData(nameof(DuplicateEnvelopeBodies))]
    public async Task DuplicateEnvelopeKeysAreRejectedWith400(string body)
    {
        using var host = new Host();
        foreach (var token in new[] { "specialist", "steward" })
        {
            var response = await host.Client.SendAsync(Rpc(body, token));
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, body + " -> " + (int)response.StatusCode);
            Assert.Contains("invalid_json", await response.Content.ReadAsStringAsync());
        }
        Assert.Empty(host.Http.Requests);
    }

    [Fact]
    public async Task SameKeyNameInDifferentObjectsIsAccepted()
    {
        using var host = new Host();
        var response = await host.Client.SendAsync(Rpc(Call("osv_query", """{"ecosystem":"npm","name":"a","version":"1"}"""), "steward"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
