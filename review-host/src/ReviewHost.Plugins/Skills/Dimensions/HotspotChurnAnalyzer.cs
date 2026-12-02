using ReviewHost.Contracts;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Identifies hotspot files by checking recent git commit frequency.
/// Files changed frequently in recent history are defect-prone (CodeScene hotspot concept).
/// One <c>git log --name-only</c> pass reads the history of the whole window, bounded by a commit cap and a timeout;
/// the churn of every changed file comes from that one pass.
/// </summary>
public sealed class HotspotChurnAnalyzer : IBudgetedDimensionAnalyzer
{
    public string Name => "HotspotChurn";

    private const int DefaultThreshold = 10;
    private const int RecentDays = 90;
    // `--format=%x01` prints this character alone on the line that starts each commit.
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
        var churn = ComputeMaxChurn(context, budget);
        if (churn.SkipReason != null)
            return SkippedDimension.Result(Name, "Hotspot churn", churn.SkipReason);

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
            Weight = 1.0,
            Level = level,
            Summary = (string.IsNullOrEmpty(hotspotFile)
                ? $"Max file churn: {maxChurn} commits in {RecentDays} days."
                : $"Max file churn: {hotspotFile} ({maxChurn} commits in {RecentDays} days).") + churn.Note,
            Findings = findings
        };
    }

    private sealed record ChurnResult(int MaxChurn, string? HotspotFile, string? SkipReason = null, string Note = "");

    private ChurnResult ComputeMaxChurn(ReviewContext context, AnalysisBudget budget)
    {
        if (context.ChangedFiles.Count == 0)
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
            "--format=%x01"
        };

        var result = _git.Run(context.RepoRoot, arguments, budget.RemainingUpTo(_gitTimeout));
        if (result.TimedOut)
            return new ChurnResult(0, null, "timeout");
        if (result.ExitCode != 0)
            return new ChurnResult(0, null, Note: " Git history could not be read.");

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in context.ChangedFiles)
            wanted.Add(NormalizePath(file));

        var (counts, commits) = CountCommitsPerFile(result, wanted);

        var maxCommits = 0;
        string? hotspotFile = null;
        foreach (var file in context.ChangedFiles)
        {
            if (counts.TryGetValue(NormalizePath(file), out var count) && count > maxCommits)
            {
                maxCommits = count;
                hotspotFile = file;
            }
        }

        var note = "";
        if (result.Truncated || commits >= _maxCommits)
            note += $" The log was capped at {_maxCommits} commits, so churn counts are lower bounds.";
        if (File.Exists(Path.Combine(gitDir, "shallow")))
            note += " The checkout is shallow, so churn counts cover only the history that was fetched.";
        return new ChurnResult(maxCommits, hotspotFile, Note: note);
    }

    /// <summary>
    /// Parses the output of the one log pass: a line holding only <see cref="CommitMarker"/> starts a commit and every other
    /// non-empty line is a path that the commit touched. Returns, for each wanted path, the number of commits that touched it,
    /// and the number of commits read.
    /// </summary>
    private static (Dictionary<string, int> Counts, int Commits) CountCommitsPerFile(GitRunResult result, HashSet<string> wanted)
    {
        var text = result.StandardOutput;
        if (result.Truncated)
        {
            // The last line may be cut short.
            var lastNewline = text.LastIndexOf('\n');
            text = lastNewline >= 0 ? text[..(lastNewline + 1)] : "";
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var commits = 0;
        var position = 0;
        while (position < text.Length)
        {
            var end = text.IndexOf('\n', position);
            if (end < 0)
                end = text.Length;
            var line = text.AsSpan(position, end - position).TrimEnd('\r');
            position = end + 1;
            if (line.IsEmpty)
                continue;
            if (line.Length == 1 && line[0] == CommitMarker)
            {
                commits++;
                continue;
            }

            var path = line.ToString();
            if (wanted.Contains(path))
                counts[path] = counts.GetValueOrDefault(path) + 1;
        }

        return (counts, commits);
    }
}
