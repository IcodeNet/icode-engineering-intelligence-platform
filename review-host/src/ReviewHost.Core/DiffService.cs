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

/// <summary>
/// The changed files and the diff of a pull request, read by <see cref="DiffService.ReadChange"/>. <see cref="Failure"/> is null when git read them,
/// and otherwise says why it could not, in words fit for a report; the files and the diff are then empty. <see cref="RangeNote"/> is null when the change
/// is measured from the merge base, and otherwise says, in words fit for an Analysis limits entry, what it is measured from instead.
/// </summary>
public sealed record GitChange(IReadOnlyList<string> Files, string? Diff, string? Failure, string? RangeNote = null, string? From = null);

/// <summary>
/// The two commits that <see cref="DiffService.ReadChange"/> compares: <see cref="From"/> and <see cref="To"/>. <see cref="Note"/> is null when
/// <see cref="From"/> is the merge base of the base and head commits, and otherwise says what the change is measured from instead.
/// </summary>
public sealed record ChangeRange(string From, string To, string? Note);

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
        GitOutputText.NameList(RunNameList(repoRoot, baseSha, headSha).Output);

    private static GitRun RunNameList(string repoRoot, string baseSha, string headSha) =>
        RunGit(repoRoot, "-c", "core.quotepath=false", "diff", "--name-only", "-z", baseSha, headSha);

    private static GitRun RunDiff(string repoRoot, string baseSha, string headSha) =>
        RunGit(repoRoot, "-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", "--no-textconv",
            "--src-prefix=a/", "--dst-prefix=b/", baseSha, headSha);

    /// <summary>
    /// The changed files and the diff of the pull request's own change, measured over <see cref="ResolveRange"/> (from the merge base, as
    /// <c>git diff base...head</c>, when the checkout holds it), with <see cref="GitChange.RangeNote"/> set when it is measured otherwise, and
    /// <see cref="GitChange.Failure"/> set when git could not read them: the checkout has no <c>.git</c> folder or file, git could not be run,
    /// did not finish, or exited with an error (a broken <c>.git</c> file, a base or head commit that is not in the checkout, a checkout that git does
    /// not trust because another user owns it). The failure names the exit code and the first line of git's error output. The files and the diff are
    /// then empty, so the caller must say that the review saw no change rather than show an empty review as passed.
    /// </summary>
    public static GitChange ReadChange(string repoRoot, string baseSha, string headSha)
    {
        // The pull request's own change starts at the merge base, as git diff base...head does: a branch that is behind its base would otherwise
        // show the base's newer commits as the pull request undoing them.
        var (range, rangeFailure) = Range(repoRoot, baseSha, headSha);
        if (rangeFailure != null)
            return new GitChange([], null, rangeFailure);
        // A failed read gives no partial view: when either call fails, the change has no files and no diff. When the file list fails, the diff
        // is not run, so a git that hangs costs one deadline, not two.
        var names = RunNameList(repoRoot, range.From, range.To);
        if (names.Failure is { } listFailure)
            return new GitChange([], null, listFailure);
        var diff = RunDiff(repoRoot, range.From, range.To);
        if (diff.Failure is { } failure)
            return new GitChange([], null, failure);
        var text = GitOutputText.Diff(diff.Output);
        return new GitChange(GitOutputText.NameList(names.Output), string.IsNullOrWhiteSpace(text) ? null : text, null, range.Note, range.From);
    }

    /// <summary>
    /// The commits that measure the pull request's own change. The merge base of <paramref name="baseSha"/> and <paramref name="headSha"/> to the head,
    /// when the checkout holds it. A shallow checkout of the pull request's merge commit often does not: the change is then read from the base to that merge
    /// commit (the checkout's <c>HEAD</c>, whose parents are the base and the head), which holds the same change applied to the base. Otherwise the base to
    /// the head, with a note that base commits made after the branch started may show as the pull request undoing them.
    /// </summary>
    public static ChangeRange ResolveRange(string repoRoot, string baseSha, string headSha) =>
        Range(repoRoot, baseSha, headSha).Range;

    // The range, or the failure of a git that could not be run or did not finish (which the other calls would repeat, each at its own deadline).
    // git merge-base exits with an error code both when there is no merge base and when a commit is missing; both fall back, and a missing commit
    // then fails the diff with git's own message.
    private static (ChangeRange Range, string? Failure) Range(string repoRoot, string baseSha, string headSha)
    {
        var mergeBase = RunGit(repoRoot, "merge-base", baseSha, headSha);
        if (mergeBase.Failure == null && FirstWord(mergeBase.Output) is { } from)
            return (new ChangeRange(from, headSha, null), null);
        if (mergeBase.Failure != null && !mergeBase.Failure.StartsWith(ExitedPrefix, StringComparison.Ordinal))
            return (new ChangeRange(baseSha, headSha, null), mergeBase.Failure);
        if (MergeCommitOf(repoRoot, baseSha, headSha) is { } merge)
            return (new ChangeRange(baseSha, merge,
                "The checkout holds no merge base of the base and head commits (a shallow checkout), so the change is read from the base commit to the pull request's merge commit."), null);
        return (new ChangeRange(baseSha, headSha,
            "The checkout holds no merge base of the base and head commits, so the change is read from the base commit to the head commit: base commits made after the branch started may show as the pull request undoing them. Use fetch-depth 0 for the merge base."), null);
    }

    // The start of the failure of a git that ran and exited with an error code (Finish).
    private const string ExitedPrefix = "git exited with code ";

    // The checkout's HEAD when it is the merge commit of the head into the base (its parents are exactly the base and the head, in that order); otherwise null.
    // The parents are read from the commit object itself, because a shallow checkout hides them from HEAD^1.
    private static string? MergeCommitOf(string repoRoot, string baseSha, string headSha)
    {
        var commit = RunGit(repoRoot, "cat-file", "commit", "HEAD");
        if (commit.Failure != null)
            return null;
        var parents = Encoding.UTF8.GetString(commit.Output).Split('\n')
            .TakeWhile(line => line.Length > 0)
            .Where(line => line.StartsWith("parent ", StringComparison.Ordinal))
            .Select(line => line["parent ".Length..].Trim())
            .ToList();
        if (parents.Count != 2 || !SameCommit(repoRoot, parents[0], baseSha) || !SameCommit(repoRoot, parents[1], headSha))
            return null;
        var head = RunGit(repoRoot, "rev-parse", "--verify", "--quiet", "HEAD^{commit}");
        return head.Failure == null ? FirstWord(head.Output) : null;
    }

    // True when the full object name equals the commit that the given name (a full or short object name, or a ref) resolves to.
    private static bool SameCommit(string repoRoot, string objectName, string name)
    {
        var resolved = RunGit(repoRoot, "rev-parse", "--verify", "--quiet", name + "^{commit}");
        return resolved.Failure == null && string.Equals(FirstWord(resolved.Output), objectName, StringComparison.OrdinalIgnoreCase);
    }

    // The first whitespace-separated word of git's output, or null when there is none.
    private static string? FirstWord(byte[] output)
    {
        var text = Encoding.UTF8.GetString(output).Trim();
        if (text.Length == 0)
            return null;
        var end = text.IndexOfAny([' ', '\n', '\r', '\t']);
        return end < 0 ? text : text[..end];
    }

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
        var output = GitOutputText.Diff(RunDiff(repoRoot, baseSha, headSha).Output);
        return string.IsNullOrWhiteSpace(output) ? null : output;
    }

    // A checkout has .git as a folder, or as a file that points to the repository: a linked worktree (git worktree add) or a submodule has the file.
    private static bool IsGitCheckout(string repoRoot)
    {
        var git = Path.Combine(repoRoot, ".git");
        return Directory.Exists(git) || File.Exists(git);
    }

    /// <summary>
    /// Records that git could not read the change: an Analysis limits entry (area <c>Diff</c>) in every run, and an <c>EIP-Config</c> note in
    /// <paramref name="warnings"/> that says whether the gate fails. Returns <paramref name="gating"/>: a gating run fails, so a checkout that git cannot
    /// read never shows as an empty, passing review; an advisory run reports the failure and does not fail.
    /// </summary>
    public static bool RecordFailure(string failure, AnalysisLimits limits, ICollection<string> warnings, bool gating)
    {
        limits.Record("Diff", AnalysisLimitKinds.Skip,
            $"git could not read the change between the base and head commits ({failure}), so the review has no changed files and no diff, and no check saw the pull request.");
        warnings.Add(gating
            ? $"git could not read the change between the base and head commits ({failure}); no check saw the pull request, so the gate fails."
            : $"git could not read the change between the base and head commits ({failure}); no check saw the pull request. This run is advisory, so it does not fail.");
        return gating;
    }

    /// <summary>
    /// Extra environment variables for the git calls of the current flow of work, for tests only (for example <c>GIT_TEST_ASSUME_DIFFERENT_OWNER</c>,
    /// which makes git treat the checkout as owned by another user). Per flow with <see cref="AsyncLocal{T}"/>, so tests that run in parallel do not see it.
    /// </summary>
    internal static readonly AsyncLocal<IReadOnlyDictionary<string, string>?> GitEnvironmentForTests = new();

    // The bytes git writes to standard output, or none with the reason when git fails. They are not decoded here: a file name in them may not be valid UTF-8.
    private static GitRun RunGit(string repoRoot, params string[] args)
    {
        if (!IsGitCheckout(repoRoot))
            return GitRun.Failed("the checkout has no .git folder or file");
        try
        {
            using var process = Process.Start(StartInfo(repoRoot, args));
            return process == null ? GitRun.Failed("git could not be started") : Finish(process, GitTimeout());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return GitRun.Failed($"git could not be run ({ex.Message})");
        }
    }

    private static ProcessStartInfo StartInfo(string repoRoot, string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = GitExecutableForTests.Value ?? "git",
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        foreach (var (name, value) in GitEnvironmentForTests.Value ?? new Dictionary<string, string>())
            psi.Environment[name] = value;
        return psi;
    }

    /// <summary>The default limit on one git call, in seconds (<c>EIP_GIT_TIMEOUT_SECONDS</c> sets another).</summary>
    public const int DefaultGitTimeoutSeconds = 120;

    // The most EIP_GIT_TIMEOUT_SECONDS may set: one hour.
    private const int MaxGitTimeoutSeconds = 3600;

    /// <summary>A path to run in place of git, for tests only (a script that hangs, for example). Per flow of work, as <see cref="GitEnvironmentForTests"/>.</summary>
    internal static readonly AsyncLocal<string?> GitExecutableForTests = new();

    /// <summary>A limit on one git call in place of <see cref="GitTimeout"/>, for tests only, so a test of a hanging git is fast.</summary>
    internal static readonly AsyncLocal<TimeSpan?> GitTimeoutForTests = new();

    /// <summary>
    /// The longest one git call may take: <see cref="DefaultGitTimeoutSeconds"/>, or a whole number of seconds from 1 to 3600 in <c>EIP_GIT_TIMEOUT_SECONDS</c>
    /// (any other value is ignored). A call that takes longer is stopped, git and every process it started, and is a failure.
    /// </summary>
    public static TimeSpan GitTimeout()
    {
        if (GitTimeoutForTests.Value is { } forTests)
            return forTests;
        return TimeSpan.FromSeconds(TimeoutSeconds(Environment.GetEnvironmentVariable("EIP_GIT_TIMEOUT_SECONDS")) ?? DefaultGitTimeoutSeconds);
    }

    // The seconds that a value of EIP_GIT_TIMEOUT_SECONDS sets: a whole number from 1 to 3600, spaces around it ignored; null for any other value.
    private static int? TimeoutSeconds(string? value) =>
        int.TryParse(value?.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
        && seconds is >= 1 and <= MaxGitTimeoutSeconds ? seconds : null;

    /// <summary>
    /// The <c>EIP-Config</c> note for a value of <c>EIP_GIT_TIMEOUT_SECONDS</c> that is set but cannot be used (not a whole number, or outside 1 to 3600
    /// seconds), saying that the default of <see cref="DefaultGitTimeoutSeconds"/> seconds is used; null when the variable is unset, blank or usable.
    /// </summary>
    public static string? GitTimeoutWarning(string? value) =>
        string.IsNullOrWhiteSpace(value) || TimeoutSeconds(value) != null
            ? null
            : $"EIP_GIT_TIMEOUT_SECONDS: '{PolicyLoader.SanitiseForMessage(value.Trim())}' is not a whole number of seconds from 1 to {MaxGitTimeoutSeconds}; each git call is limited to {DefaultGitTimeoutSeconds} seconds.";

    // Reads standard output and standard error at the same time, so a git that writes much to either never waits on the other, and waits for the
    // reads and the exit together under one deadline. A git that is still running at the deadline, even with its pipes open, is stopped with every
    // process it started.
    private static GitRun Finish(Process process, TimeSpan deadline)
    {
        using var stdout = new MemoryStream();
        var output = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        var errors = process.StandardError.ReadToEndAsync();
        if (!Completes(Task.WhenAll(output, errors, process.WaitForExitAsync()), deadline, out var readFailure))
        {
            Stop(process);
            return GitRun.Failed(readFailure ?? $"git did not finish within {deadline.TotalSeconds:0.###} second(s)");
        }
        return process.ExitCode == 0
            ? new GitRun(stdout.ToArray(), null)
            : GitRun.Failed($"{ExitedPrefix}{process.ExitCode}: {FirstLine(errors.Result)}");
    }

    // True when the work completes by the deadline; false, with the reason when a read failed, otherwise.
    private static bool Completes(Task work, TimeSpan deadline, out string? failure)
    {
        failure = null;
        try
        {
            return work.Wait(deadline);
        }
        catch (AggregateException ex)
        {
            failure = $"git's output could not be read ({ex.InnerException?.Message ?? ex.Message})";
            return false;
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It has exited already.
        }
    }

    // The longest first line of git's error output that a failure quotes.
    private const int MaxErrorLength = 300;

    // The first line of git's error output that holds text, at most MaxErrorLength characters, each character that is unsafe in a message (a control
    // or format character) shown as '?'; or a note that there is none.
    private static string FirstLine(string stderr)
    {
        var line = stderr.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (line == null)
            return "no error message";
        var safe = new string(line.Select(c => TextNormaliser.IsUnsafeForMessage(c) ? '?' : c).ToArray());
        return safe.Length <= MaxErrorLength ? safe : safe[..MaxErrorLength] + "...";
    }

    /// <summary>What one git call gave: its standard output, or the reason it failed.</summary>
    private sealed record GitRun(byte[] Output, string? Failure)
    {
        public static GitRun Failed(string reason) => new([], reason);
    }
}
