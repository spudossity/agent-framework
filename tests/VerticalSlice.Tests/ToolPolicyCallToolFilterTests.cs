extern alias McpGatewayHost;

using McpGatewayHost::McpGateway.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace VerticalSlice.Tests;

public sealed class ToolPolicyCallToolFilterTests : IAsyncDisposable
{
    private const string Allowed = GatewayFixture.Specialist;
    private const string Denied = "system:serviceaccount:other-dev:specialist";

    private readonly StreamServerTransport _transport = new(Stream.Null, Stream.Null);
    private readonly McpServer _server;

    public ToolPolicyCallToolFilterTests() => _server = McpServer.Create(_transport, new McpServerOptions());

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        await _transport.DisposeAsync();
    }

    private static ToolPolicyEnforcer Enforcer() => new(
        new AgentSdk.Contracts.ToolPolicy
        {
            Agents = new Dictionary<string, AgentSdk.Contracts.AgentToolRules>
            {
                [Allowed] = new() { AllowTools = ["mcp-gateway/http_get"] },
            },
        },
        NullLogger<ToolPolicyEnforcer>.Instance);

    private static ServiceProvider Services(string? caller, bool withEnforcer = true)
    {
        var context = new DefaultHttpContext();
        if (caller is not null)
        {
            context.Items[TokenReviewAuthMiddleware.CallerItemKey] = CallerIdentity.TryParse(caller);
        }
        var services = new ServiceCollection();
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = context });
        if (withEnforcer)
        {
            services.AddSingleton(Enforcer());
        }
        return services.BuildServiceProvider();
    }

    private RequestContext<CallToolRequestParams> Request(IServiceProvider? services, string name, McpServerTool? matched = null) =>
        new(_server, new JsonRpcRequest { Id = new RequestId(2), Method = "tools/call" }, new CallToolRequestParams { Name = name })
        {
            Services = services,
            MatchedPrimitive = matched,
        };

    private static async Task<(McpProtocolException? Error, bool NextCalled)> InvokeAsync(RequestContext<CallToolRequestParams> request)
    {
        var nextCalled = false;
        var handler = ToolPolicyCallToolFilter.EnforcePolicy((_, _) =>
        {
            nextCalled = true;
            return new ValueTask<CallToolResult>(new CallToolResult());
        });
        try
        {
            await handler(request, CancellationToken.None);
            return (null, nextCalled);
        }
        catch (McpProtocolException ex)
        {
            return (ex, nextCalled);
        }
    }

    [Fact]
    public async Task DisallowedToolIsRejectedWithoutCallingNext()
    {
        using var services = Services(Denied);
        var (error, nextCalled) = await InvokeAsync(Request(services, "http_get"));
        Assert.NotNull(error);
        Assert.Equal(McpErrorCode.InvalidRequest, error.ErrorCode);
        Assert.False(nextCalled);
    }

    [Fact]
    public async Task DisallowedResolvedToolIsRejectedEvenWhenRequestedNameIsAllowed()
    {
        using var services = Services(Allowed);
        var resolved = McpServerTool.Create(() => "x", new McpServerToolCreateOptions { Name = "http_post" });
        var (error, nextCalled) = await InvokeAsync(Request(services, "http_get", resolved));
        Assert.NotNull(error);
        Assert.Equal(McpErrorCode.InvalidRequest, error.ErrorCode);
        Assert.False(nextCalled);
    }

    [Fact]
    public async Task MissingCallerIsRejectedWithoutCallingNext()
    {
        using var services = Services(null);
        var (error, nextCalled) = await InvokeAsync(Request(services, "http_get"));
        Assert.NotNull(error);
        Assert.Equal(McpErrorCode.InvalidRequest, error.ErrorCode);
        Assert.False(nextCalled);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task MissingServicesOrEnforcerIsRejectedWithoutCallingNext(bool hasServices, bool withEnforcer)
    {
        using var services = Services(Allowed, withEnforcer);
        var (error, nextCalled) = await InvokeAsync(Request(hasServices ? services : null, "http_get"));
        Assert.NotNull(error);
        Assert.Equal(McpErrorCode.InvalidRequest, error.ErrorCode);
        Assert.False(nextCalled);
    }

    [Fact]
    public async Task AllowedToolReachesNext()
    {
        using var services = Services(Allowed);
        var (error, nextCalled) = await InvokeAsync(Request(services, "http_get"));
        Assert.Null(error);
        Assert.True(nextCalled);
    }
}
