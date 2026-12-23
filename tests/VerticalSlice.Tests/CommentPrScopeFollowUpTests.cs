extern alias McpGatewayHost;

using System.Net;
using McpGatewayHost::McpGateway;

namespace VerticalSlice.Tests;

public class CommentPrScopeFollowUpTests
{
    private static string Pull(string state) =>
        "{\"number\":4,\"state\":\"" + state + "\",\"user\":{\"login\":\"spudossity-renovate[bot]\"},\"head\":{\"ref\":\"renovate/foo\"}}";

    private static int Posts(StewardHarness h) =>
        h.Http.Requests.Count(r => r.Method == HttpMethod.Post && r.Url.EndsWith("/comments", StringComparison.Ordinal));

    [Theory]
    [InlineData("closed")]
    [InlineData("")]
    public async Task CommentPrRefusesPullRequestThatIsNotOpenWithoutPosting(string state)
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => StewardHarness.IsPull(seen) ? FakeUpstream.Json(HttpStatusCode.OK, Pull(state))
            : seen.Url.EndsWith("/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.Created, "{\"id\":7,\"html_url\":\"u\"}")
            : h.Default(seen, n);

        var result = await h.Tools.CommentPr("spudossity/gitops", 4, "note");

        Assert.Equal("not_open", result.Error);
        Assert.Null(result.Id);
        Assert.Equal(0, Posts(h));
    }

    [Fact]
    public async Task CommentPrPostsOnOpenPullRequest()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => StewardHarness.IsPull(seen) ? FakeUpstream.Json(HttpStatusCode.OK, Pull("open"))
            : seen.Url.EndsWith("/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.Created, "{\"id\":7,\"html_url\":\"u\"}")
            : h.Default(seen, n);

        var result = await h.Tools.CommentPr("spudossity/gitops", 4, "note");

        Assert.Null(result.Error);
        Assert.Equal(1, Posts(h));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("196498888x")]
    [InlineData("12 34")]
    [InlineData("-1")]
    public async Task NonNumericInstallationIdIsTreatedAsUnconfigured(string installationId)
    {
        using var missing = new StewardUpstream(TimeProvider.System, new FakeUpstream(), "6360557", null, StewardHarness.PrivateKey);
        using var invalid = new StewardUpstream(TimeProvider.System, new FakeUpstream(), "6360557", installationId, StewardHarness.PrivateKey);
        var missingTools = new GitHubTools(missing);
        var invalidTools = new GitHubTools(invalid);

        Assert.False(invalid.Configured);
        Assert.Equal((await missingTools.ListRenovatePrs()).Error, (await invalidTools.ListRenovatePrs()).Error);
        Assert.Equal("github app not configured", (await invalidTools.ListRenovatePrs()).Error);
        Assert.Equal("github app not configured", (await invalidTools.GetPr("spudossity/gitops", 1)).Error);
        Assert.Equal("github app not configured", (await invalidTools.GetFile("spudossity/gitops", "a")).Error);
        Assert.Equal("github app not configured", (await invalidTools.CommentPr("spudossity/gitops", 1, "note")).Error);
        Assert.Equal("github app not configured", (await invalidTools.OsvQuery("npm", "a", "1")).Error);
    }

    [Fact]
    public async Task NumericInstallationIdStaysConfigured()
    {
        using var upstream = new StewardUpstream(TimeProvider.System, new FakeUpstream(), "6360557", " 196498888 ", StewardHarness.PrivateKey);
        Assert.True(upstream.Configured);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task CommentPrReportsUpstreamStatusOn5xxWithoutRetrying(HttpStatusCode status)
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Method == HttpMethod.Post && seen.Url.EndsWith("/comments", StringComparison.Ordinal)
            ? FakeUpstream.Json(status, "{}")
            : h.Default(seen, n);

        var result = await h.Tools.CommentPr("spudossity/gitops", 4, "note");

        Assert.Equal("upstream status " + (int)status, result.Error);
        Assert.Equal(1, Posts(h));
    }
}
