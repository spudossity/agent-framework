extern alias McpGatewayHost;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AgentSdk.Contracts;
using McpGatewayHost::McpGateway.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace VerticalSlice.Tests;

internal sealed class FakeTokenReviewer : ITokenReviewer
{
    public Dictionary<string, string?> Tokens { get; } = new(StringComparer.Ordinal);

    public int Calls { get; private set; }

    public Task<TokenReviewResult> ReviewAsync(string bearerToken, CancellationToken cancellationToken)
    {
        Calls++;
        var username = Tokens.GetValueOrDefault(bearerToken);
        return Task.FromResult(new TokenReviewResult(CallerIdentity.TryParse(username)));
    }
}

internal sealed class GatewayFixture : IDisposable
{
    public const string Specialist = "system:serviceaccount:specialist-dev:specialist";
    public const string Policy = """
        {"agents":{
          "system:serviceaccount:specialist-dev:specialist":{"allow_tools":["mcp-gateway/http_get"],"require_approval":[]},
          "system:serviceaccount:other-dev:specialist":{"allow_tools":[],"require_approval":[]},
          "specialist":{"allow_tools":["mcp-gateway/http_get"],"require_approval":[]}
        }}
        """;

    private readonly string _policyPath = Path.Combine(Path.GetTempPath(), $"tool-policy-{Guid.NewGuid():N}.json");
    private readonly ServiceHost<McpGatewayHost::Program> _host;

    public GatewayFixture(string? policy = Policy, bool writePolicy = true)
    {
        if (writePolicy)
        {
            File.WriteAllText(_policyPath, policy);
        }
        Environment.SetEnvironmentVariable("TOOL_POLICY_PATH", _policyPath);
        _host = new ServiceHost<McpGatewayHost::Program>(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ITokenReviewer>();
            services.AddSingleton<ITokenReviewer>(Reviewer);
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Time);
        }));
    }

    public FakeTokenReviewer Reviewer { get; } = new();

    public ManualTime Time { get; } = new();

    public HttpClient Client => _host.CreateClient();

    public string PolicyPath => _policyPath;

    public void Dispose()
    {
        _host.Dispose();
        File.Delete(_policyPath);
        Environment.SetEnvironmentVariable("TOOL_POLICY_PATH", null);
    }
}

internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public class McpGatewaySecurityTests
{
    private static HttpRequestMessage Rpc(string body, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return request;
    }

    private const string ListTools = """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""";

    private static string CallTool(string name) =>
        "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":{\"url\":\"https://example.invalid/\"}}}";

    [Fact]
    public async Task HealthEndpointsStayUnauthenticated()
    {
        using var fixture = new GatewayFixture();
        var client = fixture.Client;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/readyz")).StatusCode);
        Assert.Equal(0, fixture.Reviewer.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown-token")]
    public async Task MissingOrInvalidTokenIsRejectedWith401(string? token)
    {
        using var fixture = new GatewayFixture();
        fixture.Reviewer.Tokens["user-token"] = "admin";
        var response = await fixture.Client.SendAsync(Rpc(ListTools, token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task NonServiceAccountUsernameIsRejectedWith401()
    {
        using var fixture = new GatewayFixture();
        fixture.Reviewer.Tokens["user-token"] = "kubernetes-admin";
        var response = await fixture.Client.SendAsync(Rpc(ListTools, "user-token"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ValidServiceAccountTokenIsAccepted()
    {
        using var fixture = new GatewayFixture();
        fixture.Reviewer.Tokens["good"] = GatewayFixture.Specialist;
        var response = await fixture.Client.SendAsync(Rpc(ListTools, "good"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("http_get", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AllowedToolReturns200AndDisallowedToolReturns403()
    {
        using var fixture = new GatewayFixture();
        fixture.Reviewer.Tokens["good"] = GatewayFixture.Specialist;
        fixture.Reviewer.Tokens["other-ns"] = "system:serviceaccount:other-dev:specialist";
        fixture.Reviewer.Tokens["unknown-sa"] = "system:serviceaccount:x-dev:nobody";
        var client = fixture.Client;

        var allowed = await client.SendAsync(Rpc(CallTool("http_get"), "good"));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        var deniedTool = await client.SendAsync(Rpc(CallTool("http_post"), "good"));
        Assert.Equal(HttpStatusCode.Forbidden, deniedTool.StatusCode);

        var crossNamespace = await client.SendAsync(Rpc(CallTool("http_get"), "other-ns"));
        Assert.Equal(HttpStatusCode.Forbidden, crossNamespace.StatusCode);

        var unknown = await client.SendAsync(Rpc(CallTool("http_get"), "unknown-sa"));
        Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
    }

    [Fact]
    public async Task BareServiceAccountNameInPolicyDoesNotGrantAccess()
    {
        using var fixture = new GatewayFixture("""{"agents":{"specialist":{"allow_tools":["mcp-gateway/http_get"],"require_approval":[]}}}""");
        fixture.Reviewer.Tokens["good"] = GatewayFixture.Specialist;
        var response = await fixture.Client.SendAsync(Rpc(CallTool("http_get"), "good"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task PositiveResultsAreCachedFor60SecondsOnly()
    {
        using var fixture = new GatewayFixture();
        var handler = new StubKubeHandler(authenticated: true, GatewayFixture.Specialist);
        var reviewer = new KubernetesTokenReviewer(
            new Uri("https://kubernetes.test"),
            "/nonexistent/token",
            "mcp-gateway",
            handler,
            fixture.Time);

        Assert.True((await reviewer.ReviewAsync("tok", CancellationToken.None)).Authenticated);
        Assert.True((await reviewer.ReviewAsync("tok", CancellationToken.None)).Authenticated);
        Assert.Equal(1, handler.Calls);

        fixture.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.True((await reviewer.ReviewAsync("tok", CancellationToken.None)).Authenticated);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task NegativeResultsAreNotCachedAndFailuresAreUnauthenticated()
    {
        var time = new ManualTime();
        var handler = new StubKubeHandler(authenticated: false, null);
        var reviewer = new KubernetesTokenReviewer(new Uri("https://kubernetes.test"), "/nonexistent/token", "mcp-gateway", handler, time);
        Assert.False((await reviewer.ReviewAsync("bad", CancellationToken.None)).Authenticated);
        Assert.False((await reviewer.ReviewAsync("bad", CancellationToken.None)).Authenticated);
        Assert.Equal(2, handler.Calls);

        var failing = new StubKubeHandler(authenticated: true, GatewayFixture.Specialist) { Status = HttpStatusCode.InternalServerError };
        var failingReviewer = new KubernetesTokenReviewer(new Uri("https://kubernetes.test"), "/nonexistent/token", "mcp-gateway", failing, time);
        Assert.False((await failingReviewer.ReviewAsync("tok", CancellationToken.None)).Authenticated);

        var wrongAudience = new StubKubeHandler(authenticated: true, GatewayFixture.Specialist) { Audience = "other" };
        var audienceReviewer = new KubernetesTokenReviewer(new Uri("https://kubernetes.test"), "/nonexistent/token", "mcp-gateway", wrongAudience, time);
        Assert.False((await audienceReviewer.ReviewAsync("tok", CancellationToken.None)).Authenticated);

        var human = new StubKubeHandler(authenticated: true, "admin");
        var humanReviewer = new KubernetesTokenReviewer(new Uri("https://kubernetes.test"), "/nonexistent/token", "mcp-gateway", human, time);
        Assert.False((await humanReviewer.ReviewAsync("tok", CancellationToken.None)).Authenticated);
    }

    [Fact]
    public async Task TokenReviewRequestCarriesAudienceAndBearerToken()
    {
        var handler = new StubKubeHandler(authenticated: true, GatewayFixture.Specialist);
        var reviewer = new KubernetesTokenReviewer(new Uri("https://kubernetes.test"), "/nonexistent/token", "mcp-gateway", handler, new ManualTime());
        await reviewer.ReviewAsync("caller-token", CancellationToken.None);
        Assert.Equal("/apis/authentication.k8s.io/v1/tokenreviews", handler.LastPath);
        Assert.Contains("\"audiences\":[\"mcp-gateway\"]", handler.LastBody);
        Assert.Contains("\"token\":\"caller-token\"", handler.LastBody);
    }

    [Fact]
    public void StartupFailsFastWhenPolicyMissingMalformedOrInconsistent()
    {
        using (var missing = new GatewayFixture(writePolicy: false))
        {
            Assert.ThrowsAny<Exception>(() => missing.Client);
        }
        using (var malformed = new GatewayFixture("{not json"))
        {
            Assert.ThrowsAny<Exception>(() => malformed.Client);
        }
        using (var inconsistent = new GatewayFixture("""{"agents":{"system:serviceaccount:a:b":{"allow_tools":[],"require_approval":["mcp-gateway/http_get"]}}}"""))
        {
            Assert.ThrowsAny<Exception>(() => inconsistent.Client);
        }

        var path = Path.Combine(Path.GetTempPath(), $"policy-{Guid.NewGuid():N}.json");
        Assert.Throws<InvalidOperationException>(() => ToolPolicyLoader.LoadFromFile(path));
        Assert.Throws<InvalidOperationException>(() => ToolPolicyLoader.LoadFromFile(""));
        File.WriteAllText(path, GatewayFixture.Policy);
        var policy = ToolPolicyLoader.LoadFromFile(path);
        Assert.True(policy.IsAllowed(GatewayFixture.Specialist, "mcp-gateway/http_get"));
        Assert.False(policy.IsAllowed("specialist", "mcp-gateway/nope"));
        File.Delete(path);
    }

    [Theory]
    [InlineData("system:serviceaccount:ns:sa", "ns", "sa")]
    [InlineData("system:serviceaccount:ns:", null, null)]
    [InlineData("system:serviceaccount:ns:sa:extra", null, null)]
    [InlineData("system:node:x", null, null)]
    [InlineData(null, null, null)]
    public void CallerIdentityParsesStrictly(string? username, string? ns, string? sa)
    {
        var identity = CallerIdentity.TryParse(username);
        if (ns is null)
        {
            Assert.Null(identity);
        }
        else
        {
            Assert.Equal(new CallerIdentity(username!, ns, sa!), identity);
        }
    }
}

internal sealed class StubKubeHandler(bool authenticated, string? username) : HttpMessageHandler
{
    public int Calls { get; private set; }

    public HttpStatusCode Status { get; set; } = HttpStatusCode.Created;

    public string? Audience { get; set; } = "mcp-gateway";

    public string LastPath { get; private set; } = "";

    public string LastBody { get; private set; } = "";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        LastPath = request.RequestUri!.AbsolutePath;
        LastBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var audiences = Audience is null ? "" : $$$""","audiences":["{{{Audience}}}"]""";
        var user = username is null ? "" : $$$""","user":{"username":"{{{username}}}"}""";
        var json = $$$"""{"kind":"TokenReview","status":{"authenticated":{{{(authenticated ? "true" : "false")}}}{{{user}}}{{{audiences}}}}}""";
        return new HttpResponseMessage(Status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
