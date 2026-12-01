namespace ReviewHost.Core;

/// <summary>
/// Turns an <see cref="ImportReference"/> into the names it can be matched by and matches them against a configured target.
/// A relative TypeScript, JavaScript or Python import resolves against the directory of the importing file to a repository path;
/// a TypeScript or JavaScript import also resolves through the <c>paths</c> and <c>baseUrl</c> of a <see cref="TsConfigPaths"/>.
/// Matching compares whole segments (split on <c>/</c>, <c>\</c> and <c>.</c>), case-sensitively, anywhere in the name, so
/// <c>src/server/db</c> matches <c>src/server/db/orders</c> and <c>Acme.Server.Db</c> matches <c>Acme.Server.Db.Orders</c>, not <c>src/server/dbx</c>.
/// </summary>
public static class ImportResolver
{
    /// <summary>The names an import can be matched by, most specific first. Empty when a relative import leaves the repository.</summary>
    public static IReadOnlyList<string> Candidates(ImportLanguage language, ImportReference import, string filePath, TsConfigPaths? tsConfig)
    {
        var specifier = import.Specifier;
        if (language == ImportLanguage.Script)
        {
            if (IsScriptRelative(specifier))
            {
                var resolved = Combine(DirectoryOf(filePath), specifier);
                return resolved == null ? new List<string>() : new List<string> { resolved };
            }
            var names = new List<string> { specifier };
            if (tsConfig != null)
            {
                foreach (var name in tsConfig.Resolve(specifier))
                {
                    if (!names.Contains(name))
                        names.Add(name);
                }
            }
            return names;
        }
        if (language == ImportLanguage.Python && specifier.StartsWith('.'))
        {
            var resolved = ResolvePythonRelative(specifier, filePath);
            return resolved == null ? new List<string>() : new List<string> { resolved };
        }
        return new List<string> { specifier };
    }

    /// <summary>Returns the first candidate that contains <paramref name="target"/> as whole segments, or null.</summary>
    public static string? FindMatch(IReadOnlyList<string> candidates, string target)
    {
        var wanted = Segments(target);
        if (wanted.Count == 0)
            return null;
        foreach (var candidate in candidates)
        {
            if (ContainsRun(Segments(candidate), wanted))
                return candidate;
        }
        return null;
    }

    internal static List<string> Segments(string text) =>
        text.Split(new[] { '/', '\\', '.' }, StringSplitOptions.RemoveEmptyEntries).ToList();

    private static bool ContainsRun(List<string> haystack, List<string> needle)
    {
        for (var start = 0; start + needle.Count <= haystack.Count; start++)
        {
            var all = true;
            for (var k = 0; k < needle.Count; k++)
            {
                if (!string.Equals(haystack[start + k], needle[k], StringComparison.Ordinal))
                {
                    all = false;
                    break;
                }
            }
            if (all)
                return true;
        }
        return false;
    }

    internal static bool IsScriptRelative(string specifier) =>
        specifier is "." or ".." || specifier.StartsWith("./", StringComparison.Ordinal) || specifier.StartsWith("../", StringComparison.Ordinal);

    /// <summary>The directory part of a repository-relative path, with forward slashes; empty for a file at the root.</summary>
    public static string DirectoryOf(string path)
    {
        var p = path.Replace('\\', '/');
        var slash = p.LastIndexOf('/');
        return slash < 0 ? "" : p[..slash];
    }

    /// <summary>
    /// Applies a relative path (<c>.</c> and <c>..</c> segments allowed) to a repository-relative directory. Returns null when the
    /// result would leave the repository.
    /// </summary>
    internal static string? Combine(string directory, string relative)
    {
        var parts = new List<string>(directory.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var segment in relative.Replace('\\', '/').Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
            {
                if (parts.Count == 0)
                    return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(segment);
        }
        return string.Join('/', parts);
    }

    /// <summary>One leading dot is the package of the importing file, each further dot is one level up.</summary>
    internal static string? ResolvePythonRelative(string specifier, string filePath)
    {
        var dots = 0;
        while (dots < specifier.Length && specifier[dots] == '.')
            dots++;
        var parts = new List<string>(DirectoryOf(filePath).Split('/', StringSplitOptions.RemoveEmptyEntries));
        var up = dots - 1;
        if (up > parts.Count)
            return null;
        parts.RemoveRange(parts.Count - up, up);
        parts.AddRange(specifier[dots..].Split('.', StringSplitOptions.RemoveEmptyEntries));
        return string.Join('/', parts);
    }
}
