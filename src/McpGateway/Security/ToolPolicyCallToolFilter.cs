using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpGateway.Security;

public static class ToolPolicyCallToolFilter
{
    public static McpRequestFilter<CallToolRequestParams, CallToolResult> EnforcePolicy =>
        next => (request, cancellationToken) =>
        {
            var services = request.Services!;
            var caller = services.GetRequiredService<IHttpContextAccessor>().HttpContext?.Items[TokenReviewAuthMiddleware.CallerItemKey] as CallerIdentity;
            var tool = (request.MatchedPrimitive as McpServerTool)?.ProtocolTool.Name ?? request.Params?.Name ?? "";
            if (caller is null || !services.GetRequiredService<ToolPolicyEnforcer>().IsAllowed(caller, tool))
            {
                throw new McpProtocolException($"Tool '{ToolPolicyEnforcer.ServerName}/{tool}' is not allowed for this caller.", McpErrorCode.InvalidRequest);
            }
            return next(request, cancellationToken);
        };
}
