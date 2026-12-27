using System.Diagnostics;
using System.Text;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>Why <see cref="DiffService.FilterForReview"/> leaves a changed path out.</summary>
public enum ReviewSkipReason
{
    /// <summary>A binary file by its extension.</summary>
    Binary,

    /// <summary>A file larger than <c>EIP_MAX_FILE_BYTES</c>.</summary>
    OverSizeLimit,

    /// <summary>No regular file at the path in the checkout: a deleted file, a submodule, or a symbolic link to a directory.</summary>
    Missing,

    /// <summary>The file's size could not be read.</summary>
    Unreadable
}

/// <summary>A changed path that <see cref="DiffService.FilterForReview"/> leaves out, and why.</summary>
public sealed record ReviewSkippedFile(string Path, ReviewSkipReason Reason);

/// <summary>The paths that <see cref="DiffService.FilterForReview"/> keeps, in input order, and the paths it leaves out with their reasons.</summary>
public sealed record ReviewFileFilter(IReadOnlyList<string> Kept, IReadOnlyList<ReviewSkippedFile> Skipped);

/// <summary>
/// Git diff service for PR context: changed files and unified diff.
/// FilterForReview skips binaries and files over EIP_MAX_FILE_BYTES.
/// </summary>
public static class DiffService
{
    /// <summary>Default max file size (1 MiB) when EIP_MAX_FILE_BYTES not set.</summary>
    public const long DefaultMaxFileBytes = 1024 * 1024;

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".so", ".dylib", ".bin", ".o", ".obj", ".a", ".lib",
        ".png", ".jpg", ".jpeg", ".gif", ".ico", ".bmp", ".webp", ".svg",
        ".pdf", ".zip", ".gz", ".tar", ".7z", ".rar", ".woff", ".woff2", ".ttf", ".eot",
        ".mp3", ".mp4", ".wav", ".webm", ".mov", ".avi"
    };

    /// <summary>True when <see cref="FilterForReview"/> leaves the path out as binary, by its extension.</summary>
    public static bool IsBinaryPath(string path) => BinaryExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// Returns list of changed file paths (<c>git diff --name-only -z base head</c>). The paths are NUL-separated, so git writes every path as it is,
    /// unquoted: a non-ASCII letter, a tab, a backslash and a trailing space stay part of the name, matching the decoded paths of <see cref="GetUnifiedDiff"/>.
    /// A name that is not valid UTF-8 is written in git's quoted form (<see cref="GitOutputText.NameList"/>), the same text as its key in the diff.
    /// </summary>
    public static IReadOnlyList<string> GetChangedFiles(string repoRoot, string baseSha, string headSha) =>
        GitOutputText.NameList(RunGit(repoRoot, "-c", "core.quotepath=false", "diff", "--name-only", "-z", baseSha, headSha));

    /// <summary>
    /// Filter paths to those under size limit and not binary (by extension). A file over the size limit is recorded in <paramref name="limits"/>
    /// (when given) as one skipped entry with the number of such files; a binary file or a deleted file is left out without a record.
    /// </summary>
    public static IReadOnlyList<string> FilterForReview(string repoRoot, IReadOnlyList<string> paths, AnalysisLimits? limits = null) =>
        Filter(repoRoot, paths, limits).Kept;

    /// <summary>
    /// <see cref="FilterForReview"/> with the reason for each path it leaves out: <see cref="ReviewSkipReason.Binary"/> by extension,
    /// <see cref="ReviewSkipReason.Missing"/> when the checkout has no regular file at the path, <see cref="ReviewSkipReason.Unreadable"/> when its size cannot be read,
    /// and <see cref="ReviewSkipReason.OverSizeLimit"/> above <c>EIP_MAX_FILE_BYTES</c>. The <c>Diff</c> analysis limit counts exactly the
    /// <see cref="ReviewSkipReason.OverSizeLimit"/> entries.
    /// </summary>
    public static ReviewFileFilter Filter(string repoRoot, IReadOnlyList<string> paths, AnalysisLimits? limits = null)
    {
        var maxBytes = DefaultMaxFileBytes;
        var env = Environment.GetEnvironmentVariable("EIP_MAX_FILE_BYTES");
        if (!string.IsNullOrWhiteSpace(env) && long.TryParse(env.Trim(), out var parsed) && parsed > 0)
            maxBytes = parsed;

        var kept = new List<string>();
        var skipped = new List<ReviewSkippedFile>();
        foreach (var path in paths)
        {
            var reason = SkipReason(repoRoot, path, maxBytes);
            if (reason == null)
                kept.Add(path);
            else
                skipped.Add(new ReviewSkippedFile(path, reason.Value));
        }
        var tooLarge = skipped.Count(s => s.Reason == ReviewSkipReason.OverSizeLimit);
        if (tooLarge > 0)
            limits?.Record("Diff", AnalysisLimitKinds.Skip, $"{tooLarge} changed file(s) are larger than {maxBytes} bytes (EIP_MAX_FILE_BYTES) and were not read by any check.", tooLarge);
        return new ReviewFileFilter(kept, skipped);
    }

    // A name that is not valid UTF-8 (GitQuotedPath.IsLossy) is kept without a look at the checkout: its bytes are not this text, and no check opens it.
    // It ends with a quote, so it is never left out as binary: leaving it out would hide it, and its extension as text could be another file's.
    private static ReviewSkipReason? SkipReason(string repoRoot, string path, long maxBytes)
    {
        if (IsBinaryPath(path))
            return ReviewSkipReason.Binary;
        if (GitQuotedPath.IsLossy(path))
            return null;
        try
        {
            var fullPath = Path.Combine(repoRoot, path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath))
                return ReviewSkipReason.Missing;
            return new FileInfo(fullPath).Length > maxBytes ? ReviewSkipReason.OverSizeLimit : null;
        }
        catch
        {
            return ReviewSkipReason.Unreadable;
        }
    }

    /// <summary>
    /// Returns the unified diff (<c>git diff base head</c>) in a fixed shape: no colour, no external diff or text conversion drivers,
    /// <c>a/</c> and <c>b/</c> path prefixes whatever the runner's git configuration says, and unquoted non-ASCII paths. The output is read as bytes
    /// (<see cref="GitOutputText.Diff"/>), so a name that is not valid UTF-8 is written in git's quoted form and never reads as another file's name.
    /// </summary>
    public static string? GetUnifiedDiff(string repoRoot, string baseSha, string headSha)
    {
        var output = GitOutputText.Diff(RunGit(repoRoot, "-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", "--no-textconv",
            "--src-prefix=a/", "--dst-prefix=b/", baseSha, headSha));
        return string.IsNullOrWhiteSpace(output) ? null : output;
    }

    // A checkout has .git as a folder, or as a file that points to the repository: a linked worktree (git worktree add) or a submodule has the file.
    private static bool IsGitCheckout(string repoRoot)
    {
        var git = Path.Combine(repoRoot, ".git");
        return Directory.Exists(git) || File.Exists(git);
    }

    // The bytes git writes to standard output, or none when git fails. They are not decoded here: a file name in them may not be valid UTF-8.
    private static byte[] RunGit(string repoRoot, params string[] args)
    {
        if (!IsGitCheckout(repoRoot))
            return [];

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process == null)
                return [];

            using var stdout = new MemoryStream();
            process.StandardOutput.BaseStream.CopyTo(stdout);
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(TimeSpan.FromSeconds(30));

            return process.ExitCode == 0 ? stdout.ToArray() : [];
        }
        catch
        {
            return [];
        }
    }
}
