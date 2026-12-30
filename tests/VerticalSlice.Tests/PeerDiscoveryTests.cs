extern alias OrchestratorHost;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Discovery;
using AgentSdk.Temporal;
using OrchestratorHost::Orchestrator.PeerDiscovery;
using Temporalio.Activities;
using Temporalio.Testing;

namespace VerticalSlice.Tests;

internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private long _timestamp;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _timestamp;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += by;
            _timestamp += by.Ticks;
            due = [.. _timers.Where(t => t.DueAt is { } at && at <= _timestamp)];
        }
        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public long? DueAt { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._timestamp + dueTime.Ticks;
                if (DueAt is not null && !owner._timers.Contains(this))
                {
                    owner._timers.Add(this);
                }
            }
            return true;
        }

        public void Fire()
        {
            Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            callback(state);
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class RegistryHandler(Func<RegistryHandler, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    public int Calls { get; private set; }
    public List<Uri?> Uris { get; } = [];
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Func<RegistryHandler, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } = respond;

    public static RegistryHandler Listing(params (string Name, string Url)[] agents) =>
        new((_, _) => Task.FromResult(Json(agents)));

    public static HttpResponseMessage Json((string Name, string Url)[] agents) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(agents.Select(a => new
        {
            name = a.Name,
            @namespace = a.Name + "-dev",
            service_name = a.Name,
            card = new
            {
                name = a.Name,
                url = a.Url,
                version = "0.1.0",
                extensions = new { task_queue = "agent." + a.Name },
            },
            last_seen_utc = "2026-01-01T00:00:00Z",
            healthy = true,
        })), Encoding.UTF8, "application/json"),
    };

    public static Task<HttpResponseMessage> Down(RegistryHandler _, CancellationToken __) =>
        throw new HttpRequestException("connection refused");

    public static async Task<HttpResponseMessage> Hang(RegistryHandler handler, CancellationToken ct)
    {
        handler.Entered.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        throw new InvalidOperationException("unreachable");
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Uris.Add(request.RequestUri);
        return Respond(this, cancellationToken);
    }
}

internal sealed class StalledBodyContent : HttpContent
{
    private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Reading => _reading.Task;

    public void Release() => _release.TrySetResult();

    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new StalledStream(this));

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => new StalledStream(this).CopyToAsync(stream);

    protected override bool TryComputeLength(out long length)
    {
        length = -1;
        return false;
    }

    private sealed class StalledStream(StalledBodyContent owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            owner._reading.TrySetResult();
            owner._release.Task.Wait();
            return 0;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            owner._reading.TrySetResult();
            await owner._release.Task.WaitAsync(cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public class PeerDiscoveryTests
{
    private const string RegistryUrl = "http://agent-registry.agent-registry-dev.svc.cluster.local";
    private const string RegistryPeer = "http://specialist.specialist-dev.svc.cluster.local";
    private const string StaticPeer = "http://static-specialist:8080";

    private static readonly Dictionary<string, Uri> StaticPeers = new() { ["specialist"] = new Uri(StaticPeer) };

    private static PeerDiscoveryOptions Options(string? registry = RegistryUrl, int ttl = 30, int timeout = 3) =>
        new(registry is null ? null : new Uri(registry), TimeSpan.FromSeconds(ttl), TimeSpan.FromSeconds(timeout));

    private static async Task<PeerResolution.Found> FoundAsync(RegistryPeerResolver resolver, string peer = "specialist")
    {
        var resolution = await resolver.ResolveAsync(peer);
        return Assert.IsType<PeerResolution.Found>(resolution);
    }

    [Fact]
    public async Task FreshCacheHitMakesNoRegistryCall()
    {
        var handler = RegistryHandler.Listing(("specialist", RegistryPeer));
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, new ManualTimeProvider());

        Assert.Equal(new PeerResolution.Found(new Uri(RegistryPeer), PeerSource.Registry), await FoundAsync(resolver));
        Assert.Equal(new PeerResolution.Found(new Uri(RegistryPeer), PeerSource.Cache), await FoundAsync(resolver));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(RegistryUrl + "/agents", handler.Uris[0]!.ToString());
    }

    [Fact]
    public async Task ExpiredCacheRefetchesRegistry()
    {
        var handler = RegistryHandler.Listing(("specialist", RegistryPeer));
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(ttl: 30), StaticPeers, time);

        await FoundAsync(resolver);
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(PeerSource.Cache, (await FoundAsync(resolver)).Source);
        time.Advance(TimeSpan.FromSeconds(1));
        handler.Respond = (_, _) => Task.FromResult(RegistryHandler.Json([("specialist", "http://moved-specialist.specialist-dev.svc.cluster.local")]));
        Assert.Equal(new PeerResolution.Found(new Uri("http://moved-specialist.specialist-dev.svc.cluster.local"), PeerSource.Registry), await FoundAsync(resolver));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task OneRegistryListServesEveryPeer()
    {
        var handler = RegistryHandler.Listing(("specialist", RegistryPeer), ("other", "http://other.other-dev.svc.cluster.local"));
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, new ManualTimeProvider());

        await FoundAsync(resolver);
        Assert.Equal(new PeerResolution.Found(new Uri("http://other.other-dev.svc.cluster.local"), PeerSource.Cache), await FoundAsync(resolver, "other"));
        Assert.Equal(1, handler.Calls);
    }

    public static TheoryData<string> RegistryFailures => ["error", "non2xx", "badjson", "redirect"];

    [Theory]
    [MemberData(nameof(RegistryFailures))]
    public async Task RegistryUnavailableAfterResolveFallsBackToLastKnownGood(string failure)
    {
        var handler = RegistryHandler.Listing(("specialist", RegistryPeer));
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, time);
        await FoundAsync(resolver);
        time.Advance(TimeSpan.FromSeconds(31));

        handler.Respond = failure switch
        {
            "error" => RegistryHandler.Down,
            "non2xx" => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
            "badjson" => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{nope") }),
            _ => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://elsewhere/agents") } }),
        };
        Assert.Equal(new PeerResolution.Found(new Uri(RegistryPeer), PeerSource.LastKnownGood), await FoundAsync(resolver));

        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(PeerSource.LastKnownGood, (await FoundAsync(resolver)).Source);
    }

    [Fact]
    public async Task RegistryTimeoutAfterResolveFallsBackToLastKnownGood()
    {
        var handler = RegistryHandler.Listing(("specialist", RegistryPeer));
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(timeout: 3), StaticPeers, time);
        await FoundAsync(resolver);
        time.Advance(TimeSpan.FromSeconds(31));

        handler.Respond = RegistryHandler.Hang;
        var pending = resolver.ResolveAsync("specialist").AsTask();
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.False(pending.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new PeerResolution.Found(new Uri(RegistryPeer), PeerSource.LastKnownGood), Assert.IsType<PeerResolution.Found>(await pending.WaitAsync(TimeSpan.FromSeconds(10))));
    }

    [Theory]
    [MemberData(nameof(RegistryFailures))]
    public async Task RegistryUnavailableOnColdStartFallsBackToStatic(string failure)
    {
        var handler = new RegistryHandler(failure switch
        {
            "error" => RegistryHandler.Down,
            "non2xx" => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)),
            "badjson" => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]x") }),
            _ => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)),
        });
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, new ManualTimeProvider());

        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
        Assert.Equal(new PeerResolution.NotFound("nobody"), await resolver.ResolveAsync("nobody"));
    }

    [Fact]
    public async Task RegistryTimeoutOnColdStartFallsBackToStatic()
    {
        var handler = new RegistryHandler(RegistryHandler.Hang);
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(timeout: 3), StaticPeers, time);

        var pending = resolver.ResolveAsync("specialist").AsTask();
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), Assert.IsType<PeerResolution.Found>(await pending.WaitAsync(TimeSpan.FromSeconds(10))));
    }

    [Fact]
    public async Task StalledRegistryBodyAfterResolveIsCancelledAtTimeoutAndFallsBackToLastKnownGood()
    {
        var handler = RegistryHandler.Listing(("specialist", RegistryPeer));
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(timeout: 3), StaticPeers, time);
        await FoundAsync(resolver);
        time.Advance(TimeSpan.FromSeconds(31));

        var stalled = new StalledBodyContent();
        handler.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = stalled });
        try
        {
            var pending = Task.Run(() => resolver.ResolveAsync("specialist").AsTask());
            await stalled.Reading.WaitAsync(TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(2));
            Assert.False(pending.IsCompleted);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(new PeerResolution.Found(new Uri(RegistryPeer), PeerSource.LastKnownGood), Assert.IsType<PeerResolution.Found>(await pending.WaitAsync(TimeSpan.FromSeconds(10))));
        }
        finally
        {
            stalled.Release();
        }
    }

    [Fact]
    public async Task StalledRegistryBodyOnColdStartIsCancelledAtTimeoutAndFallsBackToStatic()
    {
        var stalled = new StalledBodyContent();
        var handler = new RegistryHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = stalled }));
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(timeout: 3), StaticPeers, time);
        try
        {
            var pending = Task.Run(() => resolver.ResolveAsync("specialist").AsTask());
            await stalled.Reading.WaitAsync(TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), Assert.IsType<PeerResolution.Found>(await pending.WaitAsync(TimeSpan.FromSeconds(10))));
        }
        finally
        {
            stalled.Release();
        }
    }

    [Fact]
    public async Task CallerCancellationDuringStalledRegistryBodyPropagatesInsteadOfFallingBack()
    {
        var stalled = new StalledBodyContent();
        var handler = new RegistryHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = stalled }));
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, new ManualTimeProvider());
        using var cts = new CancellationTokenSource();
        try
        {
            var pending = Task.Run(() => resolver.ResolveAsync("specialist", cts.Token).AsTask());
            await stalled.Reading.WaitAsync(TimeSpan.FromSeconds(10));
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            stalled.Release();
        }
    }

    [Fact]
    public async Task RegistryAnswerWithoutPeerSkipsLastKnownGood()
    {
        var handler = RegistryHandler.Listing(("specialist", RegistryPeer));
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, time);
        Assert.Equal(PeerSource.Registry, (await FoundAsync(resolver)).Source);
        time.Advance(TimeSpan.FromSeconds(31));

        handler.Respond = (_, _) => Task.FromResult(RegistryHandler.Json([("other", "http://other.other-dev.svc.cluster.local")]));
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
        Assert.Equal(2, handler.Calls);

        handler.Respond = (_, _) => Task.FromResult(RegistryHandler.Json([]));
        var noStatic = new RegistryPeerResolver(new HttpClient(handler), Options(), new Dictionary<string, Uri>(), time);
        Assert.Equal(new PeerResolution.NotFound("specialist"), await noStatic.ResolveAsync("specialist"));
    }

    [Fact]
    public async Task RegistryAnswerWithoutPeerOrStaticIsNotFound()
    {
        var handler = RegistryHandler.Listing(("other", "http://other.other-dev.svc.cluster.local"));
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, new ManualTimeProvider());
        Assert.Equal(new PeerResolution.NotFound("nobody"), await resolver.ResolveAsync("nobody"));
    }

    [Fact]
    public async Task UnsetRegistryUrlIsStaticOnlyAndNeverCallsRegistry()
    {
        var handler = new RegistryHandler(RegistryHandler.Down);
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(registry: null), StaticPeers, new ManualTimeProvider());

        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
        Assert.Equal(new PeerResolution.NotFound("http://evil"), await resolver.ResolveAsync("http://evil"));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CallerCancellationPropagatesInsteadOfFallingBack()
    {
        var handler = new RegistryHandler(RegistryHandler.Hang);
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, new ManualTimeProvider());
        using var cts = new CancellationTokenSource();
        var pending = resolver.ResolveAsync("specialist", cts.Token).AsTask();
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public void OptionsDefaultWhenUnsetOrInvalid()
    {
        var names = new[] { "AGENT_REGISTRY_URL", "PEER_CACHE_TTL_SECONDS", "PEER_REGISTRY_TIMEOUT_SECONDS" };
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var n in names)
            {
                Environment.SetEnvironmentVariable(n, null);
            }
            Assert.Equal(new PeerDiscoveryOptions(null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(3)), PeerDiscoveryOptions.FromEnvironment());

            Environment.SetEnvironmentVariable("AGENT_REGISTRY_URL", RegistryUrl);
            Environment.SetEnvironmentVariable("PEER_CACHE_TTL_SECONDS", "5");
            Environment.SetEnvironmentVariable("PEER_REGISTRY_TIMEOUT_SECONDS", "0");
            Assert.Equal(new PeerDiscoveryOptions(new Uri(RegistryUrl), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3)), PeerDiscoveryOptions.FromEnvironment());
        }
        finally
        {
            foreach (var (n, v) in saved)
            {
                Environment.SetEnvironmentVariable(n, v);
            }
        }
    }

    private static HttpResponseMessage RawJson(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string NullNameEntry =
        """[{"name":null,"namespace":"ns","service_name":"svc","card":{"name":"specialist","url":"http://specialist.ns.svc.cluster.local","version":"1","extensions":{"task_queue":"q"}},"last_seen_utc":"2026-01-01T00:00:00Z","healthy":true}]""";

    private const string NullCardEntry =
        """[{"name":"specialist","namespace":"ns","service_name":"svc","card":null,"last_seen_utc":"2026-01-01T00:00:00Z","healthy":true}]""";

    [Theory]
    [InlineData("[{}]")]
    [InlineData("[null]")]
    [InlineData(NullNameEntry)]
    [InlineData(NullCardEntry)]
    public async Task SparseRegistryJsonFallsBackToLastKnownGood(string json)
    {
        var handler = RegistryHandler.Listing(("specialist", RegistryPeer));
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, time);
        Assert.Equal(PeerSource.Registry, (await FoundAsync(resolver)).Source);
        time.Advance(TimeSpan.FromSeconds(31));

        handler.Respond = (_, _) => Task.FromResult(RawJson(json));
        Assert.Equal(new PeerResolution.Found(new Uri(RegistryPeer), PeerSource.LastKnownGood), await FoundAsync(resolver));
    }

    [Theory]
    [InlineData("[{}]")]
    [InlineData("[null]")]
    [InlineData(NullNameEntry)]
    [InlineData(NullCardEntry)]
    public async Task SparseRegistryJsonOnColdStartFallsBackToStatic(string json)
    {
        var handler = new RegistryHandler((_, _) => Task.FromResult(RawJson(json)));
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, new ManualTimeProvider());
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
    }

    [Fact]
    public async Task PeerRemovedFromHealthyRegistryIsNotResurrectedByLaterOutage()
    {
        var handler = RegistryHandler.Listing(("specialist", RegistryPeer));
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, time);
        Assert.Equal(PeerSource.Registry, (await FoundAsync(resolver)).Source);

        time.Advance(TimeSpan.FromSeconds(31));
        handler.Respond = (_, _) => Task.FromResult(RegistryHandler.Json([("other", "http://other.other-dev.svc.cluster.local")]));
        Assert.Equal(PeerSource.Static, (await FoundAsync(resolver)).Source);

        time.Advance(TimeSpan.FromSeconds(31));
        handler.Respond = RegistryHandler.Down;
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
    }

    public static TheoryData<string> RejectedPeerUrls => ["file:///etc/passwd", "specialist:8080", "https://evil.example.com/a2a"];

    [Theory]
    [MemberData(nameof(RejectedPeerUrls))]
    public async Task RegistryEntryWithDisallowedUrlIsSkipped(string badUrl)
    {
        var handler = RegistryHandler.Listing(("specialist", badUrl));
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, new ManualTimeProvider());
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));

        var noStatic = new RegistryPeerResolver(new HttpClient(handler), Options(), new Dictionary<string, Uri>(), new ManualTimeProvider());
        Assert.Equal(new PeerResolution.NotFound("specialist"), await noStatic.ResolveAsync("specialist"));
    }


    [Fact]
    public async Task EmptyListThenServerErrorUsesStatic()
    {
        var calls = 0;
        var handler = new RegistryHandler((_, _) => Task.FromResult(++calls == 1 ? RawJson("[]") : new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, time);
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RemovedPeerStaysGoneAfterEmptyListThenServerError()
    {
        var handler = RegistryHandler.Listing(("specialist", RegistryPeer));
        var time = new ManualTimeProvider();
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, time);
        Assert.Equal(PeerSource.Registry, (await FoundAsync(resolver)).Source);

        time.Advance(TimeSpan.FromSeconds(31));
        handler.Respond = (_, _) => Task.FromResult(RawJson("[]"));
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));

        time.Advance(TimeSpan.FromSeconds(31));
        handler.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("specialist:8080")]
    [InlineData("https://evil.example.com/a2a")]
    [InlineData("http://127.0.0.1:8080")]
    public async Task DisallowedRegistryCardUrlIsRejectedAndFallsBackToStatic(string badUrl)
    {
        var handler = RegistryHandler.Listing(("specialist", badUrl));
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, new ManualTimeProvider());
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
    }

    [Theory]
    [InlineData("127.0.0.1:18920")]
    [InlineData("http://127.0.0.1:18920")]
    [InlineData("file:///etc/passwd")]
    [InlineData("http://registry.example.com")]
    public void BadRegistryUrlFailsStartup(string value)
    {
        var saved = Environment.GetEnvironmentVariable("AGENT_REGISTRY_URL");
        try
        {
            Environment.SetEnvironmentVariable("AGENT_REGISTRY_URL", value);
            var error = Assert.Throws<InvalidOperationException>(() => PeerDiscoveryOptions.FromEnvironment());
            Assert.Contains("AGENT_REGISTRY_URL", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGENT_REGISTRY_URL", saved);
        }
    }

    [Fact]
    public async Task MissingPeerWithRegistryUpStaysStatic()
    {
        var handler = RegistryHandler.Listing(("other", "http://other.other-dev.svc.cluster.local"));
        var resolver = new RegistryPeerResolver(new HttpClient(handler), Options(), StaticPeers, new ManualTimeProvider());
        Assert.Equal(new PeerResolution.Found(new Uri(StaticPeer), PeerSource.Static), await FoundAsync(resolver));
        Assert.Equal(new PeerResolution.NotFound("nobody"), await resolver.ResolveAsync("nobody"));
    }
}

public class PeerSourceSpanTests
{
    private sealed class FixedResolver(PeerResolution resolution) : IPeerResolver
    {
        public ValueTask<PeerResolution> ResolveAsync(string peer, CancellationToken cancellationToken = default) => ValueTask.FromResult(resolution);
    }

    private sealed class NoopA2A : IA2AClient
    {
        public List<Uri> Sent { get; } = [];

        public Task<AgentTaskResult> SendTaskAsync(Uri agentUrl, AgentTaskRequest request, CancellationToken cancellationToken = default)
        {
            Sent.Add(agentUrl);
            return Task.FromResult(AgentTaskResult.Running(request.TaskId) with { Status = AgentSdk.Contracts.TaskStatus.Completed });
        }

        public Task<AgentTaskResult> GetTaskAsync(Uri agentUrl, Guid taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<AgentTaskResult> CancelTaskAsync(Uri agentUrl, Guid taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static DelegateActivityInput Input() => new(
        new Delegation
        {
            CallId = "call_b",
            Peer = "specialist",
            Request = new AgentTaskRequest
            {
                TaskId = Guid.NewGuid(),
                CallerAgent = "orchestrator",
                SkillId = "s",
                Input = JsonSerializer.SerializeToElement(new { }),
                Budget = new TaskBudget(10, 2),
            },
        },
        Guid.NewGuid(),
        "orchestrator",
        100,
        3,
        null);

    private static async Task<(string? Tag, List<Uri> Sent)> DelegateAsync(IPeerResolver resolver)
    {
        var stopped = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AgentSdk.Observability.Telemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Add,
        };
        ActivitySource.AddActivityListener(listener);
        var a2a = new NoopA2A();
        var activities = new AgentActivities(null!, null!, a2a, "orchestrator", new ToolPolicy
        {
            Agents = new Dictionary<string, AgentToolRules> { ["orchestrator"] = new() { AllowTools = [AgentRunWorkflow.DelegateTool] } },
        }, resolver);
        using (var span = AgentSdk.Observability.Telemetry.Source.StartActivity("delegate"))
        {
            await new ActivityEnvironment().RunAsync(() => activities.DelegateAgentAsync(Input()));
        }
        var recorded = Assert.Single(stopped, s => s.OperationName == "delegate");
        return (recorded.GetTagItem("agent.peer.source") as string, a2a.Sent);
    }

    [Theory]
    [InlineData(PeerSource.Cache, "cache")]
    [InlineData(PeerSource.Registry, "registry")]
    [InlineData(PeerSource.LastKnownGood, "last_known_good")]
    [InlineData(PeerSource.Static, "static")]
    public async Task FoundPeerTagsSpanWithSource(PeerSource source, string expected)
    {
        var (tag, sent) = await DelegateAsync(new FixedResolver(new PeerResolution.Found(new Uri(TestPeer), source)));
        Assert.Equal(expected, tag);
        Assert.Equal([new Uri(TestPeer)], sent);
    }

    private const string TestPeer = "http://specialist:8080";

    [Fact]
    public async Task NotFoundThrowsUnknownPeerWithoutSending()
    {
        var a2a = new NoopA2A();
        var activities = new AgentActivities(null!, null!, a2a, "orchestrator", new ToolPolicy
        {
            Agents = new Dictionary<string, AgentToolRules> { ["orchestrator"] = new() { AllowTools = [AgentRunWorkflow.DelegateTool] } },
        }, new FixedResolver(new PeerResolution.NotFound("specialist")));
        await Assert.ThrowsAsync<UnknownPeerException>(() => new ActivityEnvironment().RunAsync(() => activities.DelegateAgentAsync(Input())));
        Assert.Empty(a2a.Sent);
    }
}
