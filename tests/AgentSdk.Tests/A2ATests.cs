using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentSdk.Tests;

internal sealed class AgentHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private AgentHost(WebApplication app)
    {
        _app = app;
        Client = app.GetTestClient();
    }

    public HttpClient Client { get; }

    public static async Task<AgentHost> StartAsync(ITaskBackend backend, Func<CancellationToken, Task<bool>>? ready = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.MapAgentA2A(TestData.Card, backend, ready);
        await app.StartAsync();
        return new AgentHost(app);
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> RpcRawAsync(string json)
    {
        var response = await Client.PostAsync("/a2a", new StringContent(json, Encoding.UTF8, "application/json"));
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        return (response.StatusCode, body);
    }

    public Task<(HttpStatusCode Status, JsonElement Body)> RpcAsync(object? method, object? parameters = null) =>
        RpcRawAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { } }));

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }
}

public class A2AServerTests
{
    [Fact]
    public async Task AgentCardAndProbes()
    {
        await using var host = await AgentHost.StartAsync(new FakeBackend());
        var card = await host.Client.GetAsync("/.well-known/agent-card.json");
        Assert.Equal(HttpStatusCode.OK, card.StatusCode);
        Assert.Equal(TestData.Card.Name, JsonDocument.Parse(await card.Content.ReadAsStringAsync()).RootElement.GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/readyz")).StatusCode);
    }

    [Fact]
    public async Task Readyz503WhenBackendDown()
    {
        await using var host = await AgentHost.StartAsync(new FakeBackend(), _ => Task.FromResult(false));
        var response = await host.Client.GetAsync("/readyz");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("not_ready", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SendIsIdempotentOnTaskId()
    {
        var backend = new FakeBackend();
        await using var host = await AgentHost.StartAsync(backend);
        var parameters = JsonDefaults.Deserialize<JsonElement>(JsonDefaults.ToElement(TestData.Request()));
        var first = await host.RpcAsync("tasks/send", parameters);
        var second = await host.RpcAsync("tasks/send", parameters);
        Assert.Equal(TestData.TaskId.ToString(), first.Body.GetProperty("result").GetProperty("task_id").GetString());
        Assert.Equal("running", first.Body.GetProperty("result").GetProperty("status").GetString());
        Assert.Equal("running", second.Body.GetProperty("result").GetProperty("status").GetString());
        Assert.Equal(1, backend.Starts);

        var got = await host.RpcAsync("tasks/get", new { task_id = TestData.TaskId });
        Assert.Equal("running", got.Body.GetProperty("result").GetProperty("status").GetString());

        var canceled = await host.RpcAsync("tasks/cancel", new { task_id = TestData.TaskId });
        Assert.Equal("canceled", canceled.Body.GetProperty("result").GetProperty("status").GetString());
        var again = await host.RpcAsync("tasks/get", new { task_id = TestData.TaskId });
        Assert.Equal("canceled", again.Body.GetProperty("result").GetProperty("status").GetString());
    }

    [Fact]
    public async Task UnknownTaskAndBadRequests()
    {
        await using var host = await AgentHost.StartAsync(new FakeBackend());
        var missing = Guid.NewGuid();
        Assert.Equal(-32001, (await host.RpcAsync("tasks/get", new { task_id = missing })).Body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32001, (await host.RpcAsync("tasks/cancel", new { task_id = missing })).Body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, (await host.RpcAsync("tasks/get", new { task_id = "nope" })).Body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, (await host.RpcAsync("tasks/send", new { task_id = "x" })).Body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32601, (await host.RpcAsync("tasks/subscribe")).Body.GetProperty("error").GetProperty("code").GetInt32());

        var bad = await host.RpcRawAsync("{");
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Equal(-32700, bad.Body.GetProperty("error").GetProperty("code").GetInt32());

        var notRpc = await host.RpcRawAsync("""{"id": 1, "method": "tasks/get"}""");
        Assert.Equal(HttpStatusCode.BadRequest, notRpc.Status);
        Assert.Equal(-32600, notRpc.Body.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task UnknownMethodCreatesNoSpan()
    {
        using var capture = new SpanCapture();
        await using var host = await AgentHost.StartAsync(new FakeBackend());
        foreach (var method in new object?[] { "tasks/subscribe", new string('x', 500), null, 7 })
        {
            var body = await host.RpcAsync(method);
            Assert.Equal(-32601, body.Body.GetProperty("error").GetProperty("code").GetInt32());
        }
        Assert.Empty(capture.Spans);
    }

    [Fact]
    public async Task KnownMethodCreatesNamedSpan()
    {
        using var capture = new SpanCapture();
        await using var host = await AgentHost.StartAsync(new FakeBackend());
        await host.RpcAsync("tasks/get", new { task_id = TestData.TaskId });
        Assert.Equal(["a2a tasks/get"], capture.Spans.Select(s => s.DisplayName));
    }

    [Fact]
    public async Task SendRejectsUnknownFields()
    {
        await using var host = await AgentHost.StartAsync(new FakeBackend());
        var response = await host.RpcAsync("tasks/send", new
        {
            task_id = TestData.TaskId,
            caller_agent = "orchestrator",
            skill_id = "answer",
            budget = new { max_tokens = 10, max_turns = 2 },
            agent_url = "http://evil",
        });
        Assert.Equal(-32602, response.Body.GetProperty("error").GetProperty("code").GetInt32());
    }
}

public class A2AClientTests
{
    [Fact]
    public async Task RoundTripSendGetCancel()
    {
        var backend = new FakeBackend();
        await using var host = await AgentHost.StartAsync(backend);
        var client = new A2AClient(host.Client);
        var url = new Uri("http://localhost");

        Assert.Equal("specialist", (await client.GetCardAsync(url)).Name);
        var sent = await client.SendTaskAsync(url, TestData.Request());
        Assert.Equal(TestData.TaskId, sent.TaskId);
        Assert.Equal(TaskStatus.Running, sent.Status);
        await client.SendTaskAsync(url, TestData.Request());
        Assert.Equal(1, backend.Starts);
        Assert.Equal(TaskStatus.Running, (await client.GetTaskAsync(url, TestData.TaskId)).Status);
        Assert.Equal(TaskStatus.Canceled, (await client.CancelTaskAsync(url, TestData.TaskId)).Status);
    }

    [Fact]
    public async Task ClientPropagatesTraceparentHeaderAndBody()
    {
        await using var host = await AgentHost.StartAsync(new FakeBackend());
        var spy = new SpyHandler(host.Client);
        var client = new A2AClient(new HttpClient(spy));
        var url = new Uri("http://localhost");
        string traceId;
        using (new Activity("parent").Start())
        {
            await client.GetCardAsync(url);
            await client.SendTaskAsync(url, TestData.Request());
            traceId = Activity.Current!.TraceId.ToHexString();
        }

        Assert.Equal(2, spy.Seen.Count);
        Assert.All(spy.Seen, s => Assert.Equal(traceId, s.Traceparent!.Split('-')[1]));
        var body = JsonDocument.Parse(spy.Seen[1].Body).RootElement;
        Assert.Equal(traceId, body.GetProperty("params").GetProperty("traceparent").GetString()!.Split('-')[1]);
    }

    [Fact]
    public async Task ClientRaisesOnJsonRpcError()
    {
        await using var host = await AgentHost.StartAsync(new FakeBackend());
        var client = new A2AClient(host.Client);
        var error = await Assert.ThrowsAsync<A2AException>(() => client.GetTaskAsync(new Uri("http://localhost"), Guid.NewGuid()));
        Assert.Equal(-32001, error.Code);
    }

    [Theory]
    [InlineData(-32700, "Parse error")]
    [InlineData(-32600, "Invalid Request")]
    public async Task Http400JsonRpcErrorRaisesA2AException(int code, string message)
    {
        var body = $$$"""{"jsonrpc":"2.0","id":null,"error":{"code":{{{code}}},"message":"{{{message}}}"}}""";
        var handler = new StubHandler(_ => Http.JsonResponse(body, HttpStatusCode.BadRequest));
        var client = new A2AClient(Http.Client(handler));

        var error = await Assert.ThrowsAsync<A2AException>(() => client.GetTaskAsync(new Uri("http://localhost"), TestData.TaskId));

        Assert.Equal(code, error.Code);
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public async Task NonJsonRpcHttpErrorRaisesHttpRequestException()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("bad gateway"),
        });
        var client = new A2AClient(Http.Client(handler));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetTaskAsync(new Uri("http://localhost"), TestData.TaskId));

        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
    }

    private sealed class SpyHandler(HttpClient inner) : HttpMessageHandler
    {
        public List<(string? Traceparent, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Seen.Add((request.Headers.TryGetValues("traceparent", out var values) ? values.First() : null, body));
            using var forwarded = new HttpRequestMessage(request.Method, request.RequestUri);
            if (request.Content is not null)
            {
                forwarded.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }
            foreach (var header in request.Headers)
            {
                forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            return await inner.SendAsync(forwarded, cancellationToken);
        }
    }
}
