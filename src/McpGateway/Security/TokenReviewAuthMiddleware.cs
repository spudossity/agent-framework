using System.Diagnostics;
using AgentSdk.Contracts;

namespace McpGateway.Security;

public sealed partial class TokenReviewAuthMiddleware(RequestDelegate next, ITokenReviewer reviewer, ILogger<TokenReviewAuthMiddleware> logger)
{
    public const string CallerItemKey = "McpGateway.CallerIdentity";
    public const string IdentityTag = "agent.identity";

    [LoggerMessage(Level = LogLevel.Information, Message = "mcp-gateway auth rejected: {Reason}")]
    private static partial void LogRejected(ILogger logger, string reason);

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/mcp"))
        {
            await next(context);
            return;
        }

        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || header[7..].Trim().Length == 0)
        {
            await RejectAsync(context, "missing bearer token");
            return;
        }

        TokenReviewResult result;
        try
        {
            result = await reviewer.ReviewAsync(header[7..].Trim(), context.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RejectAsync(context, "token review failed");
            return;
        }

        if (result.Identity is not { } identity)
        {
            await RejectAsync(context, "token not authenticated");
            return;
        }

        context.Items[CallerItemKey] = identity;
        Activity.Current?.SetTag(IdentityTag, identity.Username);
        await next(context);
    }

    private Task RejectAsync(HttpContext context, string reason)
    {
        LogRejected(logger, reason);
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return context.Response.WriteAsJsonAsync(new { error = "unauthorized" }, JsonDefaults.Options);
    }
}

public sealed partial class ToolPolicyEnforcer(ToolPolicy policy, ILogger<ToolPolicyEnforcer> logger)
{
    public const string ServerName = "mcp-gateway";

    [LoggerMessage(Level = LogLevel.Information, Message = "mcp-gateway tool policy: caller={Caller} tool={Tool} decision={Decision}")]
    private static partial void LogDecision(ILogger logger, string caller, string tool, string decision);

    public bool IsAllowed(CallerIdentity caller, string toolName)
    {
        var tool = $"{ServerName}/{toolName}";
        var allowed = policy.IsAllowed(caller.Username, tool);
        LogDecision(logger, caller.Username, tool, allowed ? "allow" : "deny");
        return allowed;
    }
}
