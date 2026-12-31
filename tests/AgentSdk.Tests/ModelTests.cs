using System.Net;
using System.Text.Json;
using AgentSdk.Contracts;
using AgentSdk.Model;

namespace AgentSdk.Tests;

public class ModelTests
{
    private static (FoundryModelClient Client, StubHandler Handler) Make(
        Func<HttpRequestMessage, HttpResponseMessage> respond, ModelConfig? config = null)
    {
        var handler = new StubHandler(respond);
        return (new FoundryModelClient(config ?? TestData.Config, Http.Client(handler)), handler);
    }

    [Theory]
    [InlineData(ModelAlias.Fast, "gpt-fast")]
    [InlineData(ModelAlias.Reasoning, "gpt-reason")]
    [InlineData(ModelAlias.Cheap, "gpt-mini")]
    public async Task AliasResolvesAndSendsApiKey(ModelAlias alias, string deployment)
    {
        var (client, handler) = Make(_ => Http.JsonResponse(TestData.Completion()));
        var result = await client.CompleteAsync(alias, [TestData.Json("""{"role":"user","content":"x"}""")]);

        var (request, body) = handler.Seen[0];
        Assert.Equal("https://foundry.example/openai/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("secret", request.Headers.GetValues("api-key").Single());
        Assert.Equal(deployment, JsonDocument.Parse(body).RootElement.GetProperty("model").GetString());
        Assert.Equal((12, 7), (result.InputTokens, result.OutputTokens));
        Assert.True(result.IsFinal);
        Assert.Equal("""{"text":"hi"}""", result.Output!.Value.GetRawText());
    }

    [Fact]
    public async Task BearerAuthAndApiVersion()
    {
        var config = TestData.Config with { AuthMode = AuthMode.Bearer, ApiVersion = "2024-05-01" };
        var (client, handler) = Make(_ => Http.JsonResponse(TestData.Completion()), config);
        await client.CompleteAsync(ModelAlias.Fast, []);
        var request = handler.Seen[0].Request;
        Assert.Equal("Bearer secret", request.Headers.Authorization!.ToString());
        Assert.False(request.Headers.Contains("api-key"));
        Assert.Equal("?api-version=2024-05-01", request.RequestUri!.Query);
    }

    [Fact]
    public async Task UnconfiguredAliasFailsBeforeHttp()
    {
        var config = TestData.Config with { Deployments = new Dictionary<ModelAlias, string> { [ModelAlias.Fast] = "gpt-fast" } };
        var (client, handler) = Make(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError), config);
        await Assert.ThrowsAsync<UnknownModelAliasException>(() => client.CompleteAsync(ModelAlias.Cheap, []));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task MaxCompletionTokensSentOnlyWhenGiven()
    {
        var (client, handler) = Make(_ => Http.JsonResponse(TestData.Completion()));
        await client.CompleteAsync(ModelAlias.Fast, [], maxCompletionTokens: 123);
        await client.CompleteAsync(ModelAlias.Fast, []);
        Assert.Equal(123, JsonDocument.Parse(handler.Seen[0].Body).RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(JsonDocument.Parse(handler.Seen[1].Body).RootElement.TryGetProperty("max_completion_tokens", out _));
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    public async Task ErrorStatusMapsToRetryClass(int status, bool retryable)
    {
        var (client, _) = Make(_ => new HttpResponseMessage((HttpStatusCode)status));
        var error = await Assert.ThrowsAnyAsync<ModelException>(() => client.CompleteAsync(ModelAlias.Fast, []));
        Assert.Equal(retryable ? typeof(ModelRetryableException) : typeof(ModelNonRetryableException), error.GetType());
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(retryable, error.Retryable);
    }

    [Fact]
    public async Task ToolCallsParsedWithGenAiSpanAttributes()
    {
        using var capture = new SpanCapture();
        var calls = new[] { TestData.RawCall("1", "search/query", """{"q": "a"}""") };
        var (client, _) = Make(_ => Http.JsonResponse(TestData.Completion("", calls)));
        var result = await client.CompleteAsync(ModelAlias.Reasoning, [], agentName: "orchestrator");

        Assert.False(result.IsFinal);
        Assert.Equal("search/query", result.ToolCalls[0].Tool);
        Assert.Equal("""{"q": "a"}""", result.ToolCalls[0].Arguments.GetRawText());

        var span = Assert.Single(capture.Spans, s => s.DisplayName == "chat");
        Assert.Equal("az.ai.inference", span.GetTagItem("gen_ai.system"));
        Assert.Equal("gpt-reason", span.GetTagItem("gen_ai.request.model"));
        Assert.Equal(12, span.GetTagItem("gen_ai.usage.input_tokens"));
        Assert.Equal(7, span.GetTagItem("gen_ai.usage.output_tokens"));
        Assert.Equal("orchestrator", span.GetTagItem("agent.name"));
    }

    [Fact]
    public async Task CallerHttpClientTimeoutIsNotMutated()
    {
        var http = Http.Client(new StubHandler(_ => Http.JsonResponse(TestData.Completion())));
        var before = http.Timeout;
        var client = new FoundryModelClient(TestData.Config with { Timeout = TimeSpan.FromSeconds(5) }, http);
        Assert.Equal(before, http.Timeout);

        await client.CompleteAsync(ModelAlias.Fast, []);

        Assert.Equal(before, http.Timeout);
        Assert.NotEqual(TimeSpan.FromSeconds(5), http.Timeout);
    }

    [Fact]
    public async Task ConfigTimeoutAppliesPerCall()
    {
        var handler = new HangingHandler();
        var http = Http.Client(handler);
        var client = new FoundryModelClient(TestData.Config with { Timeout = TimeSpan.FromMilliseconds(100) }, http);

        await Assert.ThrowsAsync<TimeoutException>(() => client.CompleteAsync(ModelAlias.Fast, []));

        Assert.True(handler.Canceled);
        Assert.Equal(TimeSpan.FromSeconds(100), http.Timeout);
    }

    [Fact]
    public async Task CallerCancellationIsNotReportedAsTimeout()
    {
        var http = Http.Client(new HangingHandler());
        var client = new FoundryModelClient(TestData.Config with { Timeout = TimeSpan.FromSeconds(30) }, http);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CompleteAsync(ModelAlias.Fast, [], cancellationToken: cts.Token));
    }

    [Theory]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":null}""")]
    [InlineData("""{"usage":{}}""")]
    public async Task MissingChoicesRaisesModelException(string payload)
    {
        var (client, _) = Make(_ => Http.JsonResponse(payload));
        var error = await Assert.ThrowsAsync<ModelNonRetryableException>(() => client.CompleteAsync(ModelAlias.Fast, []));
        Assert.Contains("no choices", error.Message);
    }

    [Fact]
    public void ParseCompletionKeepsCallIds()
    {
        var payload = TestData.Completion("", [
            TestData.RawCall("call_a", "search/query", """{"q": "a"}"""),
            TestData.RawCall("call_b", "delegate_agent", $$"""{"peer": "specialist", "request": {{TestData.ChildRequest()}}}"""),
        ]);
        var result = FoundryModelClient.ParseCompletion(TestData.Json(payload));
        Assert.Equal("call_a", result.ToolCalls[0].CallId);
        Assert.Equal("call_b", result.Delegations[0].CallId);
        Assert.Equal("specialist", result.Delegations[0].Peer);
    }

    [Fact]
    public void DelegationRejectsModelSuppliedUrl()
    {
        var payload = TestData.Completion("", [
            TestData.RawCall("call_b", "delegate_agent", $$"""{"agent_url": "http://evil", "request": {{TestData.ChildRequest()}}}"""),
        ]);
        Assert.Throws<JsonException>(() => FoundryModelClient.ParseCompletion(TestData.Json(payload)));
    }
}

internal sealed class HangingHandler : HttpMessageHandler
{
    public bool Canceled { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Canceled = true;
            throw;
        }
        return new HttpResponseMessage(HttpStatusCode.OK);
    }
}
