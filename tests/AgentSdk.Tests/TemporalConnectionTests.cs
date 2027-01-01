using AgentSdk.A2A;

namespace AgentSdk.Tests;

public class TemporalConnectionTests
{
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
