using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Mcp;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Extensions.Hosting;
using Temporalio.Testing;
using Temporalio.Worker;

namespace DependencySteward.Tests;

[Collection("steward-host")]
public class StewardWorkerTests
{
    private const string Queue = "agent.dependency-steward";
    private const string ValidMirrors = "images:\n  - source: quay.io/argoproj/argocd:v3.6.7\n    target: mirror/quay.io/argoproj/argocd:v3.6.7\n";

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Task<WorkflowEnvironment> StartTemporalAsync(int? port = null) =>
        WorkflowEnvironment.StartLocalAsync(new WorkflowEnvironmentStartLocalOptions
        {
            TargetHost = port is { } p ? $"127.0.0.1:{p}" : "127.0.0.1:0",
            SearchAttributes =
            [
                Temporalio.Common.SearchAttributeKey.CreateKeyword("AgentName"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("UserId"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("SessionId"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("ParentTaskId"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("SkillId"),
            ],
        });

    private static async Task EventuallyAsync(Func<Task<bool>> condition, int seconds = 30)
    {
        var deadline = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(seconds), "condition not met in time");
            await Task.Delay(50);
        }
    }

    private static AgentTaskRequest Request(string skill = "check_acr_mirrors") => new()
    {
        TaskId = Guid.NewGuid(),
        CallerAgent = "orchestrator",
        SkillId = skill,
        Input = JsonDocument.Parse("{}").RootElement.Clone(),
        Budget = new TaskBudget(1000, 4),
    };

    private static async Task<WorkflowHandle> StartAsync(ITemporalClient client, AgentTaskRequest request) =>
        await client.StartWorkflowAsync("AgentRunWorkflow", [request], new WorkflowOptions(TemporalTaskBackend.WorkflowIdFor("dependency-steward", request.TaskId), Queue));

    private static async Task AssertCompletesAsync(ITemporalClient client)
    {
        var handle = await StartAsync(client, Request());
        var result = await handle.GetResultAsync<AgentTaskResult>();
        Assert.True(result.Status == AgentSdk.Contracts.TaskStatus.Completed, JsonDefaults.Serialize(result));
    }

    private sealed class Steward : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _factory;
        private readonly FakeGatewayHost _mcp;

        private Steward(WebApplicationFactory<Program> factory, FakeGatewayHost mcp, HttpClient http)
        {
            _factory = factory;
            _mcp = mcp;
            Http = http;
        }

        public HttpClient Http { get; }

        public StewardTemporalWorkerService Service => _factory.Services
            .GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<StewardTemporalWorkerService>()
            .Single();

        public static async Task<Steward> StartAsync(string temporalAddress, Func<Func<IServiceProvider, TemporalWorkerService>, Func<IServiceProvider, TemporalWorkerService>>? wrap = null, TimeSpan? stopTimeout = null, ILoggerProvider? logs = null)
        {
            var gateway = new FakeGateway();
            gateway.Files["mirror/images.yaml"] = ValidMirrors;
            var mcp = await FakeGatewayHost.StartAsync(gateway);
            var tokenPath = Path.Combine(Path.GetTempPath(), $"steward-token-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(tokenPath, "steward-projected-token");
            Environment.SetEnvironmentVariable("TEMPORAL_ADDRESS", temporalAddress);
            Environment.SetEnvironmentVariable("MCP_GATEWAY_URL", mcp.Address.ToString());
            Environment.SetEnvironmentVariable("MCP_TOKEN_PATH", tokenPath);

            var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                StewardTestHost.RemoveSchedule(services);
                if (logs is not null)
                {
                    services.AddSingleton(logs);
                }
                var index = services.ToList().FindIndex(d =>
                    d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                    && d.ImplementationFactory?.Method.DeclaringType?.Assembly == typeof(StewardTemporalWorkerService).Assembly);
                var original = services[index].ImplementationFactory!;
                services[index] = ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
                {
                    var createWorker = ((StewardTemporalWorkerService)original(sp)).CreateWorker;
                    return new StewardTemporalWorkerService(sp, wrap?.Invoke(createWorker) ?? createWorker, sp.GetRequiredService<ILogger<StewardTemporalWorkerService>>())
                    {
                        InitialRetryDelay = TimeSpan.FromMilliseconds(50),
                        StopTimeout = stopTimeout ?? TimeSpan.FromSeconds(10),
                    };
                });
            }));
            return new Steward(factory, mcp, factory.CreateClient());
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _factory.DisposeAsync();
            await _mcp.DisposeAsync();
        }
    }

    [Fact]
    public async Task TemporalStartingAfterTheStewardIsPickedUp()
    {
        var port = FreePort();
        await using var steward = await Steward.StartAsync($"127.0.0.1:{port}");
        await Task.Delay(500);

        using var health = await steward.Http.GetAsync("/healthz");
        using var ready = await steward.Http.GetAsync("/readyz");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);

        await using var temporal = await StartTemporalAsync(port);
        await EventuallyAsync(async () => (await steward.Http.GetAsync("/readyz")).IsSuccessStatusCode);
        await AssertCompletesAsync(temporal.Client);
    }

    [Fact]
    public async Task TemporalRestartIsSurvived()
    {
        var port = FreePort();
        var temporal = await StartTemporalAsync(port);
        try
        {
            await using var steward = await Steward.StartAsync($"127.0.0.1:{port}");
            await AssertCompletesAsync(temporal.Client);

            await temporal.DisposeAsync();
            temporal = await StartTemporalAsync(port);

            using var health = await steward.Http.GetAsync("/healthz");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            await EventuallyAsync(async () =>
            {
                try
                {
                    await AssertCompletesAsync(temporal.Client);
                    return true;
                }
                catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                {
                    return false;
                }
            }, 60);
        }
        finally
        {
            await temporal.DisposeAsync();
        }
    }

    [Fact]
    public async Task FailedInnerWorkerIsReplaced()
    {
        await using var temporal = await StartTemporalAsync();
        var created = new List<TemporalWorkerService>();
        await using var steward = await Steward.StartAsync(temporal.Client.Connection.Options.TargetHost!, real => sp =>
        {
            var worker = real(sp);
            lock (created)
            {
                created.Add(worker);
            }
            return worker;
        });

        await EventuallyAsync(() => Task.FromResult(created.Count == 1 && created[0].ExecuteTask is not null));
        await created[0].StopAsync(CancellationToken.None);
        await EventuallyAsync(() => Task.FromResult(created.Count == 2));

        using var health = await steward.Http.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        await AssertCompletesAsync(temporal.Client);
        Assert.Equal(2, created.Count);
    }

    private sealed class StuckWorker(ITemporalClient client, bool failStart = true)
        : TemporalWorkerService(client, new TemporalWorkerOptions(Queue))
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Disposed { get; private set; }

        public void Release() => _release.TrySetResult();

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await base.StartAsync(cancellationToken);
            if (failStart)
            {
                throw new InvalidOperationException("simulated start failure after worker began executing");
            }
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => _release.Task;

        public override void Dispose()
        {
            Disposed = true;
            base.Dispose();
        }
    }

    [Fact]
    public async Task StopTimeoutFailsHardWithoutStartingASecondWorker()
    {
        await using var temporal = await StartTemporalAsync();
        var created = new List<StuckWorker>();
        await using var steward = await Steward.StartAsync(
            temporal.Client.Connection.Options.TargetHost!,
            _ => sp =>
            {
                var worker = new StuckWorker(sp.GetRequiredService<ITemporalClient>());
                lock (created)
                {
                    created.Add(worker);
                }
                return worker;
            },
            TimeSpan.FromMilliseconds(300));
        var service = steward.Service;
        try
        {
            await EventuallyAsync(() => Task.FromResult(service.ExecuteTask is { IsCompleted: true }));

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteTask!);
            Assert.False(service.IsRunning);
            Assert.Single(created);
            Assert.False(created[0].ExecuteTask!.IsCompleted);
            Assert.False(created[0].Disposed);
        }
        finally
        {
            foreach (var worker in created)
            {
                worker.Release();
            }
        }
    }

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception)));

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task StopTimeoutDuringHostShutdownLogsWarningWithoutFaulting()
    {
        await using var temporal = await StartTemporalAsync();
        var created = new List<StuckWorker>();
        var logs = new CapturedLogs();
        await using var steward = await Steward.StartAsync(
            temporal.Client.Connection.Options.TargetHost!,
            _ => sp =>
            {
                var worker = new StuckWorker(sp.GetRequiredService<ITemporalClient>(), failStart: false);
                lock (created)
                {
                    created.Add(worker);
                }
                return worker;
            },
            TimeSpan.FromMilliseconds(300),
            logs);
        var service = steward.Service;
        try
        {
            await EventuallyAsync(() => Task.FromResult(service.IsRunning));

            await service.StopAsync(CancellationToken.None);
            await EventuallyAsync(() => Task.FromResult(service.ExecuteTask is { IsCompleted: true }));

            Assert.Equal(System.Threading.Tasks.TaskStatus.RanToCompletion, service.ExecuteTask!.Status);
            Assert.False(service.IsRunning);
            Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Error);
            Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Warning
                && entry.Message.StartsWith("Temporal worker is still running", StringComparison.Ordinal));
            Assert.Single(created);
            Assert.False(created[0].ExecuteTask!.IsCompleted);
            Assert.False(created[0].Disposed);
        }
        finally
        {
            foreach (var worker in created)
            {
                worker.Release();
            }
        }
    }

    [Fact]
    public async Task ReplacementIsCreatedOnlyAfterOldWorkerExecuteTaskCompleted()
    {
        await using var temporal = await StartTemporalAsync();
        var created = new List<TemporalWorkerService>();
        var oldWorkerCompletedWhenReplaced = false;
        await using var steward = await Steward.StartAsync(temporal.Client.Connection.Options.TargetHost!, real => sp =>
        {
            lock (created)
            {
                if (created.Count == 1)
                {
                    oldWorkerCompletedWhenReplaced = created[0].ExecuteTask!.IsCompleted;
                }
                var worker = real(sp);
                created.Add(worker);
                return worker;
            }
        });

        await EventuallyAsync(() => Task.FromResult(created.Count == 1 && created[0].ExecuteTask is not null));
        await created[0].StopAsync(CancellationToken.None);
        await EventuallyAsync(() => Task.FromResult(created.Count == 2));

        Assert.True(oldWorkerCompletedWhenReplaced);
    }

    [Fact]
    public async Task ShutdownWhileRetryingStopsPromptlyWithoutStartingWorker()
    {
        var created = 0;
        var steward = await Steward.StartAsync($"127.0.0.1:{FreePort()}", real => sp =>
        {
            Interlocked.Increment(ref created);
            return real(sp);
        });
        await Task.Delay(500);

        var stopwatch = Stopwatch.StartNew();
        await steward.DisposeAsync();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(8), stopwatch.Elapsed.ToString());
        Assert.Equal(0, created);
    }

    [Fact]
    public async Task WorkflowSchedulesActivityWithHeartbeatTimeout()
    {
        await using var temporal = await StartTemporalAsync();
        await using var steward = await Steward.StartAsync(temporal.Client.Connection.Options.TargetHost!);
        await EventuallyAsync(async () => (await steward.Http.GetAsync("/readyz")).IsSuccessStatusCode);

        var handle = await StartAsync(temporal.Client, Request());
        await handle.GetResultAsync<AgentTaskResult>();

        var history = await handle.FetchHistoryAsync();
        var scheduled = history.Events.Single(e => e.EventType == EventType.ActivityTaskScheduled).ActivityTaskScheduledEventAttributes;
        Assert.Equal(TimeSpan.FromSeconds(60), scheduled.HeartbeatTimeout.ToTimeSpan());
        Assert.Equal(TimeSpan.FromMinutes(10), scheduled.StartToCloseTimeout.ToTimeSpan());
        Assert.Equal(3, scheduled.RetryPolicy.MaximumAttempts);
    }

    private sealed class BlockingGateway(FakeGateway inner, bool failAfterRelease = false) : IMcpToolClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public async Task<ToolResult> CallToolAsync(string tool, JsonElement arguments, CancellationToken cancellationToken = default)
        {
            await _release.Task.WaitAsync(cancellationToken);
            return failAfterRelease ? throw new InvalidOperationException("boom") : await inner.CallToolAsync(tool, arguments, cancellationToken);
        }
    }

    private static async Task AssertHeartbeatsStopAsync(Func<int> count)
    {
        await Task.Delay(200);
        var settled = count();
        await Task.Delay(200);
        Assert.Equal(settled, count());
    }

    [Fact]
    public async Task ActivitySendsInitialAndRepeatedHeartbeatsThenStopsOnCompletion()
    {
        var count = 0;
        var gateway = new BlockingGateway(new FakeGateway());
        var activities = new StewardActivities(new StewardSkills(new GatewayTools(gateway))) { HeartbeatInterval = TimeSpan.FromMilliseconds(20) };
        var env = new ActivityEnvironment { Heartbeater = _ => Interlocked.Increment(ref count) };
        var run = env.RunAsync(() => activities.RunSkillAsync(Request("triage_renovate_prs")));

        await EventuallyAsync(() => Task.FromResult(Volatile.Read(ref count) >= 3), 10);
        Assert.False(run.IsCompleted);

        gateway.Release();
        Assert.Equal(AgentSdk.Contracts.TaskStatus.Completed, (await run).Status);
        await AssertHeartbeatsStopAsync(() => Volatile.Read(ref count));
    }

    [Fact]
    public async Task ActivityHeartbeatsStopAfterFailure()
    {
        var count = 0;
        var gateway = new BlockingGateway(new FakeGateway(), failAfterRelease: true);
        var activities = new StewardActivities(new StewardSkills(new GatewayTools(gateway))) { HeartbeatInterval = TimeSpan.FromMilliseconds(20) };
        var env = new ActivityEnvironment { Heartbeater = _ => Interlocked.Increment(ref count) };
        var run = env.RunAsync(() => activities.RunSkillAsync(Request("triage_renovate_prs")));

        await EventuallyAsync(() => Task.FromResult(Volatile.Read(ref count) >= 2), 10);
        gateway.Release();
        await Assert.ThrowsAnyAsync<Exception>(() => run);
        await AssertHeartbeatsStopAsync(() => Volatile.Read(ref count));
    }

    [Fact]
    public async Task ActivityHeartbeatsStopAfterCancellation()
    {
        var count = 0;
        var gateway = new BlockingGateway(new FakeGateway());
        var activities = new StewardActivities(new StewardSkills(new GatewayTools(gateway))) { HeartbeatInterval = TimeSpan.FromMilliseconds(20) };
        var env = new ActivityEnvironment { Heartbeater = _ => Interlocked.Increment(ref count) };
        var run = env.RunAsync(() => activities.RunSkillAsync(Request("triage_renovate_prs")));

        await EventuallyAsync(() => Task.FromResult(Volatile.Read(ref count) >= 2), 10);
        env.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => run);
        await AssertHeartbeatsStopAsync(() => Volatile.Read(ref count));
    }

    [Fact]
    public async Task EveryStartBuildsANewDistinctInnerWorker()
    {
        var port = FreePort();
        var created = new List<TemporalWorkerService>();
        await using var steward = await Steward.StartAsync($"127.0.0.1:{port}", real => sp =>
        {
            var worker = real(sp);
            lock (created)
            {
                created.Add(worker);
            }
            return worker;
        });
        await Task.Delay(500);
        Assert.Empty(created);

        await using var temporal = await StartTemporalAsync(port);
        await EventuallyAsync(() => Task.FromResult(created.Count == 1 && created[0].ExecuteTask is not null));
        await Task.Delay(300);
        Assert.Single(created);

        await created[0].StopAsync(CancellationToken.None);
        await EventuallyAsync(() => Task.FromResult(created.Count == 2 && created[1].ExecuteTask is not null));
        await created[1].StopAsync(CancellationToken.None);
        await EventuallyAsync(() => Task.FromResult(created.Count == 3 && created[2].ExecuteTask is not null));

        Assert.NotSame(created[0], created[1]);
        Assert.NotSame(created[1], created[2]);
        Assert.NotSame(created[0], created[2]);
        Assert.True(created[0].ExecuteTask!.IsCompleted);
        Assert.True(created[1].ExecuteTask!.IsCompleted);
        await EventuallyAsync(async () => (await steward.Http.GetAsync("/readyz")).IsSuccessStatusCode);
        await AssertCompletesAsync(temporal.Client);
        Assert.False(created[2].ExecuteTask!.IsCompleted);
    }

    [Fact]
    public async Task HealthyActivityLongerThanHeartbeatTimeoutCompletesOnFirstAttempt()
    {
        await using var temporal = await StartTemporalAsync();
        var gateway = new BlockingGateway(new FakeGateway());
        var activities = new StewardActivities(new StewardSkills(new GatewayTools(gateway)));
        using var worker = new TemporalWorker(
            temporal.Client,
            new TemporalWorkerOptions(Queue).AddWorkflow<StewardRunWorkflow>().AddAllActivities(activities));

        await worker.ExecuteAsync(async () =>
        {
            var handle = await StartAsync(temporal.Client, Request("triage_renovate_prs"));
            await Task.Delay(TimeSpan.FromSeconds(65));
            Assert.Equal(WorkflowExecutionStatus.Running, (await handle.DescribeAsync()).Status);
            gateway.Release();

            var result = await handle.GetResultAsync<AgentTaskResult>();
            Assert.Equal(AgentSdk.Contracts.TaskStatus.Completed, result.Status);

            var history = await handle.FetchHistoryAsync();
            var started = history.Events.Where(e => e.EventType == EventType.ActivityTaskStarted).ToList();
            Assert.Equal(1, Assert.Single(started).ActivityTaskStartedEventAttributes.Attempt);
            Assert.DoesNotContain(history.Events, e => e.EventType == EventType.ActivityTaskTimedOut);
        });
    }

    private sealed class DeadWorkerActivities
    {
        private int _calls;

        [Activity("RunStewardSkillActivity")]
        public async Task<AgentTaskResult> RunAsync(AgentTaskRequest request)
        {
            Interlocked.Increment(ref _calls);
            var context = ActivityExecutionContext.Current;
            if (context.Info.Attempt == 1)
            {
                await Task.Delay(Timeout.Infinite, context.CancellationToken);
            }
            return new AgentTaskResult
            {
                TaskId = request.TaskId,
                Status = AgentSdk.Contracts.TaskStatus.Completed,
                Output = JsonDefaults.ToElement(new { attempt = context.Info.Attempt }),
            };
        }
    }

    [Fact]
    public async Task MissedHeartbeatsTimeOutAttemptOneAndAttemptTwoCompletes()
    {
        await using var temporal = await StartTemporalAsync();
        using var worker = new TemporalWorker(
            temporal.Client,
            new TemporalWorkerOptions(Queue).AddWorkflow<StewardRunWorkflow>().AddAllActivities(new DeadWorkerActivities()));

        await worker.ExecuteAsync(async () =>
        {
            var handle = await StartAsync(temporal.Client, Request());
            var result = await handle.GetResultAsync<AgentTaskResult>();
            Assert.Equal(AgentSdk.Contracts.TaskStatus.Completed, result.Status);

            var history = await handle.FetchHistoryAsync();
            var started = history.Events.Single(e => e.EventType == EventType.ActivityTaskStarted).ActivityTaskStartedEventAttributes;
            Assert.Equal(2, started.Attempt);
            Assert.Equal(TimeoutType.Heartbeat, started.LastFailure.TimeoutFailureInfo.TimeoutType);
        });
    }
}
