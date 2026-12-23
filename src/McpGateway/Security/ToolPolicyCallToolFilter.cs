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
            var tool = (request.MatchedPrimitive as McpServerTool)?.ProtocolTool.Name ?? request.Params?.Name ?? "";
            if (request.Services is not { } services
                || services.GetService<ToolPolicyEnforcer>() is not { } enforcer
                || services.GetService<IHttpContextAccessor>()?.HttpContext?.Items[TokenReviewAuthMiddleware.CallerItemKey] is not CallerIdentity caller
                || !enforcer.IsAllowed(caller, tool))
            {
                throw new McpProtocolException($"Tool '{ToolPolicyEnforcer.ServerName}/{tool}' is not allowed for this caller.", McpErrorCode.InvalidRequest);
            }
            return next(request, cancellationToken);
        };
}
