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
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<GatewayTools>();

var app = builder.Build();
app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));
app.MapGet("/readyz", () => Results.Json(new { status = "ready" }));
app.MapMcp("/mcp");
app.Run();

internal sealed partial class Program;

internal sealed class GatewaySecurityOptions
{
    public bool AllowInsecureLoopbackForTesting { get; init; }
}
