using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Mcp;
using AgentSdk.Observability;
using DependencySteward;
using Temporalio.Client;
using Temporalio.Extensions.Hosting;
using Temporalio.Extensions.OpenTelemetry;

const string AgentName = "dependency-steward";

static Uri McpEndpoint(string variable)
{
    var value = Environment.GetEnvironmentVariable(variable) ?? throw new InvalidOperationException(variable + " is not set");
    var trimmed = value.TrimEnd('/');
    return new Uri(trimmed.EndsWith("/mcp", StringComparison.Ordinal) ? trimmed : trimmed + "/mcp");
}

var scheduleOptions = StewardScheduleOptions.Parse(Environment.GetEnvironmentVariable(StewardScheduleOptions.EnvironmentVariable));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAgentTelemetry(AgentName);
builder.Services.AddSingleton(scheduleOptions);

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
        [AgentName] = new()
        {
            AllowTools =
            [
                "mcp-gateway/github_list_renovate_prs",
                "mcp-gateway/github_get_pr",
                "mcp-gateway/github_get_file",
                "mcp-gateway/osv_query",
                "mcp-gateway/github_comment_pr",
            ],
        },
    },
};
var servers = new Dictionary<string, Uri> { ["mcp-gateway"] = McpEndpoint("MCP_GATEWAY_URL") };
var tokenPath = Environment.GetEnvironmentVariable("MCP_TOKEN_PATH");

builder.Services.AddSingleton<IMcpToolClient>(_ => new McpToolClient(
    servers,
    policy,
    AgentName,
    new HttpClient(new ProjectedTokenHandler(tokenPath: tokenPath, gateway: servers["mcp-gateway"]) { InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) } })));
builder.Services.AddSingleton<GatewayTools>();
builder.Services.AddSingleton<StewardSkills>();
builder.Services.AddSingleton<StewardActivities>();
builder.Services.AddSingleton<ITaskBackend>(sp => new TemporalTaskBackend(sp.GetRequiredService<ITemporalClient>(), AgentName));
var firstNewService = builder.Services.Count;
builder.Services
    .AddHostedTemporalWorker(TaskQueues.For(AgentName))
    .AddWorkflow<StewardRunWorkflow>()
    .AddWorkflow<StewardScheduledRunWorkflow>()
    .AddSingletonActivities<StewardActivities>();
var workerIndex = Enumerable.Range(firstNewService, builder.Services.Count - firstNewService)
    .Single(i => builder.Services[i].ServiceType == typeof(IHostedService));
var workerFactory = builder.Services[workerIndex].ImplementationFactory!;
builder.Services[workerIndex] = ServiceDescriptor.Singleton<IHostedService>(sp => new StewardTemporalWorkerService(
    sp,
    provider => (TemporalWorkerService)workerFactory(provider),
    sp.GetRequiredService<ILogger<StewardTemporalWorkerService>>()));
// StewardScheduleService has an internal constructor, so it is built by factories rather than AddHostedService<T>().
builder.Services.AddSingleton(sp => new StewardScheduleService(
    sp,
    sp.GetRequiredService<StewardScheduleOptions>(),
    sp.GetRequiredService<ILogger<StewardScheduleService>>()));
builder.Services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<StewardScheduleService>());

var app = builder.Build();
var card = new AgentCard
{
    Name = AgentName,
    Description = "Triages Renovate PRs, OSV CVEs and ACR mirror freshness; posts risk notes. Read + comment only.",
    Url = Environment.GetEnvironmentVariable("AGENT_PUBLIC_URL") ?? "http://dependency-steward.dependency-steward-dev.svc.cluster.local",
    Version = Environment.GetEnvironmentVariable("AGENT_VERSION") ?? "0.0.0",
    Skills =
    [
        new AgentSkill { Id = "triage_renovate_prs", Name = "triage_renovate_prs", Tags = ["dependencies", "supply-chain"] },
        new AgentSkill { Id = "check_acr_mirrors", Name = "check_acr_mirrors", Tags = ["supply-chain"] },
    ],
    Extensions = new AgentExtensions { TaskQueue = TaskQueues.For(AgentName) },
};
app.MapAgentA2A(
    card,
    app.Services.GetRequiredService<ITaskBackend>(),
    _ => Task.FromResult(app.Services.GetServices<IHostedService>().OfType<StewardTemporalWorkerService>().Any(w => w.IsRunning)));
app.Run();

internal sealed partial class Program;
