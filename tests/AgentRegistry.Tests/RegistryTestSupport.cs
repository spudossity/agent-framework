using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AgentRegistry;
using AgentSdk.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace AgentRegistry.Tests;

internal sealed class ManualTimeProvider : TimeProvider
{
    private long _ticks = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;
    private readonly List<ManualTimer> _timers = [];

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        lock (_timers)
        {
            _timers.Add(timer);
        }
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        var target = Interlocked.Add(ref _ticks, by.Ticks);
        ManualTimer[] timers;
        lock (_timers)
        {
            timers = [.. _timers];
        }
        foreach (var timer in timers)
        {
            timer.FireIfDue(target);
        }
    }

    internal void Remove(ManualTimer timer)
    {
        lock (_timers)
        {
            _timers.Remove(timer);
        }
    }

    internal sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        private long _due = long.MaxValue;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : owner.GetUtcNow().UtcTicks + dueTime.Ticks;
            return true;
        }

        public void FireIfDue(long now)
        {
            if (_due <= now)
            {
                _due = long.MaxValue;
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
        }

        public void Dispose() => owner.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class FakeWatcher : IKubernetesServiceWatcher
{
    private Channel<ServiceWatchEvent> _events = Channel.CreateUnbounded<ServiceWatchEvent>();

    public ServiceList Current { get; set; } = new([], "1");

    public int Lists { get; private set; }

    public TaskCompletionSource ListGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool BlockList { get; set; }

    public bool GoneOnWatch { get; set; }

    public List<string> WatchVersions { get; } = [];

    public Task<ServiceList> ListAsync(string labelSelector, CancellationToken cancellationToken)
    {
        Lists++;
        return BlockList ? WaitAsync(cancellationToken) : Task.FromResult(Current);
    }

    private async Task<ServiceList> WaitAsync(CancellationToken cancellationToken)
    {
        await ListGate.Task.WaitAsync(cancellationToken);
        return Current;
    }

    public void Push(ServiceWatchEventType type, DiscoveredService? service) =>
        _events.Writer.TryWrite(new ServiceWatchEvent(type, service));

    public void EndWatch()
    {
        var ended = _events;
        _events = Channel.CreateUnbounded<ServiceWatchEvent>();
        ended.Writer.TryComplete();
    }

    public async IAsyncEnumerable<ServiceWatchEvent> WatchAsync(
        string labelSelector,
        string resourceVersion,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        lock (WatchVersions)
        {
            WatchVersions.Add(resourceVersion);
        }
        if (GoneOnWatch)
        {
            yield return new ServiceWatchEvent(ServiceWatchEventType.Gone, null);
            yield break;
        }
        var events = _events;
        await foreach (var evt in events.Reader.ReadAllAsync(cancellationToken))
        {
            yield return evt;
        }
    }
}

internal sealed class FakeCardFetcher : IAgentCardFetcher
{
    public ConcurrentDictionary<string, AgentCard?> Cards { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, int> Fetches { get; } = new(StringComparer.Ordinal);

    public Task<AgentCard?> FetchAsync(Uri cardUri, CancellationToken cancellationToken)
    {
        Fetches.AddOrUpdate(cardUri.Host, 1, (_, n) => n + 1);
        return Task.FromResult(Cards.GetValueOrDefault(cardUri.Host));
    }
}

internal static class Cards
{
    public static AgentCard Card(string name, string skill, params string[] tags) => new()
    {
        Name = name,
        Url = $"http://{name}:8080",
        Version = "0.1.0",
        Skills = [new AgentSkill { Id = skill, Name = skill, Tags = tags }],
        Extensions = new AgentExtensions { TaskQueue = "agent." + name },
    };

    public static DiscoveredService Service(string ns, string name, string rv) =>
        new(ns, name, new Uri($"http://{name}.{ns}.svc.cluster.local:80/.well-known/agent-card.json"), rv);

    public static string Host(string ns, string name) => $"{name}.{ns}.svc.cluster.local";
}

internal sealed class RegistryHost : WebApplicationFactory<Program>
{
    public FakeWatcher Watcher { get; } = new();

    public FakeCardFetcher Fetcher { get; } = new();

    public ManualTimeProvider Time { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureLogging(logging => logging.ClearProviders());
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IKubernetesServiceWatcher>();
            services.RemoveAll<IAgentCardFetcher>();
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<IKubernetesServiceWatcher>(Watcher);
            services.AddSingleton<IAgentCardFetcher>(Fetcher);
            services.AddSingleton<TimeProvider>(Time);
        });
    }
}

internal static class Eventually
{
    public static async Task<T> UntilAsync<T>(Func<Task<T>> probe, Func<T, bool> done)
    {
        T value = await probe();
        for (var i = 0; i < 200 && !done(value); i++)
        {
            await Task.Delay(25);
            value = await probe();
        }
        Assert.True(done(value), "condition not reached");
        return value;
    }
}
