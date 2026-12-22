using System.Collections.Concurrent;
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

    Task<ToolResult> CallToolAsync(string tool, JsonElement arguments, bool approved, CancellationToken cancellationToken = default) =>
        CallToolAsync(tool, arguments, cancellationToken);
}

public sealed class McpToolClient : IMcpToolClient, IAsyncDisposable
{
    private readonly IReadOnlyDictionary<string, Uri> _servers;
    private readonly ToolPolicy _policy;
    private readonly string _agent;
    private readonly HttpClient _transport;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private volatile bool _disposed;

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
        var tools = await UseAsync(server, client => client.ListToolsAsync(cancellationToken: cancellationToken).AsTask(), cancellationToken);
        return [.. tools.Select(t => t.ProtocolTool).Where(t => _policy.IsAllowed(_agent, $"{server}/{t.Name}"))];
    }

    public Task<ToolResult> CallToolAsync(string tool, JsonElement arguments, CancellationToken cancellationToken = default) =>
        CallToolAsync(tool, arguments, approved: false, cancellationToken);

    public async Task<ToolResult> CallToolAsync(string tool, JsonElement arguments, bool approved, CancellationToken cancellationToken = default)
    {
        if (!_policy.IsAllowed(_agent, tool))
        {
            throw new ToolNotAllowedException(_agent, tool);
        }
        if (!approved && _policy.RequiresApproval(_agent, tool))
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
        var result = await UseAsync(server, client => client.CallToolAsync(request, cancellationToken).AsTask(), cancellationToken);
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

    private async Task<T> UseAsync<T>(string server, Func<McpClient, Task<T>> call, CancellationToken cancellationToken)
    {
        var session = await GetSessionAsync(server, cancellationToken);
        try
        {
            return await call(session.Client);
        }
        catch (Exception ex) when (IsSessionFailure(ex, session.Client, cancellationToken))
        {
            await EvictAsync(server, session);
            throw;
        }
    }

    private static bool IsSessionFailure(Exception ex, McpClient client, CancellationToken cancellationToken) =>
        client.Completion.IsCompleted
        || (ex is not McpProtocolException && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested));

    private async Task EvictAsync(string server, Session session)
    {
        if (_sessions.TryRemove(new KeyValuePair<string, Session>(server, session)))
        {
            await DisposeAsync(session);
        }
    }

    private static async ValueTask DisposeAsync(Session session)
    {
        try
        {
            await session.Client.DisposeAsync();
        }
        catch
        {
        }
        try
        {
            await session.Transport.DisposeAsync();
        }
        catch
        {
        }
    }

    private async Task<Session> GetSessionAsync(string server, CancellationToken cancellationToken)
    {
        var uri = ServerUri(server);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sessions.TryGetValue(server, out var cached))
        {
            return cached;
        }

        var gate = _gates.GetOrAdd(server, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sessions.TryGetValue(server, out cached))
            {
                return cached;
            }
            var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = uri }, _transport);
            McpClient client;
            try
            {
                client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
            }
            catch
            {
                await transport.DisposeAsync();
                throw;
            }
            var session = new Session(client, transport);
            if (_disposed)
            {
                await DisposeAsync(session);
                throw new ObjectDisposedException(nameof(McpToolClient));
            }
            _sessions[server] = session;
            return session;
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        var gates = _gates.Values.ToList();
        foreach (var gate in gates)
        {
            await gate.WaitAsync();
        }
        try
        {
            foreach (var entry in _sessions.ToArray())
            {
                if (_sessions.TryRemove(entry))
                {
                    await DisposeAsync(entry.Value);
                }
            }
        }
        finally
        {
            foreach (var gate in gates)
            {
                gate.Release();
            }
            _transport.Dispose();
        }
    }

    private sealed record Session(McpClient Client, HttpClientTransport Transport);
}
