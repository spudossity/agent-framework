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

    [Fact]
    public async Task ReadinessResetsFailureCountOnSuccess()
    {
        var backend = BackendWith(false, false, true, false, true);

        Assert.True(await backend.ReadyAsync());
        Assert.False(await backend.ReadyAsync());
        Assert.True(await backend.ReadyAsync());
        Assert.True(await backend.ReadyAsync());
        Assert.True(await backend.ReadyAsync());
    }

    [Fact]
    public async Task ReadinessTreatsHungCheckAsOneFailureWithinDeadline()
    {
        var backend = new TemporalTaskBackend(null!, "ready-test", async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return true;
        });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(await backend.ReadyAsync());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"first hung check took {sw.Elapsed}");

        sw.Restart();
        Assert.False(await backend.ReadyAsync());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"second hung check took {sw.Elapsed}");
    }

    [Fact]
    public async Task ReadinessPropagatesCallerCancellation()
    {
        var backend = new TemporalTaskBackend(null!, "ready-test", async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return true;
        });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.ReadyAsync(cts.Token));
    }
}
