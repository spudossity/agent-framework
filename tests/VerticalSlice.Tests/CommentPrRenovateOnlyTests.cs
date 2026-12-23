extern alias McpGatewayHost;

using System.Net;
using McpGatewayHost::McpGateway;

namespace VerticalSlice.Tests;

public class CommentPrRenovateOnlyTests
{
    private static string Pull(string author, string headRef) =>
        "{\"number\":4,\"state\":\"open\",\"user\":{\"login\":\"" + author + "\"},\"head\":{\"ref\":\"" + headRef + "\"}}";

    private static StewardHarness Harness(string pullJson)
    {
        var h = new StewardHarness();
        h.Http.Respond = (seen, n) => StewardHarness.IsPull(seen) ? FakeUpstream.Json(HttpStatusCode.OK, pullJson)
            : seen.Method == HttpMethod.Post && seen.Url.EndsWith("/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.Created, "{\"id\":7,\"html_url\":\"u\"}")
            : h.Default(seen, n);
        return h;
    }

    private static int Posts(StewardHarness h) =>
        h.Http.Requests.Count(r => r.Method == HttpMethod.Post && r.Url.EndsWith("/comments", StringComparison.Ordinal));

    [Theory]
    [InlineData("spudossity-renovate[bot]", "custom-branch")]
    [InlineData("spudossity-renovate[bot]", "renovate/npm-foo")]
    public async Task RenovateAuthoredPrAcceptsComment(string author, string headRef)
    {
        using var h = Harness(Pull(author, headRef));
        var result = await h.Tools.CommentPr("spudossity/gitops", 4, "note");
        Assert.Null(result.Error);
        Assert.Equal(7, result.Id);
        Assert.Equal(1, Posts(h));
    }

    [Theory]
    [InlineData("alice", "renovate/npm-foo")]
    [InlineData("alice", "feature/x")]
    [InlineData("spudoss", "main")]
    [InlineData("app/renovate", "deps")]
    public async Task NonRenovatePrIsRefusedWithoutPosting(string author, string headRef)
    {
        using var h = Harness(Pull(author, headRef));
        var result = await h.Tools.CommentPr("spudossity/gitops", 4, "note");
        Assert.Equal("not_renovate_pr", result.Error);
        Assert.Null(result.Id);
        Assert.Equal(0, Posts(h));
    }
}
