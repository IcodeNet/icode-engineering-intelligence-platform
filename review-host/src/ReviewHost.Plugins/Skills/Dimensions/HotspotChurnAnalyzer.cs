using ReviewHost.Contracts;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Identifies hotspot files by checking recent git commit frequency.
/// Files changed frequently in recent history are defect-prone (CodeScene hotspot concept).
/// One <c>git log --name-only</c> pass reads the history of the whole window, bounded by a commit cap and a timeout;
/// the churn of every changed file comes from that one pass. Documentation, binary and config-only changed files
/// (<see cref="ChangedFileClassifier"/>) are not counted and cannot be the hotspot; the summary names how many were left out. CI and deploy definitions and dependency
/// manifests (<see cref="ChangedFileClassifier.IsPipelineOrDependencyFile"/>) stay counted, because their frequent change is a defect signal.
/// <c>paths.exclude</c> removes its files before the checks run.
/// </summary>
public sealed class HotspotChurnAnalyzer : IBudgetedDimensionAnalyzer
{
    public string Name => "HotspotChurn";

    private const string Area = "PrRisk.HotspotChurn";

    private const double Weight = 1.0;

    private const int DefaultThreshold = 10;
    private const int RecentDays = 90;
    // With `-z`, git ends every item with a NUL and C-quotes no path. `--format=%x01` prints this character as the item that starts each commit.
    private const char CommitMarker = '\u0001';

    /// <summary>The most commits one run reads. A history with more commits in the window gives churn counts that are lower bounds, and the summary says so.</summary>
    public const int DefaultMaxCommits = 20000;

    /// <summary>The longest one git call may run.</summary>
    public static readonly TimeSpan DefaultGitTimeout = TimeSpan.FromSeconds(20);

    private readonly IGitRunner _git;
    private readonly int _maxCommits;
    private readonly TimeSpan _gitTimeout;

    public HotspotChurnAnalyzer() : this(new ProcessGitRunner())
    {
    }

    public HotspotChurnAnalyzer(IGitRunner git, int maxCommits = DefaultMaxCommits, TimeSpan? gitTimeout = null)
    {
        _git = git;
        _maxCommits = maxCommits > 0 ? maxCommits : DefaultMaxCommits;
        _gitTimeout = gitTimeout ?? DefaultGitTimeout;
    }

    public DimensionResult Analyze(ReviewContext context) => Analyze(context, AnalysisBudget.Unlimited());

    public DimensionResult Analyze(ReviewContext context, AnalysisBudget budget)
    {
        var files = context.ChangedFiles.Where(f => !ChangedFileClassifier.IsSkippedForChurn(f)).ToList();
        var skippedFiles = context.ChangedFiles.Count - files.Count;
        var churn = ComputeMaxChurn(context, files, budget);
        if (churn.SkipReason != null)
            return SkippedDimension.Result(Name, "Hotspot churn", churn.SkipReason, Weight);

        var maxChurn = churn.MaxChurn;
        var hotspotFile = churn.HotspotFile;
        var rawScore = NormalizeToUnit(maxChurn, DefaultThreshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (maxChurn >= DefaultThreshold)
        {
            var fileRef = string.IsNullOrEmpty(hotspotFile) ? "" : $" File **`{hotspotFile}`**.";
            findings.Add(new Finding
            {
                Id = "PrRisk-HotspotChurn",
                Severity = Severity.Info,
                Rule = "PrRisk",
                Message = $"Hotspot detected: a changed file has {maxChurn} commits in the last {RecentDays} days (threshold {DefaultThreshold}).{fileRef}",
                File = hotspotFile ?? "",
                Category = "Risk",
                Suggestion = "High-churn files are defect-prone. Prioritize thorough review and consider refactoring.",
                Confidence = 0.7,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-HotspotChurn")
            });
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = Weight,
            Level = level,
            Summary = (string.IsNullOrEmpty(hotspotFile)
                ? $"Max file churn: {maxChurn} commits in {RecentDays} days."
                : $"Max file churn: {hotspotFile} ({maxChurn} commits in {RecentDays} days).") + churn.Note +
                (skippedFiles > 0 ? $" {skippedFiles} changed file(s) skipped as documentation, config or binary." : ""),
            Findings = findings
        };
    }

    private sealed record ChurnResult(int MaxChurn, string? HotspotFile, string? SkipReason = null, string Note = "");

    private ChurnResult ComputeMaxChurn(ReviewContext context, IReadOnlyList<string> files, AnalysisBudget budget)
    {
        if (files.Count == 0)
            return new ChurnResult(0, null);

        var gitDir = Path.Combine(context.RepoRoot, ".git");
        if (!Directory.Exists(gitDir))
            return new ChurnResult(0, null);

        if (budget.IsExhausted)
            return new ChurnResult(0, null, "time budget");

        var since = DateTime.UtcNow.AddDays(-RecentDays).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var arguments = new[]
        {
            "-c", "core.quotepath=false",
            "log",
            $"--since={since}",
            $"--max-count={_maxCommits}",
            "--no-merges",
            "--no-renames",
            "--name-only",
            "-z",
            "--format=%x01"
        };

        var result = _git.Run(context.RepoRoot, arguments, budget.RemainingUpTo(_gitTimeout));
        if (result.TimedOut)
            return new ChurnResult(0, null, "timeout");
        if (result.ExitCode != 0)
        {
            context.Limits.Record(Area, AnalysisLimitKinds.Skip, "The git history could not be read, so the hotspot churn of the changed files is not counted.");
            return new ChurnResult(0, null, Note: " Git history could not be read.");
        }

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
            wanted.Add(NormalizePath(file));

        var (counts, commits) = CountCommitsPerFile(result, wanted);

        var maxCommits = 0;
        string? hotspotFile = null;
        foreach (var file in files)
        {
            if (counts.TryGetValue(NormalizePath(file), out var count) && count > maxCommits)
            {
                maxCommits = count;
                hotspotFile = file;
            }
        }

        var note = "";
        if (result.Truncated || commits >= _maxCommits)
        {
            note += $" The log was capped at {_maxCommits} commits, so churn counts are lower bounds.";
            context.Limits.Record(Area, AnalysisLimitKinds.Cap, $"The git log was capped at {_maxCommits} commits; churn counts are lower bounds.", commits);
        }
        if (File.Exists(Path.Combine(gitDir, "shallow")))
        {
            note += " The checkout is shallow, so churn counts cover only the history that was fetched.";
            context.Limits.Record(Area, AnalysisLimitKinds.Truncated, "The checkout is shallow; churn counts cover only the history that was fetched.");
        }
        return new ChurnResult(maxCommits, hotspotFile, Note: note);
    }

    /// <summary>
    /// Parses the NUL-separated output of the one log pass: an item holding only <see cref="CommitMarker"/> starts a commit and
    /// every other non-empty item is a path that the commit touched (git puts one line feed before the first path of a commit).
    /// Returns, for each wanted path, the number of commits that touched it, and the number of commits read.
    /// </summary>
    private static (Dictionary<string, int> Counts, int Commits) CountCommitsPerFile(GitRunResult result, HashSet<string> wanted)
    {
        var text = result.StandardOutput;
        if (result.Truncated)
        {
            // The last item may be cut short.
            var lastSeparator = text.LastIndexOf('\0');
            text = lastSeparator >= 0 ? text[..(lastSeparator + 1)] : "";
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var commits = 0;
        var position = 0;
        while (position < text.Length)
        {
            var end = text.IndexOf('\0', position);
            if (end < 0)
                end = text.Length;
            var item = text.AsSpan(position, end - position);
            position = end + 1;
            if (!item.IsEmpty && item[0] == '\n')
                item = item[1..];
            if (item.IsEmpty)
                continue;
            if (item.Length == 1 && item[0] == CommitMarker)
            {
                commits++;
                continue;
            }

            var path = item.ToString();
            if (wanted.Contains(path))
                counts[path] = counts.GetValueOrDefault(path) + 1;
        }

        return (counts, commits);
    }
}
