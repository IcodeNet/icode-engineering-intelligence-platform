using System.Diagnostics;
using System.Text;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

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

    /// <summary>Returns list of changed file paths (git diff --name-only base head).</summary>
    public static IReadOnlyList<string> GetChangedFiles(string repoRoot, string baseSha, string headSha)
    {
        var output = RunGit(repoRoot, "diff", "--name-only", baseSha, headSha);
        if (string.IsNullOrWhiteSpace(output))
            return Array.Empty<string>();
        return output
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
    }

    /// <summary>
    /// Filter paths to those under size limit and not binary (by extension). A file over the size limit is recorded in <paramref name="limits"/>
    /// (when given) as one skipped entry with the number of such files; a binary file or a deleted file is left out without a record.
    /// </summary>
    public static IReadOnlyList<string> FilterForReview(string repoRoot, IReadOnlyList<string> paths, AnalysisLimits? limits = null)
    {
        var maxBytes = DefaultMaxFileBytes;
        var env = Environment.GetEnvironmentVariable("EIP_MAX_FILE_BYTES");
        if (!string.IsNullOrWhiteSpace(env) && long.TryParse(env.Trim(), out var parsed) && parsed > 0)
            maxBytes = parsed;

        var result = new List<string>();
        var tooLarge = 0;
        foreach (var path in paths)
        {
            if (IsBinaryPath(path))
                continue;
            var fullPath = Path.Combine(repoRoot, path.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (!File.Exists(fullPath))
                    continue;
                var fi = new FileInfo(fullPath);
                if (fi.Length > maxBytes)
                {
                    tooLarge++;
                    continue;
                }
            }
            catch
            {
                continue;
            }
            result.Add(path);
        }
        if (tooLarge > 0)
            limits?.Record("Diff", AnalysisLimitKinds.Skip, $"{tooLarge} changed file(s) are larger than {maxBytes} bytes (EIP_MAX_FILE_BYTES) and were not read by any check.", tooLarge);
        return result;
    }

    /// <summary>
    /// Returns the unified diff (<c>git diff base head</c>) in a fixed shape: no colour, no external diff or text conversion drivers,
    /// <c>a/</c> and <c>b/</c> path prefixes whatever the runner's git configuration says, and unquoted non-ASCII paths.
    /// </summary>
    public static string? GetUnifiedDiff(string repoRoot, string baseSha, string headSha)
    {
        var output = RunGit(repoRoot, "-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", "--no-textconv",
            "--src-prefix=a/", "--dst-prefix=b/", baseSha, headSha);
        return string.IsNullOrWhiteSpace(output) ? null : output;
    }

    private static string RunGit(string repoRoot, params string[] args)
    {
        if (!Directory.Exists(Path.Combine(repoRoot, ".git")))
            return string.Empty;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process == null)
                return string.Empty;

            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(TimeSpan.FromSeconds(30));

            return process.ExitCode == 0 ? stdout : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
