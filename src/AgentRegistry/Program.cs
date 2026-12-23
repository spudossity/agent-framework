using AgentRegistry;
using AgentSdk.Contracts;
using AgentSdk.Observability;

var builder = WebApplication.CreateBuilder(args);
var options = AgentRegistryOptions.FromEnvironment();
builder.Services.AddAgentTelemetry("agent-registry");
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<IKubernetesServiceWatcher>(_ => KubernetesServiceWatcher.CreateInCluster());
builder.Services.AddSingleton<IAgentCardFetcher>(sp => new AgentCardFetcher(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
{
    Timeout = Timeout.InfiniteTimeSpan,
}, sp.GetRequiredService<ILogger<AgentCardFetcher>>()));
builder.Services.AddSingleton<IAgentRegistryStore>(sp => new AgentRegistryStore(sp.GetRequiredService<TimeProvider>(), options.StaleTtl));
builder.Services.AddHostedService<AgentRegistrySyncService>();

var app = builder.Build();
app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));
app.MapGet("/readyz", (IAgentRegistryStore store) => store.HasInitialSync
    ? Results.Json(new { status = "ready" })
    : Results.Json(new { status = "not_ready" }, statusCode: StatusCodes.Status503ServiceUnavailable));
app.MapGet("/agents", (IAgentRegistryStore store, string? skill, string? tag, bool? include_unhealthy) =>
    Results.Json(store.List(skill, tag, include_unhealthy ?? false), JsonDefaults.Options));
app.MapGet("/agents/{name}", (IAgentRegistryStore store, string name) =>
    store.Get(name) is { } agent ? Results.Json(agent, JsonDefaults.Options) : Results.NotFound());
app.Run();

internal sealed partial class Program;
