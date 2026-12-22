using System.Net;
using System.Text.Json;
using AgentRegistry;
using AgentSdk.Contracts;

namespace AgentRegistry.Tests;

public class AgentRegistryTests
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<HttpClient> ReadyClientAsync(RegistryHost host)
    {
        var client = host.CreateClient();
        await Eventually.UntilAsync(
            () => client.GetAsync("/readyz"),
            r => r.StatusCode == HttpStatusCode.OK);
        return client;
    }

    private static async Task<List<RegisteredAgent>> AgentsAsync(HttpClient client, string query = "")
    {
        var response = await client.GetAsync("/agents" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonSerializer.Deserialize<List<RegisteredAgent>>(await response.Content.ReadAsStringAsync(), JsonDefaults.Options)!;
    }

    [Fact]
    public async Task HealthIsOkAndReadyFlipsAfterInitialSync()
    {
        await using var host = new RegistryHost();
        host.Watcher.BlockList = true;
        var client = host.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        var notReady = await client.GetAsync("/readyz");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, notReady.StatusCode);
        Assert.Equal("not_ready", (await JsonAsync(notReady)).GetProperty("status").GetString());

        host.Watcher.ListGate.SetResult();
        await Eventually.UntilAsync(() => client.GetAsync("/readyz"), r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal("ready", (await JsonAsync(await client.GetAsync("/readyz"))).GetProperty("status").GetString());
    }

    [Fact]
    public async Task InitialListRegistersAgentsAndFiltersBySkillAndTag()
    {
        await using var host = new RegistryHost();
        host.Watcher.Current = new([Cards.Service("orchestrator-dev", "orchestrator", "5"), Cards.Service("specialist-dev", "specialist", "6")], "7");
        host.Fetcher.Cards[Cards.Host("orchestrator-dev", "orchestrator")] = Cards.Card("orchestrator", "orchestrate", "core");
        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "inspect_and_fetch", "tools");
        var client = await ReadyClientAsync(host);

        var all = await AgentsAsync(client);
        Assert.Equal(["orchestrator", "specialist"], all.Select(a => a.Name));
        Assert.Equal("specialist-dev", all[1].Namespace);
        Assert.Equal("specialist", all[1].ServiceName);
        Assert.True(all[1].Healthy);

        Assert.Equal(["specialist"], (await AgentsAsync(client, "?skill=inspect_and_fetch")).Select(a => a.Name));
        Assert.Equal(["orchestrator"], (await AgentsAsync(client, "?tag=core")).Select(a => a.Name));
        Assert.Empty(await AgentsAsync(client, "?skill=missing"));

        var one = await client.GetAsync("/agents/specialist");
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.Equal("specialist", JsonDefaults.Deserialize<RegisteredAgent>(await JsonAsync(one)).Name);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/agents/nobody")).StatusCode);
    }

    [Fact]
    public async Task WatchAddedModifiedDeletedTransitionsUpdateRegistry()
    {
        await using var host = new RegistryHost();
        var client = await ReadyClientAsync(host);
        Assert.Empty(await AgentsAsync(client));

        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "inspect_and_fetch");
        host.Watcher.Push(ServiceWatchEventType.Added, Cards.Service("specialist-dev", "specialist", "10"));
        await Eventually.UntilAsync(() => AgentsAsync(client), a => a.Count == 1);

        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "renamed_skill");
        host.Watcher.Push(ServiceWatchEventType.Modified, Cards.Service("specialist-dev", "specialist", "11"));
        await Eventually.UntilAsync(() => AgentsAsync(client, "?skill=renamed_skill"), a => a.Count == 1);

        host.Watcher.Push(ServiceWatchEventType.Deleted, Cards.Service("specialist-dev", "specialist", "12"));
        await Eventually.UntilAsync(() => AgentsAsync(client, "?include_unhealthy=true"), a => a.Count == 0);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/agents/specialist")).StatusCode);
    }

    [Fact]
    public async Task StaleWatchEventWithOlderResourceVersionIsIgnored()
    {
        await using var host = new RegistryHost();
        host.Watcher.Current = new([Cards.Service("specialist-dev", "specialist", "20")], "20");
        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "current");
        var client = await ReadyClientAsync(host);

        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "stale");
        host.Watcher.Push(ServiceWatchEventType.Modified, Cards.Service("specialist-dev", "specialist", "15"));
        host.Fetcher.Cards[Cards.Host("orchestrator-dev", "orchestrator")] = Cards.Card("orchestrator", "orchestrate");
        host.Watcher.Push(ServiceWatchEventType.Added, Cards.Service("orchestrator-dev", "orchestrator", "21"));
        await Eventually.UntilAsync(() => AgentsAsync(client), a => a.Count == 2);

        Assert.Single(await AgentsAsync(client, "?skill=current"));
        Assert.Empty(await AgentsAsync(client, "?skill=stale"));
    }

    [Fact]
    public async Task FailedCardFetchMarksUnhealthyThenStaleTtlEvicts()
    {
        await using var host = new RegistryHost();
        host.Watcher.Current = new([Cards.Service("specialist-dev", "specialist", "5")], "5");
        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "inspect_and_fetch");
        var client = await ReadyClientAsync(host);
        Assert.Single(await AgentsAsync(client));

        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = null;
        host.Watcher.Push(ServiceWatchEventType.Modified, Cards.Service("specialist-dev", "specialist", "6"));
        var unhealthy = await Eventually.UntilAsync(() => AgentsAsync(client, "?include_unhealthy=true"), a => a.Count == 1 && !a[0].Healthy);
        Assert.False(unhealthy[0].Healthy);
        Assert.Empty(await AgentsAsync(client));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/agents/specialist")).StatusCode);

        host.Time.Advance(TimeSpan.FromSeconds(181));
        Assert.Empty(await AgentsAsync(client, "?include_unhealthy=true"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/agents/specialist")).StatusCode);
    }

    [Fact]
    public async Task RecoveredCardFetchMarksAgentHealthyAgain()
    {
        await using var host = new RegistryHost();
        host.Watcher.Current = new([Cards.Service("specialist-dev", "specialist", "5")], "5");
        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "inspect_and_fetch");
        var client = await ReadyClientAsync(host);

        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = null;
        host.Watcher.Push(ServiceWatchEventType.Modified, Cards.Service("specialist-dev", "specialist", "6"));
        await Eventually.UntilAsync(() => AgentsAsync(client, "?include_unhealthy=true"), a => a.Count == 1 && !a[0].Healthy);

        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "inspect_and_fetch");
        host.Watcher.Push(ServiceWatchEventType.Modified, Cards.Service("specialist-dev", "specialist", "7"));
        await Eventually.UntilAsync(() => AgentsAsync(client), a => a.Count == 1 && a[0].Healthy);
    }

    [Fact]
    public async Task PeriodicPollPicksUpServicesMissedByWatch()
    {
        await using var host = new RegistryHost();
        var client = await ReadyClientAsync(host);
        var lists = host.Watcher.Lists;

        host.Watcher.Current = new([Cards.Service("specialist-dev", "specialist", "9")], "9");
        host.Fetcher.Cards[Cards.Host("specialist-dev", "specialist")] = Cards.Card("specialist", "inspect_and_fetch");
        for (var i = 0; i < 100 && (await AgentsAsync(client)).Count == 0; i++)
        {
            host.Time.Advance(TimeSpan.FromSeconds(31));
            await Task.Delay(25);
        }
        Assert.Single(await AgentsAsync(client));
        Assert.True(host.Watcher.Lists > lists);
    }

    [Fact]
    public void DuplicateCardNamesResolveToHealthyMostRecentAndSurviveRemovalOfOne()
    {
        var time = new ManualTimeProvider();
        var store = new AgentRegistryStore(time, TimeSpan.FromSeconds(180));
        var older = new RegisteredAgent("dup", "a", "svc-a", Cards.Card("dup", "s"), time.GetUtcNow(), true);
        time.Advance(TimeSpan.FromSeconds(1));
        var newer = new RegisteredAgent("dup", "b", "svc-b", Cards.Card("dup", "s"), time.GetUtcNow(), true);
        store.Upsert("a/svc-a", older);
        store.Upsert("b/svc-b", newer);

        Assert.Equal(2, store.List().Count);
        Assert.Equal("b", store.Get("dup")!.Namespace);

        store.MarkUnhealthy("b/svc-b", time.GetUtcNow());
        Assert.Equal("a", store.Get("dup")!.Namespace);

        store.Remove("a/svc-a");
        Assert.Equal("b", store.Get("dup")!.Namespace);
        store.Remove("b/svc-b");
        Assert.Null(store.Get("dup"));
    }

    [Fact]
    public void StoreReadinessStartsFalseAndFlipsOnce()
    {
        var store = new AgentRegistryStore(new ManualTimeProvider(), TimeSpan.FromSeconds(180));
        Assert.False(store.HasInitialSync);
        store.MarkInitialSyncComplete();
        Assert.True(store.HasInitialSync);
    }
}

public class ServiceParsingTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void CardUriPrefersPortNamedHttp()
    {
        var service = KubernetesServiceWatcher.ParseService(Parse("""
            {"metadata":{"name":"specialist","namespace":"specialist-dev","resourceVersion":"3"},
             "spec":{"ports":[{"name":"metrics","port":9090},{"name":"http","port":8080}]}}
            """))!;
        Assert.Equal("http://specialist.specialist-dev.svc.cluster.local:8080/.well-known/agent-card.json", service.CardUri.ToString());
        Assert.Equal("specialist-dev/specialist", service.Key);
        Assert.Equal("3", service.ResourceVersion);
    }

    [Fact]
    public void CardUriFallsBackToFirstTcpPortThenEighty()
    {
        var tcp = KubernetesServiceWatcher.ParseService(Parse("""
            {"metadata":{"name":"a","namespace":"b"},"spec":{"ports":[{"name":"dns","port":53,"protocol":"UDP"},{"name":"web","port":8081}]}}
            """))!;
        Assert.Equal(8081, tcp.CardUri.Port);

        var none = KubernetesServiceWatcher.ParseService(Parse("""{"metadata":{"name":"a","namespace":"b"}}"""))!;
        Assert.Equal(80, none.CardUri.Port);

        Assert.Null(KubernetesServiceWatcher.ParseService(Parse("""{"metadata":{"name":"a"}}""")));
    }
}
