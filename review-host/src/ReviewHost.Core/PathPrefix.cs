using System;

namespace ReviewHost.Core;

/// <summary>Path-prefix matching on whole path segments.</summary>
public static class PathPrefix
{
    /// <summary>Normalises a configured prefix: forward slashes, no trailing slash.</summary>
    public static string Normalize(string? prefix) =>
        (prefix ?? string.Empty).Replace('\\', '/').TrimEnd('/');

    /// <summary>
    /// True when <paramref name="path"/> equals <paramref name="prefix"/> or lies beneath it, compared
    /// case-insensitively on a path-segment boundary. The prefix is normalised first. An empty prefix never matches.
    /// </summary>
    public static bool Matches(string? path, string? prefix)
    {
        var p = Normalize(prefix);
        if (p.Length == 0)
            return false;
        var n = (path ?? string.Empty).Replace('\\', '/');
        if (n.Length == p.Length)
            return string.Equals(n, p, StringComparison.OrdinalIgnoreCase);
        return n.Length > p.Length
            && n[p.Length] == '/'
            && n.StartsWith(p, StringComparison.OrdinalIgnoreCase);
    }
}
