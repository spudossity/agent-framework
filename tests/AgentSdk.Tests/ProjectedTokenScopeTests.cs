using System.Net;
using AgentSdk.Contracts;
using AgentSdk.Mcp;

namespace AgentSdk.Tests;

public class ProjectedTokenScopeTests
{
    private const string Gateway = "http://mcp-gateway.agents.svc:8080/mcp";

    [Theory]
    [InlineData("http://mcp-gateway.agents.svc:8080/mcp")]
    [InlineData("http://MCP-Gateway.Agents.SVC:8080/mcp")]
    [InlineData("HTTP://mcp-gateway.agents.svc:8080/mcp")]
    [InlineData("http://mcp-gateway.agents.svc:8080/mcp/messages?sessionId=1")]
    public async Task TokenIsSentToGateway(string requestUri)
    {
        Assert.Equal("Bearer projected", await SendAsync(Gateway, requestUri));
    }

    [Theory]
    [InlineData("http://mcp-gateway.agents.svc/mcp", "http://mcp-gateway.agents.svc:80/mcp")]
    [InlineData("http://mcp-gateway.agents.svc:80/mcp", "http://mcp-gateway.agents.svc/mcp")]
    [InlineData("https://mcp-gateway.agents.svc/mcp", "https://mcp-gateway.agents.svc:443/mcp")]
    [InlineData("https://mcp-gateway.agents.svc:443/mcp", "HTTPS://MCP-GATEWAY.agents.svc/mcp")]
    public async Task DefaultPortsAreNormalized(string gateway, string requestUri)
    {
        Assert.Equal("Bearer projected", await SendAsync(gateway, requestUri));
    }

    [Theory]
    [InlineData("http://cluster-meta.agents.svc:8080/mcp")]
    [InlineData("http://mcp-gateway.agents.svc.evil.example:8080/mcp")]
    [InlineData("http://mcp-gateway.agents.svc:8081/mcp")]
    [InlineData("http://mcp-gateway.agents.svc/mcp")]
    [InlineData("https://mcp-gateway.agents.svc:8080/mcp")]
    public async Task TokenIsNotSentToOtherEndpoints(string requestUri)
    {
        Assert.Null(await SendAsync(Gateway, requestUri));
    }

    [Fact]
    public async Task ExistingAuthorizationIsRemovedForOtherHosts()
    {
        Assert.Null(await SendAsync(Gateway, "http://cluster-meta.agents.svc:8080/mcp", existingAuthorization: "Bearer projected"));
    }

    [Fact]
    public async Task TokenIsNotSentWhenNoGatewayIsConfigured()
    {
        Assert.Null(await SendAsync(null, Gateway));
    }

    [Fact]
    public async Task TokenFileIsNotReadForOtherHosts()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var recorder = new RecordingHandler();
        using var client = new HttpClient(new ProjectedTokenHandler(tokenPath: missing, gateway: new Uri(Gateway)) { InnerHandler = recorder });

        await client.PostAsync("http://cluster-meta.agents.svc:8080/mcp", new StringContent(""));

        Assert.Null(Assert.Single(recorder.Authorization));
        await Assert.ThrowsAsync<FileNotFoundException>(() => client.PostAsync(Gateway, new StringContent("")));
    }

    [Fact]
    public async Task McpClientSendsTokenToGatewayAndNotToOtherMcpServers()
    {
        var gateway = new McpFixture();
        var other = new McpFixture();
        await gateway.InitializeAsync();
        await other.InitializeAsync();
        try
        {
            var policy = new ToolPolicy
            {
                Agents = new Dictionary<string, AgentToolRules>
                {
                    ["specialist"] = new() { AllowTools = ["mcp-gateway/query", "cluster-meta/query"] },
                },
            };
            await using var client = new McpToolClient(
                new Dictionary<string, Uri> { ["mcp-gateway"] = gateway.Endpoint, ["cluster-meta"] = other.Endpoint },
                policy,
                "specialist",
                McpFixture.CreateHttpClient(_ => Task.FromResult<string?>("projected"), gateway: gateway.Endpoint));

            Assert.False((await client.CallToolAsync("mcp-gateway/query", TestData.Json("{}"))).IsError);
            Assert.False((await client.CallToolAsync("cluster-meta/query", TestData.Json("{}"))).IsError);

            Assert.NotEmpty(gateway.Seen);
            Assert.All(gateway.Seen, s => Assert.Equal("Bearer projected", s.Authorization));
            Assert.NotEmpty(other.Seen);
            Assert.All(other.Seen, s => Assert.Null(s.Authorization));
        }
        finally
        {
            await gateway.DisposeAsync();
            await other.DisposeAsync();
        }
    }

    private static async Task<string?> SendAsync(string? gateway, string requestUri, string? existingAuthorization = null)
    {
        var recorder = new RecordingHandler();
        using var client = new HttpClient(new ProjectedTokenHandler(_ => Task.FromResult<string?>("projected"), gateway: gateway is null ? null : new Uri(gateway)) { InnerHandler = recorder });
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        if (existingAuthorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", existingAuthorization);
        }
        await client.SendAsync(request);
        return Assert.Single(recorder.Authorization);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string?> Authorization { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization.Add(request.Headers.Authorization?.ToString() ?? (request.Headers.TryGetValues("Authorization", out var values) ? string.Join(",", values) : null));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
