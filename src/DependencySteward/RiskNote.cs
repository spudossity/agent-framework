using System.Globalization;
using System.Text;
using AgentSdk.Contracts;

namespace DependencySteward;

internal sealed record NoteChange(string Package, string? From, string To, string UpdateType, IReadOnlyList<string> Files);

internal sealed record NoteCve(string Id, string Package, string? Severity, string? FixedIn);

internal sealed record RiskNote(
    string Repo,
    int Pr,
    string HeadSha,
    string Severity,
    IReadOnlyList<NoteChange> Changes,
    IReadOnlyList<string> BreakingSignals,
    IReadOnlyList<NoteCve> Cves,
    string Recommendation,
    string Summary);

internal sealed record SkippedPull(string Repo, int Pr, string Reason);

internal sealed record TriageResult(int Checked, IReadOnlyList<RiskNote> Notes, IReadOnlyList<SkippedPull> Skipped, IReadOnlyList<SkippedPull> Failed);

internal sealed record MirrorStatus(string Source, string Target, string SourceTag, string TargetTag, bool InSync, int? OpenBumpPr);

internal sealed record MirrorResult(IReadOnlyList<MirrorStatus> Mirrors);

internal static class RiskNotes
{
    public const string MarkerPrefix = "<!-- dependency-steward:v1 head=";
    private const int MaxCommentBytes = 16384;

    public static string Marker(string headSha) => $"{MarkerPrefix}{headSha} -->";

    public const string StewardAuthor = "spudossity-dependency-steward[bot]";

    public static bool HasMarker(IEnumerable<PullComment> comments, string headSha) =>
        comments.Any(c => c.Author == StewardAuthor && c.Body.Contains(Marker(headSha), StringComparison.Ordinal));

    private static int Rank(string? severity) => severity?.Trim().ToUpperInvariant() switch
    {
        "CRITICAL" => 4,
        "HIGH" => 3,
        "MODERATE" or "MEDIUM" => 2,
        "LOW" => 1,
        _ => 0,
    };

    public static RiskNote Build(PullDetail pull, IReadOnlyList<DependencyChange> changes, IReadOnlyList<NoteCve> cves)
    {
        var signals = new List<string>();
        if (changes.Any(c => c.UpdateType == "major"))
        {
            signals.Add("major bump");
        }
        if (pull.Body.Contains("breaking", StringComparison.OrdinalIgnoreCase) || pull.Title.Contains("breaking", StringComparison.OrdinalIgnoreCase))
        {
            signals.Add("PR description mentions breaking");
        }

        var worst = cves.Select(c => Rank(c.Severity)).DefaultIfEmpty(0).Max();
        var severity = worst switch
        {
            4 => "critical",
            3 => "high",
            _ when signals.Count > 0 || worst == 2 || cves.Count > 0 => "medium",
            _ => "low",
        };
        var recommendation = worst >= 3 ? "hold" : severity == "medium" ? "review_needed" : "merge_ok";

        var majors = changes.Count(c => c.UpdateType == "major");
        var summary = $"{changes.Count} dependency change(s), {majors} major; {cves.Count} OSV vulnerability(ies) on the new versions.";
        return new RiskNote(
            pull.Repo,
            pull.Number,
            pull.HeadSha,
            severity,
            [.. changes.Select(c => new NoteChange(c.Package, c.From, c.To, c.UpdateType, c.Files))],
            signals,
            cves,
            recommendation,
            summary);
    }

    public static string Render(RiskNote note)
    {
        var body = new StringBuilder();
        body.Append(Marker(note.HeadSha)).Append('\n');
        body.Append("### Dependency steward risk note\n\n");
        body.Append("| Field | Value |\n|---|---|\n");
        body.Append(CultureInfo.InvariantCulture, $"| Head | `{Cell(note.HeadSha)}` |\n");
        body.Append(CultureInfo.InvariantCulture, $"| Severity | {note.Severity} |\n");
        body.Append(CultureInfo.InvariantCulture, $"| Recommendation | {note.Recommendation} |\n");
        body.Append(CultureInfo.InvariantCulture, $"| Summary | {Cell(note.Summary)} |\n");
        body.Append(CultureInfo.InvariantCulture, $"| Breaking signals | {(note.BreakingSignals.Count == 0 ? "none" : Cell(string.Join("; ", note.BreakingSignals)))} |\n");

        body.Append("\n**Changes**\n\n");
        if (note.Changes.Count == 0)
        {
            body.Append("No version changes detected in the diff.\n");
        }
        else
        {
            body.Append("| Package | From | To | Type | Files |\n|---|---|---|---|---|\n");
            foreach (var c in note.Changes)
            {
                body.Append(CultureInfo.InvariantCulture, $"| {Cell(c.Package)} | {Cell(c.From ?? "-")} | {Cell(c.To)} | {c.UpdateType} | {Cell(string.Join(", ", c.Files))} |\n");
            }
        }

        body.Append("\n**CVEs (OSV)**\n\n");
        if (note.Cves.Count == 0)
        {
            body.Append("No OSV vulnerabilities found for the new versions.\n");
        }
        else
        {
            body.Append("| ID | Package | Severity | Fixed in |\n|---|---|---|---|\n");
            foreach (var c in note.Cves)
            {
                body.Append(CultureInfo.InvariantCulture, $"| {Cell(c.Id)} | {Cell(c.Package)} | {Cell(c.Severity ?? "unknown")} | {Cell(c.FixedIn ?? "-")} |\n");
            }
        }

        var text = body.ToString();
        if (Encoding.UTF8.GetByteCount(text) <= MaxCommentBytes)
        {
            return text;
        }
        return Marker(note.HeadSha) + "\n### Dependency steward risk note\n\n"
            + $"| Field | Value |\n|---|---|\n| Severity | {note.Severity} |\n| Recommendation | {note.Recommendation} |\n"
            + $"| Changes | {note.Changes.Count} |\n| CVEs | {note.Cves.Count} |\n\nDetails omitted: the full note exceeds the 16 KiB comment limit.\n";
    }

    private static string Cell(string? value) => (value ?? "").Replace("\\", "\\\\", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal).Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal).Replace("#", "\\#", StringComparison.Ordinal).Replace("@", "@\u200D", StringComparison.Ordinal).Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
}
