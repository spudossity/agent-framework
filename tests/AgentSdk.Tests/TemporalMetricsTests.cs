using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AgentSdk.Observability;
using AgentSdk.Temporal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Temporalio.Client;
using Temporalio.Extensions.Hosting;
using Temporalio.Testing;
using Temporalio.Worker;
using Temporalio.Workflows;

namespace AgentSdk.Tests;

[Workflow]
public class MetricsProbeWorkflow
{
    [WorkflowRun]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "Temporal workflow run methods must be instance methods.")]
    public Task<string> RunAsync() => Task.FromResult("done");
}

public class TemporalMetricsTests
{
    [Fact]
    public async Task CompletedWorkflowIncrementsTemporalWorkflowCompleted()
    {
        using var meter = new Meter("test-temporal-" + Guid.NewGuid());
        var measurements = new ConcurrentQueue<(string Name, double Value)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter, meter))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((i, v, _, _) => measurements.Enqueue((i.Name, v)));
        listener.SetMeasurementEventCallback<int>((i, v, _, _) => measurements.Enqueue((i.Name, v)));
        listener.SetMeasurementEventCallback<double>((i, v, _, _) => measurements.Enqueue((i.Name, v)));
        listener.Start();

        var runtime = Telemetry.CreateTemporalRuntime(meter);
        await using var env = await WorkflowEnvironment.StartLocalAsync(new WorkflowEnvironmentStartLocalOptions
        {
            Runtime = runtime,
            DataConverter = TemporalDataConverter.Instance,
        });
        var queue = "metrics-" + Guid.NewGuid();
        using var worker = new TemporalWorker(env.Client, new TemporalWorkerOptions(queue).AddWorkflow<MetricsProbeWorkflow>());
        await worker.ExecuteAsync(async () =>
        {
            var result = await env.Client.ExecuteWorkflowAsync(
                (MetricsProbeWorkflow wf) => wf.RunAsync(),
                new WorkflowOptions($"metrics-{Guid.NewGuid()}", queue));
            Assert.Equal("done", result);
        });

        var seen = false;
        for (var i = 0; i < 100 && !seen; i++)
        {
            listener.RecordObservableInstruments();
            seen = measurements.Any(m => m.Name == "temporal_workflow_completed" && m.Value >= 1);
            if (!seen)
            {
                await Task.Delay(100);
            }
        }
        Assert.True(seen, "temporal_workflow_completed not recorded; saw: " + string.Join(", ", measurements.Select(m => m.Name).Distinct()));
    }

    [Fact]
    public void AgentTelemetryAssignsSharedMetricsRuntimeToTemporalClients()
    {
        var services = new ServiceCollection();
        services.AddAgentTelemetry("metrics-test");
        services.AddTemporalClient(options => options.TargetHost = "127.0.0.1:1");
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<TemporalClientConnectOptions>>().Get(Options.DefaultName);
        Assert.Same(Telemetry.TemporalRuntime, options.Runtime);
    }
}
