using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSdk.Contracts;
using AgentSdk.Observability;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AgentSdk.Mcp;

public interface IMcpToolClient
{
    Task<ToolResult> CallToolAsync(string tool, JsonElement arguments, CancellationToken cancellationToken = default);
}

public sealed class McpToolClient : IMcpToolClient, IAsyncDisposable
{
    private readonly IReadOnlyDictionary<string, Uri> _servers;
    private readonly ToolPolicy _policy;
    private readonly string _agent;
    private readonly HttpClient _transport;
    private readonly Dictionary<string, McpClient> _clients = new(StringComparer.Ordinal);
    private readonly List<HttpClientTransport> _transports = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public McpToolClient(IReadOnlyDictionary<string, Uri> servers, ToolPolicy policy, string agent, HttpClient http)
    {
        _servers = servers;
        _policy = policy;
        _agent = agent;
        _transport = new HttpClient(new ForwardingHandler(http));
    }

    public async Task<IReadOnlyList<Tool>> ListToolsAsync(string server, CancellationToken cancellationToken = default)
    {
        using var scope = TraceparentScope.Push(Telemetry.CurrentTraceparent());
        var client = await GetClientAsync(server, cancellationToken);
        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        return [.. tools.Select(t => t.ProtocolTool).Where(t => _policy.IsAllowed(_agent, $"{server}/{t.Name}"))];
    }

    public async Task<ToolResult> CallToolAsync(string tool, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (!_policy.IsAllowed(_agent, tool))
        {
            throw new ToolNotAllowedException(_agent, tool);
        }
        if (_policy.RequiresApproval(_agent, tool))
        {
            throw new ToolApprovalRequiredException(_agent, tool);
        }

        var separator = tool.IndexOf('/', StringComparison.Ordinal);
        var server = separator < 0 ? tool : tool[..separator];
        var name = separator < 0 ? tool : tool[(separator + 1)..];

        using var span = Telemetry.Source.StartActivity("mcp.tools/call", ActivityKind.Client);
        span?.SetTag(Telemetry.McpToolName, tool);
        span?.SetTag(Telemetry.AgentName, _agent);

        var request = new CallToolRequestParams
        {
            Name = name,
            Arguments = ToArguments(arguments),
        };
        if (Telemetry.CurrentTraceparent() is { } traceparent)
        {
            request.Meta = new JsonObject { ["traceparent"] = traceparent };
        }

        using var scope = TraceparentScope.Push(Telemetry.CurrentTraceparent());
        var client = await GetClientAsync(server, cancellationToken);
        var result = await client.CallToolAsync(request, cancellationToken);
        return new ToolResult
        {
            Tool = tool,
            Content = [.. result.Content.Select(c => JsonSerializer.SerializeToElement(c, McpJsonUtilities.DefaultOptions))],
            IsError = result.IsError ?? false,
        };
    }

    private static Dictionary<string, JsonElement>? ToArguments(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        return arguments.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
    }

    private Uri ServerUri(string server) =>
        _servers.TryGetValue(server, out var uri) ? uri : throw new Contracts.McpException($"no MCP server configured for '{server}'");

    private async Task<McpClient> GetClientAsync(string server, CancellationToken cancellationToken)
    {
        var uri = ServerUri(server);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_clients.TryGetValue(server, out var client))
            {
                return client;
            }
            var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = uri }, _transport);
            try
            {
                client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
            }
            catch
            {
                await transport.DisposeAsync();
                throw;
            }
            _clients[server] = client;
            _transports.Add(transport);
            return client;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var client in _clients.Values)
            {
                await client.DisposeAsync();
            }
            _clients.Clear();
            foreach (var transport in _transports)
            {
                await transport.DisposeAsync();
            }
            _transports.Clear();
        }
        finally
        {
            _gate.Release();
        }
        _transport.Dispose();
        _gate.Dispose();
    }
}
