using System.Collections.Concurrent;
using System.Text.Json;
using AgentSdk.Contracts;
using AgentSdk.Mcp;

namespace DependencySteward.Tests;

internal sealed record FakePull(string Repo, int Number, string HeadSha, string HeadRef = "renovate/x", string Author = "spudossity-renovate[bot]", string Title = "chore(deps): update", string Body = "")
{
    public List<PullFile> Files { get; } = [];
    public List<PullComment> Comments { get; } = [];
    public bool CommentsTruncated { get; set; }
    public int Reads { get; set; }
    public string State { get; set; } = "open";
}

internal sealed class FakeGateway : IMcpToolClient
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public List<FakePull> Pulls { get; } = [];
    public Dictionary<(string Ecosystem, string Name, string Version), IReadOnlyList<OsvVuln>> Osv { get; } = [];
    public Dictionary<string, string> Files { get; } = [];
    public ConcurrentQueue<(string Tool, string Args)> Calls { get; } = new();
    public List<(string Repo, int Pr, string Body)> Posted { get; } = [];
    public string? ListError { get; set; }
    public int FileFailures { get; set; }
    public HashSet<(string Repo, int Number)> CloseOnSecondRead { get; } = [];

    public IEnumerable<string> ToolsCalled => Calls.Select(c => c.Tool);

    public TaskCompletionSource? Gate { get; set; }

    public async Task<ToolResult> CallToolAsync(string tool, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue((tool, arguments.GetRawText()));
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }
        var text = tool switch
        {
            "mcp-gateway/github_list_renovate_prs" => JsonSerializer.Serialize(List(arguments), Options),
            "mcp-gateway/github_get_pr" => JsonSerializer.Serialize(GetPr(arguments), Options),
            "mcp-gateway/github_get_file" => JsonSerializer.Serialize(GetFile(arguments), Options),
            "mcp-gateway/osv_query" => JsonSerializer.Serialize(Query(arguments), Options),
            "mcp-gateway/github_comment_pr" => JsonSerializer.Serialize(Comment(arguments), Options),
            _ => throw new InvalidOperationException("unexpected tool " + tool),
        };
        var block = JsonSerializer.SerializeToElement(new { type = "text", text });
        return new ToolResult { Tool = tool, Content = [block] };
    }

    private FakePull Find(JsonElement a) => Pulls.Single(p => p.Repo == a.GetProperty("repo").GetString() && p.Number == a.GetProperty("pr").GetInt32());

    private ListRenovatePrsResult List(JsonElement a)
    {
        if (ListError is not null)
        {
            return new ListRenovatePrsResult([], false, ListError);
        }
        var repo = a.TryGetProperty("repo", out var r) ? r.GetString() : null;
        var pulls = Pulls.Where(p => repo is null || p.Repo == repo)
            .Select(p => new PullSummary(p.Repo, p.Number, p.Title, p.HeadSha, p.HeadRef, p.Author, false, DateTimeOffset.UnixEpoch));
        return new ListRenovatePrsResult([.. pulls], false, null);
    }

    private GetPrResult GetPr(JsonElement a)
    {
        var p = Find(a);
        p.Reads++;
        if (p.Reads >= 2 && CloseOnSecondRead.Contains((p.Repo, p.Number)))
        {
            p.State = "closed";
        }
        var detail = new PullDetail(p.Repo, p.Number, p.Title, p.Body, p.State, false, p.HeadSha, p.HeadRef, "main", p.Author, [], DateTimeOffset.UnixEpoch);
        return new GetPrResult(detail, p.Files, p.Comments, false, p.CommentsTruncated, null);
    }

    private GetFileResult GetFile(JsonElement a)
    {
        var path = a.GetProperty("path").GetString()!;
        if (FileFailures > 0)
        {
            FileFailures--;
            return new GetFileResult("", path, "", 0, "", false, "unavailable");
        }
        return Files.TryGetValue(path, out var content)
            ? new GetFileResult(a.GetProperty("repo").GetString()!, path, "main", content.Length, content, false, null)
            : new GetFileResult("", path, "", 0, "", false, "not_found");
    }

    private OsvQueryResult Query(JsonElement a)
    {
        var key = (a.GetProperty("ecosystem").GetString()!, a.GetProperty("name").GetString()!, a.GetProperty("version").GetString()!);
        return new OsvQueryResult(Osv.TryGetValue(key, out var vulns) ? vulns : [], null);
    }

    private CommentPrResult Comment(JsonElement a)
    {
        var p = Find(a);
        var body = a.GetProperty("body").GetString()!;
        Posted.Add((p.Repo, p.Number, body));
        p.Comments.Add(new PullComment(Posted.Count, "spudossity-dependency-steward[bot]", body, DateTimeOffset.UnixEpoch));
        return new CommentPrResult(Posted.Count, "https://example.invalid", null);
    }
}
