using AgentSdk.Observability;
using ClusterMeta;
using ModelContextProtocol.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAgentTelemetry("cluster-meta");
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<ClusterMetaTools>();

var app = builder.Build();
app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));
app.MapGet("/readyz", () => Results.Json(new { status = "ready" }));
app.MapMcp("/mcp");
app.Run();

internal sealed partial class Program;
