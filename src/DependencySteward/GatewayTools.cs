using System.Text.Json;
using AgentSdk.Contracts;
using AgentSdk.Mcp;

namespace DependencySteward;

internal sealed class GatewayException(string message) : Exception(message);

internal sealed class GatewayTools(IMcpToolClient mcp)
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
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
