using System.Text;

namespace ReviewHost.Core;

/// <summary>Why <see cref="SafeFileReader"/> did or did not read a file.</summary>
public enum SafeReadStatus
{
    /// <summary>The file was read.</summary>
    Ok,
    /// <summary>The file does not exist (a deleted file, for example).</summary>
    Missing,
    /// <summary>The path leaves the repository root.</summary>
    OutsideRepository,
    /// <summary>The path, or one of its parent directories, is a symbolic link or reparse point.</summary>
    SymbolicLink,
    /// <summary>The path is a directory or a device, not a regular file.</summary>
    NotRegularFile,
    /// <summary>The file is larger than <see cref="SafeFileReader.MaxFileBytes"/>.</summary>
    TooLarge
}

/// <summary>One line of a file and its 1-based number.</summary>
public readonly record struct SafeLine(int Number, string Text);

/// <summary>The outcome of a safe read: the status and, when it is <see cref="SafeReadStatus.Ok"/>, the content.</summary>
public sealed record SafeReadResult(SafeReadStatus Status, IReadOnlyList<SafeLine> Lines, string Text)
{
    internal static SafeReadResult Skipped(SafeReadStatus status) => new(status, [], "");
}

/// <summary>
/// Reads files from a pull request checkout without trusting the checkout. A changed path must stay inside the repository root,
/// no component of it may be a symbolic link or reparse point, and it must be a regular file of at most
/// <see cref="MaxFileBytes"/> bytes (a git checkout holds only regular files, symbolic links and submodule directories).
/// Anything else is skipped with a <see cref="SafeReadStatus"/> and no content. Lines split on <c>\n</c> only, as git counts them,
/// and at most <see cref="MaxLineLength"/> characters of a line are kept, so a very long line is never held in memory.
/// </summary>
public static class SafeFileReader
{
    /// <summary>Largest file read, in bytes.</summary>
    public const long MaxFileBytes = CustomRuleLimits.MaxFileBytes;

    /// <summary>Characters kept per line; the rest of a line is dropped.</summary>
    public const int MaxLineLength = CustomRuleLimits.MaxLineLength;

    /// <summary>Checks a repository-relative path without reading it. <paramref name="fullPath"/> is the resolved path when the status is <see cref="SafeReadStatus.Ok"/>.</summary>
    public static SafeReadStatus Check(string repoRoot, string relativePath, out string fullPath)
    {
        fullPath = "";
        try
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                return SafeReadStatus.Missing;

            var root = Path.GetFullPath(repoRoot);
            var full = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar)));
            var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(rootWithSeparator, StringComparison.Ordinal))
                return SafeReadStatus.OutsideRepository;

            var current = root;
            foreach (var part in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(current);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return SafeReadStatus.Missing;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return SafeReadStatus.SymbolicLink;
            }

            var attrs = File.GetAttributes(full);
            if ((attrs & (FileAttributes.Directory | FileAttributes.Device)) != 0)
                return SafeReadStatus.NotRegularFile;
            if (new FileInfo(full).Length > MaxFileBytes)
                return SafeReadStatus.TooLarge;

            fullPath = full;
            return SafeReadStatus.Ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return SafeReadStatus.Missing;
        }
    }

    /// <summary>
    /// Reads the lines of a file. At most <paramref name="maxLines"/> + 1 lines are returned, so a caller can tell that the file
    /// has more. Lines end at <c>\n</c>; a trailing <c>\r</c> is dropped.
    /// </summary>
    public static SafeReadResult ReadLines(string repoRoot, string relativePath, int maxLines = int.MaxValue)
    {
        var status = Check(repoRoot, relativePath, out var full);
        if (status != SafeReadStatus.Ok)
            return SafeReadResult.Skipped(status);

        try
        {
            var lines = new List<SafeLine>();
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var buffer = new char[4096];
            var line = new StringBuilder();
            var number = 1;
            var charsRead = 0L;
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                charsRead += read;
                if (charsRead > MaxFileBytes)
                    return SafeReadResult.Skipped(SafeReadStatus.TooLarge);
                for (var i = 0; i < read; i++)
                {
                    var c = buffer[i];
                    if (c == '\n')
                    {
                        lines.Add(new SafeLine(number++, Finish(line)));
                        if (maxLines < int.MaxValue && number > maxLines + 1)
                            return new SafeReadResult(SafeReadStatus.Ok, lines, "");
                    }
                    else if (line.Length < MaxLineLength + 1)
                    {
                        line.Append(c);
                    }
                }
            }
            if (line.Length > 0)
                lines.Add(new SafeLine(number, Finish(line)));
            return new SafeReadResult(SafeReadStatus.Ok, lines, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return SafeReadResult.Skipped(SafeReadStatus.Missing);
        }
    }

    /// <summary>Reads a whole file as text, with the same checks and the same size cap as <see cref="ReadLines"/>.</summary>
    public static SafeReadResult ReadText(string repoRoot, string relativePath)
    {
        var status = Check(repoRoot, relativePath, out var full);
        if (status != SafeReadStatus.Ok)
            return SafeReadResult.Skipped(status);

        try
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var buffer = new char[4096];
            var text = new StringBuilder();
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (text.Length + read > MaxFileBytes)
                    return SafeReadResult.Skipped(SafeReadStatus.TooLarge);
                text.Append(buffer, 0, read);
            }
            return new SafeReadResult(SafeReadStatus.Ok, [], text.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return SafeReadResult.Skipped(SafeReadStatus.Missing);
        }
    }

    private static string Finish(StringBuilder line)
    {
        var text = line.ToString().TrimEnd('\r');
        line.Clear();
        return text;
    }
}

/// <summary>
/// Counts the files a run skipped because they were not safe to read, so a run reports one note instead of one per file.
/// A missing file is not counted: a deleted file is a normal change.
/// </summary>
public sealed class SafeReadSkips
{
    private int _links;
    private int _notRegular;
    private int _tooLarge;
    private int _outside;

    /// <summary>The number of files skipped.</summary>
    public int Count => _links + _notRegular + _tooLarge + _outside;

    /// <summary>Records the status of one read.</summary>
    public void Record(SafeReadStatus status)
    {
        switch (status)
        {
            case SafeReadStatus.SymbolicLink: _links++; break;
            case SafeReadStatus.NotRegularFile: _notRegular++; break;
            case SafeReadStatus.TooLarge: _tooLarge++; break;
            case SafeReadStatus.OutsideRepository: _outside++; break;
        }
    }

    /// <summary>One sentence for the run, or null when nothing was skipped. <paramref name="prefix"/> names the feature, for example <c>customRules</c>.</summary>
    public string? ToNote(string prefix)
    {
        if (Count == 0)
            return null;
        var parts = new List<string>();
        if (_links > 0)
            parts.Add($"{_links} a symbolic link or under one");
        if (_tooLarge > 0)
            parts.Add($"{_tooLarge} larger than {MaxMegabytes} MB");
        if (_notRegular > 0)
            parts.Add($"{_notRegular} not a regular file");
        if (_outside > 0)
            parts.Add($"{_outside} outside the repository");
        return $"{prefix}: {Count} changed file(s) were not read ({string.Join(", ", parts)})";
    }

    private static long MaxMegabytes => SafeFileReader.MaxFileBytes / (1024 * 1024);
}
