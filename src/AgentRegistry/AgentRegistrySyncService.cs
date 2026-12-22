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
        while (!stoppingToken.IsCancellationRequested)
        {
            if (relist)
            {
                try
                {
                    await SyncAsync(stoppingToken);
                    backoff = TimeSpan.FromSeconds(1);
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
            using var timer = new CancellationTokenSource(options.PollInterval, timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timer.Token);
            try
            {
                await _changes.WaitAsync(linked.Token);
                while (_changes.Wait(0, CancellationToken.None))
                {
                }
                await DrainEventsAsync(stoppingToken);
                relist = _relistRequested;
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
        _resourceVersion = list.ResourceVersion;
        _relistRequested = false;
    }

    private string _resourceVersion = "";
    private volatile bool _relistRequested;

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
            try
            {
                await foreach (var evt in watcher.WatchAsync(options.LabelSelector, _resourceVersion, stoppingToken))
                {
                    await _events.Writer.WriteAsync(evt, stoppingToken);
                    _changes.Release();
                    if (evt.Type == ServiceWatchEventType.Gone)
                    {
                        break;
                    }
                }
                backoff = TimeSpan.FromSeconds(1);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogSyncFailed(logger, ex);
                await DelayAsync(backoff, stoppingToken);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
            }
        }
    }

    private sealed record TrackedService(DiscoveredService Service);
}
