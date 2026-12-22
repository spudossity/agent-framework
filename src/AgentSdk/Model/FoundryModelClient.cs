using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSdk.Contracts;
using AgentSdk.Observability;

namespace AgentSdk.Model;

public interface IModelClient
{
    Task<ModelTurnResult> CompleteAsync(
        ModelAlias modelAlias,
        IReadOnlyList<JsonElement> messages,
        IReadOnlyList<JsonElement>? tools = null,
        string? agentName = null,
        int? maxCompletionTokens = null,
        CancellationToken cancellationToken = default);
}

public sealed class FoundryModelClient : IModelClient
{
    public const string DelegateTool = "delegate_agent";

    private readonly ModelConfig _config;
    private readonly HttpClient _http;

    public FoundryModelClient(ModelConfig config, HttpClient http)
    {
        _config = config;
        _http = http;
    }

    public string Resolve(ModelAlias alias) =>
        _config.Deployments.TryGetValue(alias, out var deployment)
            ? deployment
            : throw new UnknownModelAliasException(alias);

    public async Task<ModelTurnResult> CompleteAsync(
        ModelAlias modelAlias,
        IReadOnlyList<JsonElement> messages,
        IReadOnlyList<JsonElement>? tools = null,
        string? agentName = null,
        int? maxCompletionTokens = null,
        CancellationToken cancellationToken = default)
    {
        var deployment = Resolve(modelAlias);
        var body = new JsonObject
        {
            ["model"] = deployment,
            ["messages"] = new JsonArray([.. messages.Select(m => JsonNode.Parse(m.GetRawText()))]),
        };
        if (tools is { Count: > 0 })
        {
            body["tools"] = new JsonArray([.. tools.Select(t => JsonNode.Parse(t.GetRawText()))]);
        }
        if (maxCompletionTokens is { } cap)
        {
            body["max_completion_tokens"] = cap;
        }

        var url = _config.Endpoint.TrimEnd('/') + "/chat/completions";
        if (_config.ApiVersion is { } version)
        {
            url += "?api-version=" + Uri.EscapeDataString(version);
        }

        using var span = Telemetry.Source.StartActivity("chat", ActivityKind.Client);
        span?.SetTag(Telemetry.GenAiSystem, "az.ai.inference");
        span?.SetTag(Telemetry.GenAiOperationName, "chat");
        span?.SetTag(Telemetry.GenAiRequestModel, deployment);
        if (agentName is not null)
        {
            span?.SetTag(Telemetry.AgentName, agentName);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        var key = _config.ApiKey.Reveal();
        if (_config.AuthMode == AuthMode.Bearer)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        else
        {
            request.Headers.TryAddWithoutValidation("api-key", key);
        }
        Telemetry.Inject(request);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_config.Timeout);
        ModelTurnResult result;
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token);
            ThrowForStatus(response);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            result = ParseCompletion(document.RootElement);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Foundry request timed out after {_config.Timeout}", ex);
        }
        span?.SetTag(Telemetry.GenAiUsageInputTokens, result.InputTokens);
        span?.SetTag(Telemetry.GenAiUsageOutputTokens, result.OutputTokens);
        return result;
    }

    public static void ThrowForStatus(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (status < 400)
        {
            return;
        }
        var reason = response.ReasonPhrase ?? "";
        if (status is 408 or 429 || status >= 500)
        {
            throw new ModelRetryableException(status, reason);
        }
        throw new ModelNonRetryableException(status, reason);
    }

    public static ModelTurnResult ParseCompletion(JsonElement payload)
    {
        if (!payload.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            throw new ModelNonRetryableException(200, "completion has no choices");
        }
        var message = choices[0].TryGetProperty("message", out var m) ? m : default;
        var toolCalls = new List<ToolCall>();
        var delegations = new List<Delegation>();
        if (message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("tool_calls", out var calls)
            && calls.ValueKind == JsonValueKind.Array)
        {
            foreach (var raw in calls.EnumerateArray())
            {
                var function = raw.GetProperty("function");
                var name = function.GetProperty("name").GetString() ?? "";
                var argumentsJson = function.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String
                    ? a.GetString()
                    : null;
                using var arguments = JsonDocument.Parse(string.IsNullOrEmpty(argumentsJson) ? "{}" : argumentsJson);
                var callId = raw.GetProperty("id").GetString() ?? "";
                if (name == DelegateTool)
                {
                    var args = arguments.RootElement;
                    if (args.ValueKind != JsonValueKind.Object
                        || !args.TryGetProperty("peer", out var peer)
                        || !args.TryGetProperty("request", out var request))
                    {
                        throw new JsonException("delegate_agent requires 'peer' and 'request'");
                    }
                    foreach (var property in args.EnumerateObject())
                    {
                        if (property.Name is not ("peer" or "request"))
                        {
                            throw new JsonException($"unexpected delegate_agent argument '{property.Name}'");
                        }
                    }
                    delegations.Add(new Delegation
                    {
                        CallId = callId,
                        Peer = peer.GetString() ?? throw new JsonException("peer must be a string"),
                        Request = JsonDefaults.Deserialize<AgentTaskRequest>(request),
                    });
                }
                else
                {
                    toolCalls.Add(new ToolCall
                    {
                        CallId = callId,
                        Tool = name,
                        Arguments = arguments.RootElement.Clone(),
                    });
                }
            }
        }

        string? text = message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.String
                ? content.GetString()
                : null;
        var inputTokens = 0;
        var outputTokens = 0;
        if (payload.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            inputTokens = usage.TryGetProperty("prompt_tokens", out var p) ? p.GetInt32() : 0;
            outputTokens = usage.TryGetProperty("completion_tokens", out var c) ? c.GetInt32() : 0;
        }

        JsonElement? output = text is not null && toolCalls.Count == 0 && delegations.Count == 0
            ? JsonDefaults.ToElement(new Dictionary<string, string> { ["text"] = text })
            : null;

        return new ModelTurnResult
        {
            Text = text,
            ToolCalls = toolCalls,
            Delegations = delegations,
            Output = output,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
        };
    }
}
