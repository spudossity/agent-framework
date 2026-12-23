extern alias OrchestratorHost;
extern alias SpecialistHost;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentRegistry;
using AgentSdk.Contracts;
using AgentSdk.Model;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Temporalio.Testing;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace VerticalSlice.Tests;

internal sealed class SliceWatcher : IKubernetesServiceWatcher
{
    private readonly Channel<ServiceWatchEvent> _events = Channel.CreateUnbounded<ServiceWatchEvent>();

    public ServiceList Current { get; set; } = new([], "1");

    public Task<ServiceList> ListAsync(string labelSelector, CancellationToken cancellationToken) => Task.FromResult(Current);

    public async IAsyncEnumerable<ServiceWatchEvent> WatchAsync(string labelSelector, string resourceVersion, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var e in _events.Reader.ReadAllAsync(cancellationToken))
        {
            yield return e;
        }
    }
}

internal sealed class SliceCardFetcher(Func<AgentCard> card) : IAgentCardFetcher
{
    public Task<AgentCard?> FetchAsync(Uri cardUri, CancellationToken cancellationToken) => Task.FromResult<AgentCard?>(card());
}

internal sealed class SliceRegistryHost(SliceWatcher watcher, IAgentCardFetcher fetcher) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting(WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        builder.ConfigureLogging(logging => logging.ClearProviders());
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IKubernetesServiceWatcher>();
            services.RemoveAll<IAgentCardFetcher>();
            services.AddSingleton<IKubernetesServiceWatcher>(watcher);
            services.AddSingleton(fetcher);
        });
    }

    public Uri StartAndGetAddress()
    {
        UseKestrel();
        StartServer();
        var addresses = Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses;
        return new Uri(addresses.First());
    }
}

public class PeerDiscoverySliceTests
{
    private static readonly WorkflowEnvironmentStartLocalOptions TemporalOptions = new()
    {
        DataConverter = AgentSdk.Temporal.TemporalDataConverter.Instance,
        SearchAttributes =
        [
            Temporalio.Common.SearchAttributeKey.CreateKeyword("AgentName"),
            Temporalio.Common.SearchAttributeKey.CreateKeyword("UserId"),
            Temporalio.Common.SearchAttributeKey.CreateKeyword("SessionId"),
            Temporalio.Common.SearchAttributeKey.CreateKeyword("ParentTaskId"),
            Temporalio.Common.SearchAttributeKey.CreateKeyword("SkillId"),
        ],
    };

    private static ScriptedModel OrchestratorModel() => new(messages =>
        Slice.HasToolResult(messages, "call_delegate")
            ? Slice.Final("orchestrated")
            : new ModelTurnResult
            {
                Delegations =
                [
                    new Delegation
                    {
                        CallId = "call_delegate",
                        Peer = "specialist",
                        Request = new AgentTaskRequest
                        {
                            TaskId = Guid.NewGuid(),
                            CallerAgent = "orchestrator",
                            SkillId = "inspect_and_fetch",
                            Input = Slice.Json("""{"task": "inspect"}"""),
                            Budget = new TaskBudget(1000, 6),
                        },
                    },
                ],
                InputTokens = 3,
                OutputTokens = 2,
            });

    private static AgentTaskRequest Request() => new()
    {
        TaskId = Guid.NewGuid(),
        CallerAgent = "user",
        SkillId = "orchestrate",
        Input = JsonSerializer.SerializeToElement(new { text = "go" }),
        Budget = new TaskBudget(4000, 8),
    };

    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<Uri> StartSpecialistAsync(string temporalTarget, List<IAsyncDisposable> hosts)
    {
        var specialistModel = new ScriptedModel(_ => Slice.Final("specialist done"));
        var specialist = new ServiceHost<SpecialistHost::Program>(builder =>
        {
            builder.UseSetting("TEMPORAL_ADDRESS", temporalTarget);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IModelClient>();
                services.AddSingleton<IModelClient>(specialistModel);
            });
        });
        hosts.Add(specialist);
        Environment.SetEnvironmentVariable("TEMPORAL_ADDRESS", temporalTarget);
        Environment.SetEnvironmentVariable("CLUSTER_META_URL", "http://127.0.0.1:9");
        Environment.SetEnvironmentVariable("MCP_GATEWAY_URL", "http://127.0.0.1:9");
        return specialist.StartAndGetAddress();
    }

    [Fact]
    public async Task DelegatesToSpecialistDiscoveredFromRegistryWhenStaticUrlIsDead()
    {
        var saved = SaveEnv();
        OrchestratorHost::Orchestrator.PeerDiscovery.PeerDiscoveryOptions.AllowLoopbackRegistryForTests = true;
        var hosts = new List<IAsyncDisposable>();
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        try
        {
            await using var temporal = await WorkflowEnvironment.StartLocalAsync(TemporalOptions);
            var target = temporal.Client.Connection.Options.TargetHost!;
            var specialistAddress = await StartSpecialistAsync(target, hosts);
            await MapClusterHostAsync();

            var watcher = new SliceWatcher
            {
                Current = new([new DiscoveredService("specialist-dev", "specialist", new Uri("http://specialist.specialist-dev.svc.cluster.local/.well-known/agent-card.json"), "1")], "1"),
            };
            var fetcher = new SliceCardFetcher(() => new AgentCard
            {
                Name = "specialist",
                Url = $"http://specialist.specialist-dev.svc.cluster.local:{specialistAddress.Port}",
                Version = "0.1.0",
                Extensions = new AgentExtensions { TaskQueue = "agent.specialist" },
            });
            var registry = new SliceRegistryHost(watcher, fetcher);
            hosts.Add(registry);
            var registryAddress = registry.StartAndGetAddress();
            using (var probe = new HttpClient())
            {
                for (var i = 0; i < 200; i++)
                {
                    var body = await probe.GetStringAsync(new Uri(registryAddress, "agents"));
                    if (body.Contains("specialist.specialist-dev.svc.cluster.local", StringComparison.Ordinal))
                    {
                        break;
                    }
                    await Task.Delay(50);
                }
            }

            Environment.SetEnvironmentVariable("AGENT_REGISTRY_URL", registryAddress.ToString());
            Environment.SetEnvironmentVariable("SPECIALIST_URL", $"http://127.0.0.1:{ClosedPort()}");
            var orchestratorModel = OrchestratorModel();
            var orchestrator = new ServiceHost<OrchestratorHost::Program>(builder =>
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IModelClient>();
                    services.AddSingleton<IModelClient>(orchestratorModel);
                }));
            hosts.Add(orchestrator);
            using var client = new HttpClient { BaseAddress = orchestrator.StartAndGetAddress() };

            var result = await Slice.SendAsync(client, Request());
            Assert.Equal(TaskStatus.Completed, result.Status);
            Assert.Contains(spans, span => span.GetTagItem(AgentSdk.Observability.Telemetry.PeerSource) as string == "registry");
        }
        finally
        {
            foreach (var host in hosts)
            {
                await host.DisposeAsync();
            }
            await UnmapClusterHostAsync();
            RestoreEnv(saved);
            OrchestratorHost::Orchestrator.PeerDiscovery.PeerDiscoveryOptions.AllowLoopbackRegistryForTests = false;
        }
    }

    private const string ClusterHost = "specialist.specialist-dev.svc.cluster.local";
    private const string HostsMarker = "# fsb-peer-discovery-slice";

    private static async Task MapClusterHostAsync()
    {
        if ((await File.ReadAllLinesAsync("/etc/hosts")).Any(l => l.Contains(HostsMarker, StringComparison.Ordinal)))
        {
            return;
        }
        await SudoAsync($"echo '127.0.0.1 {ClusterHost} {HostsMarker}' >> /etc/hosts");
    }

    private static Task UnmapClusterHostAsync() =>
        SudoAsync($"sed -i '/{HostsMarker}/d' /etc/hosts");

    private static async Task SudoAsync(string command)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sudo", ["-n", "sh", "-c", command]) { RedirectStandardError = true })!;
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, "sudo failed: " + await process.StandardError.ReadToEndAsync());
    }

    [Fact]
    public async Task DelegatesViaStaticUrlWhenRegistryIsDown()
    {
        var saved = SaveEnv();
        OrchestratorHost::Orchestrator.PeerDiscovery.PeerDiscoveryOptions.AllowLoopbackRegistryForTests = true;
        var hosts = new List<IAsyncDisposable>();
        try
        {
            await using var temporal = await WorkflowEnvironment.StartLocalAsync(TemporalOptions);
            var target = temporal.Client.Connection.Options.TargetHost!;
            var specialistAddress = await StartSpecialistAsync(target, hosts);

            Environment.SetEnvironmentVariable("AGENT_REGISTRY_URL", $"http://127.0.0.1:{ClosedPort()}");
            Environment.SetEnvironmentVariable("SPECIALIST_URL", specialistAddress.ToString());
            var orchestratorModel = OrchestratorModel();
            var orchestrator = new ServiceHost<OrchestratorHost::Program>(builder =>
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IModelClient>();
                    services.AddSingleton<IModelClient>(orchestratorModel);
                }));
            hosts.Add(orchestrator);
            using var client = new HttpClient { BaseAddress = orchestrator.StartAndGetAddress() };

            var result = await Slice.SendAsync(client, Request());
            Assert.Equal(TaskStatus.Completed, result.Status);
            var sends = ((ServiceHost<SpecialistHost::Program>)hosts[0]).Capture.Requests.Where(r => r.Path == "/a2a" && r.Body.Contains("tasks/send", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(sends);
        }
        finally
        {
            foreach (var host in hosts)
            {
                await host.DisposeAsync();
            }
            RestoreEnv(saved);
            OrchestratorHost::Orchestrator.PeerDiscovery.PeerDiscoveryOptions.AllowLoopbackRegistryForTests = false;
        }
    }

    private static readonly string[] EnvNames = ["AGENT_REGISTRY_URL", "SPECIALIST_URL", "TEMPORAL_ADDRESS",];

    private static Dictionary<string, string?> SaveEnv() => EnvNames.ToDictionary(n => n, Environment.GetEnvironmentVariable);

    private static void RestoreEnv(Dictionary<string, string?> saved)
    {
        foreach (var (n, v) in saved)
        {
            Environment.SetEnvironmentVariable(n, v);
        }
    }
}
