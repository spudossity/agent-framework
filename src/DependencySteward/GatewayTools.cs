using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSdk.Mcp;

namespace DependencySteward;

internal sealed record PullSummary([property: JsonPropertyName("repo")] string Repo, [property: JsonPropertyName("number")] int Number, [property: JsonPropertyName("title")] string Title, [property: JsonPropertyName("head_sha")] string HeadSha, [property: JsonPropertyName("head_ref")] string HeadRef, [property: JsonPropertyName("author")] string Author, [property: JsonPropertyName("draft")] bool Draft, [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt);

internal sealed record ListRenovatePrsResult([property: JsonPropertyName("pulls")] IReadOnlyList<PullSummary>? Pulls, [property: JsonPropertyName("truncated")] bool Truncated, [property: JsonPropertyName("error")] string? Error);

internal sealed record PullDetail([property: JsonPropertyName("repo")] string Repo, [property: JsonPropertyName("number")] int Number, [property: JsonPropertyName("title")] string Title, [property: JsonPropertyName("body")] string Body, [property: JsonPropertyName("state")] string State, [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("head_sha")] string HeadSha, [property: JsonPropertyName("head_ref")] string HeadRef, [property: JsonPropertyName("base_ref")] string BaseRef, [property: JsonPropertyName("author")] string Author, [property: JsonPropertyName("labels")] IReadOnlyList<string> Labels, [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt);

internal sealed record PullFile([property: JsonPropertyName("filename")] string Filename, [property: JsonPropertyName("status")] string Status, [property: JsonPropertyName("additions")] int Additions, [property: JsonPropertyName("deletions")] int Deletions, [property: JsonPropertyName("patch")] string? Patch, [property: JsonPropertyName("patch_truncated")] bool PatchTruncated);

internal sealed record PullComment([property: JsonPropertyName("id")] long Id, [property: JsonPropertyName("author")] string Author, [property: JsonPropertyName("body")] string Body, [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

internal sealed record GetPrResult([property: JsonPropertyName("pull")] PullDetail? Pull, [property: JsonPropertyName("files")] IReadOnlyList<PullFile>? Files, [property: JsonPropertyName("comments")] IReadOnlyList<PullComment>? Comments,
    [property: JsonPropertyName("files_truncated")] bool FilesTruncated, [property: JsonPropertyName("comments_truncated")] bool CommentsTruncated, [property: JsonPropertyName("error")] string? Error);

internal sealed record GetFileResult([property: JsonPropertyName("repo")] string Repo, [property: JsonPropertyName("path")] string Path, [property: JsonPropertyName("ref")] string Ref, [property: JsonPropertyName("size")] int Size, [property: JsonPropertyName("content")] string Content, [property: JsonPropertyName("truncated")] bool Truncated, [property: JsonPropertyName("error")] string? Error);

internal sealed record OsvVuln([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("aliases")] IReadOnlyList<string>? Aliases, [property: JsonPropertyName("summary")] string Summary, [property: JsonPropertyName("severity")] string? Severity, [property: JsonPropertyName("fixed_in")] IReadOnlyList<string>? FixedIn);

internal sealed record OsvQueryResult([property: JsonPropertyName("vulns")] IReadOnlyList<OsvVuln>? Vulns, [property: JsonPropertyName("error")] string? Error);

internal sealed record CommentPrResult([property: JsonPropertyName("id")] long? Id, [property: JsonPropertyName("html_url")] string? HtmlUrl, [property: JsonPropertyName("error")] string? Error);

internal sealed class GatewayException(string message) : Exception(message);

internal sealed class GatewayTools(IMcpToolClient mcp)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public Task<ListRenovatePrsResult> ListRenovatePrsAsync(string? repo, CancellationToken ct) =>
        CallAsync<ListRenovatePrsResult>("mcp-gateway/github_list_renovate_prs", repo is null ? new { } : new { repo }, ct);

    public Task<GetPrResult> GetPrAsync(string repo, int pr, CancellationToken ct) =>
        CallAsync<GetPrResult>("mcp-gateway/github_get_pr", new { repo, pr }, ct);

    public Task<GetFileResult> GetFileAsync(string repo, string path, string? @ref, CancellationToken ct) =>
        CallAsync<GetFileResult>("mcp-gateway/github_get_file", @ref is null ? new Dictionary<string, string> { ["repo"] = repo, ["path"] = path } : (object)new Dictionary<string, string> { ["repo"] = repo, ["path"] = path, ["ref"] = @ref }, ct);

    public Task<OsvQueryResult> OsvQueryAsync(string ecosystem, string name, string version, CancellationToken ct) =>
        CallAsync<OsvQueryResult>("mcp-gateway/osv_query", new { ecosystem, name, version }, ct);

    public Task<CommentPrResult> CommentPrAsync(string repo, int pr, string body, CancellationToken ct) =>
        CallAsync<CommentPrResult>("mcp-gateway/github_comment_pr", new { repo, pr, body }, ct);

    private async Task<T> CallAsync<T>(string tool, object arguments, CancellationToken ct)
    {
        var result = await mcp.CallToolAsync(tool, JsonSerializer.SerializeToElement(arguments, Options), ct);
        if (result.IsError)
        {
            throw new GatewayException($"{tool} failed: {string.Join(" ", result.Content.Select(Text))}");
        }
        foreach (var block in result.Content)
        {
            var text = Text(block);
            if (text is null)
            {
                continue;
            }
            try
            {
                return JsonSerializer.Deserialize<T>(text, Options) ?? throw new GatewayException($"{tool} returned null");
            }
            catch (JsonException ex)
            {
                throw new GatewayException($"{tool} returned unreadable content: {ex.Message}");
            }
        }
        throw new GatewayException($"{tool} returned no content");
    }

    private static string? Text(JsonElement block) =>
        block.ValueKind == JsonValueKind.Object
        && block.TryGetProperty("type", out var type) && type.GetString() == "text"
        && block.TryGetProperty("text", out var text)
            ? text.GetString()
            : null;
}
