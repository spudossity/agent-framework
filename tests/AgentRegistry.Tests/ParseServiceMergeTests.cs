using System.Net;
using System.Text;
using AgentRegistry;

namespace AgentRegistry.Tests;

public sealed class ParseServiceMergeTests
{
    private const string Normal = """{"metadata":{"name":"specialist","namespace":"specialist-dev","resourceVersion":"7"},"spec":{"ports":[{"name":"http","port":8080}]}}""";
    private const string External = """{"metadata":{"name":"legacy","namespace":"specialist-dev","resourceVersion":"8"},"spec":{"type":"ExternalName","externalName":"example.com"}}""";

    [Fact]
    public async Task ListReturnsNormalServicesAndSkipsExternalName()
    {
        using var watcher = Watcher($$"""{"metadata":{"resourceVersion":"9"},"items":[{{Normal}},{{External}}]}""");

        var list = await watcher.ListAsync("app=x", CancellationToken.None);

        var service = Assert.Single(list.Services);
        Assert.Equal("specialist", service.Name);
        Assert.Equal("7", service.ResourceVersion);
        Assert.Equal("http://specialist.specialist-dev.svc.cluster.local:8080/.well-known/agent-card.json", service.CardUri.ToString());
        Assert.Equal("9", list.ResourceVersion);
    }

    [Fact]
    public async Task WatchEventParsesNormalServiceLikeList()
    {
        using var listWatcher = Watcher($$"""{"metadata":{"resourceVersion":"9"},"items":[{{Normal}}]}""");
        var listed = Assert.Single((await listWatcher.ListAsync("app=x", CancellationToken.None)).Services);

        var events = await WatchAsync($$"""
            {"type":"ADDED","object":{{Normal}}}
            {"type":"MODIFIED","object":{{Normal}}}
            {"type":"DELETED","object":{{Normal}}}
            """);

        Assert.Equal([ServiceWatchEventType.Added, ServiceWatchEventType.Modified, ServiceWatchEventType.Deleted], events.Select(e => e.Type));
        Assert.All(events, e => Assert.Equal(listed, e.Service));
    }

    [Theory]
    [InlineData("ADDED")]
    [InlineData("MODIFIED")]
    [InlineData("DELETED")]
    public async Task WatchEventKeepsExternalNameServiceAsDeleted(string type)
    {
        var events = await WatchAsync($$"""{"type":"{{type}}","object":{{External}}}""");

        var evt = Assert.Single(events);
        Assert.Equal(ServiceWatchEventType.Deleted, evt.Type);
        Assert.Equal("legacy", evt.Service!.Name);
        Assert.Equal("specialist-dev", evt.Service.Namespace);
        Assert.Equal("8", evt.Service.ResourceVersion);
    }

    [Fact]
    public async Task WatchEventDropsServicesWithoutNameOrNamespace()
    {
        var events = await WatchAsync("""
            {"type":"ADDED","object":{"metadata":{"namespace":"x"},"spec":{"type":"ExternalName"}}}
            {"type":"MODIFIED","object":{"metadata":{"name":"a"}}}
            {"type":"ADDED","object":{"spec":{"type":"ExternalName"}}}
            """);

        Assert.Empty(events);
    }

    private const string RvPrefix = "{\"metadata\":{\"name\":\"a\",\"namespace\":\"n\",\"resourceVersion\":";
    private const string ExternalSuffix = "\"spec\":{\"type\":\"ExternalName\"}}";

    [Theory]
    [InlineData("5", false)]
    [InlineData("true", false)]
    [InlineData("null", true)]
    public async Task NonStringResourceVersionBehavesIdenticallyOnListAndWatch(string resourceVersion, bool tolerated)
    {
        var normal = RvPrefix + resourceVersion + "}}";
        var external = RvPrefix + resourceVersion + "}," + ExternalSuffix;

        using var listWatcher = Watcher($$"""{"metadata":{"resourceVersion":"9"},"items":[{{normal}}]}""");
        using var watchWatcher = Watcher($$"""{"type":"ADDED","object":{{normal}}}""");
        using var externalWatcher = Watcher($$"""{"type":"MODIFIED","object":{{external}}}""");
        if (tolerated)
        {
            Assert.Equal("", Assert.Single((await listWatcher.ListAsync("app=x", CancellationToken.None)).Services).ResourceVersion);
            Assert.Equal("", Assert.Single(await CollectAsync(watchWatcher)).Service!.ResourceVersion);
            Assert.Equal("", Assert.Single(await CollectAsync(externalWatcher)).Service!.ResourceVersion);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => listWatcher.ListAsync("app=x", CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync(watchWatcher));
            await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync(externalWatcher));
        }
    }

    private static KubernetesServiceWatcher Watcher(string body) =>
        new(new Uri("https://kubernetes.test"), "/nonexistent", new JsonBodyHandler(body));

    private static async Task<List<ServiceWatchEvent>> WatchAsync(string lines)
    {
        using var watcher = Watcher(lines);
        return await CollectAsync(watcher);
    }

    private static async Task<List<ServiceWatchEvent>> CollectAsync(KubernetesServiceWatcher watcher)
    {
        var events = new List<ServiceWatchEvent>();
        await foreach (var evt in watcher.WatchAsync("app=x", "1", CancellationToken.None))
        {
            events.Add(evt);
        }
        return events;
    }

    private sealed class JsonBodyHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
