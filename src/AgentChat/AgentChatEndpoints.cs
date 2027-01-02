using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentChat;

public static class AgentChatEndpoints
{
    private const string SkillId = "orchestrate";
    private const int StreamChunkRunes = 24;

    /// <summary>
    /// Keeps the chat surface on its own port: /v1/* is served only on the chat port, and the chat port serves
    /// nothing else (no A2A, no health routes). Call before mapping endpoints.
    /// </summary>
    public static IApplicationBuilder UseAgentChatPortIsolation(this IApplicationBuilder app, AgentChatOptions options)
    {
        if (options.Port is not { } port)
        {
            return app;
        }
        return app.Use(async (context, next) =>
        {
            var onChatPort = context.Connection.LocalPort == port;
            var isChatPath = context.Request.Path.StartsWithSegments("/v1", StringComparison.Ordinal);
            if (onChatPort != isChatPath)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next(context);
        });
    }

    public static IEndpointRouteBuilder MapAgentChat(this IEndpointRouteBuilder app, AgentChatOptions options, ITaskBackend backend)
    {
        app.MapGet("/v1/models", (Delegate)((HttpContext context) => HandleModels(context, options)));
        app.MapPost("/v1/chat/completions", (Delegate)((HttpContext context) => HandleCompletionAsync(context, options, backend)));
        return app;
    }

    private static IResult HandleModels(HttpContext context, AgentChatOptions options)
    {
        if (!Authenticate(context, options, out _, out var failure))
        {
            return failure!;
        }
        return Json(new ModelList("list", [.. ChatModels.All.Select(m => new ModelInfo(m, "model", "spudossity"))]));
    }

    private static async Task<IResult> HandleCompletionAsync(HttpContext context, AgentChatOptions options, ITaskBackend backend)
    {
        if (!Authenticate(context, options, out var email, out var failure))
        {
            return failure!;
        }

        if (!SessionMapping.TryGetSessionId(SingleHeader(context, SessionMapping.ChatIdHeader), out var sessionId))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request_error", $"{SessionMapping.ChatIdHeader} is missing or invalid");
        }

        var bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
        {
            bodyLimit.MaxRequestBodySize = options.MaxRequestBodyBytes;
        }

        ChatCompletionRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<ChatCompletionRequest>(context.Request.Body, ChatJson.Options, context.RequestAborted);
        }
        catch (Exception ex) when (ex is JsonException or BadHttpRequestException)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request_error", "invalid JSON body");
        }

        if (!TryValidate(request, out var model, out var input, out var stream, out var invalid))
        {
            return invalid!;
        }

        var taskId = Guid.NewGuid();
        var task = new AgentTaskRequest
        {
            TaskId = taskId,
            UserId = SessionMapping.UserIdFor(email!),
            SessionId = sessionId,
            CallerAgent = "agent-chat",
            SkillId = SkillId,
            Input = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["text"] = input! }),
            Budget = new TaskBudget(maxTokens: 8192, maxTurns: 8, deadlineMs: (int)options.TaskTimeout.TotalMilliseconds),
        };

        AgentTaskResult result;
        try
        {
            result = await RunAsync(backend, task, options, context.RequestAborted);
        }
        catch (TimeoutException)
        {
            await TryCancelAsync(backend, taskId);
            return Error(StatusCodes.Status504GatewayTimeout, "timeout", "the agent did not finish in time");
        }

        if (result.Status == TaskStatus.WaitingApproval)
        {
            await TryCancelAsync(backend, taskId);
            return Error(StatusCodes.Status502BadGateway, "agent_error", "the agent needs an approval, which chat cannot give");
        }
        if (result.Status != TaskStatus.Completed)
        {
            return Error(StatusCodes.Status502BadGateway, "agent_error", "the agent run did not complete");
        }

        var text = ExtractText(result.Output);
        var id = $"chatcmpl-{taskId:N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!stream)
        {
            return Json(new ChatCompletion(id, "chat.completion", created, model!, [new CompletionChoice(0, new AssistantMessage("assistant", text), "stop")]));
        }
        return new SseResult(id, created, model!, text);
    }

    // The task API returns the finished result, not tokens, so the run completes before anything is sent.
    private static async Task<AgentTaskResult> RunAsync(ITaskBackend backend, AgentTaskRequest task, AgentChatOptions options, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(options.TaskTimeout);
        try
        {
            var result = await backend.SendAsync(task, deadline.Token);
            while (!result.IsTerminal && result.Status != TaskStatus.WaitingApproval)
            {
                await Task.Delay(options.PollInterval, deadline.Token);
                result = await backend.GetAsync(task.TaskId, deadline.Token) ?? result;
            }
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    private static async Task TryCancelAsync(ITaskBackend backend, Guid taskId)
    {
        try
        {
            await backend.CancelAsync(taskId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best effort: the workflow also has its own execution timeout.
        }
    }

    private static string ExtractText(JsonElement? output)
    {
        if (output is not { } element)
        {
            return "";
        }
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString() ?? "";
        }
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
        {
            return text.GetString() ?? "";
        }
        return element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : element.GetRawText();
    }

    private static bool TryValidate(ChatCompletionRequest? request, out string? model, out string? input, out bool stream, out IResult? failure)
    {
        model = null;
        input = null;
        stream = request?.Stream ?? false;
        if (request is null || string.IsNullOrEmpty(request.Model))
        {
            failure = Error(StatusCodes.Status400BadRequest, "invalid_request_error", "model is required");
            return false;
        }
        if (!ChatModels.All.Contains(request.Model, StringComparer.Ordinal))
        {
            failure = Json(
                new { error = new { message = "The model does not exist or is not available.", type = "invalid_request_error", code = "model_not_found", param = "model" } },
                StatusCodes.Status404NotFound);
            return false;
        }
        model = request.Model;

        if (request.Messages is not { ValueKind: JsonValueKind.Array } messages || messages.GetArrayLength() == 0)
        {
            failure = Error(StatusCodes.Status400BadRequest, "invalid_request_error", "messages must be a non-empty array");
            return false;
        }

        string? lastRole = null;
        string? lastContent = null;
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String
                || role.GetString() is not ("system" or "user" or "assistant")
                || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
            {
                failure = Error(StatusCodes.Status400BadRequest, "invalid_request_error", "each message needs a role of system, user or assistant and a string content");
                return false;
            }
            lastRole = role.GetString();
            lastContent = content.GetString();
        }

        if (lastRole != "user" || string.IsNullOrWhiteSpace(lastContent))
        {
            failure = Error(StatusCodes.Status400BadRequest, "invalid_request_error", "the last message must be a non-empty user message");
            return false;
        }
        input = lastContent;
        failure = null;
        return true;
    }

    // Order matters: key (401), then email present (401), then email allowed (403).
    private static bool Authenticate(HttpContext context, AgentChatOptions options, out string? email, out IResult? failure)
    {
        email = null;
        if (!BearerMatches(context, options.ApiKey))
        {
            failure = Error(StatusCodes.Status401Unauthorized, "invalid_api_key", "missing or invalid API key");
            return false;
        }
        var header = SingleHeader(context, SessionMapping.EmailHeader);
        if (string.IsNullOrWhiteSpace(header))
        {
            failure = Error(StatusCodes.Status401Unauthorized, "missing_user", $"{SessionMapping.EmailHeader} is required");
            return false;
        }
        if (!options.AllowedEmails.Contains(SessionMapping.NormalizeEmail(header)))
        {
            failure = Error(StatusCodes.Status403Forbidden, "forbidden", "this user is not allowed");
            return false;
        }
        email = header;
        failure = null;
        return true;
    }

    private static bool BearerMatches(HttpContext context, string expectedKey)
    {
        if (string.IsNullOrEmpty(expectedKey))
        {
            return false;
        }
        var header = context.Request.Headers.Authorization;
        if (header.Count != 1 || header[0] is not { } value
            || !value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var presented = value["Bearer ".Length..].Trim();
        // Hash both sides so the comparison is constant-time regardless of length.
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expectedKey)));
    }

    private static string? SingleHeader(HttpContext context, string name)
    {
        var values = context.Request.Headers[name];
        return values.Count == 1 ? values[0] : null;
    }

    private static IResult Json<T>(T value, int status = StatusCodes.Status200OK) =>
        Results.Json(value, ChatJson.Options, statusCode: status);

    private static IResult Error(int status, string code, string message) =>
        Json(new { error = new { message, type = code, code } }, status);

    private sealed class SseResult(string id, long created, string model, string text) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache";
            var ct = httpContext.RequestAborted;

            await WriteAsync(response, new ChunkChoice(0, new ChunkDelta { Role = "assistant" }, null), ct);
            foreach (var piece in Split(text))
            {
                await WriteAsync(response, new ChunkChoice(0, new ChunkDelta { Content = piece }, null), ct);
            }
            await WriteAsync(response, new ChunkChoice(0, new ChunkDelta(), "stop"), ct);
            await response.WriteAsync("data: [DONE]\n\n", ct);
            await response.Body.FlushAsync(ct);
        }

        private async Task WriteAsync(HttpResponse response, ChunkChoice choice, CancellationToken ct)
        {
            var chunk = new ChatCompletionChunk(id, "chat.completion.chunk", created, model, [choice]);
            await response.WriteAsync($"data: {JsonSerializer.Serialize(chunk, ChatJson.Options)}\n\n", ct);
            await response.Body.FlushAsync(ct);
        }

        private static IEnumerable<string> Split(string value)
        {
            var piece = new StringBuilder();
            var runes = 0;
            foreach (var rune in value.EnumerateRunes())
            {
                piece.Append(rune.ToString());
                if (++runes == StreamChunkRunes)
                {
                    yield return piece.ToString();
                    piece.Clear();
                    runes = 0;
                }
            }
            if (piece.Length > 0)
            {
                yield return piece.ToString();
            }
        }
    }
}
