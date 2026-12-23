using System.Globalization;
using System.Threading.Channels;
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

    private readonly Dictionary<string, DiscoveredService> _tracked = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _fetchSlots = new(MaxConcurrency);
    private readonly Channel<ServiceWatchEvent> _events = Channel.CreateUnbounded<ServiceWatchEvent>();
    private readonly TaskCompletionSource _initialSync = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _syncCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _resourceVersion = "";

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
                await _events.Reader.WaitToReadAsync(linked.Token);
                relist = await DrainEventsAsync(stoppingToken) || timeProvider.GetUtcNow() >= nextPollAt;
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                relist = true;
            }
        }
    }

    private async Task DelayAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, timeProvider, stoppingToken);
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
            _tracked[service.Key] = service;
        }
        foreach (var key in _tracked.Keys.Where(k => !present.Contains(k)).ToList())
        {
            _tracked.Remove(key);
            store.Remove(key);
        }
        await Task.WhenAll(_tracked.Values.Select(s => RefreshAsync(s, cancellationToken)));
        store.MarkInitialSyncComplete();
        AdvanceResourceVersion(list.ResourceVersion);
        if (string.IsNullOrEmpty(Volatile.Read(ref _resourceVersion)))
        {
            Volatile.Write(ref _resourceVersion, list.ResourceVersion);
        }
        Interlocked.Exchange(ref _syncCompleted, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        _initialSync.TrySetResult();
    }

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

    private async Task<bool> DrainEventsAsync(CancellationToken cancellationToken)
    {
        var relist = false;
        var touched = new Dictionary<string, DiscoveredService>(StringComparer.Ordinal);
        while (_events.Reader.TryRead(out var evt))
        {
            if (evt.Type == ServiceWatchEventType.Gone)
            {
                relist = true;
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
                touched.Remove(service.Key);
                continue;
            }
            if (_tracked.TryGetValue(service.Key, out var existing) && IsOlder(service.ResourceVersion, existing.ResourceVersion))
            {
                continue;
            }
            _tracked[service.Key] = service;
            touched[service.Key] = service;
        }
        await Task.WhenAll(touched.Values.Select(s => RefreshAsync(s, cancellationToken)));
        return relist;
    }

    private static bool IsOlder(string candidate, string current) =>
        ulong.TryParse(candidate, NumberStyles.None, CultureInfo.InvariantCulture, out var a)
        && ulong.TryParse(current, NumberStyles.None, CultureInfo.InvariantCulture, out var b)
        && a < b;

    private async Task RefreshAsync(DiscoveredService service, CancellationToken cancellationToken)
    {
        await _fetchSlots.WaitAsync(cancellationToken);
        AgentSdk.Contracts.AgentCard? card;
        try
        {
            using var span = Telemetry.Source.StartActivity("registry.fetch_card");
            span?.SetTag("k8s.namespace.name", service.Namespace);
            card = await fetcher.FetchAsync(service.CardUri, cancellationToken);
            span?.SetTag(Telemetry.AgentName, card?.Name);
        }
        finally
        {
            _fetchSlots.Release();
        }

        if (!_tracked.TryGetValue(service.Key, out var current) || !ReferenceEquals(current, service))
        {
            return;
        }
        if (card is not null)
        {
            store.Upsert(service.Key, new RegisteredAgent(
                card.Name,
                service.Namespace,
                service.Name,
                card,
                timeProvider.GetUtcNow(),
                true));
        }
        else
        {
            store.MarkUnhealthy(service.Key, timeProvider.GetUtcNow());
        }
    }

    private async Task WatchLoopAsync(CancellationToken stoppingToken)
    {
        var backoff = TimeSpan.FromSeconds(1);
        try
        {
            await _initialSync.Task.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            var syncedBeforeWatch = Volatile.Read(ref _syncCompleted).Task;
            Task? synced = null;
            var restartAfterRelist = false;
            var goneSeen = false;
            try
            {
                await foreach (var evt in watcher.WatchAsync(options.LabelSelector, Volatile.Read(ref _resourceVersion), stoppingToken))
                {
                    if (evt.Type == ServiceWatchEventType.Gone)
                    {
                        synced = Volatile.Read(ref _syncCompleted).Task;
                        await _events.Writer.WriteAsync(evt, stoppingToken);
                        goneSeen = true;
                        break;
                    }
                    await _events.Writer.WriteAsync(evt, stoppingToken);
                }
                restartAfterRelist = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogSyncFailed(logger, ex);
            }

            if (restartAfterRelist && !stoppingToken.IsCancellationRequested)
            {
                if (!goneSeen)
                {
                    synced = Volatile.Read(ref _syncCompleted).Task;
                    _events.Writer.TryWrite(new ServiceWatchEvent(ServiceWatchEventType.Gone, null));
                }
                try
                {
                    await synced!.WaitAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }
            await DelayAsync(backoff, stoppingToken);
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
            if (synced is { IsCompleted: true } || syncedBeforeWatch.IsCompleted)
            {
                backoff = TimeSpan.FromSeconds(1);
            }
        }
    }
}
