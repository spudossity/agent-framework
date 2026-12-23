extern alias McpGatewayHost;

using System.Net;
using System.Text;
using AgentSdk.Kubernetes;
using McpGatewayHost::McpGateway.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace VerticalSlice.Tests;

public class GatewayReviewRegressionTests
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
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }
        return request;
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":123}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":123}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":null}}""")]
    [InlineData("""[1, "x", {"method":{}}]""")]
    public async Task NonStringJsonRpcFieldsDoNotReturn500(string body)
    {
        using var fixture = new GatewayFixture();
        fixture.Reviewer.Tokens["good"] = GatewayFixture.Specialist;
        var response = await fixture.Client.SendAsync(Rpc(body, "good"));
        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Fact]
    public async Task OversizedMcpBodyIsRejectedWith413()
    {
        using var fixture = new GatewayFixture();
        fixture.Reviewer.Tokens["good"] = GatewayFixture.Specialist;
        var body = """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{"pad":" """ + new string('x', ToolPolicyMiddleware.MaxBodyBytes) + "\"}}";
        var response = await fixture.Client.SendAsync(Rpc(body, "good"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task PolicyMiddlewareFailsClosedWhenCallerIdentityIsMissing()
    {
        var called = false;
        var middleware = new ToolPolicyMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }, new ToolPolicyEnforcer(new AgentSdk.Contracts.ToolPolicy(), NullLogger<ToolPolicyEnforcer>.Instance));
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.Method = "POST";
        context.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(context);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.False(called);

        var health = new DefaultHttpContext();
        health.Request.Path = "/healthz";
        await middleware.InvokeAsync(health);
        Assert.True(called);
    }

    [Fact]
    public async Task NonStringAudienceElementsAreIgnoredWithoutThrowing()
    {
        var handler = new AudienceShapeHandler();
        var reviewer = new KubernetesTokenReviewer(new Uri("https://kubernetes.test"), "/nonexistent/token", "mcp-gateway", handler, new ManualTime());
        var result = await reviewer.ReviewAsync("tok", CancellationToken.None);
        Assert.True(result.Authenticated);
    }

    [Fact]
    public async Task TokenCacheIsBounded()
    {
        var handler = new AudienceShapeHandler();
        var reviewer = new KubernetesTokenReviewer(new Uri("https://kubernetes.test"), "/nonexistent/token", "mcp-gateway", handler, new ManualTime());
        for (var i = 0; i < KubernetesTokenReviewer.CacheSizeLimit + 50; i++)
        {
            await reviewer.ReviewAsync("tok-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), CancellationToken.None);
        }
        Assert.InRange(reviewer.CachedTokenCount, 1, KubernetesTokenReviewer.CacheSizeLimit);
    }
}

internal sealed class AudienceShapeHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        const string json = """{"status":{"authenticated":true,"user":{"username":"system:serviceaccount:specialist-dev:specialist"},"audiences":[1,{"a":1},"mcp-gateway"]}}""";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
    }
}

public class GatewayTlsNameCheckTests
{
    [Theory]
    [InlineData(System.Net.Security.SslPolicyErrors.None, false)]
    [InlineData(System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors, false)]
    [InlineData(System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch, true)]
    [InlineData(System.Net.Security.SslPolicyErrors.RemoteCertificateNotAvailable, true)]
    public void GatewayRejectsHostnameErrors(System.Net.Security.SslPolicyErrors errors, bool expected) =>
        Assert.Equal(expected, InClusterKubernetesClient.HasNameError(errors));
}

public sealed class ReviewerTokenHeaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reviewer-token-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task ReviewerSendsNoAuthorizationHeaderWhenTokenFileIsMissing()
    {
        var handler = new RecordingKubeHandler("""{"status":{"authenticated":false}}""");
        using var reviewer = new KubernetesTokenReviewer(new Uri("https://kubernetes.test"), Path.Combine(_dir, "missing"), "mcp-gateway", handler, TimeProvider.System);

        await reviewer.ReviewAsync("caller", CancellationToken.None);

        Assert.Null(Assert.Single(handler.Authorization));
    }

    [Fact]
    public async Task ReviewerSendsTokenFileAsBearerToken()
    {
        var path = Path.Combine(_dir, "token");
        await File.WriteAllTextAsync(path, "sa-token\n");
        var handler = new RecordingKubeHandler("""{"status":{"authenticated":false}}""");
        using var reviewer = new KubernetesTokenReviewer(new Uri("https://kubernetes.test"), path, "mcp-gateway", handler, TimeProvider.System);

        await reviewer.ReviewAsync("caller", CancellationToken.None);

        Assert.Equal("Bearer sa-token", Assert.Single(handler.Authorization));
    }
}

internal sealed class RecordingKubeHandler(string body) : HttpMessageHandler
{
    public List<string?> Authorization { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Authorization.Add(request.Headers.Authorization?.ToString());
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
