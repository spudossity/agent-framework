using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;

namespace McpGateway;

public sealed record PullSummary(
    [property: JsonPropertyName("repo")] string Repo,
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("head_sha")] string HeadSha,
    [property: JsonPropertyName("head_ref")] string HeadRef,
    [property: JsonPropertyName("author")] string Author,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt);

public sealed record ListRenovatePrsResult(
    [property: JsonPropertyName("pulls")] IReadOnlyList<PullSummary> Pulls,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("error")] string? Error);

public sealed record PullDetail(
    [property: JsonPropertyName("repo")] string Repo,
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("head_sha")] string HeadSha,
    [property: JsonPropertyName("head_ref")] string HeadRef,
    [property: JsonPropertyName("base_ref")] string BaseRef,
    [property: JsonPropertyName("author")] string Author,
    [property: JsonPropertyName("labels")] IReadOnlyList<string> Labels,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt);

public sealed record PullFile(
    [property: JsonPropertyName("filename")] string Filename,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("additions")] int Additions,
    [property: JsonPropertyName("deletions")] int Deletions,
    [property: JsonPropertyName("patch")] string? Patch,
    [property: JsonPropertyName("patch_truncated")] bool PatchTruncated);

public sealed record PullComment(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("author")] string Author,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

public sealed record GetPrResult(
    [property: JsonPropertyName("pull")] PullDetail? Pull,
    [property: JsonPropertyName("files")] IReadOnlyList<PullFile> Files,
    [property: JsonPropertyName("comments")] IReadOnlyList<PullComment> Comments,
    [property: JsonPropertyName("files_truncated")] bool FilesTruncated,
    [property: JsonPropertyName("comments_truncated")] bool CommentsTruncated,
    [property: JsonPropertyName("error")] string? Error);

public sealed record GetFileResult(
    [property: JsonPropertyName("repo")] string Repo,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("size")] int Size,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("error")] string? Error);

public sealed record OsvVuln(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("aliases")] IReadOnlyList<string> Aliases,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("severity")] string? Severity,
    [property: JsonPropertyName("fixed_in")] IReadOnlyList<string> FixedIn);

public sealed record OsvQueryResult(
    [property: JsonPropertyName("vulns")] IReadOnlyList<OsvVuln> Vulns,
    [property: JsonPropertyName("error")] string? Error);

public sealed record CommentPrResult(
    [property: JsonPropertyName("id")] long? Id,
    [property: JsonPropertyName("html_url")] string? HtmlUrl,
    [property: JsonPropertyName("error")] string? Error);

[McpServerToolType]
public sealed partial class GitHubTools(StewardUpstream upstream)
{
    public const int MaxFileBytes = 64 * 1024;
    public const int MaxPatchBytes = 8 * 1024;
    public const int MaxCommentBytes = 16 * 1024;
    private const string RenovateAuthor = "spudossity-renovate[bot]";

    private const string NotRenovatePr = "not_renovate_pr";

    private static bool IsRenovatePr(JsonElement pr) => Login(pr) == RenovateAuthor;

    [GeneratedRegex("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoPattern();

    [McpServerTool(Name = "github_list_renovate_prs", ReadOnly = true)]
    [Description("Lists open pull requests authored by spudossity-renovate[bot] in one installed repo, or in every repo the dependency-steward App is installed on when repo is omitted.")]
    public async Task<ListRenovatePrsResult> ListRenovatePrs(string? repo = null, CancellationToken cancellationToken = default)
    {
        if (!upstream.Configured)
        {
            return new ListRenovatePrsResult([], false, StewardUpstream.NotConfigured);
        }
        try
        {
            List<string> repos;
            var truncated = false;
            if (repo is null)
            {
                var installed = await upstream.GitHubAsync(HttpMethod.Get, "/installation/repositories?per_page=100", null, true, cancellationToken);
                if (StewardUpstream.ErrorFor(installed) is { } listError)
                {
                    return new ListRenovatePrsResult([], false, listError);
                }
                using var doc = JsonDocument.Parse(installed.Body);
                repos = [.. doc.RootElement.GetProperty("repositories").EnumerateArray().Select(r => Str(r, "full_name"))];
                truncated = installed.HasNext;
            }
            else
            {
                if (await CheckRepoAsync(repo, cancellationToken) is { } repoError)
                {
                    return new ListRenovatePrsResult([], false, repoError);
                }
                repos = [repo];
            }

            var pulls = new List<PullSummary>();
            foreach (var name in repos)
            {
                var response = await upstream.GitHubAsync(HttpMethod.Get, $"/repos/{RepoPath(name)}/pulls?state=open&per_page=100", null, true, cancellationToken);
                if (StewardUpstream.ErrorFor(response) is { } error)
                {
                    return new ListRenovatePrsResult([], false, error);
                }
                truncated |= response.HasNext;
                using var doc = JsonDocument.Parse(response.Body);
                foreach (var pr in doc.RootElement.EnumerateArray())
                {
                    var author = Login(pr);
                    if (IsRenovatePr(pr))
                    {
                        pulls.Add(new PullSummary(name, pr.GetProperty("number").GetInt32(), Str(pr, "title"), Str(pr.GetProperty("head"), "sha"), Str(pr.GetProperty("head"), "ref"), author, Bool(pr, "draft"), pr.GetProperty("updated_at").GetDateTimeOffset()));
                    }
                }
            }
            return new ListRenovatePrsResult([.. pulls.OrderBy(p => p.Repo, StringComparer.Ordinal).ThenBy(p => p.Number)], truncated, null);
        }
        catch (Exception ex) when (IsBadPayload(ex))
        {
            return new ListRenovatePrsResult([], false, StewardUpstream.RequestFailed);
        }
    }

    [McpServerTool(Name = "github_get_pr", ReadOnly = true)]
    [Description("Returns a pull request's details, changed files with per-file patches (8 KiB each, 64 KiB total), and issue comments.")]
    public async Task<GetPrResult> GetPr(string repo, int pr, CancellationToken cancellationToken = default)
    {
        if (await CheckRepoAsync(repo, cancellationToken) is { } repoError)
        {
            return EmptyPr(repoError);
        }
        try
        {
            var root = $"/repos/{RepoPath(repo)}";
            var pull = await upstream.GitHubAsync(HttpMethod.Get, $"{root}/pulls/{pr}", null, true, cancellationToken);
            if (StewardUpstream.ErrorFor(pull) is { } pullError)
            {
                return EmptyPr(pullError);
            }
            using var pullDoc = JsonDocument.Parse(pull.Body);
            var p = pullDoc.RootElement;
            var detail = new PullDetail(
                repo,
                p.GetProperty("number").GetInt32(),
                Str(p, "title"),
                Str(p, "body"),
                Str(p, "state"),
                Bool(p, "draft"),
                Str(p.GetProperty("head"), "sha"),
                Str(p.GetProperty("head"), "ref"),
                Str(p.GetProperty("base"), "ref"),
                Login(p),
                [.. Labels(p)],
                p.GetProperty("updated_at").GetDateTimeOffset());

            var filesResponse = await upstream.GitHubAsync(HttpMethod.Get, $"{root}/pulls/{pr}/files?per_page=100", null, true, cancellationToken);
            if (StewardUpstream.ErrorFor(filesResponse) is { } filesError)
            {
                return EmptyPr(filesError);
            }
            using var filesDoc = JsonDocument.Parse(filesResponse.Body);
            var files = new List<PullFile>();
            var budget = MaxFileBytes;
            foreach (var f in filesDoc.RootElement.EnumerateArray())
            {
                string? patch = null;
                var patchTruncated = false;
                if (f.TryGetProperty("patch", out var patchElement) && patchElement.ValueKind == JsonValueKind.String)
                {
                    var full = patchElement.GetString()!;
                    if (budget == 0)
                    {
                        patchTruncated = true;
                    }
                    else
                    {
                        var (cut, cutTruncated) = CutUtf8(full, Math.Min(MaxPatchBytes, budget));
                        patch = cut;
                        patchTruncated = cutTruncated;
                        budget -= Encoding.UTF8.GetByteCount(cut);
                    }
                }
                files.Add(new PullFile(Str(f, "filename"), Str(f, "status"), f.GetProperty("additions").GetInt32(), f.GetProperty("deletions").GetInt32(), patch, patchTruncated));
            }

            var commentsResponse = await upstream.GitHubAsync(HttpMethod.Get, $"{root}/issues/{pr}/comments?per_page=100", null, true, cancellationToken);
            if (StewardUpstream.ErrorFor(commentsResponse) is { } commentsError)
            {
                return EmptyPr(commentsError);
            }
            using var commentsDoc = JsonDocument.Parse(commentsResponse.Body);
            var comments = commentsDoc.RootElement.EnumerateArray()
                .Select(c => new PullComment(c.GetProperty("id").GetInt64(), Login(c), Str(c, "body"), c.GetProperty("created_at").GetDateTimeOffset()))
                .ToList();
            return new GetPrResult(detail, files, comments, filesResponse.HasNext, commentsResponse.HasNext, null);
        }
        catch (Exception ex) when (IsBadPayload(ex))
        {
            return EmptyPr(StewardUpstream.RequestFailed);
        }
    }

    [McpServerTool(Name = "github_get_file", ReadOnly = true)]
    [Description("Returns a repository file as decoded UTF-8 text, capped at 64 KiB. ref defaults to the repository's default branch.")]
    public async Task<GetFileResult> GetFile(string repo, string path, string? @ref = null, CancellationToken cancellationToken = default)
    {
        if (await CheckRepoAsync(repo, cancellationToken) is { } repoError)
        {
            return EmptyFile(repoError);
        }
        if (string.IsNullOrWhiteSpace(path) || path.Split('/').Any(s => s is "." or ".."))
        {
            return EmptyFile("invalid path");
        }
        try
        {
            var root = $"/repos/{RepoPath(repo)}";
            var resolved = @ref;
            if (resolved is not null && string.IsNullOrWhiteSpace(resolved))
            {
                return EmptyFile("invalid ref");
            }
            if (string.IsNullOrEmpty(resolved))
            {
                var meta = await upstream.GitHubAsync(HttpMethod.Get, root, null, true, cancellationToken);
                if (StewardUpstream.ErrorFor(meta) is { } metaError)
                {
                    return EmptyFile(metaError);
                }
                using var metaDoc = JsonDocument.Parse(meta.Body);
                resolved = Str(metaDoc.RootElement, "default_branch");
            }
            var encodedPath = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
            var response = await upstream.GitHubAsync(HttpMethod.Get, $"{root}/contents/{encodedPath}?ref={Uri.EscapeDataString(resolved)}", null, true, cancellationToken);
            if (StewardUpstream.ErrorFor(response) is { } error)
            {
                return EmptyFile(error);
            }
            using var doc = JsonDocument.Parse(response.Body);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                return EmptyFile("path is a directory");
            }
            var size = doc.RootElement.GetProperty("size").GetInt32();
            if (Str(doc.RootElement, "encoding") != "base64")
            {
                return EmptyFile(size > 1024 * 1024 ? "file too large" : StewardUpstream.RequestFailed);
            }
            var bytes = Convert.FromBase64String(Str(doc.RootElement, "content").Replace("\n", "", StringComparison.Ordinal));
            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return EmptyFile("binary file");
            }
            if (text.Contains('\0', StringComparison.Ordinal))
            {
                return EmptyFile("binary file");
            }
            var (content, truncated) = CutUtf8(text, MaxFileBytes);
            return new GetFileResult(repo, path, resolved, size, content, truncated, null);
        }
        catch (Exception ex) when (IsBadPayload(ex) || ex is FormatException)
        {
            return EmptyFile(StewardUpstream.RequestFailed);
        }
    }

    [McpServerTool(Name = "osv_query", ReadOnly = true)]
    [Description("Queries OSV for vulnerabilities affecting a package version.")]
    public async Task<OsvQueryResult> OsvQuery(string ecosystem, string name, string version, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ecosystem) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(version))
        {
            return new OsvQueryResult([], "invalid query");
        }
        var body = JsonSerializer.Serialize(new { version, package = new { name, ecosystem } });
        var response = await upstream.OsvQueryAsync(body, cancellationToken);
        if (StewardUpstream.ErrorFor(response) is { } error)
        {
            return new OsvQueryResult([], error);
        }
        try
        {
            using var doc = JsonDocument.Parse(response.Body);
            var vulns = new List<OsvVuln>();
            if (doc.RootElement.TryGetProperty("vulns", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in list.EnumerateArray())
                {
                    string? severity = v.TryGetProperty("database_specific", out var db) && db.ValueKind == JsonValueKind.Object && db.TryGetProperty("severity", out var s) && s.ValueKind == JsonValueKind.String
                        ? s.GetString()
                        : null;
                    var fixedIn = new List<string>();
                    if (v.TryGetProperty("affected", out var affected) && affected.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in affected.EnumerateArray())
                        {
                            if (!a.TryGetProperty("ranges", out var ranges) || ranges.ValueKind != JsonValueKind.Array)
                            {
                                continue;
                            }
                            foreach (var range in ranges.EnumerateArray())
                            {
                                if (range.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array)
                                {
                                    fixedIn.AddRange(events.EnumerateArray().Where(e => e.TryGetProperty("fixed", out var fx) && fx.ValueKind == JsonValueKind.String).Select(e => e.GetProperty("fixed").GetString()!));
                                }
                            }
                        }
                    }
                    var aliases = v.TryGetProperty("aliases", out var al) && al.ValueKind == JsonValueKind.Array ? al.EnumerateArray().Select(a => a.GetString() ?? "").ToList() : [];
                    vulns.Add(new OsvVuln(Str(v, "id"), aliases, Str(v, "summary"), severity, fixedIn));
                }
            }
            return new OsvQueryResult(vulns, null);
        }
        catch (Exception ex) when (IsBadPayload(ex))
        {
            return new OsvQueryResult([], StewardUpstream.RequestFailed);
        }
    }

    [McpServerTool(Name = "github_comment_pr", ReadOnly = false)]
    [Description("Posts one issue comment on an open pull request authored by spudossity-renovate[bot] in an installed repo, and refuses every other pull request. The body must be non-empty and at most 16384 UTF-8 bytes.")]
    public async Task<CommentPrResult> CommentPr(string repo, int pr, string body, CancellationToken cancellationToken = default)
    {
        if (await CheckRepoAsync(repo, cancellationToken) is { } repoError)
        {
            return new CommentPrResult(null, null, repoError);
        }
        if (string.IsNullOrWhiteSpace(body))
        {
            return new CommentPrResult(null, null, "comment body is empty");
        }
        if (Encoding.UTF8.GetByteCount(body) > MaxCommentBytes)
        {
            return new CommentPrResult(null, null, "comment body exceeds 16384 bytes");
        }
        var root = $"/repos/{RepoPath(repo)}";
        var pull = await upstream.GitHubAsync(HttpMethod.Get, $"{root}/pulls/{pr}", null, true, cancellationToken);
        if (StewardUpstream.ErrorFor(pull) is { } pullError)
        {
            return new CommentPrResult(null, null, pullError);
        }
        try
        {
            using var pullDoc = JsonDocument.Parse(pull.Body);
            if (!IsRenovatePr(pullDoc.RootElement))
            {
                return new CommentPrResult(null, null, NotRenovatePr);
            }
            if (Str(pullDoc.RootElement, "state") != "open")
            {
                return new CommentPrResult(null, null, "not_open");
            }
        }
        catch (Exception ex) when (IsBadPayload(ex))
        {
            return new CommentPrResult(null, null, StewardUpstream.RequestFailed);
        }
        var response = await upstream.GitHubAsync(HttpMethod.Post, $"{root}/issues/{pr}/comments", JsonSerializer.Serialize(new { body }), false, cancellationToken);
        if (StewardUpstream.ErrorFor(response) is { } error)
        {
            return new CommentPrResult(null, null, error);
        }
        try
        {
            using var doc = JsonDocument.Parse(response.Body);
            return new CommentPrResult(doc.RootElement.GetProperty("id").GetInt64(), Str(doc.RootElement, "html_url"), null);
        }
        catch (Exception ex) when (IsBadPayload(ex))
        {
            return new CommentPrResult(null, null, StewardUpstream.RequestFailed);
        }
    }

    private async Task<string?> CheckRepoAsync(string? repo, CancellationToken cancellationToken)
    {
        if (!upstream.Configured)
        {
            return StewardUpstream.NotConfigured;
        }
        if (repo is null || !RepoPattern().IsMatch(repo))
        {
            return "invalid repo";
        }
        var (allowed, error) = await upstream.RepoAllowedAsync(repo, cancellationToken);
        if (error is not null)
        {
            return StewardUpstream.ErrorFor(error);
        }
        return allowed ? null : "repo_not_in_installation";
    }

    private static string RepoPath(string repo) => string.Join('/', repo.Split('/').Select(Uri.EscapeDataString));

    private static GetPrResult EmptyPr(string error) => new(null, [], [], false, false, error);

    private static GetFileResult EmptyFile(string error) => new("", "", "", 0, "", false, error);

    private static bool IsBadPayload(Exception ex) => ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException;

    private static string Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static IEnumerable<string> Labels(JsonElement element) =>
        element.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array ? labels.EnumerateArray().Select(l => Str(l, "name")) : [];

    private static string Login(JsonElement element) =>
        element.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Str(user, "login") : "";

    internal static (string Text, bool Truncated) CutUtf8(string text, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return (text, false);
        }
        var n = maxBytes;
        while (n > 0 && (bytes[n] & 0xC0) == 0x80)
        {
            n--;
        }
        return (Encoding.UTF8.GetString(bytes, 0, n), true);
    }
}
