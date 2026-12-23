using System.Text.Json;
using AgentSdk.Contracts;

namespace McpGateway.Security;

public sealed class ToolPolicyMiddleware(RequestDelegate next, ToolPolicyEnforcer enforcer)
{
    public const int MaxBodyBytes = 1024 * 1024;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/mcp"))
        {
            await next(context);
            return;
        }
        if (context.Items[TokenReviewAuthMiddleware.CallerItemKey] is not CallerIdentity caller)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await context.Response.WriteAsJsonAsync(new { error = "unauthorized" }, JsonDefaults.Options, context.RequestAborted);
            return;
        }
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await next(context);
            return;
        }

        if (context.Request.ContentLength > MaxBodyBytes)
        {
            await TooLargeAsync(context);
            return;
        }
        context.Request.EnableBuffering();
        using var body = await ReadCappedAsync(context.Request.Body, context.RequestAborted);
        context.Request.Body.Position = 0;
        if (body is null)
        {
            await TooLargeAsync(context);
            return;
        }

        List<string> tools;
        try
        {
            tools = CalledTools(body.GetBuffer().AsMemory(0, (int)body.Length));
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "invalid_json" }, JsonDefaults.Options, context.RequestAborted);
            return;
        }

        foreach (var tool in tools)
        {
            if (!enforcer.IsAllowed(caller, tool))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "forbidden", tool = $"{ToolPolicyEnforcer.ServerName}/{tool}" }, JsonDefaults.Options, context.RequestAborted);
                return;
            }
        }

        await next(context);
    }

    private static Task TooLargeAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        return context.Response.WriteAsJsonAsync(new { error = "payload_too_large" }, JsonDefaults.Options, context.RequestAborted);
    }

    private static async Task<MemoryStream?> ReadCappedAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                buffer.Dispose();
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        return buffer;
    }

    private static void RejectDuplicateNames(ReadOnlySpan<byte> body)
    {
        var reader = new Utf8JsonReader(body);
        var objects = new Stack<HashSet<string>?>();
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    objects.Push(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    break;
                case JsonTokenType.StartArray:
                    objects.Push(null);
                    break;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    objects.Pop();
                    break;
                case JsonTokenType.PropertyName:
                    var name = reader.GetString()!;
                    if (!objects.Peek()!.Add(name) && name.ToLowerInvariant() is "name" or "method" or "params")
                    {
                        throw new JsonException("duplicate name key");
                    }
                    break;
            }
        }
    }

    private static List<string> CalledTools(ReadOnlyMemory<byte> body)
    {
        RejectDuplicateNames(body.Span);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var messages = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : [root];
        var tools = new List<string>();
        foreach (var message in messages)
        {
            if (message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("method", out var method)
                && method.ValueKind == JsonValueKind.String
                && method.GetString() == "tools/call"
                && message.TryGetProperty("params", out var p)
                && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String
                && name.GetString() is { } tool)
            {
                tools.Add(tool);
            }
        }
        return tools;
    }
}
