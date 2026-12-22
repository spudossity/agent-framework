using System.Globalization;
using AgentSdk.Observability;

namespace AgentRegistry;

public sealed record AgentRegistryOptions(string LabelSelector, TimeSpan PollInterval, TimeSpan StaleTtl)
{
    public const string DefaultLabelSelector = "spudossity.io/component=agent";

    public static AgentRegistryOptions FromEnvironment() => new(
        Environment.GetEnvironmentVariable("AGENT_LABEL_SELECTOR") is { Length: > 0 } selector ? selector : DefaultLabelSelector,
        TimeSpan.FromSeconds(PositiveInt("REGISTRY_POLL_INTERVAL_SECONDS", 30)),
        TimeSpan.FromSeconds(PositiveInt("REGISTRY_STALE_TTL_SECONDS", 180)));

    private static int PositiveInt(string variable, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;
}

public sealed partial class AgentRegistrySyncService(
    IKubernetesServiceWatcher watcher,
    IAgentCardFetcher fetcher,
    IAgentRegistryStore store,
    AgentRegistryOptions options,
    TimeProvider timeProvider,
    ILogger<AgentRegistrySyncService> logger) : BackgroundService
{
    private const int MaxConcurrency = 8;

    private readonly Dictionary<string, TrackedService> _tracked = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _fetchSlots = new(MaxConcurrency);
    private readonly SemaphoreSlim _changes = new(0);
    private readonly System.Threading.Channels.Channel<ServiceWatchEvent> _events =
        System.Threading.Channels.Channel.CreateUnbounded<ServiceWatchEvent>();

    [LoggerMessage(Level = LogLevel.Warning, Message = "agent registry kubernetes sync failed; retrying")]
    private static partial void LogSyncFailed(ILogger logger, Exception exception);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var watch = WatchLoopAsync(stoppingToken);
        try
        {
            await PollLoopAsync(stoppingToken);
        }
        finally
        {
            await watch;
        }
    }

    private async Task PollLoopAsync(CancellationToken stoppingToken)
    {
        var backoff = TimeSpan.FromSeconds(1);
        var relist = true;
        var nextPollAt = timeProvider.GetUtcNow() + options.PollInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (relist)
            {
                try
                {
                    await SyncAsync(stoppingToken);
                    backoff = TimeSpan.FromSeconds(1);
                    nextPollAt = timeProvider.GetUtcNow() + options.PollInterval;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    LogSyncFailed(logger, ex);
                    await DelayAsync(backoff, stoppingToken);
                    backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
                    continue;
                }
            }

            relist = false;
            var remaining = nextPollAt - timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                relist = true;
                continue;
            }
            using var timer = new CancellationTokenSource(remaining, timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timer.Token);
            try
            {
                await _changes.WaitAsync(linked.Token);
                while (_changes.Wait(0, CancellationToken.None))
                {
                }
                await DrainEventsAsync(stoppingToken);
                relist = _relistRequested || timeProvider.GetUtcNow() >= nextPollAt;
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                relist = true;
            }
        }
    }

    private static async Task DelayAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task SyncAsync(CancellationToken cancellationToken)
    {
        using var span = Telemetry.Source.StartActivity("registry.sync");
        var list = await watcher.ListAsync(options.LabelSelector, cancellationToken);
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in list.Services)
        {
            present.Add(service.Key);
            _tracked[service.Key] = new TrackedService(service);
        }
        foreach (var key in _tracked.Keys.Where(k => !present.Contains(k)).ToList())
        {
            _tracked.Remove(key);
            store.Remove(key);
        }
        await Task.WhenAll(_tracked.Values.Select(t => RefreshAsync(t, cancellationToken)));
        store.MarkInitialSyncComplete();
        AdvanceResourceVersion(list.ResourceVersion);
        if (string.IsNullOrEmpty(Volatile.Read(ref _resourceVersion)))
        {
            Volatile.Write(ref _resourceVersion, list.ResourceVersion);
        }
        _relistRequested = false;
        Interlocked.Increment(ref _syncGeneration);
    }

    private string _resourceVersion = "";
    private volatile bool _relistRequested;
    private long _syncGeneration;

    private void AdvanceResourceVersion(string candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref _resourceVersion);
            if (string.IsNullOrEmpty(candidate) || IsOlder(candidate, current) || candidate == current)
            {
                return;
            }
            if (!ulong.TryParse(candidate, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                && !string.IsNullOrEmpty(current))
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _resourceVersion, candidate, current) == current)
            {
                return;
            }
        }
    }

    private async Task DrainEventsAsync(CancellationToken cancellationToken)
    {
        var touched = new HashSet<TrackedService>();
        while (_events.Reader.TryRead(out var evt))
        {
            if (evt.Type == ServiceWatchEventType.Gone)
            {
                _relistRequested = true;
                continue;
            }
            if (evt.Service is not { } service)
            {
                continue;
            }
            AdvanceResourceVersion(service.ResourceVersion);
            if (evt.Type == ServiceWatchEventType.Deleted)
            {
                _tracked.Remove(service.Key);
                store.Remove(service.Key);
                continue;
            }
            if (_tracked.TryGetValue(service.Key, out var existing) && IsOlder(service.ResourceVersion, existing.Service.ResourceVersion))
            {
                continue;
            }
            var tracked = new TrackedService(service);
            _tracked[service.Key] = tracked;
            touched.Add(tracked);
        }
        await Task.WhenAll(touched.Where(_tracked.ContainsValue).Select(t => RefreshAsync(t, cancellationToken)));
        if (_relistRequested)
        {
            _changes.Release();
        }
    }

    private static bool IsOlder(string candidate, string current) =>
        ulong.TryParse(candidate, NumberStyles.None, CultureInfo.InvariantCulture, out var a)
        && ulong.TryParse(current, NumberStyles.None, CultureInfo.InvariantCulture, out var b)
        && a < b;

    private async Task RefreshAsync(TrackedService tracked, CancellationToken cancellationToken)
    {
        await _fetchSlots.WaitAsync(cancellationToken);
        AgentSdk.Contracts.AgentCard? card;
        try
        {
            using var span = Telemetry.Source.StartActivity("registry.fetch_card");
            span?.SetTag("k8s.namespace.name", tracked.Service.Namespace);
            card = await fetcher.FetchAsync(tracked.Service.CardUri, cancellationToken);
            span?.SetTag(Telemetry.AgentName, card?.Name);
        }
        finally
        {
            _fetchSlots.Release();
        }

        if (!_tracked.TryGetValue(tracked.Service.Key, out var current) || !ReferenceEquals(current, tracked))
        {
            return;
        }
        if (card is not null)
        {
            store.Upsert(tracked.Service.Key, new RegisteredAgent(
                card.Name,
                tracked.Service.Namespace,
                tracked.Service.Name,
                card,
                timeProvider.GetUtcNow(),
                true));
        }
        else
        {
            store.MarkUnhealthy(tracked.Service.Key, timeProvider.GetUtcNow());
        }
    }

    private async Task WatchLoopAsync(CancellationToken stoppingToken)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!store.HasInitialSync)
            {
                await DelayAsync(TimeSpan.FromMilliseconds(200), stoppingToken);
                continue;
            }
            var generation = Interlocked.Read(ref _syncGeneration);
            var restartAfterRelist = false;
            try
            {
                await foreach (var evt in watcher.WatchAsync(options.LabelSelector, Volatile.Read(ref _resourceVersion), stoppingToken))
                {
                    await _events.Writer.WriteAsync(evt, stoppingToken);
                    _changes.Release();
                    if (evt.Type == ServiceWatchEventType.Gone)
                    {
                        restartAfterRelist = true;
                        break;
                    }
                }
                restartAfterRelist = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogSyncFailed(logger, ex);
            }

            if (restartAfterRelist && !stoppingToken.IsCancellationRequested)
            {
                _relistRequested = true;
                _changes.Release();
                await WaitForSyncAsync(generation, stoppingToken);
            }
            await DelayAsync(backoff, stoppingToken);
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
            if (Interlocked.Read(ref _syncGeneration) != generation)
            {
                backoff = TimeSpan.FromSeconds(1);
            }
        }
    }

    private async Task WaitForSyncAsync(long generation, CancellationToken stoppingToken)
    {
        while (Interlocked.Read(ref _syncGeneration) == generation && !stoppingToken.IsCancellationRequested)
        {
            await DelayAsync(TimeSpan.FromMilliseconds(100), stoppingToken);
        }
    }

    private sealed record TrackedService(DiscoveredService Service);
}
