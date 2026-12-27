using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Finds the pull requests that last changed the lines a change edits or removes, for the "Related pull requests" section of <c>report.md</c>. It reads
/// the old-side line numbers of the removed lines from the unified diff and runs <c>git blame --porcelain --first-parent</c> on them at the commit the
/// diff starts from (the merge base), one call per file. With <c>--first-parent</c> a line is charged to the commit on the base branch that brought it in,
/// so a merged pull request shows as its merge commit (<c>Merge pull request #n from …</c>) and a squashed one as its <c>(#n)</c> commit. Only the
/// number is taken from the commit subject; the line text and every other field are ignored. Deleted files, binary files and files that do not count
/// towards the review effort are skipped. At most <see cref="DefaultMaxLines"/> lines are blamed, and all calls share a time budget of
/// <see cref="DefaultBudget"/>; reaching either records one <see cref="RelatedPullRequestsMarkdown.LimitArea"/> limit.
/// </summary>
public sealed class ChangedLinesBlamer
{
    /// <summary>The most removed lines one run blames.</summary>
    public const int DefaultMaxLines = 2000;

    /// <summary>The time all blame calls of one run share.</summary>
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex Header = new(@"^([0-9a-f]{40,64}) [0-9]+ [0-9]+(?: [0-9]+)?$", RegexOptions.CultureInvariant, MatchTimeout);

    private readonly IGitRunner _git;
    private readonly int _maxLines;
    private readonly TimeSpan _budget;

    public ChangedLinesBlamer(IGitRunner git, int maxLines = DefaultMaxLines, TimeSpan? budget = null)
    {
        _git = git;
        _maxLines = maxLines > 0 ? maxLines : DefaultMaxLines;
        _budget = budget ?? DefaultBudget;
    }

    /// <summary>The removed lines of one file: its path at the old side and the old-side line numbers, in diff order.</summary>
    internal sealed record RemovedLines(string OldPath, List<int> Lines);

    /// <summary>
    /// The pull requests that last changed the removed lines of <paramref name="unifiedDiff"/> at <paramref name="commit"/> (a validated commit id), most
    /// lines first, then the lower number; at most <see cref="RelatedPullRequestsMarkdown.MaxItems"/>, without <paramref name="thisPullRequest"/>. Null
    /// when no line was traced to a pull request. Only files in <paramref name="files"/> (new-side paths) are read.
    /// </summary>
    public ChangedLinesBlame? Blame(string repoRoot, string commit, string? unifiedDiff, IReadOnlySet<string> files, int? thisPullRequest, AnalysisLimits limits)
    {
        var removed = Parse(unifiedDiff, files);
        var total = removed.Sum(r => r.Lines.Count);
        if (total == 0)
            return null;
        if (total > _maxLines)
            limits.Record(RelatedPullRequestsMarkdown.LimitArea, AnalysisLimitKinds.Cap,
                string.Create(CultureInfo.InvariantCulture, $"Only the first {_maxLines} of the {total} edited or removed lines were traced to the pull requests that last changed them."), _maxLines);

        var counts = new Dictionary<int, int>();
        var traced = 0;
        var failed = false;
        var clock = Stopwatch.StartNew();
        foreach (var file in Take(removed, _maxLines))
        {
            var left = _budget - clock.Elapsed;
            var result = left > TimeSpan.Zero ? _git.Run(repoRoot, Arguments(commit, file), left) : new GitRunResult(-1, "", TimedOut: true);
            if (result.TimedOut)
            {
                limits.Record(RelatedPullRequestsMarkdown.LimitArea, AnalysisLimitKinds.Timeout, "The edited or removed lines were not all traced in time, so the pull requests that last changed them may be missing.");
                break;
            }
            // A file whose history cannot be read is passed over; the other files are still traced, and one limit says so after the loop.
            if (result.ExitCode != 0 || result.Truncated)
            {
                failed = true;
                continue;
            }
            traced += Count(result.StandardOutput, counts, thisPullRequest);
        }
        if (failed)
            limits.Record(RelatedPullRequestsMarkdown.LimitArea, AnalysisLimitKinds.Skip, "The history of some edited or removed lines could not be read, so the pull requests that last changed them may be missing.");

        var ordered = counts
            .Select(kv => new BlamedPullRequest(kv.Key, kv.Value))
            .OrderByDescending(p => p.Lines)
            .ThenBy(p => p.Number)
            .Take(RelatedPullRequestsMarkdown.MaxItems)
            .ToList();
        return ordered.Count == 0 ? null : new ChangedLinesBlame(ordered, traced);
    }

    // The files with their lines cut so that no more than max lines are blamed in all. A file with no line to blame is never yielded: blame with no
    // -L range would read the whole file.
    private static IEnumerable<RemovedLines> Take(IReadOnlyList<RemovedLines> removed, int max)
    {
        var left = max;
        foreach (var file in removed.Where(r => r.Lines.Count > 0))
        {
            if (left <= 0)
                yield break;
            var lines = file.Lines.Take(left).ToList();
            left -= lines.Count;
            yield return file with { Lines = lines };
        }
    }

    // One blame call: the porcelain output of the given lines, each run of consecutive lines as one -L range, at the commit.
    private static List<string> Arguments(string commit, RemovedLines file)
    {
        var arguments = new List<string> { "-c", "core.quotepath=false", "blame", "--porcelain", "--first-parent" };
        foreach (var (start, end) in Ranges(file.Lines))
            arguments.AddRange(["-L", string.Create(CultureInfo.InvariantCulture, $"{start},{end}")]);
        arguments.AddRange([commit, "--", file.OldPath]);
        return arguments;
    }

    /// <summary>The sorted, distinct line numbers as runs of consecutive lines.</summary>
    internal static List<(int Start, int End)> Ranges(IEnumerable<int> lines)
    {
        var ranges = new List<(int Start, int End)>();
        foreach (var line in lines.Where(l => l > 0).Distinct().Order())
        {
            if (ranges.Count > 0 && ranges[^1].End == line - 1)
                ranges[^1] = (ranges[^1].Start, line);
            else
                ranges.Add((line, line));
        }
        return ranges;
    }

    /// <summary>
    /// Counts the blamed lines of porcelain output: every header line (<c>&lt;sha&gt; &lt;old&gt; &lt;new&gt; [&lt;count&gt;]</c>) is one line, charged to
    /// the pull request that the <c>summary</c> of its commit names. Content lines start with a tab and are never read. Returns the number of lines.
    /// </summary>
    internal static int Count(string porcelain, Dictionary<int, int> counts, int? thisPullRequest)
    {
        var summaries = new Dictionary<string, string>(StringComparer.Ordinal);
        var lineCommits = new List<string>();
        string? current = null;
        foreach (var raw in porcelain.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '\t')
                continue;
            var header = Header.Match(line);
            if (header.Success)
            {
                current = header.Groups[1].Value;
                lineCommits.Add(current);
            }
            else if (current != null && line.StartsWith("summary ", StringComparison.Ordinal))
                summaries.TryAdd(current, line["summary ".Length..]);
        }
        foreach (var number in lineCommits.Select(sha => PullRequestOf(summaries, sha)).OfType<int>().Where(n => n != thisPullRequest))
            counts[number] = counts.GetValueOrDefault(number) + 1;
        return lineCommits.Count;
    }

    // The pull request that the summary of the commit names, or null.
    private static int? PullRequestOf(Dictionary<string, string> summaries, string sha) =>
        summaries.TryGetValue(sha, out var subject) && RelatedPullRequestsFinder.TryPullRequest(subject, "", out var number, out _) ? number : null;

    /// <summary>
    /// The removed lines of each file of <paramref name="unifiedDiff"/> that is in <paramref name="files"/> (by its new-side path), keyed in diff order. A
    /// deleted file (<c>+++ /dev/null</c>), a binary file and a file whose old path is not valid UTF-8 (kept in git's quoted form) are left out; a file
    /// with no removed line is kept with an empty list, which <see cref="Blame"/> never passes to git.
    /// </summary>
    internal static List<RemovedLines> Parse(string? unifiedDiff, IReadOnlySet<string> files)
    {
        var reader = new RemovedLineReader(files);
        if (!string.IsNullOrEmpty(unifiedDiff))
        {
            foreach (var line in unifiedDiff.Split('\n'))
                reader.Read(line);
        }
        return reader.Result;
    }

    // Reads a unified diff one line at a time and collects the old-side numbers of the removed lines of each blamed file.
    private sealed class RemovedLineReader(IReadOnlySet<string> files)
    {
        private readonly DiffLineWalker _walker = new();
        private string? _oldPath;
        private RemovedLines? _current;
        private int _oldLine;

        public List<RemovedLines> Result { get; } = [];

        public void Read(string line)
        {
            switch (_walker.Read(line))
            {
                case DiffLineKind.FileHeader:
                    _current = Start(Result, _oldPath, _walker.File, files);
                    break;
                case DiffLineKind.HunkHeader:
                    _oldLine = _walker.HunkOldStart ?? 0;
                    break;
                case DiffLineKind.NewSide:
                    // A context line moves the old side on; an added line does not.
                    if (_walker.AddedCode(line) == null)
                        _oldLine++;
                    break;
                default:
                    ReadOther(line);
                    break;
            }
        }

        // A removed line, an old-side header or the start of a new file section.
        private void ReadOther(string line)
        {
            if (_walker.RemovedCode(line) != null)
                _current?.Lines.Add(_oldLine++);
            else if (line.StartsWith("--- ", StringComparison.Ordinal))
                _oldPath = GitQuotedPath.HeaderPath(line[4..], "a/");
            else if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                (_oldPath, _current) = (null, null);
        }
    }

    // The entry of a new file section, or null when its lines are not blamed.
    private static RemovedLines? Start(List<RemovedLines> result, string? oldPath, string newPath, IReadOnlySet<string> files)
    {
        if (newPath.Length == 0 || oldPath == null || !files.Contains(newPath) || DiffService.IsBinaryPath(newPath) || GitQuotedPath.IsLossy(oldPath))
            return null;
        var entry = new RemovedLines(GitQuotedPath.Normalise(oldPath), []);
        result.Add(entry);
        return entry;
    }
}
