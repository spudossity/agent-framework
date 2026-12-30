using System.Globalization;
using System.Text.Json;
using AgentSdk.Contracts;
using ModelContextProtocol;

namespace AgentSdk.Tests;

public class StewardToolContractsTests
{
    private static readonly DateTimeOffset Time = DateTimeOffset.Parse("2026-12-30T12:00:00+00:00", CultureInfo.InvariantCulture);

    private static readonly JsonSerializerOptions StewardOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var serializer in new[] { "mcp", "steward" })
        {
            foreach (var name in new[]
            {
                "PullSummary",
                "ListRenovatePrsResult",
                "PullDetail",
                "PullFile",
                "PullComment",
                "GetPrResult",
                "GetFileResult",
                "OsvVuln",
                "OsvQueryResult",
                "CommentPrResult",
                "ListRenovatePrsError",
                "GetPrError",
                "CommentPrError",
                "NullOptionalFields",
                "NullOsvSeverity",
                "GetFileError",
                "OsvQueryError",
            })
            {
                data.Add(serializer, name);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesFixedJson(string serializer, string name)
    {
        var options = Options(serializer);
        switch (name)
        {
            case "PullSummary":
                Check<PullSummary>(options, """{"repo":"spudossity/gitops","number":12,"title":"Update package","head_sha":"abc123","head_ref":"renovate/package","author":"renovate[bot]","draft":true,"updated_at":"2026-12-30T12:00:00+00:00"}""", actual =>
                {
                    Assert.Equal("spudossity/gitops", actual.Repo);
                    Assert.Equal(12, actual.Number);
                    Assert.Equal("Update package", actual.Title);
                    Assert.Equal("abc123", actual.HeadSha);
                    Assert.Equal("renovate/package", actual.HeadRef);
                    Assert.Equal("renovate[bot]", actual.Author);
                    Assert.True(actual.Draft);
                    Assert.Equal(Time, actual.UpdatedAt);
                });
                break;
            case "ListRenovatePrsResult":
                Check<ListRenovatePrsResult>(options, """{"pulls":[{"repo":"spudossity/gitops","number":12,"title":"Update package","head_sha":"abc123","head_ref":"renovate/package","author":"renovate[bot]","draft":true,"updated_at":"2026-12-30T12:00:00+00:00"}],"truncated":false,"error":null}""", actual =>
                {
                    var pull = Assert.Single(actual.Pulls);
                    Assert.Equal("spudossity/gitops", pull.Repo);
                    Assert.Equal(12, pull.Number);
                    Assert.Equal("Update package", pull.Title);
                    Assert.Equal("abc123", pull.HeadSha);
                    Assert.Equal("renovate/package", pull.HeadRef);
                    Assert.Equal("renovate[bot]", pull.Author);
                    Assert.True(pull.Draft);
                    Assert.Equal(Time, pull.UpdatedAt);
                    Assert.False(actual.Truncated);
                    Assert.Null(actual.Error);
                });
                break;
            case "PullDetail":
                Check<PullDetail>(options, """{"repo":"spudossity/gitops","number":12,"title":"Update package","body":"Release notes","state":"open","draft":true,"head_sha":"abc123","head_ref":"renovate/package","base_ref":"main","author":"renovate[bot]","labels":["dependencies","nuget"],"updated_at":"2026-12-30T12:00:00+00:00"}""", actual =>
                {
                    Assert.Equal("spudossity/gitops", actual.Repo);
                    Assert.Equal(12, actual.Number);
                    Assert.Equal("Update package", actual.Title);
                    Assert.Equal("Release notes", actual.Body);
                    Assert.Equal("open", actual.State);
                    Assert.True(actual.Draft);
                    Assert.Equal("abc123", actual.HeadSha);
                    Assert.Equal("renovate/package", actual.HeadRef);
                    Assert.Equal("main", actual.BaseRef);
                    Assert.Equal("renovate[bot]", actual.Author);
                    Assert.Equal(["dependencies", "nuget"], actual.Labels);
                    Assert.Equal(Time, actual.UpdatedAt);
                });
                break;
            case "PullFile":
                Check<PullFile>(options, """{"filename":"Directory.Packages.props","status":"modified","additions":3,"deletions":2,"patch":"@@ -1,2 -1,2 @@","patch_truncated":true}""", actual =>
                {
                    Assert.Equal("Directory.Packages.props", actual.Filename);
                    Assert.Equal("modified", actual.Status);
                    Assert.Equal(3, actual.Additions);
                    Assert.Equal(2, actual.Deletions);
                    Assert.Equal("@@ -1,2 -1,2 @@", actual.Patch);
                    Assert.True(actual.PatchTruncated);
                });
                break;
            case "PullComment":
                Check<PullComment>(options, """{"id":5000000001,"author":"reviewer","body":"Looks good","created_at":"2026-12-30T12:00:00+00:00"}""", actual =>
                {
                    Assert.Equal(5000000001L, actual.Id);
                    Assert.Equal("reviewer", actual.Author);
                    Assert.Equal("Looks good", actual.Body);
                    Assert.Equal(Time, actual.CreatedAt);
                });
                break;
            case "GetPrResult":
                Check<GetPrResult>(options, """{"pull":{"repo":"spudossity/gitops","number":12,"title":"Update package","body":"Release notes","state":"open","draft":true,"head_sha":"abc123","head_ref":"renovate/package","base_ref":"main","author":"renovate[bot]","labels":["dependencies","nuget"],"updated_at":"2026-12-30T12:00:00+00:00"},"files":[{"filename":"Directory.Packages.props","status":"modified","additions":3,"deletions":2,"patch":"@@ -1,2 -1,2 @@","patch_truncated":true}],"comments":[{"id":5000000001,"author":"reviewer","body":"Looks good","created_at":"2026-12-30T12:00:00+00:00"}],"files_truncated":false,"comments_truncated":false,"error":null}""", actual =>
                {
                    var pull = actual.Pull;
                    Assert.NotNull(pull);
                    Assert.Equal("spudossity/gitops", pull.Repo);
                    Assert.Equal(12, pull.Number);
                    Assert.Equal("Update package", pull.Title);
                    Assert.Equal("Release notes", pull.Body);
                    Assert.Equal("open", pull.State);
                    Assert.True(pull.Draft);
                    Assert.Equal("abc123", pull.HeadSha);
                    Assert.Equal("renovate/package", pull.HeadRef);
                    Assert.Equal("main", pull.BaseRef);
                    Assert.Equal("renovate[bot]", pull.Author);
                    Assert.Equal(["dependencies", "nuget"], pull.Labels);
                    Assert.Equal(Time, pull.UpdatedAt);
                    var file = Assert.Single(actual.Files);
                    Assert.Equal("Directory.Packages.props", file.Filename);
                    Assert.Equal("modified", file.Status);
                    Assert.Equal(3, file.Additions);
                    Assert.Equal(2, file.Deletions);
                    Assert.Equal("@@ -1,2 -1,2 @@", file.Patch);
                    Assert.True(file.PatchTruncated);
                    var comment = Assert.Single(actual.Comments);
                    Assert.Equal(5000000001L, comment.Id);
                    Assert.Equal("reviewer", comment.Author);
                    Assert.Equal("Looks good", comment.Body);
                    Assert.Equal(Time, comment.CreatedAt);
                    Assert.False(actual.FilesTruncated);
                    Assert.False(actual.CommentsTruncated);
                    Assert.Null(actual.Error);
                });
                break;
            case "GetFileResult":
                Check<GetFileResult>(options, """{"repo":"spudossity/gitops","path":"mirror/images.yaml","ref":"main","size":10,"content":"images: []","truncated":false,"error":null}""", actual =>
                {
                    Assert.Equal("spudossity/gitops", actual.Repo);
                    Assert.Equal("mirror/images.yaml", actual.Path);
                    Assert.Equal("main", actual.Ref);
                    Assert.Equal(10, actual.Size);
                    Assert.Equal("images: []", actual.Content);
                    Assert.False(actual.Truncated);
                    Assert.Null(actual.Error);
                });
                break;
            case "OsvVuln":
                Check<OsvVuln>(options, """{"id":"GHSA-1234","aliases":["CVE-2026-1234"],"summary":"Package vulnerability","severity":"HIGH","fixed_in":["1.2.3"]}""", actual =>
                {
                    Assert.Equal("GHSA-1234", actual.Id);
                    Assert.Equal(["CVE-2026-1234"], actual.Aliases);
                    Assert.Equal("Package vulnerability", actual.Summary);
                    Assert.Equal("HIGH", actual.Severity);
                    Assert.Equal(["1.2.3"], actual.FixedIn);
                });
                break;
            case "OsvQueryResult":
                Check<OsvQueryResult>(options, """{"vulns":[{"id":"GHSA-1234","aliases":["CVE-2026-1234"],"summary":"Package vulnerability","severity":"HIGH","fixed_in":["1.2.3"]}],"error":null}""", actual =>
                {
                    var vuln = Assert.Single(actual.Vulns);
                    Assert.Equal("GHSA-1234", vuln.Id);
                    Assert.Equal(["CVE-2026-1234"], vuln.Aliases);
                    Assert.Equal("Package vulnerability", vuln.Summary);
                    Assert.Equal("HIGH", vuln.Severity);
                    Assert.Equal(["1.2.3"], vuln.FixedIn);
                    Assert.Null(actual.Error);
                });
                break;
            case "CommentPrResult":
                Check<CommentPrResult>(options, """{"id":5000000001,"html_url":"https://github.com/spudossity/gitops/pull/12#issuecomment-1","error":null}""", actual =>
                {
                    Assert.Equal(5000000001L, actual.Id);
                    Assert.Equal("https://github.com/spudossity/gitops/pull/12#issuecomment-1", actual.HtmlUrl);
                    Assert.Null(actual.Error);
                });
                break;
            case "ListRenovatePrsError":
                Check<ListRenovatePrsResult>(options, """{"pulls":[],"truncated":false,"error":"upstream failed"}""", actual =>
                {
                    Assert.Empty(actual.Pulls);
                    Assert.False(actual.Truncated);
                    Assert.Equal("upstream failed", actual.Error);
                });
                break;
            case "GetPrError":
                Check<GetPrResult>(options, """{"pull":null,"files":[],"comments":[],"files_truncated":false,"comments_truncated":false,"error":"upstream failed"}""", actual =>
                {
                    Assert.Null(actual.Pull);
                    Assert.Empty(actual.Files);
                    Assert.Empty(actual.Comments);
                    Assert.False(actual.FilesTruncated);
                    Assert.False(actual.CommentsTruncated);
                    Assert.Equal("upstream failed", actual.Error);
                });
                break;
            case "CommentPrError":
                Check<CommentPrResult>(options, """{"id":null,"html_url":null,"error":"upstream failed"}""", actual =>
                {
                    Assert.Null(actual.Id);
                    Assert.Null(actual.HtmlUrl);
                    Assert.Equal("upstream failed", actual.Error);
                });
                break;
            case "NullOptionalFields":
                Check<GetPrResult>(options, """{"pull":{"repo":"spudossity/gitops","number":12,"title":"Update package","body":"Release notes","state":"open","draft":true,"head_sha":"abc123","head_ref":"renovate/package","base_ref":"main","author":"renovate[bot]","labels":["dependencies","nuget"],"updated_at":"2026-12-30T12:00:00+00:00"},"files":[{"filename":"Directory.Packages.props","status":"modified","additions":3,"deletions":2,"patch":null,"patch_truncated":false}],"comments":[],"files_truncated":false,"comments_truncated":false,"error":null}""", actual =>
                {
                    Assert.NotNull(actual.Pull);
                    var file = Assert.Single(actual.Files);
                    Assert.Null(file.Patch);
                    Assert.False(file.PatchTruncated);
                    Assert.Empty(actual.Comments);
                    Assert.Null(actual.Error);
                });
                break;
            case "NullOsvSeverity":
                Check<OsvVuln>(options, """{"id":"GHSA-1234","aliases":["CVE-2026-1234"],"summary":"Package vulnerability","severity":null,"fixed_in":["1.2.3"]}""", actual =>
                {
                    Assert.Equal("GHSA-1234", actual.Id);
                    Assert.Equal(["CVE-2026-1234"], actual.Aliases);
                    Assert.Equal("Package vulnerability", actual.Summary);
                    Assert.Equal(["1.2.3"], actual.FixedIn);
                    Assert.Null(actual.Severity);
                });
                break;
            case "GetFileError":
                Check<GetFileResult>(options, """{"repo":"spudossity/gitops","path":"mirror/images.yaml","ref":"main","size":0,"content":"","truncated":false,"error":"upstream failed"}""", actual =>
                {
                    Assert.Equal("spudossity/gitops", actual.Repo);
                    Assert.Equal("mirror/images.yaml", actual.Path);
                    Assert.Equal("main", actual.Ref);
                    Assert.Equal(0, actual.Size);
                    Assert.Empty(actual.Content);
                    Assert.False(actual.Truncated);
                    Assert.Equal("upstream failed", actual.Error);
                });
                break;
            case "OsvQueryError":
                Check<OsvQueryResult>(options, """{"vulns":[],"error":"upstream failed"}""", actual =>
                {
                    Assert.Empty(actual.Vulns);
                    Assert.Equal("upstream failed", actual.Error);
                });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    }

    [Theory]
    [InlineData("mcp", """{"pulls":null,"truncated":false,"error":null}""")]
    [InlineData("steward", """{"pulls":null,"truncated":false,"error":null}""")]
    [InlineData("mcp", """{"truncated":false,"error":null}""")]
    [InlineData("steward", """{"truncated":false,"error":null}""")]
    public void ListRenovatePrsAcceptsNullOrMissingCollections(string serializer, string json)
    {
        var actual = JsonSerializer.Deserialize<ListRenovatePrsResult>(json, Options(serializer));
        Assert.NotNull(actual);
        Assert.Null(actual.Pulls);
    }

    [Theory]
    [InlineData("mcp", """{"pull":null,"files":null,"comments":null,"files_truncated":false,"comments_truncated":false,"error":null}""")]
    [InlineData("steward", """{"pull":null,"files":null,"comments":null,"files_truncated":false,"comments_truncated":false,"error":null}""")]
    [InlineData("mcp", """{"pull":null,"files_truncated":false,"comments_truncated":false,"error":null}""")]
    [InlineData("steward", """{"pull":null,"files_truncated":false,"comments_truncated":false,"error":null}""")]
    public void GetPrAcceptsNullOrMissingCollections(string serializer, string json)
    {
        var actual = JsonSerializer.Deserialize<GetPrResult>(json, Options(serializer));
        Assert.NotNull(actual);
        Assert.Null(actual.Pull);
        Assert.Null(actual.Files);
        Assert.Null(actual.Comments);
    }

    [Theory]
    [InlineData("mcp", """{"vulns":[{"id":"GHSA-1234","aliases":null,"summary":"Package vulnerability","severity":null,"fixed_in":null}],"error":null}""")]
    [InlineData("steward", """{"vulns":[{"id":"GHSA-1234","aliases":null,"summary":"Package vulnerability","severity":null,"fixed_in":null}],"error":null}""")]
    [InlineData("mcp", """{"vulns":[{"id":"GHSA-1234","summary":"Package vulnerability","severity":null}],"error":null}""")]
    [InlineData("steward", """{"vulns":[{"id":"GHSA-1234","summary":"Package vulnerability","severity":null}],"error":null}""")]
    public void OsvVulnAcceptsNullOrMissingCollections(string serializer, string json)
    {
        var actual = JsonSerializer.Deserialize<OsvQueryResult>(json, Options(serializer));
        Assert.NotNull(actual);
        var vuln = Assert.Single(actual.Vulns);
        Assert.Null(vuln.Aliases);
        Assert.Null(vuln.FixedIn);
    }

    [Theory]
    [InlineData("mcp", """{"vulns":null,"error":null}""")]
    [InlineData("steward", """{"vulns":null,"error":null}""")]
    [InlineData("mcp", """{"error":null}""")]
    [InlineData("steward", """{"error":null}""")]
    public void OsvQueryAcceptsNullOrMissingCollections(string serializer, string json)
    {
        var actual = JsonSerializer.Deserialize<OsvQueryResult>(json, Options(serializer));
        Assert.NotNull(actual);
        Assert.Null(actual.Vulns);
    }

    private static JsonSerializerOptions Options(string serializer) => serializer switch
    {
        "mcp" => McpJsonUtilities.DefaultOptions,
        "steward" => StewardOptions,
        _ => throw new ArgumentOutOfRangeException(nameof(serializer), serializer, null),
    };

    private static void Check<T>(JsonSerializerOptions options, string json, Action<T> verify)
    {
        var actual = JsonSerializer.Deserialize<T>(json, options);
        Assert.NotNull(actual);
        verify(actual);
        Assert.Equal(json, JsonSerializer.Serialize(actual, options));
    }
}
