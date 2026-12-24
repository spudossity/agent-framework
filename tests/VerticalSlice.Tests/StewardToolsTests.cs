extern alias McpGatewayHost;

using System.Net;
using System.Text;
using System.Text.Json;
using McpGatewayHost::McpGateway;

namespace VerticalSlice.Tests;

public class StewardToolsTests
{
    private static string Pull(int number, string author, string headRef) =>
        "{\"number\":" + number + ",\"title\":\"bump " + number + "\",\"draft\":false,\"updated_at\":\"2026-12-23T10:00:00Z\",\"user\":{\"login\":\"" + author + "\"},\"head\":{\"sha\":\"sha" + number + "\",\"ref\":\"" + headRef + "\"},\"base\":{\"ref\":\"main\"}}";

    private static HttpResponseMessage Pulls(string url, string gitops, string framework) =>
        FakeUpstream.Json(HttpStatusCode.OK, url.Contains("/gitops/", StringComparison.Ordinal) ? gitops : framework);

    [Fact]
    public async Task ListRenovatePrsFiltersByAuthorAndSorts()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.Contains("/pulls?", StringComparison.Ordinal)
            ? Pulls(seen.Url,
                "[" + Pull(7, "someone", "feature/x") + "," + Pull(5, "spudossity-renovate[bot]", "custom") + "," + Pull(3, "other", "renovate/npm-foo") + "]",
                "[" + Pull(2, "app/renovate", "deps") + "," + Pull(1, "spudossity-renovate[bot]", "renovate/bar") + "]")
            : h.Default(seen, n);

        var result = await h.Tools.ListRenovatePrs();

        Assert.Null(result.Error);
        Assert.False(result.Truncated);
        Assert.Equal([("spudossity/agent-framework", 1), ("spudossity/gitops", 5)], result.Pulls.Select(p => (p.Repo, p.Number)));
        Assert.Equal("sha5", result.Pulls[1].HeadSha);
        Assert.All(h.Http.Requests.Where(r => r.Url.Contains("/pulls?", StringComparison.Ordinal)), r => Assert.Contains("per_page=100", r.Url));
    }

    [Fact]
    public async Task ListRenovatePrsWithRepoOnlyListsThatRepo()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.Contains("/pulls?", StringComparison.Ordinal)
            ? FakeUpstream.Json(HttpStatusCode.OK, "[" + Pull(3, "spudossity-renovate[bot]", "renovate/npm-foo") + "," + Pull(4, "other", "renovate/other") + "]", "<https://api.github.com/x?page=2>; rel=\"next\"")
            : h.Default(seen, n);

        var result = await h.Tools.ListRenovatePrs("spudossity/gitops");

        Assert.Single(result.Pulls);
        Assert.True(result.Truncated);
        Assert.Single(h.Http.Requests, r => r.Url.Contains("/pulls?", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("spudossity/infra", "repo_not_in_installation")]
    [InlineData("spudossity", "invalid repo")]
    [InlineData("spudossity/gitops/extra", "invalid repo")]
    [InlineData("spudossity/git ops", "invalid repo")]
    public async Task RepoOutsideInstallationOrMalformedIsRejectedWithoutRepoCall(string repo, string error)
    {
        using var h = new StewardHarness();

        var list = await h.Tools.ListRenovatePrs(repo);
        var get = await h.Tools.GetPr(repo, 1);
        var file = await h.Tools.GetFile(repo, "mirror/images.yaml");
        var comment = await h.Tools.CommentPr(repo, 1, "note");

        Assert.Equal(error, list.Error);
        Assert.Equal(error, get.Error);
        Assert.Null(get.Pull);
        Assert.Equal(error, file.Error);
        Assert.Equal(error, comment.Error);
        Assert.DoesNotContain(h.Http.Requests, r => r.Url.Contains("/repos/", StringComparison.Ordinal));
        Assert.DoesNotContain(h.Http.Requests, r => r.Method == HttpMethod.Post && r.Url.Contains("/comments", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallationRepoListIsCachedForFiveMinutes()
    {
        using var h = new StewardHarness();
        await h.Tools.GetPr("spudossity/infra", 1);
        await h.Tools.GetPr("spudossity/infra", 1);
        Assert.Equal(1, h.Http.Requests.Count(r => r.Url.Contains("/installation/repositories", StringComparison.Ordinal)));

        h.Time.Advance(TimeSpan.FromMinutes(6));
        await h.Tools.GetPr("spudossity/infra", 1);
        Assert.Equal(2, h.Http.Requests.Count(r => r.Url.Contains("/installation/repositories", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task GetPrReturnsDetailFilesAndIssueComments()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) =>
        {
            if (seen.Url.EndsWith("/pulls/12", StringComparison.Ordinal))
            {
                return FakeUpstream.Json(HttpStatusCode.OK, "{\"number\":12,\"title\":\"chore(deps)\",\"body\":\"b\",\"state\":\"open\",\"draft\":true,\"updated_at\":\"2026-12-23T10:00:00Z\",\"user\":{\"login\":\"spudossity-renovate[bot]\"},\"head\":{\"sha\":\"abc\",\"ref\":\"renovate/x\"},\"base\":{\"ref\":\"main\"},\"labels\":[{\"name\":\"dependencies\"}]}");
            }
            if (seen.Url.Contains("/pulls/12/files", StringComparison.Ordinal))
            {
                return FakeUpstream.Json(HttpStatusCode.OK, "[{\"filename\":\"mirror/images.yaml\",\"status\":\"modified\",\"additions\":2,\"deletions\":2,\"patch\":\"@@ -1 +1 @@\"},{\"filename\":\"logo.png\",\"status\":\"modified\",\"additions\":0,\"deletions\":0}]");
            }
            if (seen.Url.Contains("/issues/12/comments", StringComparison.Ordinal))
            {
                return FakeUpstream.Json(HttpStatusCode.OK, "[{\"id\":99,\"user\":{\"login\":\"spudossity-dependency-steward[bot]\"},\"body\":\"<!-- dependency-steward:v1 head=abc -->\",\"created_at\":\"2026-12-23T10:05:00Z\"}]", "<u>; rel=\"next\"");
            }
            return h.Default(seen, n);
        };

        var result = await h.Tools.GetPr("spudossity/gitops", 12);

        Assert.Null(result.Error);
        Assert.Equal("abc", result.Pull!.HeadSha);
        Assert.True(result.Pull.Draft);
        Assert.Equal(["dependencies"], result.Pull.Labels);
        Assert.Equal(2, result.Files.Count);
        Assert.Equal("@@ -1 +1 @@", result.Files[0].Patch);
        Assert.Null(result.Files[1].Patch);
        Assert.False(result.Files[1].PatchTruncated);
        Assert.Equal(99, Assert.Single(result.Comments).Id);
        Assert.False(result.FilesTruncated);
        Assert.True(result.CommentsTruncated);
    }

    [Fact]
    public async Task GetPrCapsEachPatchAt8KiBAndAllPatchesAt64KiB()
    {
        using var h = new StewardHarness();
        var big = new string('a', 10 * 1024);
        var files = string.Join(',', Enumerable.Range(0, 10).Select(i => "{\"filename\":\"f" + i + "\",\"status\":\"modified\",\"additions\":1,\"deletions\":1,\"patch\":\"" + big + "\"}"));
        h.Http.Respond = (seen, n) =>
            seen.Url.EndsWith("/pulls/1", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, Pull(1, "x", "y"))
            : seen.Url.Contains("/files", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, "[" + files + "]")
            : seen.Url.Contains("/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, "[]")
            : h.Default(seen, n);

        var result = await h.Tools.GetPr("spudossity/gitops", 1);

        Assert.Equal(10, result.Files.Count);
        Assert.All(result.Files, f => Assert.True(f.PatchTruncated));
        Assert.All(result.Files.Take(8), f => Assert.Equal(8 * 1024, Encoding.UTF8.GetByteCount(f.Patch!)));
        Assert.All(result.Files.Skip(8), f => Assert.Null(f.Patch));
        Assert.Equal(64 * 1024, result.Files.Sum(f => f.Patch is null ? 0 : Encoding.UTF8.GetByteCount(f.Patch)));
    }

    [Fact]
    public async Task GetPrMaps404ToNotFoundAndOtherStatusToUpstreamStatus()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.Contains("/pulls/", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.NotFound, "{}") : h.Default(seen, n);
        Assert.Equal("not_found", (await h.Tools.GetPr("spudossity/gitops", 404)).Error);

        h.Http.Respond = (seen, n) => seen.Url.Contains("/pulls/", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.Forbidden, "{}") : h.Default(seen, n);
        Assert.Equal("upstream status 403", (await h.Tools.GetPr("spudossity/gitops", 1)).Error);
    }

    private static string Contents(byte[] bytes, string encoding = "base64") =>
        "{\"type\":\"file\",\"size\":" + bytes.Length + ",\"encoding\":\"" + encoding + "\",\"content\":\"" + Convert.ToBase64String(bytes) + "\"}";

    [Fact]
    public async Task GetFileDecodesTextAndResolvesDefaultBranch()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) =>
            seen.Url.Contains("/contents/", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, Contents(Encoding.UTF8.GetBytes("images: []\n")))
            : seen.Url.EndsWith("/repos/spudossity/gitops", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, "{\"default_branch\":\"main\"}")
            : h.Default(seen, n);

        var result = await h.Tools.GetFile("spudossity/gitops", "mirror/images.yaml");

        Assert.Null(result.Error);
        Assert.Equal("images: []\n", result.Content);
        Assert.Equal("main", result.Ref);
        Assert.False(result.Truncated);
        Assert.Contains(h.Http.Requests, r => r.Url.Contains("/contents/mirror/images.yaml?ref=main", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetFileCapsAt64KiBOnCharacterBoundary()
    {
        using var h = new StewardHarness();
        var text = new string('a', 64 * 1024 - 1) + "€€";
        h.Http.Respond = (seen, n) => seen.Url.Contains("/contents/", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, Contents(Encoding.UTF8.GetBytes(text))) : h.Default(seen, n);

        var result = await h.Tools.GetFile("spudossity/gitops", "big.txt", "v1");

        Assert.True(result.Truncated);
        Assert.Equal(64 * 1024 - 1, Encoding.UTF8.GetByteCount(result.Content));
        Assert.Equal("v1", result.Ref);
        Assert.DoesNotContain(h.Http.Requests, r => r.Url.EndsWith("/repos/spudossity/gitops", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0xff, 0xfe })]
    [InlineData(new byte[] { 0x61, 0x00, 0x62 })]
    public async Task GetFileRejectsBinary(byte[] bytes)
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.Contains("/contents/", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, Contents(bytes)) : h.Default(seen, n);
        var result = await h.Tools.GetFile("spudossity/gitops", "logo.png", "main");
        Assert.Equal("binary file", result.Error);
        Assert.Equal("", result.Content);
    }

    [Fact]
    public async Task GetFileReportsDirectoryAndLargeFile()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.Contains("/contents/", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, "[{\"name\":\"a\"}]") : h.Default(seen, n);
        Assert.Equal("path is a directory", (await h.Tools.GetFile("spudossity/gitops", "mirror", "main")).Error);

        h.Http.Respond = (seen, n) => seen.Url.Contains("/contents/", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, "{\"type\":\"file\",\"size\":2000000,\"encoding\":\"none\",\"content\":\"\"}") : h.Default(seen, n);
        Assert.Equal("file too large", (await h.Tools.GetFile("spudossity/gitops", "huge.txt", "main")).Error);
    }

    [Fact]
    public async Task OsvQueryMapsVulnerabilities()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url == "https://api.osv.dev/v1/query"
            ? FakeUpstream.Json(HttpStatusCode.OK, "{\"vulns\":[{\"id\":\"GHSA-1\",\"aliases\":[\"CVE-2026-1\"],\"summary\":\"bad\",\"database_specific\":{\"severity\":\"HIGH\"},\"affected\":[{\"ranges\":[{\"events\":[{\"introduced\":\"0\"},{\"fixed\":\"1.2.3\"}]}]}]},{\"id\":\"OSV-2\"}]}")
            : h.Default(seen, n);

        var result = await h.Tools.OsvQuery("npm", "left-pad", "1.0.0");

        Assert.Null(result.Error);
        Assert.Equal(2, result.Vulns.Count);
        Assert.Equal("HIGH", result.Vulns[0].Severity);
        Assert.Equal(["1.2.3"], result.Vulns[0].FixedIn);
        Assert.Equal(["CVE-2026-1"], result.Vulns[0].Aliases);
        Assert.Null(result.Vulns[1].Severity);
        var request = Assert.Single(h.Http.Requests);
        Assert.Null(request.Authorization);
        Assert.Contains("\"ecosystem\":\"npm\"", request.Body);
    }

    [Theory]
    [InlineData("", "a", "1")]
    [InlineData("npm", " ", "1")]
    [InlineData("npm", "a", "")]
    public async Task OsvQueryRejectsEmptyInputsWithoutCalling(string ecosystem, string name, string version)
    {
        using var h = new StewardHarness();
        var result = await h.Tools.OsvQuery(ecosystem, name, version);
        Assert.Equal("invalid query", result.Error);
        Assert.Empty(h.Http.Requests);
    }

    [Fact]
    public async Task CommentPrPostsOnceAndReturnsIdAndUrl()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => StewardHarness.IsPull(seen) ? FakeUpstream.Json(HttpStatusCode.OK, StewardHarness.RenovatePull) : seen.Method == HttpMethod.Post && seen.Url.EndsWith("/issues/4/comments", StringComparison.Ordinal)
            ? FakeUpstream.Json(HttpStatusCode.Created, "{\"id\":555,\"html_url\":\"https://github.com/spudossity/gitops/pull/4#issuecomment-555\"}")
            : h.Default(seen, n);

        var result = await h.Tools.CommentPr("spudossity/gitops", 4, "<!-- dependency-steward:v1 head=abc -->\nnote");

        Assert.Null(result.Error);
        Assert.Equal(555, result.Id);
        Assert.EndsWith("issuecomment-555", result.HtmlUrl);
        var post = Assert.Single(h.Http.Requests, r => r.Method == HttpMethod.Post && r.Url.Contains("/comments", StringComparison.Ordinal));
        Assert.Equal("https://api.github.com/repos/spudossity/gitops/issues/4/comments", post.Url);
        Assert.Equal(StewardHarness.Token1, post.Authorization);
    }

    [Fact]
    public async Task CommentPrRejectsEmptyAndOver16KiBBodiesWithoutPosting()
    {
        using var h = new StewardHarness();
        var empty = await h.Tools.CommentPr("spudossity/gitops", 4, "");
        var over = await h.Tools.CommentPr("spudossity/gitops", 4, new string('a', 16384) + "b");
        var multibyte = await h.Tools.CommentPr("spudossity/gitops", 4, new string('€', 5462));

        Assert.Equal("comment body is empty", empty.Error);
        Assert.Equal("comment body exceeds 16384 bytes", over.Error);
        Assert.Equal("comment body exceeds 16384 bytes", multibyte.Error);
        Assert.DoesNotContain(h.Http.Requests, r => r.Url.Contains("/comments", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CommentPrAcceptsExactly16KiB()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => StewardHarness.IsPull(seen) ? FakeUpstream.Json(HttpStatusCode.OK, StewardHarness.RenovatePull) : seen.Url.EndsWith("/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.Created, "{\"id\":1,\"html_url\":\"u\"}") : h.Default(seen, n);
        Assert.Null((await h.Tools.CommentPr("spudossity/gitops", 4, new string('a', 16384))).Error);
    }

    [Fact]
    public async Task CommentPrNeverRetries()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => StewardHarness.IsPull(seen) ? FakeUpstream.Json(HttpStatusCode.OK, StewardHarness.RenovatePull) : seen.Url.EndsWith("/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.BadGateway, "{}") : h.Default(seen, n);
        var result = await h.Tools.CommentPr("spudossity/gitops", 4, "note");
        Assert.Equal("upstream status 502", result.Error);
        Assert.Equal(1, h.Http.Requests.Count(r => r.Url.EndsWith("/comments", StringComparison.Ordinal)));

        h.Http.Respond = (seen, n) => StewardHarness.IsPull(seen) ? FakeUpstream.Json(HttpStatusCode.OK, StewardHarness.RenovatePull) : seen.Url.EndsWith("/comments", StringComparison.Ordinal) ? throw new HttpRequestException("boom") : h.Default(seen, n);
        result = await h.Tools.CommentPr("spudossity/gitops", 4, "note");
        Assert.Equal("upstream request failed", result.Error);
        Assert.Equal(2, h.Http.Requests.Count(r => r.Url.EndsWith("/comments", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ReadsRetryTwiceOnTransientFailures()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url == "https://api.osv.dev/v1/query" ? FakeUpstream.Json(HttpStatusCode.ServiceUnavailable, "{}") : h.Default(seen, n);
        Assert.Equal("upstream status 503", (await h.Tools.OsvQuery("npm", "a", "1")).Error);
        Assert.Equal(3, h.Http.Requests.Count);

        using var h2 = new StewardHarness();
        h2.Http.Respond = (seen, n) => seen.Url == "https://api.osv.dev/v1/query" ? throw new HttpRequestException("down") : h2.Default(seen, n);
        Assert.Equal("upstream request failed", (await h2.Tools.OsvQuery("npm", "a", "1")).Error);
        Assert.Equal(3, h2.Http.Requests.Count);
    }

    [Fact]
    public async Task UpstreamTimeoutBecomesRequestFailed()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => throw new OperationCanceledException();
        var result = await h.Tools.OsvQuery("npm", "a", "1");
        Assert.Equal("upstream request failed", result.Error);
    }

    [Fact]
    public async Task InstallationTokenIsMintedOnceAndReusedUntilFiveMinutesBeforeExpiry()
    {
        using var h = new StewardHarness();
        await h.Tools.ListRenovatePrs("spudossity/gitops");
        await h.Tools.ListRenovatePrs("spudossity/gitops");
        Assert.Equal(1, h.Http.Mints);

        h.Time.Advance(TimeSpan.FromMinutes(54));
        await h.Tools.ListRenovatePrs("spudossity/gitops");
        Assert.Equal(1, h.Http.Mints);

        h.Time.Advance(TimeSpan.FromMinutes(2));
        await h.Tools.ListRenovatePrs("spudossity/gitops");
        Assert.Equal(2, h.Http.Mints);

        var mint = h.Http.Requests.First(r => r.Url.Contains("/access_tokens", StringComparison.Ordinal));
        Assert.Equal("https://api.github.com/app/installations/196498888/access_tokens", mint.Url);
        Assert.Equal(3, mint.Authorization!.Split('.').Length);
    }

    [Fact]
    public async Task CachedTokenRejectedWith401IsRefreshedOnce()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.Contains("/pulls/", StringComparison.Ordinal) && seen.Authorization == StewardHarness.Token1
            ? FakeUpstream.Json(HttpStatusCode.Unauthorized, "{}")
            : seen.Url.EndsWith("/pulls/1", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, Pull(1, "x", "y"))
            : seen.Url.Contains("/files", StringComparison.Ordinal) || seen.Url.Contains("/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, "[]")
            : h.Default(seen, n);

        var result = await h.Tools.GetPr("spudossity/gitops", 1);

        Assert.Null(result.Error);
        Assert.Equal(2, h.Http.Mints);
    }

    [Fact]
    public async Task InstallationTokenNeverAppearsInResults()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.EndsWith("/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.Created, "{\"id\":1,\"html_url\":\"u\"}") : h.Default(seen, n);
        var results = new[]
        {
            JsonSerializer.Serialize(await h.Tools.ListRenovatePrs()),
            JsonSerializer.Serialize(await h.Tools.GetPr("spudossity/gitops", 1)),
            JsonSerializer.Serialize(await h.Tools.GetFile("spudossity/gitops", "a", "main")),
            JsonSerializer.Serialize(await h.Tools.CommentPr("spudossity/gitops", 1, "note")),
            JsonSerializer.Serialize(await h.Tools.OsvQuery("npm", "a", "1")),
        };
        Assert.All(results, r =>
        {
            Assert.DoesNotContain(StewardHarness.Token1, r);
            Assert.DoesNotContain("PRIVATE KEY", r);
        });
    }

    [Fact]
    public async Task UnconfiguredAppReturnsNotConfiguredAndHttpGetIsUnaffected()
    {
        using var h = new StewardHarness(configured: false);
        Assert.Equal("github app not configured", (await h.Tools.ListRenovatePrs()).Error);
        Assert.Equal("github app not configured", (await h.Tools.GetPr("spudossity/gitops", 1)).Error);
        Assert.Equal("github app not configured", (await h.Tools.GetFile("spudossity/gitops", "a")).Error);
        Assert.Equal("github app not configured", (await h.Tools.CommentPr("spudossity/gitops", 1, "n")).Error);
        Assert.Equal("github app not configured", (await h.Tools.OsvQuery("npm", "a", "1")).Error);
        Assert.Empty(h.Http.Requests);
    }

    [Fact]
    public async Task EveryRequestGoesToGitHubOrOsvOnly()
    {
        using var h = new StewardHarness();
        await h.Tools.ListRenovatePrs();
        await h.Tools.GetPr("spudossity/gitops", 1);
        await h.Tools.GetFile("spudossity/gitops", "a");
        await h.Tools.CommentPr("spudossity/gitops", 1, "n");
        await h.Tools.OsvQuery("npm", "a", "1");
        Assert.All(h.Http.Requests, r => Assert.True(r.Url.StartsWith("https://api.github.com/", StringComparison.Ordinal) || r.Url.StartsWith("https://api.osv.dev/", StringComparison.Ordinal), r.Url));
    }

    private const int Cap = 2 * 1024 * 1024;

    private static string Padded(int bytes, string json)
    {
        var body = json.Replace("@", new string('a', bytes - Encoding.UTF8.GetByteCount(json) + 1), StringComparison.Ordinal);
        Assert.Equal(bytes, Encoding.UTF8.GetByteCount(body));
        return body;
    }

    private static HttpResponseMessage Oversized(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(Padded(Cap + 1, json), Encoding.UTF8, "application/json") };

    [Fact]
    public async Task OversizedGitHubResponseIsRejectedCleanly()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.Contains("/pulls?", StringComparison.Ordinal) ? Oversized("[" + Pull(5, "spudossity-renovate[bot]", "renovate/x")[..^1] + ",\"body\":\"@\"}]") : h.Default(seen, n);
        var list = await h.Tools.ListRenovatePrs("spudossity/gitops");
        Assert.Equal("upstream request failed", list.Error);
        Assert.Empty(list.Pulls);

        h.Http.Respond = (seen, n) => seen.Url.Contains("/contents/", StringComparison.Ordinal) ? Oversized("{\"size\":1,\"encoding\":\"base64\",\"content\":\"YQ==\",\"pad\":\"@\"}") : h.Default(seen, n);
        Assert.Equal("upstream request failed", (await h.Tools.GetFile("spudossity/gitops", "a.txt", "main")).Error);
    }

    [Fact]
    public async Task OversizedOsvResponseIsRejectedCleanly()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url == "https://api.osv.dev/v1/query" ? Oversized("{\"pad\":\"@\",\"vulns\":[]}") : h.Default(seen, n);
        var result = await h.Tools.OsvQuery("npm", "a", "1");
        Assert.Equal("upstream request failed", result.Error);
        Assert.Empty(result.Vulns);
    }

    [Fact]
    public async Task OversizedPrFileListReturnsErrorWithoutPartialFiles()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.Contains("/pulls/12/files", StringComparison.Ordinal) ? Oversized("[{\"filename\":\"a.txt\",\"status\":\"modified\",\"additions\":1,\"deletions\":0,\"patch\":\"@\"}]")
            : seen.Url.EndsWith("/pulls/12", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, "{\"number\":12,\"title\":\"chore(deps)\",\"body\":\"b\",\"state\":\"open\",\"draft\":false,\"updated_at\":\"2026-12-23T10:00:00Z\",\"user\":{\"login\":\"spudossity-renovate[bot]\"},\"head\":{\"sha\":\"abc\",\"ref\":\"renovate/x\"},\"base\":{\"ref\":\"main\"}}")
            : h.Default(seen, n);
        var result = await h.Tools.GetPr("spudossity/gitops", 12);
        Assert.Contains(h.Http.Requests, r => r.Url.Contains("/pulls/12/files", StringComparison.Ordinal));
        Assert.Equal("upstream request failed", result.Error);
        Assert.Null(result.Pull);
        Assert.Empty(result.Files);
    }

    [Theory]
    [InlineData(Cap - 1)]
    [InlineData(Cap)]
    public async Task ResponseAtOrUnderTheCapIsAccepted(int bytes)
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url == "https://api.osv.dev/v1/query" ? FakeUpstream.Json(HttpStatusCode.OK, Padded(bytes, "{\"pad\":\"@\",\"vulns\":[]}")) : h.Default(seen, n);
        Assert.Null((await h.Tools.OsvQuery("npm", "a", "1")).Error);

        var files = Padded(bytes, "[{\"filename\":\"a.txt\",\"status\":\"modified\",\"additions\":1,\"deletions\":0,\"patch\":\"@\"}]");
        h.Http.Respond = (seen, n) => seen.Url.Contains("/pulls/12/files", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, files)
            : seen.Url.EndsWith("/pulls/12", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, "{\"number\":12,\"title\":\"chore(deps)\",\"body\":\"b\",\"state\":\"open\",\"draft\":false,\"updated_at\":\"2026-12-23T10:00:00Z\",\"user\":{\"login\":\"spudossity-renovate[bot]\"},\"head\":{\"sha\":\"abc\",\"ref\":\"renovate/x\"},\"base\":{\"ref\":\"main\"}}")
            : seen.Url.Contains("/issues/12/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.OK, "[]")
            : h.Default(seen, n);
        var pr = await h.Tools.GetPr("spudossity/gitops", 12);
        Assert.Null(pr.Error);
        Assert.Equal("a.txt", Assert.Single(pr.Files).Filename);
    }

    [Fact]
    public async Task NullInstallationTokenFailsCleanly()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.Contains("/access_tokens", StringComparison.Ordinal)
            ? FakeUpstream.Json(HttpStatusCode.Created, "{\"token\":null,\"expires_at\":\"2026-01-01T01:00:00Z\"}")
            : h.Default(seen, n);
        Assert.Equal("upstream request failed", (await h.Tools.ListRenovatePrs("spudossity/gitops")).Error);
        Assert.Equal("upstream request failed", (await h.Tools.GetPr("spudossity/gitops", 1)).Error);
        Assert.Equal("upstream request failed", (await h.Tools.CommentPr("spudossity/gitops", 1, "note")).Error);
        Assert.DoesNotContain(h.Http.Requests, r => r.Url.Contains("/repos/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    public async Task UnexpectedJsonShapesFailCleanly(string payload)
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.Contains("/repos/", StringComparison.Ordinal) || seen.Url.Contains("/installation/repositories", StringComparison.Ordinal)
            ? FakeUpstream.Json(HttpStatusCode.OK, payload)
            : h.Default(seen, n);
        Assert.Equal("upstream request failed", (await h.Tools.ListRenovatePrs()).Error);
        Assert.Equal("upstream request failed", (await h.Tools.ListRenovatePrs("spudossity/gitops")).Error);
        Assert.Equal("upstream request failed", (await h.Tools.GetPr("spudossity/gitops", 1)).Error);
        Assert.Equal("upstream request failed", (await h.Tools.GetFile("spudossity/gitops", "a.txt", "main")).Error);
        Assert.Equal("upstream request failed", (await h.Tools.GetFile("spudossity/gitops", "a.txt")).Error);

        h.Http.Respond = (seen, n) => seen.Url == "https://api.osv.dev/v1/query" ? FakeUpstream.Json(HttpStatusCode.OK, payload) : h.Default(seen, n);
        Assert.Equal("upstream request failed", (await h.Tools.OsvQuery("npm", "a", "1")).Error);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("\n\t")]
    public async Task WhitespaceOnlyCommentBodyAndRefAreRejected(string blank)
    {
        using var h = new StewardHarness();
        var comment = await h.Tools.CommentPr("spudossity/gitops", 4, blank);
        Assert.Equal("comment body is empty", comment.Error);
        var file = await h.Tools.GetFile("spudossity/gitops", "a.txt", blank);
        Assert.Equal("invalid ref", file.Error);
        Assert.DoesNotContain(h.Http.Requests, r => r.Url.Contains("/repos/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CommentPrChecksTheNumberIsAPullRequestBeforePosting()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.EndsWith("/comments", StringComparison.Ordinal)
            ? FakeUpstream.Json(HttpStatusCode.Created, "{\"id\":7,\"html_url\":\"u\"}")
            : h.Default(seen, n);
        var ok = await h.Tools.CommentPr("spudossity/gitops", 4, "note");
        Assert.Null(ok.Error);
        Assert.Equal(7, ok.Id);
        var repoCalls = h.Http.Requests.Where(r => r.Url.Contains("/repos/", StringComparison.Ordinal)).Select(r => r.Method + " " + r.Url).ToList();
        Assert.Equal(["GET https://api.github.com/repos/spudossity/gitops/pulls/4", "POST https://api.github.com/repos/spudossity/gitops/issues/4/comments"], repoCalls);

        h.Http.Respond = (seen, n) => StewardHarness.IsPull(seen) ? FakeUpstream.Json(HttpStatusCode.NotFound, "{}")
            : seen.Url.EndsWith("/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.Created, "{\"id\":8,\"html_url\":\"u\"}")
            : h.Default(seen, n);
        var refused = await h.Tools.CommentPr("spudossity/gitops", 9, "note");
        Assert.Equal("not_found", refused.Error);
        Assert.Null(refused.Id);
        Assert.Equal(1, h.Http.Requests.Count(r => r.Method == HttpMethod.Post && r.Url.EndsWith("/comments", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task CommentPr401EvictsTheCachedToken()
    {
        using var h = new StewardHarness();
        h.Http.Respond = (seen, n) => seen.Url.EndsWith("/comments", StringComparison.Ordinal) && seen.Authorization == StewardHarness.Token1
            ? FakeUpstream.Json(HttpStatusCode.Unauthorized, "{}")
            : seen.Url.EndsWith("/comments", StringComparison.Ordinal) ? FakeUpstream.Json(HttpStatusCode.Created, "{\"id\":1,\"html_url\":\"u\"}")
            : h.Default(seen, n);

        var denied = await h.Tools.CommentPr("spudossity/gitops", 4, "note");
        Assert.Equal("upstream status 401", denied.Error);
        Assert.Equal(1, h.Http.Requests.Count(r => r.Method == HttpMethod.Post && r.Url.EndsWith("/comments", StringComparison.Ordinal)));
        Assert.Equal(1, h.Http.Mints);

        var next = await h.Tools.CommentPr("spudossity/gitops", 4, "note");
        Assert.Null(next.Error);
        Assert.Equal(2, h.Http.Mints);
        Assert.Equal(StewardHarness.Token2, h.Http.Requests.Last(r => r.Url.EndsWith("/comments", StringComparison.Ordinal)).Authorization);
    }
}
