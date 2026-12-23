namespace DependencySteward;

internal sealed record MirrorPair(string Source, string Target);

internal static class Mirrors
{
    public static IReadOnlyList<MirrorPair> Parse(string yaml)
    {
        var pairs = new List<MirrorPair>();
        string? source = null;
        foreach (var raw in yaml.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('#'))
            {
                continue;
            }
            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                source = null;
                line = line[2..].Trim();
            }
            if (Value(line, "source:") is { } s)
            {
                source = s;
            }
            else if (Value(line, "target:") is { } t && source is not null)
            {
                pairs.Add(new MirrorPair(source, t));
                source = null;
            }
        }
        return pairs;
    }

    private static string? Value(string line, string key)
    {
        if (!line.StartsWith(key, StringComparison.Ordinal))
        {
            return null;
        }
        var value = line[key.Length..].Trim();
        var comment = value.IndexOf(" #", StringComparison.Ordinal);
        if (comment >= 0)
        {
            value = value[..comment].Trim();
        }
        return value.Trim('"', '\'');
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
