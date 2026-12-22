using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSdk.Contracts;
using AgentSdk.Observability;

namespace AgentSdk.A2A;

public interface IA2AClient
{
    Task<AgentTaskResult> SendTaskAsync(Uri agentUrl, AgentTaskRequest request, CancellationToken cancellationToken = default);

    Task<AgentTaskResult> GetTaskAsync(Uri agentUrl, Guid taskId, CancellationToken cancellationToken = default);

    Task<AgentTaskResult> CancelTaskAsync(Uri agentUrl, Guid taskId, CancellationToken cancellationToken = default);
}

public sealed class A2AClient : IA2AClient
{
    private readonly HttpClient _http;
    private int _nextId;

    public A2AClient(HttpClient http)
    {
        _http = http;
    }

    public async Task<AgentCard> GetCardAsync(Uri agentUrl, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Join(agentUrl, "/.well-known/agent-card.json"));
        Telemetry.Inject(request);
        using var response = await _http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var element = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return JsonDefaults.Deserialize<AgentCard>(element);
    }

    public Task<AgentTaskResult> SendTaskAsync(Uri agentUrl, AgentTaskRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Traceparent is null && Telemetry.CurrentTraceparent() is { } traceparent)
        {
            request = request with { Traceparent = traceparent };
        }
        return RpcAsync(agentUrl, "tasks/send", JsonDefaults.ToElement(request), cancellationToken);
    }

    public Task<AgentTaskResult> GetTaskAsync(Uri agentUrl, Guid taskId, CancellationToken cancellationToken = default) =>
        RpcAsync(agentUrl, "tasks/get", JsonDefaults.ToElement(new Dictionary<string, string> { ["task_id"] = taskId.ToString() }), cancellationToken);

    public Task<AgentTaskResult> CancelTaskAsync(Uri agentUrl, Guid taskId, CancellationToken cancellationToken = default) =>
        RpcAsync(agentUrl, "tasks/cancel", JsonDefaults.ToElement(new Dictionary<string, string> { ["task_id"] = taskId.ToString() }), cancellationToken);

    private async Task<AgentTaskResult> RpcAsync(Uri agentUrl, string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = JsonNode.Parse(parameters.GetRawText()),
        };
        using var span = Telemetry.Source.StartActivity($"a2a {method}", ActivityKind.Client);
        using var request = new HttpRequestMessage(HttpMethod.Post, Join(agentUrl, "/a2a"))
        {
            Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        Telemetry.Inject(request);
        using var response = await _http.SendAsync(request, cancellationToken);
        using var document = await ParseRpcResponseAsync(response, cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
        {
            var code = error.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
            var message = error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            throw new A2AException(code, message);
        }
        response.EnsureSuccessStatusCode();
        return JsonDefaults.Deserialize<AgentTaskResult>(root.GetProperty("result"));
    }

    private static async Task<JsonDocument> ParseRpcResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            response.EnsureSuccessStatusCode();
            throw;
        }
    }

    private static Uri Join(Uri baseUrl, string path) => new(baseUrl.ToString().TrimEnd('/') + path);
}
