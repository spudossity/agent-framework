using System.Text.Json;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Mcp;
using AgentSdk.Model;
using AgentSdk.Sessions;
using AgentSdk.Temporal;
using Microsoft.Extensions.DependencyInjection;
using Temporalio.Activities;
using Temporalio.Client;
using Temporalio.Exceptions;
using Temporalio.Testing;
using Temporalio.Worker;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentSdk.Tests;

internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public class SessionStoreTests
{
    private static readonly SessionKey Key = new("orchestrator", "user-1", "session-1");

    private static JsonElement Msg(string role, string content) =>
        JsonDefaults.ToElement(new Dictionary<string, string> { ["role"] = role, ["content"] = content });

    private static SessionAppendRequest Append(long expected, Guid? idempotencyKey = null, SessionKey? key = null, TimeSpan? ttl = null, params JsonElement[] messages) => new()
    {
        Key = key ?? Key,
        ExpectedVersion = expected,
        IdempotencyKey = idempotencyKey ?? Guid.NewGuid(),
        Messages = messages.Length == 0 ? [Msg("user", "hi"), Msg("assistant", "hello")] : messages,
        Ttl = ttl,
    };

    private static Task<SessionSnapshot> Load(InMemorySessionStore store, SessionKey? key = null, int maxMessages = 40, int maxBytes = 64 * 1024) =>
        store.LoadAsync(key ?? Key, maxMessages, maxBytes);

    private static string[] Contents(SessionSnapshot snapshot) =>
        [.. snapshot.Messages.Select(m => m.GetProperty("content").GetString()!)];

    [Fact]
    public async Task MissingSessionLoadsEmptyAtVersionZero()
    {
        var snapshot = await Load(new InMemorySessionStore());
        Assert.Equal(0, snapshot.Version);
        Assert.Empty(snapshot.Messages);
    }

    [Fact]
    public async Task AppendsAccumulateInChronologicalOrderAndBumpVersion()
    {
        var store = new InMemorySessionStore();
        var first = await store.AppendAsync(Append(0, messages: [Msg("user", "a"), Msg("assistant", "b")]));
        var second = await store.AppendAsync(Append(1, messages: [Msg("user", "c"), Msg("assistant", "d")]));
        Assert.Equal((1L, false), (first.NewVersion, first.Deduplicated));
        Assert.Equal((2L, false), (second.NewVersion, second.Deduplicated));
        var snapshot = await Load(store);
        Assert.Equal(2, snapshot.Version);
        Assert.Equal(["a", "b", "c", "d"], Contents(snapshot));
    }

    [Fact]
    public async Task RetryWithSameIdempotencyKeyIsDeduplicatedBeforeVersionCheck()
    {
        var store = new InMemorySessionStore();
        var taskId = Guid.NewGuid();
        await store.AppendAsync(Append(0, taskId, messages: [Msg("user", "a"), Msg("assistant", "b")]));
        await store.AppendAsync(Append(1, messages: [Msg("user", "c"), Msg("assistant", "d")]));

        var retry = await store.AppendAsync(Append(0, taskId, messages: [Msg("user", "a"), Msg("assistant", "b")]));

        Assert.True(retry.Deduplicated);
        Assert.Equal(1, retry.NewVersion);
        Assert.Equal(["a", "b", "c", "d"], Contents(await Load(store)));
    }

    [Fact]
    public async Task StaleExpectedVersionWithNewIdempotencyKeyThrowsConflict()
    {
        var store = new InMemorySessionStore();
        await store.AppendAsync(Append(0));
        var error = await Assert.ThrowsAsync<SessionConflictException>(() => store.AppendAsync(Append(0)));
        Assert.Equal((0L, 1L), (error.ExpectedVersion, error.ActualVersion));
        Assert.Equal(1, (await Load(store)).Version);
    }

    [Fact]
    public async Task LoadKeepsNewestMessagesWithinMaxMessages()
    {
        var store = new InMemorySessionStore();
        await store.AppendAsync(Append(0, messages: [Msg("user", "a"), Msg("assistant", "b"), Msg("user", "c"), Msg("assistant", "d")]));
        Assert.Equal(["c", "d"], Contents(await Load(store, maxMessages: 2)));
        Assert.Empty((await Load(store, maxMessages: 0)).Messages);
    }

    [Fact]
    public async Task LoadKeepsNewestMessagesWithinMaxBytes()
    {
        var store = new InMemorySessionStore();
        var a = Msg("user", "a");
        var b = Msg("assistant", "b");
        await store.AppendAsync(Append(0, messages: [a, b]));
        var sizeB = System.Text.Encoding.UTF8.GetByteCount(b.GetRawText());
        Assert.Equal(["b"], Contents(await Load(store, maxBytes: sizeB)));
        Assert.Equal(["a", "b"], Contents(await Load(store, maxBytes: sizeB + System.Text.Encoding.UTF8.GetByteCount(a.GetRawText()))));
        Assert.Empty((await Load(store, maxBytes: sizeB - 1)).Messages);
    }

    [Fact]
    public async Task StoredMessagesAreTrimmedToRingBufferSize()
    {
        var store = new InMemorySessionStore(new SessionStoreOptions { MaxStoredMessages = 3 });
        await store.AppendAsync(Append(0, messages: [Msg("user", "a"), Msg("assistant", "b")]));
        await store.AppendAsync(Append(1, messages: [Msg("user", "c"), Msg("assistant", "d")]));
        var snapshot = await Load(store, maxMessages: 100);
        Assert.Equal(2, snapshot.Version);
        Assert.Equal(["b", "c", "d"], Contents(snapshot));
    }

    [Fact]
    public async Task SessionExpiresAfterTtlAndRestartsAtVersionZero()
    {
        var time = new ManualTimeProvider();
        var store = new InMemorySessionStore(new SessionStoreOptions { DefaultTtl = TimeSpan.FromMinutes(10) }, time);
        var taskId = Guid.NewGuid();
        await store.AppendAsync(Append(0, taskId));

        time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(1, (await Load(store)).Version);

        time.Advance(TimeSpan.FromMinutes(1));
        var expired = await Load(store);
        Assert.Equal(0, expired.Version);
        Assert.Empty(expired.Messages);

        var fresh = await store.AppendAsync(Append(0, taskId));
        Assert.False(fresh.Deduplicated);
        Assert.Equal(1, fresh.NewVersion);
    }

    [Fact]
    public async Task PerAppendTtlOverridesDefault()
    {
        var time = new ManualTimeProvider();
        var store = new InMemorySessionStore(new SessionStoreOptions { DefaultTtl = TimeSpan.FromHours(24) }, time);
        await store.AppendAsync(Append(0, ttl: TimeSpan.FromMinutes(1)));
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(0, (await Load(store)).Version);
    }

    [Fact]
    public async Task SessionsAreIsolatedByUserAgentAndSession()
    {
        var store = new InMemorySessionStore();
        await store.AppendAsync(Append(0, messages: [Msg("user", "mine")]));
        Assert.Equal(0, (await Load(store, new SessionKey("orchestrator", "user-2", "session-1"))).Version);
        Assert.Equal(0, (await Load(store, new SessionKey("specialist", "user-1", "session-1"))).Version);
        Assert.Equal(0, (await Load(store, new SessionKey("orchestrator", "user-1", "session-2"))).Version);
        Assert.Equal(["mine"], Contents(await Load(store)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("slash/es")]
    [InlineData("neue-ü")]
    public void SessionKeyRejectsInvalidIds(string bad)
    {
        Assert.Throws<ArgumentException>(() => new SessionKey("orchestrator", bad, "s"));
        Assert.Throws<ArgumentException>(() => new SessionKey("orchestrator", "u", bad));
        Assert.Throws<ArgumentException>(() => new SessionKey(bad, "u", "s"));
    }

    [Fact]
    public void SessionKeyRejectsIdsOver128Chars()
    {
        Assert.NotNull(new SessionKey("a", new string('x', 128), "s"));
        Assert.Throws<ArgumentException>(() => new SessionKey("a", new string('x', 129), "s"));
    }
}

public class SessionContractTests
{
    [Fact]
    public void SessionFieldsRoundTripAsSnakeCaseAndAreOmittedWhenNull()
    {
        var stateless = JsonDefaults.Serialize(TestData.Request());
        Assert.DoesNotContain("session_id", stateless);
        Assert.DoesNotContain("user_id", stateless);

        var json = JsonDefaults.Serialize(TestData.Request() with { SessionId = "s-1", UserId = "u.1" });
        Assert.Contains("\"session_id\":\"s-1\"", json);
        Assert.Contains("\"user_id\":\"u.1\"", json);
        var back = JsonDefaults.Deserialize<AgentTaskRequest>(TestData.Json(json));
        Assert.Equal(("s-1", "u.1"), (back.SessionId, back.UserId));
    }
}

public class SessionA2ATests
{
    private static System.Text.Json.Nodes.JsonObject Params(string? sessionJson, string? userJson)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonDefaults.Serialize(TestData.Request()))!.AsObject();
        if (sessionJson is not null)
        {
            node["session_id"] = System.Text.Json.Nodes.JsonNode.Parse(sessionJson);
        }
        if (userJson is not null)
        {
            node["user_id"] = System.Text.Json.Nodes.JsonNode.Parse(userJson);
        }
        return node;
    }

    [Theory]
    [InlineData("\"s1\"", null)]
    [InlineData(null, "\"u1\"")]
    [InlineData("\"s1\"", "null")]
    [InlineData("\"bad id\"", "\"u1\"")]
    [InlineData("\"s1\"", "\"u/1\"")]
    [InlineData("\"\"", "\"u1\"")]
    public async Task HalfSpecifiedOrInvalidSessionPairIsInvalidParams(string? sessionJson, string? userJson)
    {
        var backend = new FakeBackend();
        await using var host = await AgentHost.StartAsync(backend);
        var response = await host.RpcAsync("tasks/send", Params(sessionJson, userJson));
        Assert.Equal(-32602, response.Body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, backend.Starts);
    }

    [Fact]
    public async Task OverlongSessionIdIsInvalidParams()
    {
        await using var host = await AgentHost.StartAsync(new FakeBackend());
        var response = await host.RpcAsync("tasks/send", Params("\"" + new string('a', 129) + "\"", "\"u1\""));
        Assert.Equal(-32602, response.Body.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("\"s1\"", "\"u1\"")]
    public async Task StatelessAndValidSessionPairAreAccepted(string? sessionJson, string? userJson)
    {
        var backend = new FakeBackend();
        await using var host = await AgentHost.StartAsync(backend);
        var response = await host.RpcAsync("tasks/send", Params(sessionJson, userJson));
        Assert.Equal("running", response.Body.GetProperty("result").GetProperty("status").GetString());
        Assert.Equal(1, backend.Starts);
    }
}

public class SessionDelegationTests
{
    [Fact]
    public async Task DelegateStripsSessionAndUserFromChildRequest()
    {
        var a2a = new FakeA2A([TaskStatus.Completed]);
        var child = JsonDefaults.Deserialize<AgentTaskRequest>(TestData.Json(TestData.ChildRequest())) with
        {
            SessionId = "victim-session",
            UserId = "victim-user",
        };
        var input = new DelegateActivityInput(
            new Delegation { CallId = "call_b", Peer = "specialist", Request = child },
            TestData.TaskId,
            "orchestrator",
            100,
            3,
            null);
        var activities = new AgentActivities(new UnusedModel(), new UnusedMcp(), a2a, "orchestrator", TestData.Policy,
            new StaticPeerResolver(new Dictionary<string, Uri> { ["specialist"] = new Uri(TestData.PeerUrl) }), TimeSpan.Zero);

        await new ActivityEnvironment().RunAsync(() => activities.DelegateAgentAsync(input));

        var sent = Assert.Single(a2a.Sent).Request;
        Assert.Null(sent.SessionId);
        Assert.Null(sent.UserId);
        Assert.DoesNotContain("session_id", JsonDefaults.Serialize(sent));
    }
}

public class SessionActivityTests
{
    [Fact]
    public async Task SessionActivitiesFailWhenNoStoreConfigured()
    {
        var activities = new AgentActivities(new UnusedModel(), new UnusedMcp(), new FakeA2A([TaskStatus.Completed]), "orchestrator", TestData.Policy);
        var env = new ActivityEnvironment();
        await Assert.ThrowsAsync<SessionStoreNotConfiguredException>(() =>
            env.RunAsync(() => activities.LoadSessionAsync(new LoadSessionActivityInput("u1", "s1"))));
        await Assert.ThrowsAsync<SessionStoreNotConfiguredException>(() =>
            env.RunAsync(() => activities.AppendSessionAsync(new AppendSessionActivityInput("u1", "s1", 0, Guid.NewGuid(), []))));
    }

    [Fact]
    public async Task SessionActivitiesScopeKeysByAgentName()
    {
        var store = new InMemorySessionStore();
        var orchestrator = new AgentActivities(new UnusedModel(), new UnusedMcp(), new FakeA2A([TaskStatus.Completed]), "orchestrator", TestData.Policy, sessionStore: store);
        var specialist = new AgentActivities(new UnusedModel(), new UnusedMcp(), new FakeA2A([TaskStatus.Completed]), "specialist", TestData.Policy, sessionStore: store);
        var env = new ActivityEnvironment();
        var message = JsonDefaults.ToElement(new Dictionary<string, string> { ["role"] = "user", ["content"] = "x" });

        await env.RunAsync(() => orchestrator.AppendSessionAsync(new AppendSessionActivityInput("u1", "s1", 0, Guid.NewGuid(), [message])));

        Assert.Equal(1, (await env.RunAsync(() => orchestrator.LoadSessionAsync(new LoadSessionActivityInput("u1", "s1")))).Version);
        Assert.Equal(0, (await env.RunAsync(() => specialist.LoadSessionAsync(new LoadSessionActivityInput("u1", "s1")))).Version);
    }

    [Fact]
    public void SessionFailuresAreNonRetryable()
    {
        var types = AgentRunWorkflow.Retry.NonRetryableErrorTypes!;
        Assert.Contains(nameof(SessionConflictException), types);
        Assert.Contains(nameof(SessionStoreNotConfiguredException), types);
    }
}

public class SessionDependencyInjectionTests
{
    private sealed class CustomStore : ISessionStore
    {
        public Task<SessionSnapshot> LoadAsync(SessionKey key, int maxMessages, int maxBytes, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SessionSnapshot { Version = 0 });

        public Task<SessionAppendResult> AppendAsync(SessionAppendRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SessionAppendResult { NewVersion = 1, Deduplicated = false });
    }

    [Fact]
    public void AddInMemorySessionStoreRegistersStoreAndConfiguredOptions()
    {
        var services = new ServiceCollection();
        services.AddInMemorySessionStore();
        using var provider = services.BuildServiceProvider();
        Assert.IsType<InMemorySessionStore>(provider.GetRequiredService<ISessionStore>());
        Assert.Equal(40, provider.GetRequiredService<SessionStoreOptions>().MaxLoadedMessages);
        Assert.Same(provider.GetRequiredService<ISessionStore>(), provider.GetRequiredService<ISessionStore>());
    }

    [Fact]
    public void AddSessionStoreSwapsBackend()
    {
        var services = new ServiceCollection();
        services.AddInMemorySessionStore();
        services.AddSessionStore<CustomStore>();
        using var provider = services.BuildServiceProvider();
        Assert.IsType<CustomStore>(Assert.Single(provider.GetServices<ISessionStore>()));
        Assert.Single(provider.GetServices<SessionStoreOptions>());
    }
}

internal sealed class SessionModel(IReadOnlyList<ModelTurnResult> turns) : IModelClient
{
    public List<IReadOnlyList<JsonElement>> Seen { get; } = [];

    public Task<ModelTurnResult> CompleteAsync(ModelAlias modelAlias, IReadOnlyList<JsonElement> messages, IReadOnlyList<JsonElement>? tools = null, string? agentName = null, int? maxCompletionTokens = null, CancellationToken cancellationToken = default)
    {
        Seen.Add([.. messages]);
        return Task.FromResult(turns[Math.Min(Seen.Count - 1, turns.Count - 1)]);
    }
}

internal sealed class CountingSessionStore(ISessionStore inner) : ISessionStore
{
    public int Loads { get; private set; }

    public int Appends { get; private set; }

    public List<SessionAppendRequest> AppendRequests { get; } = [];

    public Task<SessionSnapshot> LoadAsync(SessionKey key, int maxMessages, int maxBytes, CancellationToken cancellationToken = default)
    {
        Loads++;
        return inner.LoadAsync(key, maxMessages, maxBytes, cancellationToken);
    }

    public Task<SessionAppendResult> AppendAsync(SessionAppendRequest request, CancellationToken cancellationToken = default)
    {
        Appends++;
        AppendRequests.Add(request);
        return inner.AppendAsync(request, cancellationToken);
    }
}

public class SessionWorkflowTests(TemporalFixture fixture) : IClassFixture<TemporalFixture>
{
    private readonly WorkflowEnvironment _env = fixture.Env;

    private static AgentTaskRequest SessionRequest(string? sessionId = "s1", string? userId = "u1") =>
        TestData.Request(Guid.NewGuid()) with { SessionId = sessionId, UserId = userId };

    private async Task<AgentTaskResult> RunAsync(AgentActivities activities, AgentTaskRequest request)
    {
        var queue = "q-" + Guid.NewGuid();
        using var worker = new TemporalWorker(_env.Client, new TemporalWorkerOptions(queue)
            .AddWorkflow<AgentRunWorkflow>()
            .AddAllActivities(activities));
        return await worker.ExecuteAsync(() => _env.Client.ExecuteWorkflowAsync(
            (AgentRunWorkflow wf) => wf.RunAsync(request),
            new WorkflowOptions(request.TaskId.ToString(), queue)));
    }

    private static AgentActivities Activities(IModelClient model, ISessionStore? store, string agent = "orchestrator") =>
        new(model, new UnusedMcp(), new FakeA2A([TaskStatus.Completed]), agent, TestData.Policy, sessionStore: store);

    private static string[] Roles(IReadOnlyList<JsonElement> messages) =>
        [.. messages.Select(m => m.GetProperty("role").GetString()!)];

    private static string[] Contents(IReadOnlyList<JsonElement> messages) =>
        [.. messages.Select(m => m.GetProperty("content").GetString()!)];

    [Fact]
    public async Task SecondTurnInSameSessionSeesPriorTurnAndAppendsItsOwn()
    {
        var store = new CountingSessionStore(new InMemorySessionStore());
        var first = new SessionModel([TestData.Final]);
        var firstRequest = SessionRequest();
        var firstResult = await RunAsync(Activities(first, store), firstRequest);
        Assert.Equal(TaskStatus.Completed, firstResult.Status);
        Assert.Equal(["user"], Roles(first.Seen[0]));

        var second = new SessionModel([TestData.Final with { Text = "again" }]);
        var secondRequest = SessionRequest() with { Input = TestData.Json("""{"q": "follow up"}""") };
        var secondResult = await RunAsync(Activities(second, store), secondRequest);

        Assert.Equal(TaskStatus.Completed, secondResult.Status);
        var seen = second.Seen[0];
        Assert.Equal(["user", "assistant", "user"], Roles(seen));
        Assert.Equal("""{"q":"hello"}""", seen[0].GetProperty("content").GetString());
        Assert.Equal("done", seen[1].GetProperty("content").GetString());
        Assert.Equal("""{"q":"follow up"}""", seen[2].GetProperty("content").GetString());

        var snapshot = await store.LoadAsync(new SessionKey("orchestrator", "u1", "s1"), 40, 64 * 1024);
        Assert.Equal(2, snapshot.Version);
        Assert.Equal(["user", "assistant", "user", "assistant"], Roles(snapshot.Messages));
        Assert.Equal([firstRequest.TaskId, secondRequest.TaskId], store.AppendRequests.Select(r => r.IdempotencyKey));
        Assert.Equal([0L, 1L], store.AppendRequests.Select(r => r.ExpectedVersion));
    }

    [Fact]
    public async Task SessionsDoNotLeakAcrossUsersOrAgents()
    {
        var store = new InMemorySessionStore();
        await RunAsync(Activities(new SessionModel([TestData.Final]), store), SessionRequest());

        var otherUser = new SessionModel([TestData.Final]);
        await RunAsync(Activities(otherUser, store), SessionRequest(userId: "u2"));
        Assert.Single(otherUser.Seen[0]);

        var otherAgent = new SessionModel([TestData.Final]);
        await RunAsync(Activities(otherAgent, store, "other-agent"), SessionRequest());
        Assert.Single(otherAgent.Seen[0]);
    }

    [Fact]
    public async Task StatelessTaskSkipsSessionActivitiesEvenWithoutStore()
    {
        var model = new SessionModel([TestData.ToolTurn, TestData.Final]);
        var result = await RunAsync(new AgentActivities(model, new RecordingMcp(), new FakeA2A([TaskStatus.Completed]), "orchestrator", TestData.Policy), TestData.Request(Guid.NewGuid()));
        Assert.Equal(TaskStatus.Completed, result.Status);
        Assert.Equal(2, model.Seen.Count);
    }

    [Fact]
    public async Task StatelessTaskWithStoreNeverTouchesIt()
    {
        var store = new CountingSessionStore(new InMemorySessionStore());
        var result = await RunAsync(Activities(new SessionModel([TestData.Final]), store), TestData.Request(Guid.NewGuid()));
        Assert.Equal(TaskStatus.Completed, result.Status);
        Assert.Equal((0, 0), (store.Loads, store.Appends));
    }

    [Theory]
    [InlineData("s1", null)]
    [InlineData(null, "u1")]
    [InlineData("bad id", "u1")]
    [InlineData("s1", "")]
    public async Task InvalidSessionPairFailsWithoutTouchingStore(string? sessionId, string? userId)
    {
        var store = new CountingSessionStore(new InMemorySessionStore());
        var model = new SessionModel([TestData.Final]);
        var result = await RunAsync(Activities(model, store), SessionRequest(sessionId, userId));
        Assert.Equal(TaskStatus.Failed, result.Status);
        Assert.Equal("invalid_session", result.Error!.Code);
        Assert.Empty(model.Seen);
        Assert.Equal((0, 0), (store.Loads, store.Appends));
    }

    [Fact]
    public async Task FailedRunDoesNotAppend()
    {
        var store = new CountingSessionStore(new InMemorySessionStore());
        var request = SessionRequest() with { Budget = new TaskBudget(10_000, 2) };
        var result = await RunAsync(Activities(new SessionModel([TestData.ToolTurn]), store), request);
        Assert.Equal(TaskStatus.Failed, result.Status);
        Assert.Equal(1, store.Loads);
        Assert.Equal(0, store.Appends);
    }

    [Fact]
    public async Task SessionTaskWithoutConfiguredStoreFails()
    {
        var result = await RunAsync(Activities(new SessionModel([TestData.Final]), null), SessionRequest());
        Assert.Equal(TaskStatus.Failed, result.Status);
        Assert.Equal("activity_failed", result.Error!.Code);
    }

    [Fact]
    public async Task AppendConflictFailsWithoutRetry()
    {
        var inner = new InMemorySessionStore();
        var conflicting = new ConflictOnAppendStore(inner);
        var result = await RunAsync(Activities(new SessionModel([TestData.Final]), conflicting), SessionRequest());
        Assert.Equal(TaskStatus.Failed, result.Status);
        Assert.Equal(1, conflicting.AppendAttempts);
    }

    private sealed class ConflictOnAppendStore(ISessionStore inner) : ISessionStore
    {
        public int AppendAttempts { get; private set; }

        public Task<SessionSnapshot> LoadAsync(SessionKey key, int maxMessages, int maxBytes, CancellationToken cancellationToken = default) =>
            inner.LoadAsync(key, maxMessages, maxBytes, cancellationToken);

        public async Task<SessionAppendResult> AppendAsync(SessionAppendRequest request, CancellationToken cancellationToken = default)
        {
            AppendAttempts++;
            await inner.AppendAsync(request with { IdempotencyKey = Guid.NewGuid() }, cancellationToken);
            return await inner.AppendAsync(request, cancellationToken);
        }
    }
}

internal sealed class RecordingMcp : IMcpToolClient
{
    public Task<ToolResult> CallToolAsync(string tool, JsonElement arguments, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ToolResult { Tool = tool, Content = [TestData.Json("""{"type": "text", "text": "42"}""")] });
}

public class SessionStoreReviewFixTests
{
    private static readonly SessionKey Key = new("orchestrator", "user-1", "session-1");

    private static JsonElement Msg(string content) =>
        JsonDefaults.ToElement(new Dictionary<string, string> { ["role"] = "user", ["content"] = content });

    private static SessionAppendRequest Append(SessionKey key, long expected, Guid? idempotencyKey = null, string content = "x") => new()
    {
        Key = key,
        ExpectedVersion = expected,
        IdempotencyKey = idempotencyKey ?? Guid.NewGuid(),
        Messages = [Msg(content)],
    };

    private static int EntryCount(InMemorySessionStore store)
    {
        var entries = typeof(InMemorySessionStore)
            .GetField("_entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(store)!;
        return (int)entries.GetType().GetProperty("Count")!.GetValue(entries)!;
    }

    [Fact]
    public async Task DeduplicatedRetryReturnsTheVersionItsOwnAppendCommitted()
    {
        var store = new InMemorySessionStore();
        var first = Guid.NewGuid();
        await store.AppendAsync(Append(Key, 0, first));
        await store.AppendAsync(Append(Key, 1));
        await store.AppendAsync(Append(Key, 2));

        var retry = await store.AppendAsync(Append(Key, 0, first));

        Assert.True(retry.Deduplicated);
        Assert.Equal(1, retry.NewVersion);
        Assert.Equal(3, (await store.LoadAsync(Key, 40, 64 * 1024)).Version);
    }

    [Fact]
    public async Task IdempotencyMapEvictsOldestKeysPastMaxStoredMessages()
    {
        var store = new InMemorySessionStore(new SessionStoreOptions { MaxStoredMessages = 2 });
        var keys = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        for (var i = 0; i < keys.Length; i++)
        {
            await store.AppendAsync(Append(Key, i, keys[i]));
        }

        var recent = await store.AppendAsync(Append(Key, 0, keys[1]));
        Assert.True(recent.Deduplicated);
        Assert.Equal(2, recent.NewVersion);
        Assert.True((await store.AppendAsync(Append(Key, 0, keys[2]))).Deduplicated);

        await Assert.ThrowsAsync<SessionConflictException>(() => store.AppendAsync(Append(Key, 0, keys[0])));
        Assert.Equal(3, (await store.LoadAsync(Key, 40, 64 * 1024)).Version);
    }

    [Fact]
    public async Task AppendSweepsAbandonedExpiredSessions()
    {
        var time = new ManualTimeProvider();
        var store = new InMemorySessionStore(new SessionStoreOptions { DefaultTtl = TimeSpan.FromMinutes(5) }, time);
        var abandoned = new SessionKey("orchestrator", "user-2", "abandoned");
        await store.AppendAsync(Append(abandoned, 0));
        await store.AppendAsync(Append(Key, 0));
        Assert.Equal(2, EntryCount(store));

        time.Advance(TimeSpan.FromMinutes(4));
        await store.AppendAsync(Append(Key, 1));
        Assert.Equal(2, EntryCount(store));

        time.Advance(TimeSpan.FromMinutes(1));
        await store.AppendAsync(Append(Key, 2));
        Assert.Equal(1, EntryCount(store));
        Assert.Equal(3, (await store.LoadAsync(Key, 40, 64 * 1024)).Version);
    }

    [Fact]
    public async Task ConcurrentLoadsAndAppendsAroundExpiryNeverLoseWrites()
    {
        for (var i = 0; i < 300; i++)
        {
            var time = new ManualTimeProvider();
            var store = new InMemorySessionStore(new SessionStoreOptions { DefaultTtl = TimeSpan.FromMinutes(1) }, time);
            await store.AppendAsync(Append(Key, 0, content: "old"));
            time.Advance(TimeSpan.FromMinutes(1));

            var loads = Enumerable.Range(0, 3).Select(_ => Task.Run(() => store.LoadAsync(Key, 40, 64 * 1024)));
            var append = Task.Run(() => store.AppendAsync(Append(Key, 0, content: "new")));
            var other = Task.Run(() => store.AppendAsync(Append(new SessionKey("orchestrator", "sweep", "s"), 0)));
            await Task.WhenAll([.. loads, append, other]);

            Assert.False((await append).Deduplicated);
            var snapshot = await store.LoadAsync(Key, 40, 64 * 1024);
            Assert.Equal(1, snapshot.Version);
            Assert.Equal("new", Assert.Single(snapshot.Messages).GetProperty("content").GetString());
        }
    }

    [Theory]
    [InlineData("alice\n")]
    [InlineData("alice\n\n")]
    [InlineData("\nalice")]
    public void TrailingOrLeadingNewlineIsRejected(string bad)
    {
        Assert.False(SessionIds.IsValid(bad));
        Assert.Throws<ArgumentException>(() => new SessionKey("orchestrator", bad, "s"));
        Assert.Throws<ArgumentException>(() => new SessionKey("orchestrator", "u", bad));
    }

    [Theory]
    [InlineData("alice\n", "u1")]
    [InlineData("s1", "alice\n")]
    public async Task TrailingNewlineSessionOrUserIdIsInvalidParams(string session, string user)
    {
        var backend = new FakeBackend();
        await using var host = await AgentHost.StartAsync(backend);
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonDefaults.Serialize(TestData.Request()))!.AsObject();
        node["session_id"] = session;
        node["user_id"] = user;
        var response = await host.RpcAsync("tasks/send", node);
        Assert.Equal(-32602, response.Body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, backend.Starts);
    }

    private sealed class OptionsStore(SessionStoreOptions options) : ISessionStore
    {
        public SessionStoreOptions Options { get; } = options;

        public Task<SessionSnapshot> LoadAsync(SessionKey key, int maxMessages, int maxBytes, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SessionSnapshot { Version = 0 });

        public Task<SessionAppendResult> AppendAsync(SessionAppendRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SessionAppendResult { NewVersion = 1, Deduplicated = false });
    }

    [Fact]
    public void ConfigureCallbackMutatesOptionsForBothRegistrations()
    {
        var services = new ServiceCollection();
        services.AddInMemorySessionStore(o =>
        {
            o.MaxLoadedMessages = 5;
            o.DefaultTtl = TimeSpan.FromMinutes(1);
        });
        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<SessionStoreOptions>();
            Assert.Equal(5, options.MaxLoadedMessages);
            Assert.Equal(TimeSpan.FromMinutes(1), options.DefaultTtl);
        }

        services = new ServiceCollection();
        services.AddSessionStore<OptionsStore>(o => o.MaxStoredMessages = 7);
        using (var provider = services.BuildServiceProvider())
        {
            Assert.Equal(7, provider.GetRequiredService<SessionStoreOptions>().MaxStoredMessages);
            Assert.Equal(7, Assert.IsType<OptionsStore>(provider.GetRequiredService<ISessionStore>()).Options.MaxStoredMessages);
        }
    }

    public static TheoryData<Action<SessionStoreOptions>> InvalidOptions =>
    [
        o => o.MaxLoadedMessages = 0,
        o => o.MaxLoadedBytes = -1,
        o => o.MaxStoredMessages = 0,
        o => o.DefaultTtl = TimeSpan.Zero,
        o => o.DefaultTtl = TimeSpan.FromSeconds(-1),
    ];

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void InvalidOptionsAreRejectedAtRegistrationAndConstruction(Action<SessionStoreOptions> invalid)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddInMemorySessionStore(invalid));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddSessionStore<OptionsStore>(invalid));
        var options = new SessionStoreOptions();
        invalid(options);
        Assert.Throws<ArgumentOutOfRangeException>(() => new InMemorySessionStore(options));
    }
}
