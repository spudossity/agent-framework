using AgentChat;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Discovery;
using AgentSdk.Mcp;
using AgentSdk.Model;
using AgentSdk.Observability;
using AgentSdk.Sessions;
using AgentSdk.Temporal;
using Orchestrator.PeerDiscovery;
using Temporalio.Client;
using Temporalio.Extensions.Hosting;
using Temporalio.Extensions.OpenTelemetry;

const string AgentName = "orchestrator";

var builder = WebApplication.CreateBuilder(args);
var chat = AgentChatOptions.FromEnvironment();
if (chat.Port is { } chatPort)
{
    // Second listener for the chat adapter, next to the A2A port (ASPNETCORE_HTTP_PORTS, default 8080).
    var httpPorts = builder.Configuration["HTTP_PORTS"] ?? "8080";
    builder.Configuration["HTTP_PORTS"] = $"{httpPorts};{chatPort}";
}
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
        [AgentName] = new() { AllowTools = [AgentRunWorkflow.DelegateTool] },
    },
};
var peers = new Dictionary<string, Uri>
{
    ["specialist"] = new(Environment.GetEnvironmentVariable("SPECIALIST_URL") ?? throw new InvalidOperationException("SPECIALIST_URL is not set")),
};

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(PeerDiscoveryOptions.FromEnvironment());
builder.Services.AddSingleton<IPeerResolver>(sp => new RegistryPeerResolver(
    new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) }),
    sp.GetRequiredService<PeerDiscoveryOptions>(),
    peers,
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<RegistryPeerResolver>>()));
builder.Services.AddSingleton<IModelClient>(_ => new FoundryModelClient(ModelConfig.FromEnvironment(), new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })));
builder.Services.AddSingleton<IMcpToolClient>(_ => new McpToolClient(new Dictionary<string, Uri>(), policy, AgentName, new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })));
builder.Services.AddSingleton<IA2AClient>(_ => new A2AClient(new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })));
builder.Services.AddSingleton(sp => new AgentActivities(
    sp.GetRequiredService<IModelClient>(),
    sp.GetRequiredService<IMcpToolClient>(),
    sp.GetRequiredService<IA2AClient>(),
    AgentName,
    policy,
    sp.GetRequiredService<IPeerResolver>(),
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
    Description = "Delegates tasks to the specialist agent and aggregates results.",
    Url = Environment.GetEnvironmentVariable("AGENT_PUBLIC_URL") ?? "http://orchestrator:8080",
    Version = "0.1.0",
    Skills = [new AgentSkill { Id = "orchestrate", Name = "orchestrate" }],
    Extensions = new AgentExtensions { TaskQueue = TaskQueues.For(AgentName) },
};
if (chat.Port is not null)
{
    app.UseAgentChatPortIsolation(chat);
}
app.MapAgentA2A(card, app.Services.GetRequiredService<ITaskBackend>());
if (chat.Port is not null)
{
    app.MapAgentChat(chat, app.Services.GetRequiredService<ITaskBackend>());
}
app.Run();

internal sealed partial class Program;
