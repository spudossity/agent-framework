extern alias McpGatewayHost;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McpGatewayHost::McpGateway;
using McpGatewayHost::McpGateway.Security;

namespace VerticalSlice.Tests;

internal sealed record UpstreamSeen(HttpMethod Method, string Url, string? Authorization, string? Body);

internal sealed class FakeUpstream : HttpMessageHandler
{
    public List<UpstreamSeen> Requests { get; } = [];

    public Func<UpstreamSeen, int, HttpResponseMessage> Respond { get; set; } = (_, _) => Json(HttpStatusCode.NotFound, "{}");

    public int Mints => Requests.Count(r => r.Url.Contains("/access_tokens", StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var seen = new UpstreamSeen(request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.Parameter, body);
        Requests.Add(seen);
        return Respond(seen, Requests.Count);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json, string? link = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (link is not null)
        {
            response.Headers.TryAddWithoutValidation("Link", link);
        }
        return response;
    }
}

internal sealed class StewardHarness : IDisposable
{
    public const string Token1 = "ghs_installation_token_one_secret";
    public const string Token2 = "ghs_installation_token_two_secret";
    public static readonly string PrivateKey = RSA.Create(2048).ExportRSAPrivateKeyPem();

    public FakeUpstream Http { get; } = new();

    public ManualTime Time { get; } = new();

    public StewardUpstream Upstream { get; }

    public GitHubTools Tools { get; }

    public int TokenSerial { get; set; }

    public StewardHarness(bool configured = true)
    {
        Upstream = new StewardUpstream(Time, Http, configured ? "6360557" : null, configured ? "196498888" : null, configured ? PrivateKey : null);
        Tools = new GitHubTools(Upstream);
        Http.Respond = Default;
    }

    public HashSet<string> Installed { get; } = new(StringComparer.Ordinal) { "spudossity/gitops", "spudossity/agent-framework" };

    public HttpResponseMessage Default(UpstreamSeen seen, int _)
    {
        if (seen.Url.Contains("/access_tokens", StringComparison.Ordinal))
        {
            TokenSerial++;
            var token = TokenSerial == 1 ? Token1 : Token2;
            var expires = Time.GetUtcNow().AddHours(1).ToString("O");
            return FakeUpstream.Json(HttpStatusCode.Created, "{\"token\":\"" + token + "\",\"expires_at\":\"" + expires + "\"}");
        }
        if (IsPull(seen))
        {
            return FakeUpstream.Json(HttpStatusCode.OK, RenovatePull);
        }
        if (seen.Url.Contains("/installation/repositories", StringComparison.Ordinal))
        {
            return FakeUpstream.Json(HttpStatusCode.OK, "{\"repositories\":[" + string.Join(',', Installed.Select(r => "{\"full_name\":\"" + r + "\"}")) + "]}");
        }
        return FakeUpstream.Json(HttpStatusCode.NotFound, "{}");
    }

    public const string RenovatePull = "{\"number\":1,\"state\":\"open\",\"user\":{\"login\":\"spudossity-renovate[bot]\"},\"head\":{\"ref\":\"renovate/foo\"}}";

    public static bool IsPull(UpstreamSeen seen) =>
        seen.Method == HttpMethod.Get && System.Text.RegularExpressions.Regex.IsMatch(seen.Url, @"/repos/[^/]+/[^/]+/pulls/[0-9]+$");

    public void Dispose() => Upstream.Dispose();
}
