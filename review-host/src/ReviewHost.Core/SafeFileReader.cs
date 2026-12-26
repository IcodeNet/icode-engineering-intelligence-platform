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
/// <see cref="MaxFileBytes"/> bytes (a git checkout holds only regular files, symbolic links and submodule directories). A named pipe (FIFO),
/// a socket and a character or block device are not regular files: on Linux and macOS the type is read with <c>lstat</c>, and the open
/// itself never waits and confirms the type of the open file (see <see cref="OpenForRead"/>), so such a file is refused without waiting.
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

            var type = TypeStatus(full);
            if (type != SafeReadStatus.Ok)
                return type;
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

    // Ok for a regular file. On Linux and macOS, .NET gives a named pipe, a socket and a device the attributes of a regular file, so the type comes from lstat there.
    private static SafeReadStatus TypeStatus(string full)
    {
        if ((File.GetAttributes(full) & (FileAttributes.Directory | FileAttributes.Device)) != 0)
            return SafeReadStatus.NotRegularFile;
        return UnixFileTypes.Supported ? UnixStatus(full) : SafeReadStatus.Ok;
    }

    private static SafeReadStatus UnixStatus(string full) => UnixFileTypes.KindOf(full) switch
    {
        UnixFileKind.Regular => SafeReadStatus.Ok,
        UnixFileKind.Missing => SafeReadStatus.Missing,
        UnixFileKind.SymbolicLink => SafeReadStatus.SymbolicLink,
        _ => SafeReadStatus.NotRegularFile,
    };

    /// <summary>
    /// Opens a path that <see cref="Check"/> accepted, for reading. On Linux and macOS the open never waits (a named pipe put in place
    /// after the check does not block it), does not follow a symbolic link at the last part of the path, and is refused unless the
    /// open file is a regular file; null is returned with the reason in <paramref name="status"/>. Elsewhere the file is opened as usual.
    /// </summary>
    internal static FileStream? OpenForRead(string fullPath, out SafeReadStatus status)
    {
        if (!UnixFileTypes.Supported)
        {
            status = SafeReadStatus.Ok;
            return new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        var handle = UnixFileTypes.OpenRegular(fullPath, out status);
        if (handle == null)
            return null;
        try
        {
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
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
            using var stream = OpenForRead(full, out var opened);
            if (stream == null)
                return SafeReadResult.Skipped(opened);
            var lines = new List<SafeLine>();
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
            using var stream = OpenForRead(full, out var opened);
            if (stream == null)
                return SafeReadResult.Skipped(opened);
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
