namespace ReviewHost.Core;

/// <summary>
/// Decides whether a path lies inside a root by where it leads as well as by how it is spelled. Every symbolic link or reparse point in the path and in the root is
/// followed to its final target, so a path spelled outside the pull request checkout that leads into it (a link outside the checkout, or the checkout reached
/// through another name for its directory) counts as inside. A path whose links cannot be followed (a loop, or a link that cannot be read) counts as inside, so
/// the checks that use this fail closed.
/// </summary>
public static class PathContainment
{
    /// <summary>The most links followed while one path is resolved; a longer chain counts as a loop.</summary>
    public const int MaxLinks = 40;

    /// <summary>
    /// True when <paramref name="path"/> is <paramref name="root"/> or under it as spelled (<see cref="IsLexicallyInside"/>), or when the path passes through the
    /// real directory of the root, or anything under it, at any step on the way to its final target, or when a link on the way cannot be followed. A blank root
    /// contains nothing.
    /// </summary>
    public static bool IsInside(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
            return false;
        if (IsLexicallyInside(path, root))
            return true;
        if (!TryRealPath(root, out var realRoot))
            return true;
        try
        {
            // Every directory the path passes through on the way to its final target counts, so a path that enters the checkout and leaves it again through
            // a link inside it is inside too.
            var links = 0;
            var visited = new List<string>();
            Resolve(Path.GetFullPath(path), ref links, visited);
            return visited.Any(step => IsLexicallyInside(step, realRoot));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>True when the full form of <paramref name="path"/> is <paramref name="root"/> or under it, by spelling alone (no link is followed).</summary>
    public static bool IsLexicallyInside(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
            return false;
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return !(relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative));
    }

    /// <summary>
    /// The full path with every link component replaced by its final target, component by component from the root of the file system. Components that do not exist
    /// are kept as spelled. False when a link cannot be followed or the chain is longer than <see cref="MaxLinks"/>.
    /// </summary>
    public static bool TryRealPath(string path, out string realPath)
    {
        realPath = "";
        try
        {
            var links = 0;
            realPath = Resolve(Path.GetFullPath(path), ref links, null);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The part of <paramref name="path"/> below the deepest of its parent directories whose real path is the real path of <paramref name="root"/>, or null when no
    /// parent resolves to the root itself. A path that names the checkout through another name for its directory gives the rest of the path, so the components inside
    /// the checkout can still be checked one by one; a path that enters the checkout through a link to a directory or file inside it gives null.
    /// </summary>
    public static string? RelativeToRoot(string path, string root)
    {
        if (!TryRealPath(root, out var realRoot))
            return null;
        var full = Path.GetFullPath(path);
        for (var parent = Path.GetDirectoryName(full); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
        {
            if (TryRealPath(parent, out var realParent) && Path.GetRelativePath(realRoot, realParent) == ".")
                return Path.GetRelativePath(parent, full);
        }
        return null;
    }

    private static string Resolve(string full, ref int links, List<string>? visited)
    {
        var current = Path.GetPathRoot(full) ?? "";
        var parts = full[current.Length..].Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            var target = info.LinkTarget;
            if (target == null)
            {
                visited?.Add(current);
                continue;
            }
            if (++links > MaxLinks)
                throw new IOException("Too many symbolic links.");
            var targetFull = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(Path.GetDirectoryName(current) ?? "", target));
            current = Resolve(targetFull, ref links, visited);
        }
        return current;
    }
}
