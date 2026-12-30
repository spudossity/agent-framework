namespace DependencySteward;

internal sealed record MirrorPair(string Source, string Target);

internal static class Mirrors
{
    public static IReadOnlyList<MirrorPair> Parse(string yaml)
    {
        var pairs = new List<MirrorPair>();
        Entry? entry = null;
        var count = 0;
        var lines = yaml.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            if (line == "-" || line.StartsWith("- ", StringComparison.Ordinal))
            {
                Finish(entry, pairs);
                entry = new Entry(++count);
                line = line[1..].Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }
            }
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || (colon + 1 < line.Length && line[colon + 1] != ' '))
            {
                throw Malformed(i + 1, line);
            }
            var key = line[..colon];
            var value = Scalar(line[(colon + 1)..]);
            if (value.StartsWith('[') || value.StartsWith('{'))
            {
                throw Malformed(i + 1, line);
            }
            if (entry is null)
            {
                if (key is "source" or "target")
                {
                    throw Malformed(i + 1, line);
                }
                continue;
            }
            if (key == "source")
            {
                entry.Source = entry.Source is null ? value : throw Malformed(i + 1, line);
            }
            else if (key == "target")
            {
                entry.Target = entry.Target is null ? value : throw Malformed(i + 1, line);
            }
        }
        Finish(entry, pairs);
        if (pairs.Count == 0)
        {
            throw new MirrorConfigException("mirror/images.yaml has no mirror entries");
        }
        return pairs;
    }

    private static void Finish(Entry? entry, List<MirrorPair> pairs)
    {
        if (entry is null)
        {
            return;
        }
        var missing = (string.IsNullOrEmpty(entry.Source), string.IsNullOrEmpty(entry.Target)) switch
        {
            (true, true) => "source and target",
            (true, false) => "source",
            (false, true) => "target",
            _ => null,
        };
        if (missing is not null)
        {
            throw new MirrorConfigException($"mirror/images.yaml entry {entry.Number} ({(string.IsNullOrEmpty(entry.Source) ? null : entry.Source) ?? (string.IsNullOrEmpty(entry.Target) ? null : entry.Target) ?? "no source or target"}) is missing {missing}");
        }
        var duplicate = pairs.FindIndex(p => p.Source == entry.Source);
        if (duplicate >= 0)
        {
            throw new MirrorConfigException($"mirror/images.yaml entries {duplicate + 1} and {entry.Number} have duplicate source {entry.Source}");
        }
        pairs.Add(new MirrorPair(entry.Source!, entry.Target!));
    }

    private static MirrorConfigException Malformed(int line, string text) =>
        new($"mirror/images.yaml is malformed at line {line}: {text}");

    private static string Scalar(string value)
    {
        value = value.Trim();
        var comment = value.IndexOf(" #", StringComparison.Ordinal);
        if (comment >= 0)
        {
            value = value[..comment].Trim();
        }
        return value.Trim('"', '\'');
    }

    private sealed class Entry(int number)
    {
        public int Number { get; } = number;
        public string? Source { get; set; }
        public string? Target { get; set; }
    }

    public static string Tag(string image)
    {
        var at = image.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            return image[(at + 1)..];
        }
        var colon = image.LastIndexOf(':');
        return colon > image.LastIndexOf('/') ? image[(colon + 1)..] : "";
    }

    private static string Repository(string image)
    {
        var at = image.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            image = image[..at];
        }
        var colon = image.LastIndexOf(':');
        return colon > image.LastIndexOf('/') ? image[..colon] : image;
    }

    public static bool Touches(string patch, MirrorPair pair)
    {
        var repositories = new[] { Repository(pair.Source), Repository(pair.Target) };
        return patch.Split('\n')
            .Where(l => l.StartsWith('+') || l.StartsWith('-'))
            .Any(l => repositories.Any(r => l.Contains(r + ":", StringComparison.Ordinal) || l.Contains(r + "@", StringComparison.Ordinal)));
    }
}
