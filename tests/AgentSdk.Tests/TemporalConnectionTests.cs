using AgentSdk.A2A;
using AgentSdk.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Temporalio.Client;

namespace AgentSdk.Tests;

public class TemporalConnectionTests
{
    [Fact]
    public void AgentTelemetryConfiguresKeepAliveOnEveryTemporalClient()
    {
        var services = new ServiceCollection();
        services.AddAgentTelemetry("keepalive-test");
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<TemporalClientConnectOptions>>().Value;

        Assert.NotNull(options.KeepAlive);
        Assert.Equal(TimeSpan.FromSeconds(30), options.KeepAlive!.Interval);
        Assert.Equal(TimeSpan.FromSeconds(15), options.KeepAlive.Timeout);
    }

    private static TemporalTaskBackend BackendWith(params bool[] results)
    {
        var calls = 0;
        return new TemporalTaskBackend(null!, "ready-test", _ =>
        {
            var next = results[Math.Min(calls++, results.Length - 1)];
            return Task.FromResult(next);
        });
    }

    [Fact]
    public async Task ReadinessStaysHealthyOnSingleCheckFailure()
    {
        var backend = BackendWith(true, false, true);

        Assert.True(await backend.ReadyAsync());
        Assert.True(await backend.ReadyAsync());
        Assert.True(await backend.ReadyAsync());
    }

    [Fact]
    public async Task ReadinessGoesUnhealthyOnSustainedFailureAndRecovers()
    {
        var backend = BackendWith(false, false, false, true);

        Assert.True(await backend.ReadyAsync());
        Assert.False(await backend.ReadyAsync());
        Assert.False(await backend.ReadyAsync());
        Assert.True(await backend.ReadyAsync());
    }
}
