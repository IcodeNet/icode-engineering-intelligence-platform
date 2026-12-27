using System.Globalization;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// The diff whose edited or removed lines are traced for related pull requests, the commit the diff starts from (the merge base; the base commit when
/// null), and the caps of the trace: the most lines and the time all its git calls share.
/// </summary>
public sealed record ChangedLinesInput(string? UnifiedDiff, string? Commit, int MaxLines = ChangedLinesBlamer.DefaultMaxLines, TimeSpan? Budget = null);

/// <summary>
/// Finds the merged pull requests that recently touched the files or modules of a change, for the "Related pull requests" section of <c>report.md</c>.
/// It reads the local git history only: one <c>git log --first-parent</c> pass over the base commit, so each entry is a squash or merge commit on the
/// base branch and the commits of the pull request under review are not read. A squash commit names its pull request with a trailing <c>(#n)</c> in the
/// subject; a merge commit with a <c>Merge pull request #n from …</c> subject, and its title is the first line of the body. Other commits (such as rebase
/// merges) name no pull request and are not listed. With the diff, it also asks <see cref="ChangedLinesBlamer"/> for the pull requests that last changed
/// the edited or removed lines. It calls no API, needs no token, fetches nothing and keeps nothing after the run.
/// </summary>
public sealed class RelatedPullRequestsFinder
{
    /// <summary>The most commits one run reads.</summary>
    public const int DefaultMaxCommits = 5000;

    /// <summary>The longest one git call may run.</summary>
    public static readonly TimeSpan DefaultGitTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The id of git's empty tree, the base of a run that reviews the whole tree.</summary>
    public const string EmptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    private const char CommitMarker = '\u0001';
    private const char FieldSeparator = '\u0002';
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex SquashSubject = new(@"\(#([0-9]{1,9})\)\s*$", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex MergeSubject = new(@"^Merge pull request #([0-9]{1,9}) from \S", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex CommitId = new("^[0-9a-f]{7,64}$", RegexOptions.CultureInvariant, MatchTimeout);

    private readonly IGitRunner _git;
    private readonly int _maxCommits;
    private readonly TimeSpan _gitTimeout;

    public RelatedPullRequestsFinder() : this(new ProcessGitRunner())
    {
    }

    public RelatedPullRequestsFinder(IGitRunner git, int maxCommits = DefaultMaxCommits, TimeSpan? gitTimeout = null)
    {
        _git = git;
        _maxCommits = maxCommits > 0 ? maxCommits : DefaultMaxCommits;
        _gitTimeout = gitTimeout ?? DefaultGitTimeout;
    }

    /// <summary>
    /// The related pull requests of a change, or null when there is nothing to list. <paramref name="baseCommit"/> is the base commit of the pull
    /// request (a hexadecimal commit id); without one there is no pull request and nothing is read. Only the files that count towards the review effort
    /// are compared, so documentation, config-only, generated and binary files relate no pull request. A shallow checkout, a history that cannot be read,
    /// a timeout or the commit cap record one <see cref="RelatedPullRequestsMarkdown.LimitArea"/> limit. With <paramref name="changedLines"/>, the lines the
    /// change edits or removes are also traced with <see cref="ChangedLinesBlamer"/> at its commit (the merge base), and the pull requests found there are
    /// listed first and left out of the files list.
    /// </summary>
    public RelatedPullRequestList? Find(
        string repoRoot,
        string? baseCommit,
        IReadOnlyList<string> changedFiles,
        int? thisPullRequest,
        string? repository,
        DateTimeOffset now,
        AnalysisLimits limits,
        ChangedLinesInput? changedLines = null)
    {
        // No pull request (no base commit), or a run that reviews the whole tree against the empty tree (the baseline job): nothing to relate.
        if (string.IsNullOrWhiteSpace(baseCommit) || string.Equals(baseCommit.Trim(), EmptyTree, StringComparison.OrdinalIgnoreCase))
            return null;
        var files = changedFiles
            .Select(DiffAnalysisHelpers.NormalizePath)
            .Where(p => p.Length > 0 && ReviewEffortEstimator.Counts(p))
            .ToHashSet(StringComparer.Ordinal);
        if (files.Count == 0)
            return null;

        var commit = baseCommit.Trim();
        if (!CommitId.IsMatch(commit))
        {
            limits.Record(RelatedPullRequestsMarkdown.LimitArea, AnalysisLimitKinds.Skip, "The base commit is not a commit id, so related pull requests are not listed.");
            return null;
        }
        if (!HistoryReadable(repoRoot, limits))
            return null;

        // The blamer matches the names as the diff writes them, so it gets the changed files as git names them (a backslash kept), classified by
        // their normalised form.
        var blameFiles = changedFiles
            .Where(p => p.Length > 0 && ReviewEffortEstimator.Counts(DiffAnalysisHelpers.NormalizePath(p)))
            .ToHashSet(StringComparer.Ordinal);
        var blame = BlameChangedLines(repoRoot, commit, changedLines, blameFiles, thisPullRequest, limits);
        var listed = blame?.Items.Select(b => b.Number).ToHashSet() ?? [];
        var byFiles = FilesRelated(repoRoot, commit, files, now, limits)
            .Where(r => r.Number != thisPullRequest && !listed.Contains(r.Number))
            .Take(RelatedPullRequestsMarkdown.MaxItems)
            .ToList();
        if (byFiles.Count == 0 && blame == null)
            return null;
        return new RelatedPullRequestList(RelatedPullRequestsMarkdown.IsValidRepository(repository) ? repository : null, byFiles, Blame: blame);
    }

    // False, with one limit, when the checkout is shallow or git cannot say whether it is.
    private bool HistoryReadable(string repoRoot, AnalysisLimits limits)
    {
        var shallow = _git.Run(repoRoot, new[] { "rev-parse", "--is-shallow-repository" }, _gitTimeout);
        if (shallow.TimedOut || shallow.ExitCode != 0)
        {
            limits.Record(RelatedPullRequestsMarkdown.LimitArea, AnalysisLimitKinds.Skip, "The git history could not be read, so related pull requests are not listed.");
            return false;
        }
        if (shallow.StandardOutput.Trim() == "true")
        {
            limits.Record(RelatedPullRequestsMarkdown.LimitArea, AnalysisLimitKinds.Skip, "The checkout is shallow, so related pull requests are not listed; set fetch-depth to 0 to list them.");
            return false;
        }
        return true;
    }

    // The pull requests that last changed the edited or removed lines, or null without a diff or when the commit to blame at is not a commit id.
    private ChangedLinesBlame? BlameChangedLines(string repoRoot, string baseCommit, ChangedLinesInput? changedLines, HashSet<string> files, int? thisPullRequest, AnalysisLimits limits)
    {
        if (changedLines == null || string.IsNullOrEmpty(changedLines.UnifiedDiff))
            return null;
        var at = string.IsNullOrWhiteSpace(changedLines.Commit) ? baseCommit : changedLines.Commit.Trim();
        if (!CommitId.IsMatch(at))
            return null;
        return new ChangedLinesBlamer(_git, changedLines.MaxLines, changedLines.Budget).Blame(repoRoot, at, changedLines.UnifiedDiff, files, thisPullRequest, limits);
    }

    // The merged pull requests of the last WindowDays days that touched the files or modules, in list order (not yet capped).
    private List<RelatedPullRequest> FilesRelated(string repoRoot, string commit, HashSet<string> files, DateTimeOffset now, AnalysisLimits limits)
    {
        var since = now.UtcDateTime.AddDays(-RelatedPullRequestsMarkdown.WindowDays);
        var arguments = new[]
        {
            "-c", "core.quotepath=false",
            "-c", "log.showSignature=false",
            "log",
            "--no-show-signature",
            "--first-parent",
            "--diff-merges=first-parent",
            "--no-renames",
            "--name-only",
            "-z",
            "--since=" + since.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            "--max-count=" + (_maxCommits + 1).ToString(CultureInfo.InvariantCulture),
            "--format=%x01%ct%x02%s%x02%b",
            commit,
            "--"
        };
        var result = _git.Run(repoRoot, arguments, _gitTimeout);
        if (result.TimedOut)
        {
            limits.Record(RelatedPullRequestsMarkdown.LimitArea, AnalysisLimitKinds.Timeout, "The git history was not read in time, so the pull requests that touched the same files or modules are not listed.");
            return [];
        }
        if (result.ExitCode != 0)
        {
            limits.Record(RelatedPullRequestsMarkdown.LimitArea, AnalysisLimitKinds.Skip, "The git history could not be read, so the pull requests that touched the same files or modules are not listed.");
            return [];
        }

        // One commit more than the cap is asked for, so the cap is recorded only when the history really has more.
        var (commits, read) = Parse(result);
        if (read > _maxCommits)
            commits = commits.Take(_maxCommits).ToList();
        if (result.Truncated || read > _maxCommits)
            limits.Record(RelatedPullRequestsMarkdown.LimitArea, AnalysisLimitKinds.Cap,
                string.Create(CultureInfo.InvariantCulture, $"The git history was read up to {_maxCommits} commits, so older pull requests that touched the same files or modules may be missing."), Math.Min(read, _maxCommits));
        return Rank(commits, files, now);
    }

    private static List<RelatedPullRequest> Rank(List<LogCommit> commits, HashSet<string> files, DateTimeOffset now)
    {
        var modules = ModulesOf(files);
        var cutoff = now.AddDays(-RelatedPullRequestsMarkdown.WindowDays);
        var seen = new HashSet<int>();
        var related = new List<RelatedPullRequest>();
        foreach (var c in commits)
        {
            if (c.CommittedAt < cutoff || !TryPullRequest(c.Subject, c.Body, out var number, out var title) || !seen.Add(number))
                continue;
            var touched = c.Files.Where(ReviewEffortEstimator.Counts).ToHashSet(StringComparer.Ordinal);
            var sharedFiles = touched.Count(files.Contains);
            var sharedModules = ModulesOf(touched).Count(modules.Contains);
            if (sharedFiles == 0 && sharedModules == 0)
                continue;
            related.Add(new RelatedPullRequest(number, title, c.CommittedAt, sharedFiles, sharedModules));
        }
        return related
            .OrderByDescending(r => r.SharedFiles)
            .ThenByDescending(r => r.SharedModules)
            .ThenByDescending(r => r.MergedAt)
            .ThenByDescending(r => r.Number)
            .ToList();
    }

    /// <summary>
    /// The pull request number and title of a base-branch commit: a squash commit with a trailing <c>(#n)</c> (the title is the subject before it), or a
    /// merge commit <c>Merge pull request #n from …</c> (the title is the first non-empty line of the body). False for any other commit and for number 0.
    /// </summary>
    internal static bool TryPullRequest(string subject, string body, out int number, out string title)
    {
        number = 0;
        title = "";
        var merge = MergeSubject.Match(subject);
        if (merge.Success)
        {
            number = int.Parse(merge.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
            title = body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
            return Accept(ref number, ref title);
        }
        var squash = SquashSubject.Match(subject);
        if (squash.Success)
        {
            number = int.Parse(squash.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
            title = subject[..squash.Index].Trim();
            return Accept(ref number, ref title);
        }
        return false;
    }

    private static bool Accept(ref int number, ref string title)
    {
        if (number > 0)
            return true;
        number = 0;
        title = "";
        return false;
    }

    private static HashSet<string> ModulesOf(IEnumerable<string> paths) =>
        paths.Select(ReviewEffortEstimator.ModuleOf).Where(m => m != ".").ToHashSet(StringComparer.Ordinal);

    private sealed record LogCommit(DateTimeOffset CommittedAt, string Subject, string Body, List<string> Files);

    /// <summary>
    /// Parses the NUL-separated output of the log pass: an item that starts with <see cref="CommitMarker"/> holds the commit time, subject and body,
    /// separated by <see cref="FieldSeparator"/>, and every other non-empty item is a path that the commit touched relative to its first parent.
    /// </summary>
    private static (List<LogCommit> Commits, int Read) Parse(GitRunResult result)
    {
        var text = result.StandardOutput;
        if (result.Truncated)
        {
            var lastSeparator = text.LastIndexOf('\0');
            text = lastSeparator >= 0 ? text[..(lastSeparator + 1)] : "";
        }

        var commits = new List<LogCommit>();
        var read = 0;
        LogCommit? current = null;
        foreach (var raw in text.Split('\0'))
        {
            var item = raw.StartsWith('\n') ? raw[1..] : raw;
            if (item.Length == 0)
                continue;
            if (item[0] == CommitMarker)
            {
                read++;
                current = null;
                var fields = item[1..].Split(FieldSeparator, 3);
                if (fields.Length == 3 && long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                    && seconds <= 253402300799)
                {
                    current = new LogCommit(DateTimeOffset.FromUnixTimeSeconds(seconds), fields[1], fields[2], new List<string>());
                    commits.Add(current);
                }
                continue;
            }
            current?.Files.Add(item);
        }
        return (commits, read);
    }
}
