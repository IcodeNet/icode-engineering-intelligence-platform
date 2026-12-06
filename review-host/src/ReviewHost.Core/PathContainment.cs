namespace ReviewHost.Core;

/// <summary>
/// Decides whether a path lies inside a root by where it leads as well as by how it is spelled. Every symbolic link or reparse point in the path and in the root is
/// followed to its final target, so a path spelled outside the pull request checkout that leads into it (a link outside the checkout, or the checkout reached
/// through another name for its directory) counts as inside. A <c>..</c> component applies to the directory that the components before it lead to, as the
/// operating system applies it, so on Linux and macOS <c>link/../policy.yml</c> names the parent of the link's target, not the directory that holds the link; on
/// Windows, which removes <c>..</c> by spelling before it opens a path, it is removed by spelling. <see cref="IsInside"/> also checks the path with <c>..</c>
/// removed by spelling, the form the .NET file APIs open. A path whose links cannot be followed (a loop, a chain longer
/// than <see cref="MaxLinks"/>, an entry that is a link or reparse point whose target cannot be read, or an entry whose type cannot be read) counts as inside, so
/// the checks that use this fail closed.
/// </summary>
public static class PathContainment
{
    /// <summary>The most links followed while one path is resolved; a longer chain counts as a loop.</summary>
    public const int MaxLinks = 40;

    /// <summary>
    /// True when <paramref name="path"/> is <paramref name="root"/> or under it as spelled (<see cref="IsLexicallyInside"/>), or when the path passes through the
    /// real directory of the root, or anything under it, at any step on the way to its final target, or when a link on the way cannot be followed. A path with
    /// a <c>..</c> component is resolved twice, with <c>..</c> applied after the link before it (as the operating system does) and with <c>..</c> removed by
    /// spelling first (as the .NET file APIs do before they open a path), and is inside when either reading is. A blank root contains nothing.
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
            // a link inside it is inside too. The .NET file APIs remove .. by spelling before they open a path, while the operating system and other tools
            // apply it after the link before it, so the path is inside when either reading passes through the checkout.
            foreach (var reading in new[] { Absolute(path), Path.GetFullPath(path) }.Distinct(StringComparer.Ordinal))
            {
                var links = 0;
                var visited = new List<string>();
                Resolve(reading, ref links, visited);
                if (visited.Any(step => IsLexicallyInside(step, realRoot)))
                    return true;
            }
            return false;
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
    /// The full path with every link component replaced by its final target, component by component from the root of the file system, with each <c>..</c> applied
    /// to the directory reached so far. Components that do not exist are kept as spelled. False when a link cannot be followed or the chain is longer than
    /// <see cref="MaxLinks"/>.
    /// </summary>
    public static bool TryRealPath(string path, out string realPath)
    {
        realPath = "";
        try
        {
            var links = 0;
            realPath = Resolve(Absolute(path), ref links, null);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when <paramref name="path"/> has a <c>..</c> component that the operating system applies after following links, so its spelling alone does not say
    /// where it leads. Always false on Windows, which removes <c>..</c> by spelling.
    /// </summary>
    public static bool HasParentComponent(string path) =>
        !OperatingSystem.IsWindows() && !string.IsNullOrEmpty(path) && Split(path).Contains("..");

    /// <summary>
    /// The part of <paramref name="path"/> below the shortest of its leading parts that leads to the real directory of <paramref name="root"/>, or null. The
    /// leading parts are resolved one at a time from the root of the file system; the result is null when one of them passes through anything under the real
    /// root before one leads to the root itself (a link outside the checkout to a directory or file inside it, or a link inside the checkout reached on the way),
    /// when no leading part leads to the root, when the rest is empty or has a <c>..</c> component, or when a link cannot be followed. A path that names the
    /// checkout through another name for its directory gives the rest of the path as spelled, so every component inside the checkout, links included, can still
    /// be checked one by one.
    /// </summary>
    public static string? RelativeToRoot(string path, string root)
    {
        if (!TryRealPath(root, out var realRoot))
            return null;
        try
        {
            var full = Absolute(path);
            var start = Path.GetPathRoot(full) ?? "";
            var parts = Split(full[start.Length..]);
            for (var i = 0; i < parts.Length; i++)
            {
                var links = 0;
                var visited = new List<string>();
                var real = Resolve(Path.Combine(start, Path.Combine(parts[..(i + 1)])), ref links, visited);
                if (visited.Any(step => IsStrictlyInside(step, realRoot)))
                    return null;
                if (Path.GetRelativePath(realRoot, real) != ".")
                    continue;
                var rest = parts[(i + 1)..].Where(part => part != ".").ToArray();
                return rest.Length == 0 || rest.Contains("..") ? null : Path.Combine(rest);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsStrictlyInside(string path, string root) =>
        IsLexicallyInside(path, root) && Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path)) != ".";

    private static string[] Split(string path) =>
        path.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// The absolute form of <paramref name="path"/>. On Linux and macOS no <c>..</c> component is removed by spelling, because the operating system applies it
    /// only after the links before it are followed; Windows removes them by spelling, so <see cref="Path.GetFullPath(string)"/> matches it there.
    /// </summary>
    private static string Absolute(string path)
    {
        if (OperatingSystem.IsWindows())
            return Path.GetFullPath(path);
        return Path.IsPathRooted(path) ? path : Path.Combine(Directory.GetCurrentDirectory(), path);
    }

    private static string Resolve(string path, ref int links, List<string>? visited)
    {
        var current = Path.GetPathRoot(path) ?? "";
        foreach (var part in Split(path[current.Length..]))
        {
            if (part == ".")
                continue;
            if (part == "..")
            {
                // Every link before this component is already followed, so the parent of the directory reached so far is where the operating system goes.
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }
            current = Path.Combine(current, part);
            var target = LinkTarget(current);
            if (target == null)
            {
                visited?.Add(current);
                continue;
            }
            if (++links > MaxLinks)
                throw new IOException("Too many symbolic links.");
            // A relative target is relative to the directory that holds the link, which is already a real directory here.
            var parent = Path.GetDirectoryName(current) ?? current;
            current = Resolve(Absolute(Path.IsPathRooted(target) ? target : Path.Combine(parent, target)), ref links, visited);
        }
        return current;
    }

    /// <summary>
    /// The target of the entry at <paramref name="path"/> when it is a link, or null when it is not a link or does not exist. On Linux and macOS
    /// <see cref="FileSystemInfo.LinkTarget"/> gives null, not an exception, when the target cannot be read, so an entry whose attributes say it is a link or
    /// reparse point but whose target is null throws, and so does an entry whose attributes cannot be read.
    /// </summary>
    private static string? LinkTarget(string path)
    {
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        var target = info.LinkTarget;
        if (target != null)
            return target;
        var attributes = info.Attributes;
        if ((int)attributes != -1 && (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A symbolic link or reparse point cannot be read.");
        return null;
    }
}
