using System.Text.Json.Serialization;

namespace AgentSdk.Contracts;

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
