using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using AgentSdk.Contracts;
using AgentSdk.Observability;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Temporalio.Activities;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Client.Schedules;
using Temporalio.Common;
using Temporalio.Exceptions;
using Temporalio.Extensions.Hosting;
using Temporalio.Testing;
using Temporalio.Worker;

namespace DependencySteward.Tests;

internal static class StewardTestHost
{
    /// <summary>Removes the schedule service so tests that count gateway calls see only their own runs.</summary>
    internal static void RemoveSchedule(IServiceCollection services)
    {
        services.RemoveAll<StewardScheduleService>();
        var forwarder = services.Last(d =>
            d.ServiceType == typeof(IHostedService)
            && d.ImplementationFactory?.Method.DeclaringType?.Assembly == typeof(StewardScheduleService).Assembly);
        services.Remove(forwarder);
    }
}

[Collection("steward-host")]
public class StewardScheduleTests
{
    private const string Queue = "agent.dependency-steward";
    private const string ScheduleId = "dependency-steward-schedule";
    private const string ScheduledWorkflow = "StewardScheduledRunWorkflow";
    private static readonly string[] AllowedWorkflows = ["AgentRunWorkflow", ScheduledWorkflow];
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
                SearchAttributeKey.CreateKeyword("AgentName"),
                SearchAttributeKey.CreateKeyword("UserId"),
                SearchAttributeKey.CreateKeyword("SessionId"),
                SearchAttributeKey.CreateKeyword("ParentTaskId"),
                SearchAttributeKey.CreateKeyword("SkillId"),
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

    private static async Task<List<WorkflowExecution>> ExecutionsAsync(ITemporalClient client)
    {
        var all = new List<WorkflowExecution>();
        await foreach (var execution in client.ListWorkflowsAsync(string.Empty))
        {
            all.Add(execution);
        }
        return all;
    }

    private static async Task<List<WorkflowExecution>> ScheduledRunsAsync(ITemporalClient client) =>
        (await ExecutionsAsync(client)).Where(e => e.WorkflowType == ScheduledWorkflow).ToList();

    private static async Task<int> CompletedRunsAsync(ITemporalClient client) =>
        (await ScheduledRunsAsync(client)).Count(e => e.Status == WorkflowExecutionStatus.Completed);

    private static async Task<int> ScheduleCountAsync(ITemporalClient client)
    {
        var count = 0;
        await foreach (var schedule in client.ListSchedulesAsync())
        {
            Assert.Equal(ScheduleId, schedule.Id);
            count++;
        }
        return count;
    }

    private static async Task<ScheduleDescription?> TryDescribeAsync(ITemporalClient client)
    {
        try
        {
            return await client.GetScheduleHandle(ScheduleId).DescribeAsync();
        }
        catch (RpcException ex) when (ex.Code == RpcException.StatusCode.NotFound)
        {
            return null;
        }
    }

    private static async Task<ScheduleDescription> AwaitScheduleAsync(ITemporalClient client)
    {
        ScheduleDescription? found = null;
        await EventuallyAsync(async () => (found = await TryDescribeAsync(client)) is not null, 60);
        return found!;
    }

    private static async Task AssertNoReconcileWorkflowsAsync(ITemporalClient client)
    {
        var all = await ExecutionsAsync(client);
        Assert.DoesNotContain(all, e => e.WorkflowType.Contains("reconcile", StringComparison.OrdinalIgnoreCase));
        Assert.All(all, e => Assert.Contains(e.WorkflowType, AllowedWorkflows));
    }

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class Probe : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<string> _results = new();
        private readonly ConcurrentQueue<string> _errors = new();
        private int _overdue = -1;

        public Probe()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == Telemetry.SourceName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                string? result = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "steward.schedule.result")
                    {
                        result = tag.Value?.ToString();
                    }
                    else if (tag.Key == "error.type" && tag.Value?.ToString() is { } error)
                    {
                        _errors.Enqueue(error);
                    }
                }
                _results.Enqueue(result ?? "missing");
            });
            _listener.SetMeasurementEventCallback<int>((_, value, _, _) => Volatile.Write(ref _overdue, value));
            _listener.Start();
        }

        public IReadOnlyCollection<string> Errors => _errors;

        public int Count(string result) => _results.Count(r => r == result);

        public int Overdue()
        {
            _listener.RecordObservableInstruments();
            return Volatile.Read(ref _overdue);
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class Steward : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _factory;
        private readonly FakeGatewayHost _mcp;

        private Steward(WebApplicationFactory<Program> factory, FakeGatewayHost mcp, FakeGateway gateway)
        {
            _factory = factory;
            _mcp = mcp;
            Gateway = gateway;
        }

        public FakeGateway Gateway { get; }

        public IServiceProvider Services => _factory.Services;

        public static async Task<Steward> StartAsync(string temporalAddress, string? intervalMinutes, FakeGateway? gateway = null)
        {
            gateway ??= new FakeGateway();
            gateway.Files["mirror/images.yaml"] = ValidMirrors;
            var mcp = await FakeGatewayHost.StartAsync(gateway);
            var tokenPath = Path.Combine(Path.GetTempPath(), $"steward-token-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(tokenPath, "steward-projected-token");
            Environment.SetEnvironmentVariable("TEMPORAL_ADDRESS", temporalAddress);
            Environment.SetEnvironmentVariable("MCP_GATEWAY_URL", mcp.Address.ToString());
            Environment.SetEnvironmentVariable("MCP_TOKEN_PATH", tokenPath);
            Environment.SetEnvironmentVariable(StewardScheduleOptions.EnvironmentVariable, intervalMinutes);
            try
            {
                var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                    services.Replace(ServiceDescriptor.Singleton(sp => new StewardScheduleService(
                        sp,
                        sp.GetRequiredService<StewardScheduleOptions>(),
                        sp.GetRequiredService<ILogger<StewardScheduleService>>())
                    {
                        ReconcileInterval = TimeSpan.FromMilliseconds(200),
                    }))));
                _ = factory.Services;
                return new Steward(factory, mcp, gateway);
            }
            finally
            {
                Environment.SetEnvironmentVariable(StewardScheduleOptions.EnvironmentVariable, null);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            await _mcp.DisposeAsync();
        }
    }

    private static StewardScheduleService Service(ITemporalClient client, TimeSpan interval, TimeProvider? time = null)
    {
        var services = new ServiceCollection().AddSingleton(client).BuildServiceProvider();
        return new StewardScheduleService(services, new StewardScheduleOptions(interval), NullLogger<StewardScheduleService>.Instance)
        {
            TimeProvider = time ?? TimeProvider.System,
        };
    }

    [Fact]
    public async Task CreatesTheScheduleWithTheExpectedActionAndOneInitialRun()
    {
        await using var temporal = await StartTemporalAsync();
        await using var steward = await Steward.StartAsync(temporal.Client.Connection.Options.TargetHost!, "1");

        var description = await AwaitScheduleAsync(temporal.Client);
        var action = Assert.IsType<ScheduleActionStartWorkflow>(description.Schedule.Action);
        Assert.Equal(ScheduledWorkflow, action.Workflow);
        Assert.Empty(action.Args);
        Assert.Equal("agent:dependency-steward:scheduled", action.Options.Id);
        Assert.Equal(Queue, action.Options.TaskQueue);
        Assert.Equal(TimeSpan.FromMinutes(90), action.Options.ExecutionTimeout);
        Assert.Equal("dependency-steward", action.Options.TypedSearchAttributes!.Get(SearchAttributeKey.CreateKeyword("AgentName")));
        Assert.Equal("scheduled_run", action.Options.TypedSearchAttributes!.Get(SearchAttributeKey.CreateKeyword("SkillId")));
        Assert.Equal(TimeSpan.FromMinutes(1), Assert.Single(description.Schedule.Spec.Intervals).Every);
        Assert.Equal(ScheduleOverlapPolicy.Skip, description.Schedule.Policy.Overlap);
        Assert.Equal(TimeSpan.FromMinutes(5), description.Schedule.Policy.CatchupWindow);
        Assert.False(description.Schedule.Policy.PauseOnFailure);
        Assert.False(description.Schedule.State.Paused);
        Assert.Equal(1, await ScheduleCountAsync(temporal.Client));

        await EventuallyAsync(async () => await CompletedRunsAsync(temporal.Client) == 1);
        var run = Assert.Single(await ScheduledRunsAsync(temporal.Client));
        Assert.StartsWith("agent:dependency-steward:scheduled", run.Id, StringComparison.Ordinal);
        var history = await temporal.Client.GetWorkflowHandle(run.Id).FetchHistoryAsync();
        var scheduled = history.Events.Where(e => e.EventType == EventType.ActivityTaskScheduled).ToList();
        Assert.Equal(2, scheduled.Count);
        Assert.All(scheduled, e => Assert.Equal(TimeSpan.FromSeconds(60), e.ActivityTaskScheduledEventAttributes.HeartbeatTimeout.ToTimeSpan()));
        Assert.Contains("mcp-gateway/github_list_renovate_prs", steward.Gateway.ToolsCalled);
        Assert.Contains("mcp-gateway/github_get_file", steward.Gateway.ToolsCalled);
    }

    [Fact]
    public async Task RestartingTheStewardTwiceLeavesTheScheduleUntouched()
    {
        await using var temporal = await StartTemporalAsync();
        var address = temporal.Client.Connection.Options.TargetHost!;
        using var probe = new Probe();
        ScheduleDescription first;
        await using (var steward = await Steward.StartAsync(address, "1"))
        {
            first = await AwaitScheduleAsync(temporal.Client);
            await EventuallyAsync(async () => await CompletedRunsAsync(temporal.Client) == 1);
        }

        for (var restart = 0; restart < 2; restart++)
        {
            var before = probe.Count("unchanged");
            await using var steward = await Steward.StartAsync(address, "1");
            await EventuallyAsync(() => Task.FromResult(probe.Count("unchanged") >= before + 2));
        }

        var last = await AwaitScheduleAsync(temporal.Client);
        Assert.Equal(first.Info.LastUpdatedAt, last.Info.LastUpdatedAt);
        Assert.Equal(first.Info.CreatedAt, last.Info.CreatedAt);
        Assert.Equal(1, probe.Count("created"));
        Assert.Equal(0, probe.Count("updated"));
        Assert.Equal(1, await ScheduleCountAsync(temporal.Client));
        Assert.Single(await ScheduledRunsAsync(temporal.Client));
    }

    [Fact]
    public async Task ConcurrentReconciliationsCreateOneScheduleAndOneInitialRun()
    {
        await using var temporal = await StartTemporalAsync();
        using var probe = new Probe();
        using var a = Service(temporal.Client, TimeSpan.FromMinutes(1));
        using var b = Service(temporal.Client, TimeSpan.FromMinutes(1));

        await Task.WhenAll(a.ReconcileAsync(CancellationToken.None), b.ReconcileAsync(CancellationToken.None));

        Assert.Equal(1, probe.Count("created"));
        await EventuallyAsync(async () => (await ScheduledRunsAsync(temporal.Client)).Count == 1);
        await Task.Delay(1000);
        Assert.Single(await ScheduledRunsAsync(temporal.Client));
        Assert.Equal(1, await ScheduleCountAsync(temporal.Client));
    }

    [Theory]
    [InlineData(null, 180)]
    [InlineData("1", 1)]
    [InlineData("45", 45)]
    [InlineData("1440", 1440)]
    public void ValidIntervalsAreParsed(string? value, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), StewardScheduleOptions.Parse(value).Interval);

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("1441")]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData(" 5")]
    [InlineData("soon")]
    public void InvalidIntervalsNameTheVariable(string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => StewardScheduleOptions.Parse(value));
        Assert.Contains("STEWARD_SCHEDULE_INTERVAL_MINUTES", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidIntervalFailsStartup()
    {
        Environment.SetEnvironmentVariable(StewardScheduleOptions.EnvironmentVariable, "0");
        try
        {
            using var factory = new WebApplicationFactory<Program>();
            var ex = Assert.ThrowsAny<Exception>(() => factory.Services);
            Assert.Contains("STEWARD_SCHEDULE_INTERVAL_MINUTES", ex.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(StewardScheduleOptions.EnvironmentVariable, null);
        }
    }

    [Fact]
    public async Task ChangedIntervalUpdatesTheScheduleAndAManualPauseSurvivesRestarts()
    {
        await using var temporal = await StartTemporalAsync();
        var address = temporal.Client.Connection.Options.TargetHost!;
        using var probe = new Probe();
        await using (var steward = await Steward.StartAsync(address, "1"))
        {
            await AwaitScheduleAsync(temporal.Client);
        }

        await using (var steward = await Steward.StartAsync(address, "2"))
        {
            await EventuallyAsync(async () =>
                (await TryDescribeAsync(temporal.Client))?.Schedule.Spec.Intervals.Single().Every == TimeSpan.FromMinutes(2));
        }
        Assert.Equal(1, probe.Count("updated"));

        await temporal.Client.GetScheduleHandle(ScheduleId).PauseAsync("test pause");
        var before = probe.Count("unchanged");
        await using (var steward = await Steward.StartAsync(address, "2"))
        {
            await EventuallyAsync(() => Task.FromResult(probe.Count("unchanged") >= before + 2));
        }
        Assert.True((await AwaitScheduleAsync(temporal.Client)).Schedule.State.Paused);

        await using (var steward = await Steward.StartAsync(address, "3"))
        {
            await EventuallyAsync(async () =>
                (await TryDescribeAsync(temporal.Client))?.Schedule.Spec.Intervals.Single().Every == TimeSpan.FromMinutes(3));
        }
        var final = await AwaitScheduleAsync(temporal.Client);
        Assert.True(final.Schedule.State.Paused);
        Assert.Equal(2, probe.Count("updated"));
    }

    [Fact]
    public async Task ScheduleIsRecreatedAfterTemporalRestartAndTheSameStewardRunsIt()
    {
        var port = FreePort();
        var temporal = await StartTemporalAsync(port);
        try
        {
            await using var steward = await Steward.StartAsync($"127.0.0.1:{port}", "1");
            await AwaitScheduleAsync(temporal.Client);
            await EventuallyAsync(async () => await CompletedRunsAsync(temporal.Client) == 1, 60);

            await temporal.DisposeAsync();
            temporal = await StartTemporalAsync(port);

            await EventuallyAsync(async () =>
            {
                try
                {
                    return await TryDescribeAsync(temporal.Client) is not null && await CompletedRunsAsync(temporal.Client) == 1;
                }
                catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                {
                    return false;
                }
            }, 90);

            await temporal.Client.GetScheduleHandle(ScheduleId).TriggerAsync();
            await EventuallyAsync(async () => await CompletedRunsAsync(temporal.Client) == 2, 60);
        }
        finally
        {
            await temporal.DisposeAsync();
        }
    }

    [Fact]
    public async Task TriggeringWithSkipWhileARunIsBlockedStartsNoSecondRun()
    {
        await using var temporal = await StartTemporalAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new FakeGateway { Gate = gate };
        await using var steward = await Steward.StartAsync(temporal.Client.Connection.Options.TargetHost!, "1", gateway);
        await AwaitScheduleAsync(temporal.Client);
        await EventuallyAsync(() => Task.FromResult(!gateway.Calls.IsEmpty));
        Assert.Single(await ScheduledRunsAsync(temporal.Client));

        await temporal.Client.GetScheduleHandle(ScheduleId).TriggerAsync(new ScheduleTriggerOptions { Overlap = ScheduleOverlapPolicy.Skip });
        await Task.Delay(1500);
        var running = await ScheduledRunsAsync(temporal.Client);
        Assert.Single(running);
        Assert.Equal(WorkflowExecutionStatus.Running, running[0].Status);

        gate.SetResult();
        await EventuallyAsync(async () => await CompletedRunsAsync(temporal.Client) == 1);
        await temporal.Client.GetScheduleHandle(ScheduleId).TriggerAsync(new ScheduleTriggerOptions { Overlap = ScheduleOverlapPolicy.Skip });
        await EventuallyAsync(async () => await CompletedRunsAsync(temporal.Client) == 2);
    }

    private sealed class RecordingActivities(params string[] failing)
    {
        public ConcurrentQueue<string> Order { get; } = new();

        [Activity("RunStewardSkillActivity")]
        public Task<AgentTaskResult> RunAsync(AgentTaskRequest request)
        {
            Order.Enqueue(request.SkillId);
            if (failing.Contains(request.SkillId))
            {
                throw new ApplicationFailureException("failed " + request.SkillId, nonRetryable: true);
            }
            return Task.FromResult(new AgentTaskResult
            {
                TaskId = request.TaskId,
                Status = AgentSdk.Contracts.TaskStatus.Completed,
                Output = JsonDefaults.ToElement(new { skill = request.SkillId }),
            });
        }
    }

    private static async Task<(RecordingActivities Activities, Exception? Failure, IReadOnlyList<AgentTaskResult>? Results)> RunScheduledWorkflowAsync(params string[] failing)
    {
        await using var temporal = await StartTemporalAsync();
        var activities = new RecordingActivities(failing);
        using var worker = new TemporalWorker(
            temporal.Client,
            new TemporalWorkerOptions(Queue).AddWorkflow<StewardScheduledRunWorkflow>().AddAllActivities(activities));
        return await worker.ExecuteAsync(async () =>
        {
            var handle = await temporal.Client.StartWorkflowAsync(
                ScheduledWorkflow,
                Array.Empty<object?>(),
                new WorkflowOptions($"scheduled-test-{Guid.NewGuid():N}", Queue));
            try
            {
                return (activities, (Exception?)null, (IReadOnlyList<AgentTaskResult>?)await handle.GetResultAsync<IReadOnlyList<AgentTaskResult>>());
            }
            catch (WorkflowFailedException ex)
            {
                Assert.Equal(WorkflowExecutionStatus.Failed, (await handle.DescribeAsync()).Status);
                return (activities, ex, null);
            }
        });
    }

    [Fact]
    public async Task WorkflowRunsTriageThenMirrorCheckAndReturnsBothResults()
    {
        var (activities, failure, results) = await RunScheduledWorkflowAsync();

        Assert.Null(failure);
        Assert.Equal(["triage_renovate_prs", "check_acr_mirrors"], activities.Order);
        Assert.Equal(2, results!.Count);
        Assert.All(results, r => Assert.Equal(AgentSdk.Contracts.TaskStatus.Completed, r.Status));
        Assert.NotEqual(results[0].TaskId, results[1].TaskId);
    }

    [Theory]
    [InlineData("triage_renovate_prs")]
    [InlineData("check_acr_mirrors")]
    [InlineData("triage_renovate_prs", "check_acr_mirrors")]
    public async Task WorkflowRunsBothSkillsThenFailsNamingTheFailedOnes(params string[] failing)
    {
        var (activities, failure, _) = await RunScheduledWorkflowAsync(failing);

        Assert.Equal(["triage_renovate_prs", "check_acr_mirrors"], activities.Order);
        var cause = Assert.IsType<ApplicationFailureException>(failure!.InnerException);
        foreach (var skill in new[] { "triage_renovate_prs", "check_acr_mirrors" })
        {
            Assert.Equal(failing.Contains(skill), cause.Message.Contains(skill, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task OnlyTheTwoWorkflowsAreRegisteredAndNoReconcileWorkflowEverRuns()
    {
        var port = FreePort();
        var temporal = await StartTemporalAsync(port);
        try
        {
            using var probe = new Probe();
            await using var steward = await Steward.StartAsync($"127.0.0.1:{port}", "1");
            var registered = steward.Services.GetRequiredService<IOptionsMonitor<TemporalWorkerServiceOptions>>().Get(Queue).Workflows.Select(w => w.Name);
            Assert.Equal(["AgentRunWorkflow", ScheduledWorkflow], registered.Order(StringComparer.Ordinal));

            await EventuallyAsync(async () => await CompletedRunsAsync(temporal.Client) == 1, 60);
            await AssertNoReconcileWorkflowsAsync(temporal.Client);

            var ticks = probe.Count("unchanged");
            await EventuallyAsync(() => Task.FromResult(probe.Count("unchanged") >= ticks + 3));
            await AssertNoReconcileWorkflowsAsync(temporal.Client);

            await temporal.DisposeAsync();
            temporal = await StartTemporalAsync(port);
            await EventuallyAsync(async () =>
            {
                try
                {
                    return await CompletedRunsAsync(temporal.Client) == 1;
                }
                catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                {
                    return false;
                }
            }, 90);
            await AssertNoReconcileWorkflowsAsync(temporal.Client);
        }
        finally
        {
            await temporal.DisposeAsync();
        }
    }

    [Fact]
    public async Task CounterReportsCreatedUpdatedUnchangedAndFailedWithErrorType()
    {
        await using var temporal = await StartTemporalAsync();
        using var probe = new Probe();
        using var one = Service(temporal.Client, TimeSpan.FromMinutes(1));
        using var two = Service(temporal.Client, TimeSpan.FromMinutes(2));

        await one.ReconcileAsync(CancellationToken.None);
        await one.ReconcileAsync(CancellationToken.None);
        await two.ReconcileAsync(CancellationToken.None);
        Assert.Equal(1, probe.Count("created"));
        Assert.Equal(1, probe.Count("unchanged"));
        Assert.Equal(1, probe.Count("updated"));
        Assert.Equal(0, probe.Count("failed"));

        var unreachable = TemporalClient.CreateLazy(new TemporalClientConnectOptions($"127.0.0.1:{FreePort()}"));
        using var broken = Service(unreachable, TimeSpan.FromMinutes(1));
        await Assert.ThrowsAnyAsync<Exception>(() => broken.ReconcileAsync(CancellationToken.None));
        Assert.Equal(1, probe.Count("failed"));
        Assert.Single(probe.Errors);
    }

    [Fact]
    public async Task OverdueGaugeIsOneOnlyWhenAnUnpausedScheduleHasBeenSilentTooLong()
    {
        await using var temporal = await StartTemporalAsync();
        using var probe = new Probe();
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        using var service = Service(temporal.Client, TimeSpan.FromMinutes(1), clock);
        var handle = temporal.Client.GetScheduleHandle(ScheduleId);

        await service.ReconcileAsync(CancellationToken.None);
        Assert.Equal(0, probe.Overdue());

        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(0, probe.Overdue());
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, probe.Overdue());

        await handle.PauseAsync("test pause");
        await service.ReconcileAsync(CancellationToken.None);
        Assert.Equal(0, probe.Overdue());

        await handle.UnpauseAsync();
        await service.ReconcileAsync(CancellationToken.None);
        Assert.Equal(1, probe.Overdue());
    }

    [Fact]
    public async Task OverdueGaugeFallsBackToStewardStartTimeWhenReconciliationNeverSucceeded()
    {
        using var probe = new Probe();
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var unreachable = TemporalClient.CreateLazy(new TemporalClientConnectOptions($"127.0.0.1:{FreePort()}"));
        using var service = Service(unreachable, TimeSpan.FromMinutes(1), clock);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await EventuallyAsync(() => Task.FromResult(probe.Count("failed") >= 1));
            Assert.Equal(0, probe.Overdue());
            clock.Advance(TimeSpan.FromMinutes(32));
            Assert.Equal(1, probe.Overdue());
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }
}
