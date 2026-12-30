using System.Text.RegularExpressions;
using AgentSdk.Contracts;

namespace DependencySteward;

internal sealed record DependencyChange(string Ecosystem, string Package, string? From, string To, string UpdateType, IReadOnlyList<string> Files);

internal static partial class Changes
{
    private sealed record Candidate(string Ecosystem, string Package, string Version);

    public static IReadOnlyList<DependencyChange> Parse(IReadOnlyList<PullFile> files)
    {
        var found = new List<(string Ecosystem, string Package, string? From, string To, string File)>();
        foreach (var file in files)
        {
            if (file.Patch is null)
            {
                continue;
            }
            var removed = new List<Candidate>();
            var added = new List<Candidate>();
            foreach (var line in file.Patch.Split('\n'))
            {
                if (line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith("+++", StringComparison.Ordinal))
                {
                    continue;
                }
                if (line.StartsWith('-'))
                {
                    removed.AddRange(Candidates(file.Filename, line[1..]));
                }
                else if (line.StartsWith('+'))
                {
                    added.AddRange(Candidates(file.Filename, line[1..]));
                }
            }
            foreach (var next in added)
            {
                var previous = removed.FirstOrDefault(r => r.Ecosystem == next.Ecosystem && r.Package == next.Package);
                if (previous?.Version == next.Version)
                {
                    continue;
                }
                found.Add((next.Ecosystem, next.Package, previous?.Version, next.Version, file.Filename));
            }
        }

        return [.. found
            .GroupBy(c => (c.Ecosystem, c.Package, c.From, c.To))
            .Select(g => new DependencyChange(g.Key.Ecosystem, g.Key.Package, g.Key.From, g.Key.To, UpdateType(g.Key.From, g.Key.To), [.. g.Select(c => c.File).Distinct()]))];
    }

    private static IEnumerable<Candidate> Candidates(string filename, string line)
    {
        var name = filename[(filename.LastIndexOf('/') + 1)..];
        if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || name is "Directory.Packages.props" or "Directory.Build.props" or "Packages.props")
        {
            foreach (Match m in NuGet().Matches(line))
            {
                yield return new Candidate("NuGet", m.Groups["name"].Value, m.Groups["version"].Value);
            }
        }
        else if (name is "package.json")
        {
            foreach (Match m in Npm().Matches(line))
            {
                yield return new Candidate("npm", m.Groups["name"].Value, m.Groups["version"].Value);
            }
        }
        else if (name.StartsWith("requirements", StringComparison.Ordinal) && name.EndsWith(".txt", StringComparison.Ordinal))
        {
            foreach (Match m in PyPi().Matches(line))
            {
                yield return new Candidate("PyPI", m.Groups["name"].Value, m.Groups["version"].Value);
            }
        }
        else if (name is "go.mod")
        {
            foreach (Match m in Go().Matches(line))
            {
                yield return new Candidate("Go", m.Groups["name"].Value, m.Groups["version"].Value);
            }
        }

        if (name.StartsWith("Dockerfile", StringComparison.Ordinal) || filename.StartsWith(".github/workflows/", StringComparison.Ordinal) || name.EndsWith(".yaml", StringComparison.Ordinal) || name.EndsWith(".yml", StringComparison.Ordinal))
        {
            foreach (Match m in Image().Matches(line))
            {
                yield return new Candidate("Docker", m.Groups["name"].Value, m.Groups["version"].Value);
            }
        }
        if (filename.StartsWith(".github/workflows/", StringComparison.Ordinal) || filename.StartsWith(".github/actions/", StringComparison.Ordinal))
        {
            foreach (Match m in Action().Matches(line))
            {
                yield return new Candidate("GitHub Actions", m.Groups["name"].Value, m.Groups["version"].Value);
            }
        }
    }

    internal static string UpdateType(string? from, string to)
    {
        if (from is null)
        {
            return "pin";
        }
        if (IsDigest(from) || IsDigest(to))
        {
            return "digest";
        }
        var a = Numbers(from);
        var b = Numbers(to);
        if (a is null || b is null)
        {
            return "pin";
        }
        if (a[0] != b[0])
        {
            return "major";
        }
        if (a[1] != b[1])
        {
            return "minor";
        }
        return a[2] != b[2] ? "patch" : "pin";
    }

    private static bool IsDigest(string value) => value.StartsWith("sha256:", StringComparison.Ordinal) || Digest().IsMatch(value);

    private static int[]? Numbers(string version)
    {
        var m = SemVer().Match(version);
        if (!m.Success)
        {
            return null;
        }
        return
        [
            int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
            m.Groups[2].Success ? int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) : 0,
            m.Groups[3].Success ? int.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) : 0,
        ];
    }

    [GeneratedRegex(@"(?:Include|Update)\s*=\s*""(?<name>[^""]+)""[^>]*?Version\s*=\s*""(?<version>[^""]+)""")]
    private static partial Regex NuGet();

    [GeneratedRegex(@"""(?<name>(?:@[^/""]+/)?[^""]+)""\s*:\s*""[~^]?(?<version>\d[^""]*)""")]
    private static partial Regex Npm();

    [GeneratedRegex(@"^\s*(?<name>[A-Za-z0-9_.\-]+)\s*(?:\[[^\]]*\])?\s*==\s*(?<version>[^\s;\\]+)")]
    private static partial Regex PyPi();

    [GeneratedRegex(@"^\s*(?:require\s+)?(?<name>[a-z0-9.\-]+\.[a-z]+/[^\s]+)\s+(?<version>v\d[^\s]*)")]
    private static partial Regex Go();

    [GeneratedRegex(@"(?:^|[\s'""=@])(?<name>(?:[a-z0-9.\-]+(?::\d+)?/)?[a-z0-9_]+(?:[./][a-z0-9_.\-]+)*):(?<version>v?\d[\w.\-]*)")]
    private static partial Regex Image();

    [GeneratedRegex(@"uses:\s*['""]?(?<name>[\w.\-]+/[\w.\-]+(?:/[\w.\-]+)*)@(?<version>[^\s'""]+)")]
    private static partial Regex Action();

    [GeneratedRegex(@"^[0-9a-f]{40}$")]
    private static partial Regex Digest();

    [GeneratedRegex(@"^v?(\d+)(?:\.(\d+))?(?:\.(\d+))?")]
    private static partial Regex SemVer();
}
