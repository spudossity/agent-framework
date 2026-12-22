using System.ComponentModel;
using ModelContextProtocol.Server;

namespace McpGateway;

[McpServerToolType]
public sealed class GatewayTools(GatewayFetcher fetcher)
{
    [McpServerTool(Name = "http_get", ReadOnly = true)]
    [Description("Fetches an allowlisted external https URL and returns status_code, content_type, body (capped at 64 KiB), and truncated.")]
    public Task<HttpGetResult> HttpGet(string url, CancellationToken cancellationToken) => fetcher.GetAsync(url, cancellationToken);
}
