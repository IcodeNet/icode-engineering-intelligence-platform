using System.Diagnostics;
using System.Text;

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

    /// <summary>Filter paths to those under size limit and not binary (by extension).</summary>
    public static IReadOnlyList<string> FilterForReview(string repoRoot, IReadOnlyList<string> paths)
    {
        var maxBytes = DefaultMaxFileBytes;
        var env = Environment.GetEnvironmentVariable("EIP_MAX_FILE_BYTES");
        if (!string.IsNullOrWhiteSpace(env) && long.TryParse(env.Trim(), out var parsed) && parsed > 0)
            maxBytes = parsed;

        var result = new List<string>();
        foreach (var path in paths)
        {
            var ext = Path.GetExtension(path);
            if (BinaryExtensions.Contains(ext))
                continue;
            var fullPath = Path.Combine(repoRoot, path.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (!File.Exists(fullPath))
                    continue;
                var fi = new FileInfo(fullPath);
                if (fi.Length > maxBytes)
                    continue;
            }
            catch
            {
                continue;
            }
            result.Add(path);
        }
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
