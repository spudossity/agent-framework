extern alias McpGatewayHost;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AgentSdk.Contracts;
using McpGatewayHost::McpGateway.Security;
using Microsoft.Extensions.DependencyInjection;

namespace VerticalSlice.Tests;

/// <summary>
/// Builds the real mcp-gateway host WITHOUT replacing <see cref="ITokenReviewer"/>, so the
/// registration in Program.cs is what makes the auth middleware work. Removing it makes the
/// middleware unconstructible and these tests fail.
/// </summary>
public sealed class McpGatewayRealWiringTests : IDisposable
{
    private const string ListTools = """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""";

    private readonly string _policyPath = Path.Combine(Path.GetTempPath(), $"tool-policy-{Guid.NewGuid():N}.json");
    private readonly Dictionary<string, string?> _savedEnv = new();
    private readonly ServiceHost<McpGatewayHost::Program> _host;

    public McpGatewayRealWiringTests()
    {
        File.WriteAllText(_policyPath, """{"agents":{}}""");
        SetEnv("TOOL_POLICY_PATH", _policyPath);
        // Point the real reviewer at a closed loopback port so review fails fast and offline.
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        SetEnv("KUBERNETES_SERVICE_HOST", "127.0.0.1");
        SetEnv("KUBERNETES_SERVICE_PORT", port.ToString(CultureInfo.InvariantCulture));
        _host = new ServiceHost<McpGatewayHost::Program>();
    }

    [Fact]
    public void GatewayRegistersKubernetesTokenReviewer()
    {
        Assert.IsType<KubernetesTokenReviewer>(_host.Services.GetRequiredService<ITokenReviewer>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bogus-token")]
    public async Task UnauthenticatedOrInvalidTokenIsRejectedWith401(string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(ListTools, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await _host.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    public void Dispose()
    {
        _host.Dispose();
        File.Delete(_policyPath);
        foreach (var (name, value) in _savedEnv)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    private void SetEnv(string name, string value)
    {
        _savedEnv[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }
}
