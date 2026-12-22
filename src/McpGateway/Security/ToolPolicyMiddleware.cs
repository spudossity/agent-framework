using System.Text.Json;
using AgentSdk.Contracts;

namespace McpGateway.Security;

public sealed class ToolPolicyMiddleware(RequestDelegate next, ToolPolicyEnforcer enforcer)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/mcp")
            || !HttpMethods.IsPost(context.Request.Method)
            || context.Items[TokenReviewAuthMiddleware.CallerItemKey] is not CallerIdentity caller)
        {
            await next(context);
            return;
        }

        context.Request.EnableBuffering();
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
        context.Request.Body.Position = 0;

        foreach (var tool in CalledTools(buffer.ToArray()))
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

    private static List<string> CalledTools(byte[] body)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return [];
        }
        using (doc)
        {
            var root = doc.RootElement;
            var messages = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : [root];
            var tools = new List<string>();
            foreach (var message in messages)
            {
                if (message.ValueKind == JsonValueKind.Object
                    && message.TryGetProperty("method", out var method)
                    && method.GetString() == "tools/call"
                    && message.TryGetProperty("params", out var p)
                    && p.ValueKind == JsonValueKind.Object
                    && p.TryGetProperty("name", out var name)
                    && name.GetString() is { } tool)
                {
                    tools.Add(tool);
                }
            }
            return tools;
        }
    }
}
