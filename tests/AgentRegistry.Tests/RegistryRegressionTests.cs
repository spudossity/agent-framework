using System.Net;
using System.Text;
using System.Text.Json;
using AgentRegistry;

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
        $$$"""{"name":"{{{name}}}","url":"http://x","version":"1","extensions":{"task_queue":"q"}}""";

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
        Assert.Equal("[fd00::1]", KubernetesServiceWatcher.Bracket("fd00::1"));
        Assert.Equal("kubernetes.default.svc", KubernetesServiceWatcher.Bracket("kubernetes.default.svc"));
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
        await Task.Delay(3000);
        int watches;
        lock (host.Watcher.WatchVersions)
        {
            watches = host.Watcher.WatchVersions.Count;
        }
        Assert.InRange(watches, 1, 6);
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
        await Eventually.UntilAsync(() => client.GetAsync("/agents"), r => r.StatusCode == HttpStatusCode.OK);
        host.Watcher.Push(ServiceWatchEventType.Gone, null);
        await Eventually.UntilAsync(
            () => Task.FromResult(host.Watcher.WatchVersions.Count),
            n => n >= 2);
        await Task.Delay(1500);
        lock (host.Watcher.WatchVersions)
        {
            Assert.Contains("42", host.Watcher.WatchVersions);
        }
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
        Assert.Equal(expected, KubernetesServiceWatcher.HasNameError(errors));
}
