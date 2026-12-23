using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Mcp;
using AgentSdk.Model;
using AgentSdk.Observability;
using AgentSdk.Sessions;
using AgentSdk.Temporal;
using Temporalio.Client;
using Temporalio.Extensions.Hosting;
using Temporalio.Extensions.OpenTelemetry;

const string AgentName = "specialist";

static Uri McpEndpoint(string variable)
{
    var value = Environment.GetEnvironmentVariable(variable) ?? throw new InvalidOperationException($"{variable} is not set");
    return new Uri(value.TrimEnd('/') is var trimmed && trimmed.EndsWith("/mcp", StringComparison.Ordinal) ? trimmed : trimmed + "/mcp");
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAgentTelemetry(AgentName);
builder.Services.AddInMemorySessionStore();

var temporalAddress = Environment.GetEnvironmentVariable("TEMPORAL_ADDRESS") ?? "temporal.temporal.svc.cluster.local:7233";
builder.Services.AddTemporalClient(options =>
{
    options.TargetHost = temporalAddress;
    options.Interceptors = [new TracingInterceptor()];
});

var policy = new ToolPolicy
{
    Agents = new Dictionary<string, AgentToolRules>
    {
        [AgentName] = new() { AllowTools = ["cluster-meta/get_cluster_info", "cluster-meta/health_check", "mcp-gateway/http_get"] },
    },
};
var servers = new Dictionary<string, Uri>
{
    ["cluster-meta"] = McpEndpoint("CLUSTER_META_URL"),
    ["mcp-gateway"] = McpEndpoint("MCP_GATEWAY_URL"),
};
var tokenPath = Environment.GetEnvironmentVariable("MCP_TOKEN_PATH");

builder.Services.AddSingleton<IModelClient>(_ => new FoundryModelClient(ModelConfig.FromEnvironment(), new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })));
builder.Services.AddSingleton<IMcpToolClient>(_ => new McpToolClient(
    servers,
    policy,
    AgentName,
    new HttpClient(new ProjectedTokenHandler(tokenPath: tokenPath, gateway: servers["mcp-gateway"]) { InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) } })));
builder.Services.AddSingleton<IA2AClient>(_ => new A2AClient(new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })));
builder.Services.AddSingleton(sp => new AgentActivities(
    sp.GetRequiredService<IModelClient>(),
    sp.GetRequiredService<IMcpToolClient>(),
    sp.GetRequiredService<IA2AClient>(),
    AgentName,
    policy,
    sessionStore: sp.GetRequiredService<ISessionStore>(),
    sessionOptions: sp.GetRequiredService<SessionStoreOptions>()));
builder.Services.AddSingleton<ITaskBackend>(sp => new TemporalTaskBackend(sp.GetRequiredService<ITemporalClient>(), AgentName));
builder.Services
    .AddHostedTemporalWorker(TaskQueues.For(AgentName))
    .AddWorkflow<AgentRunWorkflow>()
    .AddSingletonActivities<AgentActivities>();

var app = builder.Build();
var card = new AgentCard
{
    Name = AgentName,
    Description = "Inspects cluster metadata and fetches external read-only resources through mcp-gateway.",
    Url = Environment.GetEnvironmentVariable("AGENT_PUBLIC_URL") ?? "http://specialist:8080",
    Version = "0.1.0",
    Skills = [new AgentSkill { Id = "inspect_and_fetch", Name = "inspect_and_fetch" }],
    Extensions = new AgentExtensions { TaskQueue = TaskQueues.For(AgentName) },
};
app.MapAgentA2A(card, app.Services.GetRequiredService<ITaskBackend>());
app.Run();

internal sealed partial class Program;
