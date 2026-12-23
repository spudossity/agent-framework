using System.Net;
using System.Text;

namespace VerticalSlice.Tests;

public class ToolPolicyBypassRegressionTests
{
    private const string Denied = "system:serviceaccount:other-dev:specialist";
    private const string ListTools = """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""";

    private static HttpRequestMessage Rpc(byte[] body, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new ByteArrayContent(body) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static byte[] Utf8(string body) => Encoding.UTF8.GetBytes(body);

    private static byte[] WithBom(string body) => [0xEF, 0xBB, 0xBF, .. Utf8(body)];

    private static string Call(string name) =>
        "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":{\"url\":\"https://example.invalid/\"}}}";

    private static GatewayFixture Fixture()
    {
        var fixture = new GatewayFixture();
        fixture.Reviewer.Tokens["good"] = GatewayFixture.Specialist;
        fixture.Reviewer.Tokens["denied"] = Denied;
        return fixture;
    }

    private static bool ExecutedToolCall(string response) =>
        response.Contains("\"result\"", StringComparison.Ordinal) && response.Contains("content", StringComparison.Ordinal);

    [Theory]
    [InlineData("{not json")]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"http_get",}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"tools/call"} trailing""")]
    [InlineData("")]
    public async Task MalformedBodyIsRejectedWith400(string body)
    {
        using var fixture = Fixture();
        var response = await fixture.Client.SendAsync(Rpc(Utf8(body), "good"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("good", ListTools)]
    [InlineData("good", """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"http_get","arguments":{"url":"https://example.invalid/"}}}""")]
    [InlineData("denied", """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"http_get","arguments":{"url":"https://example.invalid/"}}}""")]
    public async Task BomPrefixedBodyIsRejectedWith400(string token, string body)
    {
        using var fixture = Fixture();
        var response = await fixture.Client.SendAsync(Rpc(WithBom(body), token));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(ExecutedToolCall(await response.Content.ReadAsStringAsync()));
    }

    public static TheoryData<string> DifferentialBodies =>
    [
        Call("http_get"),
        Call("http_get").Replace("\"method\":\"tools/call\"", "\"method\":\"tools/list\",\"method\":\"tools/call\""),
        Call("http_get").Replace("\"name\":\"http_get\"", "\"name\":\"http_post\",\"name\":\"http_get\""),
        Call("http_get").Replace("\"params\":{", "\"params\":{\"name\":\"http_post\"},\"params\":{"),
        Call("http_get").Replace("tools/call", "tools\\/call"),
        Call("http_get").Replace("\"name\"", "\"na\\u006de\""),
        "[" + Call("http_get") + "]",
    ];

    [Theory]
    [MemberData(nameof(DifferentialBodies))]
    public async Task DeniedCallerNeverExecutesToolThroughAlternateBodies(string body)
    {
        using var fixture = Fixture();
        var response = await fixture.Client.SendAsync(Rpc(Utf8(body), "denied"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.False(ExecutedToolCall(text), $"{(int)response.StatusCode} {text}");
    }

    [Theory]
    [MemberData(nameof(DifferentialBodies))]
    public async Task DeniedCallerNeverExecutesToolThroughBomPrefixedAlternateBodies(string body)
    {
        using var fixture = Fixture();
        var response = await fixture.Client.SendAsync(Rpc(WithBom(body), "denied"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(ExecutedToolCall(text), $"{(int)response.StatusCode} {text}");
    }

    [Fact]
    public async Task AllowedCallerCanListAndCallAllowedTool()
    {
        using var fixture = Fixture();
        var client = fixture.Client;

        var list = await client.SendAsync(Rpc(Utf8(ListTools), "good"));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains("\"http_get\"", await list.Content.ReadAsStringAsync());

        var call = await client.SendAsync(Rpc(Utf8(Call("http_get")), "good"));
        var text = await call.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, call.StatusCode);
        Assert.True(ExecutedToolCall(text), text);
        Assert.DoesNotContain("not allowed", text);
    }
}
