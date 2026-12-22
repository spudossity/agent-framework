using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSdk.Contracts;
using AgentSdk.Observability;
using AgentSdk.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AgentSdk.A2A;

public static class A2AServer
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int TaskNotFound = -32001;

    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal) { "tasks/send", "tasks/get", "tasks/cancel" };

    public static IEndpointRouteBuilder MapAgentA2A(
        this IEndpointRouteBuilder app,
        AgentCard card,
        ITaskBackend backend,
        Func<CancellationToken, Task<bool>>? ready = null)
    {
        app.MapGet("/.well-known/agent-card.json", () => Results.Json(card, JsonDefaults.Options));
        app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));
        app.MapGet("/readyz", async (CancellationToken ct) =>
        {
            var check = ready ?? backend.ReadyAsync;
            return await check(ct)
                ? Results.Json(new { status = "ready" })
                : Results.Json(new { status = "not_ready" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        });
        app.MapPost("/a2a", (Delegate)((HttpContext context) => HandleAsync(context, card, backend)));
        return app;
    }

    private static async Task<IResult> HandleAsync(HttpContext context, AgentCard card, ITaskBackend backend)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            return Error(null, ParseError, "invalid JSON", StatusCodes.Status400BadRequest);
        }

        using (document)
        {
            var body = document.RootElement;
            if (body.ValueKind != JsonValueKind.Object
                || !body.TryGetProperty("jsonrpc", out var version)
                || version.ValueKind != JsonValueKind.String
                || version.GetString() != "2.0")
            {
                return Error(null, InvalidRequest, "expected JSON-RPC 2.0 request", StatusCodes.Status400BadRequest);
            }

            var rpcId = body.TryGetProperty("id", out var id) ? id.Clone() : (JsonElement?)null;
            var method = body.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            var hasParams = body.TryGetProperty("params", out var parameters);
            if (hasParams && parameters.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            {
                return Error(rpcId, InvalidParams, "params must be an object");
            }
            if (method is null || !Methods.Contains(method))
            {
                return Error(rpcId, MethodNotFound, $"unknown method '{method}'");
            }

            var headers = context.Request.Headers.Select(h => new KeyValuePair<string, string>(h.Key, h.Value.ToString()));
            using var span = Telemetry.StartFromHeaders($"a2a {method}", headers);
            span?.SetTag(Telemetry.AgentName, card.Name);
            var ct = context.RequestAborted;

            if (method == "tasks/send")
            {
                AgentTaskRequest task;
                try
                {
                    task = JsonDefaults.Deserialize<AgentTaskRequest>(hasParams ? parameters : default);
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
                {
                    return Error(rpcId, InvalidParams, ex.Message);
                }
                if ((task.SessionId is not null || task.UserId is not null)
                    && (!SessionIds.IsValid(task.SessionId) || !SessionIds.IsValid(task.UserId)))
                {
                    return Error(rpcId, InvalidParams, $"session_id and user_id must both be set and match {SessionIds.Pattern}");
                }
                span?.SetTag(Telemetry.TemporalWorkflowId, TemporalTaskBackend.WorkflowIdFor(card.Name, task.TaskId));
                return Ok(rpcId, await backend.SendAsync(task, ct));
            }

            Guid taskId;
            try
            {
                taskId = Guid.Parse(parameters.GetProperty("task_id").GetString() ?? "");
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return Error(rpcId, InvalidParams, "params.task_id must be a UUID");
            }

            var result = method == "tasks/get"
                ? await backend.GetAsync(taskId, ct)
                : await backend.CancelAsync(taskId, ct);
            return result is null
                ? Error(rpcId, TaskNotFound, $"task {taskId} not found")
                : Ok(rpcId, result);
        }
    }

    private static IResult Error(JsonElement? rpcId, int code, string message, int status = StatusCodes.Status200OK)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = rpcId is { } id ? JsonNode.Parse(id.GetRawText()) : null,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        };
        return Results.Text(payload.ToJsonString(), "application/json", statusCode: status);
    }

    private static IResult Ok(JsonElement? rpcId, AgentTaskResult result)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = rpcId is { } id ? JsonNode.Parse(id.GetRawText()) : null,
            ["result"] = JsonNode.Parse(JsonDefaults.Serialize(result)),
        };
        return Results.Text(payload.ToJsonString(), "application/json");
    }
}
