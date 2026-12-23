using AgentSdk.Contracts;
using AgentSdk.Observability;
using McpGateway;
using McpGateway.Security;
using ModelContextProtocol.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAgentTelemetry("mcp-gateway");
builder.Services.AddSingleton(new GatewaySecurityOptions());
builder.Services.AddSingleton(sp => new SsrfGuard(
    Environment.GetEnvironmentVariable("MCP_GATEWAY_ALLOWED_HOSTS"),
    sp.GetRequiredService<GatewaySecurityOptions>().AllowInsecureLoopbackForTesting));
builder.Services.AddSingleton(_ => new CredentialMap(Environment.GetEnvironmentVariable(CredentialMap.EnvironmentVariable)));
builder.Services.AddSingleton<GatewayFetcher>();
builder.Services.AddSingleton<StewardUpstream>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(ToolPolicyLoader.LoadFromFile(Environment.GetEnvironmentVariable("TOOL_POLICY_PATH") ?? ""));
builder.Services.AddSingleton<ITokenReviewer>(sp => KubernetesTokenReviewer.CreateInCluster(sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<ToolPolicyEnforcer>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<GatewayTools>()
    .WithTools<GitHubTools>()
    .WithRequestFilters(filters => filters.AddCallToolFilter(ToolPolicyCallToolFilter.EnforcePolicy));

var app = builder.Build();
app.UseMiddleware<TokenReviewAuthMiddleware>();
app.UseMiddleware<ToolPolicyMiddleware>();
app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));
app.MapGet("/readyz", () => Results.Json(new { status = "ready" }));
app.MapMcp("/mcp");
app.Run();

internal sealed partial class Program;

internal sealed class GatewaySecurityOptions
{
    public bool AllowInsecureLoopbackForTesting { get; init; }
}
