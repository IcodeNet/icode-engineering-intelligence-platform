using System.Text;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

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
/// and at most <see cref="MaxLineLength"/> + 1 characters of a line are kept (the extra character tells a caller that the line is longer than <see cref="MaxLineLength"/>), so a very long line is never held in memory.
/// </summary>
public static class SafeFileReader
{
    /// <summary>Largest file read, in bytes.</summary>
    public const long MaxFileBytes = SafeReadLimits.MaxFileBytes;

    /// <summary>Longest line a caller works with, in characters. The reader keeps one more, so that a caller can tell that a line is longer; the rest of a line is dropped.</summary>
    public const int MaxLineLength = CustomRuleLimits.MaxLineLength;

    /// <summary>
    /// Checks a repository-relative path without reading it. <paramref name="fullPath"/> is the resolved path when the status is <see cref="SafeReadStatus.Ok"/>.
    /// A file larger than <paramref name="maxBytes"/> gives <see cref="SafeReadStatus.TooLarge"/>.
    /// </summary>
    public static SafeReadStatus Check(string repoRoot, string relativePath, out string fullPath, long maxBytes = MaxFileBytes)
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
            if (new FileInfo(full).Length > maxBytes)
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
