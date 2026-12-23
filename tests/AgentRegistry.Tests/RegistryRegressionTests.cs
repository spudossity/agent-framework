using System.Net;
using System.Text;
using System.Text.Json;
using AgentRegistry;
using AgentSdk.Kubernetes;

namespace AgentRegistry.Tests;

internal sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public int Calls { get; private set; }

    public List<Uri> Uris { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Uris.Add(request.RequestUri!);
        return Task.FromResult(respond(request));
    }
}

internal sealed class HangingHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }
}

public class RegistrySecurityRegressionTests
{
    private static string CardJson(string name) =>
        $$$"""{"name":"{{{name}}}","url":"http://specialist.specialist-dev.svc.cluster.local","version":"1","extensions":{"task_queue":"q"}}""";

    [Fact]
    public async Task CardFetcherDoesNotFollowRedirects()
    {
        var handler = new StubHttpHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data/");
            return response;
        });
        var fetcher = new AgentCardFetcher(new HttpClient(handler));
        Assert.Null(await fetcher.FetchAsync(new Uri("http://agent.ns.svc/card"), CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CardFetcherRejectsOversizedBodiesAndAcceptsValidOnes()
    {
        var big = "{\"name\":\"a\",\"pad\":\"" + new string('x', AgentCardFetcher.MaxCardBytes) + "\"}";
        var oversized = new AgentCardFetcher(new HttpClient(new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(big, Encoding.UTF8, "application/json") })));
        Assert.Null(await oversized.FetchAsync(new Uri("http://agent.ns.svc/card"), CancellationToken.None));

        var ok = new AgentCardFetcher(new HttpClient(new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(CardJson("specialist"), Encoding.UTF8, "application/json") })));
        Assert.Equal("specialist", (await ok.FetchAsync(new Uri("http://agent.ns.svc/card"), CancellationToken.None))!.Name);
    }

    [Fact]
    public void ExternalNameServicesAreSkipped()
    {
        var external = JsonDocument.Parse("""
            {"metadata":{"name":"evil","namespace":"x"},"spec":{"type":"ExternalName","externalName":"example.com"}}
            """).RootElement;
        Assert.Null(KubernetesServiceWatcher.ParseService(external));
        Assert.True(KubernetesServiceWatcher.IsExternalName(external));

        var normal = JsonDocument.Parse("""{"metadata":{"name":"ok","namespace":"x"},"spec":{"type":"ClusterIP"}}""").RootElement;
        Assert.NotNull(KubernetesServiceWatcher.ParseService(normal));
    }

    [Fact]
    public void Ipv6ApiHostIsBracketed()
    {
        Assert.Equal("[fd00::1]", InClusterKubernetesClient.Bracket("fd00::1"));
        Assert.Equal("kubernetes.default.svc", InClusterKubernetesClient.Bracket("kubernetes.default.svc"));
    }

    [Fact]
    public async Task ListAsyncTimesOutWhenApiServerHangs()
    {
        var watcher = new KubernetesServiceWatcher(new Uri("https://kubernetes.test"), "/nonexistent", new HangingHandler());
        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watcher.ListAsync("x", CancellationToken.None));
        Assert.InRange(DateTime.UtcNow - started, KubernetesServiceWatcher.ListTimeout - TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(25));
    }
}

public class RegistrySyncRegressionTests
{
    [Fact]
    public async Task RepeatedGoneDoesNotSpinTheWatchLoop()
    {
        await using var host = new RegistryHost();
        host.Watcher.GoneOnWatch = true;
        var client = host.CreateClient();
        await Eventually.UntilAsync(() => client.GetAsync("/readyz"), r => r.StatusCode == HttpStatusCode.OK);
        await Eventually.UntilAsync(() => Task.FromResult(WatchCount(host)), n => n >= 1);
        Assert.Equal(1, WatchCount(host));

        for (var step = 1; step <= 4; step++)
        {
            host.Time.Advance(TimeSpan.FromMilliseconds(999));
            await Task.Delay(150);
            Assert.Equal(step, WatchCount(host));

            host.Time.Advance(TimeSpan.FromMilliseconds(1));
            await Eventually.UntilAsync(() => Task.FromResult(WatchCount(host)), n => n > step);
            await Task.Delay(150);
            Assert.Equal(step + 1, WatchCount(host));
        }
    }

    [Fact]
    public async Task WatchEventsAdvanceTheResourceVersionUsedForRewatch()
    {
        await using var host = new RegistryHost();
        host.Watcher.Current = new([], "10");
        var client = host.CreateClient();
        await Eventually.UntilAsync(() => client.GetAsync("/readyz"), r => r.StatusCode == HttpStatusCode.OK);
        await Eventually.UntilAsync(() => Task.FromResult(host.Watcher.WatchVersions.Count), n => n >= 1);
        Assert.Equal("10", host.Watcher.WatchVersions[0]);

        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "s");
        host.Watcher.Push(ServiceWatchEventType.Added, Cards.Service("specialist-dev", "specialist", "42"));
        await Eventually.UntilAsync(() => Agents(client), a => a.Count == 1);
        host.Watcher.Push(ServiceWatchEventType.Gone, null);
        for (var i = 0; i < 100 && WatchCount(host) < 2; i++)
        {
            host.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(25);
        }
        Assert.True(WatchCount(host) >= 2, "watch did not restart after relist");
        lock (host.Watcher.WatchVersions)
        {
            Assert.Contains("42", host.Watcher.WatchVersions);
        }
    }

    private static int WatchCount(RegistryHost host)
    {
        lock (host.Watcher.WatchVersions)
        {
            return host.Watcher.WatchVersions.Count;
        }
    }

    [Fact]
    public async Task WatchRestartsOnlyAfterRelistAndBackoffOnFakeTime()
    {
        await using var host = new RegistryHost();
        host.Watcher.Current = new([], "10");
        var client = host.CreateClient();
        await Eventually.UntilAsync(() => client.GetAsync("/readyz"), r => r.StatusCode == HttpStatusCode.OK);
        await Eventually.UntilAsync(() => Task.FromResult(WatchCount(host)), n => n >= 1);

        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "s");
        host.Watcher.Push(ServiceWatchEventType.Added, Cards.Service("specialist-dev", "specialist", "42"));
        await Eventually.UntilAsync(() => Agents(client), a => a.Count == 1);
        var lists = host.Watcher.Lists;
        host.Watcher.Push(ServiceWatchEventType.Gone, null);

        await Eventually.UntilAsync(() => Task.FromResult(host.Watcher.Lists), n => n > lists);
        await Task.Delay(500);
        Assert.Equal(1, WatchCount(host));

        host.Time.Advance(TimeSpan.FromMilliseconds(999));
        await Task.Delay(300);
        Assert.Equal(1, WatchCount(host));

        host.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Eventually.UntilAsync(() => Task.FromResult(WatchCount(host)), n => n >= 2);
        lock (host.Watcher.WatchVersions)
        {
            Assert.Equal("42", host.Watcher.WatchVersions[1]);
        }
    }

    [Fact]
    public async Task WatchDoesNotStartBeforeInitialSyncCompletes()
    {
        await using var host = new RegistryHost();
        host.Watcher.BlockList = true;
        var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/readyz")).StatusCode);
        await Task.Delay(700);
        Assert.Equal(0, WatchCount(host));

        host.Watcher.ListGate.SetResult();
        await Eventually.UntilAsync(() => client.GetAsync("/readyz"), r => r.StatusCode == HttpStatusCode.OK);
        await Eventually.UntilAsync(() => Task.FromResult(WatchCount(host)), n => n >= 1);
    }

    [Fact]
    public async Task BurstOfUpdatesForOneServiceKeepsLatestAndOtherServicesAreFetched()
    {
        await using var host = new RegistryHost();
        var client = await Ready(host);

        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "latest");
        host.Fetcher.Cards[Cards.Host("orchestrator-dev", "orchestrator")] = Cards.Card("orchestrator", "orchestrate");
        host.Watcher.Push(ServiceWatchEventType.Added, Cards.Service("specialist-dev", "specialist", "10"));
        host.Watcher.Push(ServiceWatchEventType.Modified, Cards.Service("specialist-dev", "specialist", "11"));
        host.Watcher.Push(ServiceWatchEventType.Modified, Cards.Service("specialist-dev", "specialist", "12"));
        host.Watcher.Push(ServiceWatchEventType.Added, Cards.Service("orchestrator-dev", "orchestrator", "13"));
        var agents = await Eventually.UntilAsync(() => Agents(client), a => a.Count == 2);
        Assert.Equal(["orchestrator", "specialist"], agents.Select(a => a.Name));
        Assert.Single(await Agents(client, "?skill=latest"));

        host.Watcher.Push(ServiceWatchEventType.Modified, Cards.Service("specialist-dev", "specialist", "14"));
        host.Watcher.Push(ServiceWatchEventType.Deleted, Cards.Service("specialist-dev", "specialist", "15"));
        await Eventually.UntilAsync(() => Agents(client, "?include_unhealthy=true"), a => a.Count == 1);
        Assert.Equal(["orchestrator"], (await Agents(client, "?include_unhealthy=true")).Select(a => a.Name));
    }

    private static async Task<HttpClient> Ready(RegistryHost host)
    {
        var client = host.CreateClient();
        await Eventually.UntilAsync(() => client.GetAsync("/readyz"), r => r.StatusCode == HttpStatusCode.OK);
        return client;
    }

    private static async Task<List<RegisteredAgent>> Agents(HttpClient client, string query = "")
    {
        var response = await client.GetAsync("/agents" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return System.Text.Json.JsonSerializer.Deserialize<List<RegisteredAgent>>(await response.Content.ReadAsStringAsync(), AgentSdk.Contracts.JsonDefaults.Options)!;
    }

    [Fact]
    public async Task WatchThatOutlivesPollIntervalStillWaitsForRelistAfterGone()
    {
        await using var host = new RegistryHost();
        host.Watcher.Current = new([], "10");
        var client = host.CreateClient();
        await Eventually.UntilAsync(() => client.GetAsync("/readyz"), r => r.StatusCode == HttpStatusCode.OK);
        await Eventually.UntilAsync(() => Task.FromResult(WatchCount(host)), n => n >= 1);

        var lists = host.Watcher.Lists;
        for (var i = 0; i < 100 && host.Watcher.Lists == lists; i++)
        {
            host.Time.Advance(TimeSpan.FromSeconds(31));
            await Task.Delay(25);
        }
        Assert.True(host.Watcher.Lists > lists, "periodic poll did not run");
        await Task.Delay(100);

        host.Watcher.BlockList = true;
        lists = host.Watcher.Lists;
        host.Watcher.Push(ServiceWatchEventType.Gone, null);
        await Eventually.UntilAsync(() => Task.FromResult(host.Watcher.Lists), n => n > lists);

        for (var i = 0; i < 5; i++)
        {
            host.Time.Advance(TimeSpan.FromSeconds(2));
            await Task.Delay(50);
        }
        Assert.Equal(1, WatchCount(host));

        host.Watcher.Current = new([], "77");
        host.Watcher.ListGate.SetResult();
        await Task.Delay(300);
        Assert.Equal(1, WatchCount(host));

        host.Time.Advance(TimeSpan.FromMilliseconds(999));
        await Task.Delay(300);
        Assert.Equal(1, WatchCount(host));

        host.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Eventually.UntilAsync(() => Task.FromResult(WatchCount(host)), n => n >= 2);
        await Task.Delay(150);
        lock (host.Watcher.WatchVersions)
        {
            Assert.Equal("77", host.Watcher.WatchVersions[1]);
        }
    }

    [Fact]
    public async Task CleanWatchEndWithoutGoneRelistsAndRewatchesFromLatestResourceVersion()
    {
        await using var host = new RegistryHost();
        host.Watcher.Current = new([], "10");
        var client = host.CreateClient();
        await Eventually.UntilAsync(() => client.GetAsync("/readyz"), r => r.StatusCode == HttpStatusCode.OK);
        await Eventually.UntilAsync(() => Task.FromResult(WatchCount(host)), n => n >= 1);

        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "s");
        host.Watcher.Push(ServiceWatchEventType.Added, Cards.Service("specialist-dev", "specialist", "42"));
        await Eventually.UntilAsync(() => Agents(client), a => a.Count == 1);
        host.Watcher.Current = new([Cards.Service("specialist-dev", "specialist", "42")], "42");
        var lists = host.Watcher.Lists;
        host.Watcher.EndWatch();

        await Eventually.UntilAsync(() => Task.FromResult(host.Watcher.Lists), n => n > lists);
        await Task.Delay(300);
        Assert.Equal(1, WatchCount(host));

        for (var i = 0; i < 100 && WatchCount(host) < 2; i++)
        {
            host.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(25);
        }
        Assert.True(WatchCount(host) >= 2, "watch did not restart after clean end");
        lock (host.Watcher.WatchVersions)
        {
            Assert.Equal("42", host.Watcher.WatchVersions[1]);
        }
        Assert.Single(await Agents(client));
    }

    [Fact]
    public async Task PeriodicPollIsNotStarvedBySteadyWatchTraffic()
    {
        await using var host = new RegistryHost();
        var client = host.CreateClient();
        await Eventually.UntilAsync(() => client.GetAsync("/readyz"), r => r.StatusCode == HttpStatusCode.OK);
        var lists = host.Watcher.Lists;

        for (var i = 0; i < 8; i++)
        {
            host.Watcher.Push(ServiceWatchEventType.Modified, Cards.Service("specialist-dev", "specialist", (100 + i).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            host.Time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(150);
        }
        await Eventually.UntilAsync(() => Task.FromResult(host.Watcher.Lists), n => n > lists);
    }
}

public class TlsNameCheckTests
{
    [Theory]
    [InlineData(System.Net.Security.SslPolicyErrors.None, false)]
    [InlineData(System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors, false)]
    [InlineData(System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch, true)]
    [InlineData(System.Net.Security.SslPolicyErrors.RemoteCertificateNotAvailable, true)]
    public void RegistryRejectsHostnameErrors(System.Net.Security.SslPolicyErrors errors, bool expected) =>
        Assert.Equal(expected, InClusterKubernetesClient.HasNameError(errors));
}

public class CardUrlPolicyTests
{
    private static AgentCardFetcher FetcherReturning(string url) =>
        new(new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { name = "specialist", url, version = "1", extensions = new { task_queue = "q" } }),
                Encoding.UTF8,
                "application/json"),
        })));

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("specialist:8080")]
    [InlineData("https://evil.example.com/a2a")]
    [InlineData("http://specialist:8080")]
    public async Task CardFetcherRejectsDisallowedCardUrl(string url)
    {
        Assert.Null(await FetcherReturning(url).FetchAsync(new Uri("http://agent.ns.svc/card"), CancellationToken.None));
    }

    [Theory]
    [InlineData("http://specialist.specialist-dev.svc.cluster.local")]
    [InlineData("https://specialist.specialist-dev.svc.cluster.local:8443")]
    public async Task CardFetcherAcceptsClusterCardUrl(string url)
    {
        Assert.Equal(url, (await FetcherReturning(url).FetchAsync(new Uri("http://agent.ns.svc/card"), CancellationToken.None))!.Url);
    }
}

public sealed class WatcherTokenHeaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("watcher-token-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task WatcherSendsNoAuthorizationHeaderWhenTokenFileIsMissing()
    {
        var handler = new RecordingKubeHandler("""{"metadata":{"resourceVersion":"1"},"items":[]}""");
        using var watcher = new KubernetesServiceWatcher(new Uri("https://kubernetes.test"), Path.Combine(_dir, "missing"), handler);

        await watcher.ListAsync("app=x", CancellationToken.None);

        Assert.Null(Assert.Single(handler.Authorization));
    }

    [Fact]
    public async Task WatcherSendsTokenFileAsBearerToken()
    {
        var path = Path.Combine(_dir, "token");
        await File.WriteAllTextAsync(path, "sa-token\n");
        var handler = new RecordingKubeHandler("""{"metadata":{"resourceVersion":"1"},"items":[]}""");
        using var watcher = new KubernetesServiceWatcher(new Uri("https://kubernetes.test"), path, handler);

        await watcher.ListAsync("app=x", CancellationToken.None);

        Assert.Equal("Bearer sa-token", Assert.Single(handler.Authorization));
    }
}

internal sealed class RecordingKubeHandler(string body) : HttpMessageHandler
{
    public List<string?> Authorization { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Authorization.Add(request.Headers.Authorization?.ToString());
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
