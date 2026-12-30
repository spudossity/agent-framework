using System.Text.Json;
using AgentSdk.Contracts;

namespace DependencySteward;

internal sealed record TriageInput(IReadOnlyList<string>? Repos = null, bool DryRun = false);

internal sealed class StewardSkills(GatewayTools gateway)
{
    public const string TriageSkill = "triage_renovate_prs";
    public const string MirrorsSkill = "check_acr_mirrors";
    public const string MirrorRepo = "spudossity/gitops";
    public const string MirrorPath = "mirror/images.yaml";
    public const string RenovateAuthor = "spudossity-renovate[bot]";

    private static readonly JsonSerializerOptions InputOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public static bool IsRenovate(string author) => author == RenovateAuthor;

    public async Task<object> RunAsync(string skillId, JsonElement input, CancellationToken ct) => skillId switch
    {
        TriageSkill => await TriageAsync(ParseInput(input), ct),
        MirrorsSkill => await CheckMirrorsAsync(ct),
        _ => throw new UnknownSkillException(skillId),
    };

    private static TriageInput ParseInput(JsonElement input)
    {
        if (input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return new TriageInput();
        }
        if (input.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidSkillInputException("input must be an object");
        }
        try
        {
            return input.Deserialize<TriageInput>(InputOptions) ?? new TriageInput();
        }
        catch (JsonException ex)
        {
            throw new InvalidSkillInputException(ex.Message);
        }
    }

    public async Task<TriageResult> TriageAsync(TriageInput input, CancellationToken ct)
    {
        var pulls = new List<PullSummary>();
        if (input.Repos is { Count: > 0 } repos)
        {
            foreach (var repo in repos.Distinct(StringComparer.Ordinal))
            {
                pulls.AddRange(await ListAsync(repo, ct));
            }
        }
        else
        {
            pulls.AddRange(await ListAsync(null, ct));
        }

        var notes = new List<RiskNote>();
        var skipped = new List<SkippedPull>();
        var failed = new List<SkippedPull>();
        foreach (var summary in pulls)
        {
            if (!IsRenovate(summary.Author))
            {
                skipped.Add(new SkippedPull(summary.Repo, summary.Number, "not_renovate"));
                continue;
            }
            try
            {
                var (note, skip) = await TriageOneAsync(summary, input.DryRun, ct);
                if (note is not null)
                {
                    notes.Add(note);
                }
                if (skip is not null)
                {
                    skipped.Add(skip);
                }
            }
            catch (Exception ex) when (ex is GatewayException or ToolFailure)
            {
                failed.Add(new SkippedPull(summary.Repo, summary.Number, ex.Message));
            }
        }
        return new TriageResult(pulls.Count, notes, skipped, failed);
    }

    private async Task<IReadOnlyList<PullSummary>> ListAsync(string? repo, CancellationToken ct)
    {
        var list = await gateway.ListRenovatePrsAsync(repo, ct);
        if (list.Error is not null)
        {
            throw new GatewayException($"github_list_renovate_prs{(repo is null ? "" : " " + repo)}: {list.Error}");
        }
        return list.Pulls ?? [];
    }

    private async Task<(RiskNote? Note, SkippedPull? Skip)> TriageOneAsync(PullSummary summary, bool dryRun, CancellationToken ct)
    {
        var pr = await gateway.GetPrAsync(summary.Repo, summary.Number, ct);
        if (pr.Error is not null || pr.Pull is null)
        {
            throw new ToolFailure($"github_get_pr: {pr.Error ?? "no pull"}");
        }
        var pull = pr.Pull;
        if (!IsRenovate(pull.Author))
        {
            return (null, new SkippedPull(pull.Repo, pull.Number, "not_renovate"));
        }

        var comments = pr.Comments ?? [];
        if (RiskNotes.HasMarker(comments, pull.HeadSha))
        {
            return (null, new SkippedPull(pull.Repo, pull.Number, "already_noted"));
        }
        if (pr.CommentsTruncated)
        {
            throw new ToolFailure("comments truncated; cannot rule out an existing note");
        }

        var changes = Changes.Parse(pr.Files ?? []);
        var cves = new List<NoteCve>();
        foreach (var change in changes.Where(c => c.Ecosystem != "Docker"))
        {
            var osv = await gateway.OsvQueryAsync(change.Ecosystem, change.Package, StripVersionPrefix(change.Ecosystem, change.To), ct);
            if (osv.Error is not null)
            {
                throw new ToolFailure($"osv_query {change.Package}: {osv.Error}");
            }
            foreach (var vuln in osv.Vulns ?? [])
            {
                cves.Add(new NoteCve(vuln.Id, change.Package, vuln.Severity, vuln.FixedIn is { Count: > 0 } fixedIn ? string.Join(", ", fixedIn) : null));
            }
        }

        var note = RiskNotes.Build(pull, changes, cves);
        if (dryRun)
        {
            return (note, null);
        }

        var again = await gateway.GetPrAsync(pull.Repo, pull.Number, ct);
        if (again.Error is not null || again.Pull is null)
        {
            throw new ToolFailure($"github_get_pr: {again.Error ?? "no pull"}");
        }
        if (again.Pull.State != "open")
        {
            return (null, new SkippedPull(pull.Repo, pull.Number, "not_open"));
        }
        if (again.Pull.HeadSha != pull.HeadSha)
        {
            throw new ToolFailure("head changed during triage");
        }
        if (RiskNotes.HasMarker(again.Comments ?? [], pull.HeadSha))
        {
            return (null, new SkippedPull(pull.Repo, pull.Number, "already_noted"));
        }
        if (again.CommentsTruncated)
        {
            throw new ToolFailure("comments truncated; cannot rule out an existing note");
        }

        var posted = await gateway.CommentPrAsync(pull.Repo, pull.Number, RiskNotes.Render(note), ct);
        if (posted.Error is not null)
        {
            throw new ToolFailure($"github_comment_pr: {posted.Error}");
        }
        return (note, null);
    }

    private static string StripVersionPrefix(string ecosystem, string version) =>
        ecosystem is "GitHub Actions" or "Go" ? version : version.TrimStart('v');

    public async Task<MirrorResult> CheckMirrorsAsync(CancellationToken ct)
    {
        var file = await gateway.GetFileAsync(MirrorRepo, MirrorPath, null, ct);
        if (file.Error is not null)
        {
            throw new GatewayException($"github_get_file {MirrorPath}: {file.Error}");
        }
        if (file.Truncated)
        {
            throw new GatewayException($"{MirrorPath} is truncated");
        }
        var pairs = Mirrors.Parse(file.Content);

        var bumps = new List<(int Number, string Patch)>();
        foreach (var summary in await ListAsync(MirrorRepo, ct))
        {
            var pr = await gateway.GetPrAsync(MirrorRepo, summary.Number, ct);
            if (pr.Error is not null)
            {
                throw new GatewayException($"github_get_pr {summary.Number}: {pr.Error}");
            }
            var patch = (pr.Files ?? []).FirstOrDefault(f => f.Filename == MirrorPath)?.Patch;
            if (patch is not null)
            {
                bumps.Add((summary.Number, patch));
            }
        }

        return new MirrorResult([.. pairs.Select(p => new MirrorStatus(
            p.Source,
            p.Target,
            Mirrors.Tag(p.Source),
            Mirrors.Tag(p.Target),
            Mirrors.Tag(p.Source) == Mirrors.Tag(p.Target),
            bumps.Where(b => Mirrors.Touches(b.Patch, p)).Select(b => (int?)b.Number).FirstOrDefault()))]);
    }
}

internal sealed class ToolFailure(string message) : Exception(message);

internal sealed class MirrorConfigException(string message) : Exception(message);

internal sealed class UnknownSkillException(string skillId) : Exception($"unknown skill '{skillId}'");

internal sealed class InvalidSkillInputException(string message) : Exception(message);
