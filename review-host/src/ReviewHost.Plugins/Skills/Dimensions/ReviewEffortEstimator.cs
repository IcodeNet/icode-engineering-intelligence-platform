using System.Globalization;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// The weights of the review effort estimate, in one place. Each signal gives points by band; the sum of the points gives the score.
/// A band array lists upper bounds: a value above the bound at index <c>i</c> earns at least <c>i + 1</c> points.
/// </summary>
public static class ReviewEffortWeights
{
    /// <summary>Changed lines (added plus removed) of the counted files: over 50, 200, 500, 1000 and 2000 lines give 1 to 5 points.</summary>
    public static readonly int[] LineBands = [50, 200, 500, 1000, 2000];

    /// <summary>Counted files: over 15 and 30 files give 1 and 2 points.</summary>
    public static readonly int[] FileBands = [15, 30];

    /// <summary>Distinct modules: over 3 and 5 modules give 1 and 2 points.</summary>
    public static readonly int[] ModuleBands = [3, 5];

    /// <summary>Points when the PR risk hotspot churn dimension reached its threshold (a counted file with many recent commits).</summary>
    public const int HotspotPoints = 1;

    /// <summary>Points when a file with a source code extension changed and no test file did.</summary>
    public const int NoTestsPoints = 1;

    /// <summary>Score bands of the total points: over 0, 2, 4 and 6 points give scores 2 to 5; 0 points is score 1.</summary>
    public static readonly int[] ScoreBands = [0, 2, 4, 6];

    /// <summary>Minutes before any line or file is counted.</summary>
    public const double BaseMinutes = 5;

    /// <summary>Minutes per changed line (600 lines an hour).</summary>
    public const double MinutesPerLine = 0.1;

    /// <summary>Minutes per counted file, for the switch between files.</summary>
    public const double MinutesPerFile = 1;

    /// <summary>The estimate never says more than this many minutes.</summary>
    public const int MaxMinutes = 240;

    /// <summary>The number of points that <paramref name="value"/> earns in <paramref name="bands"/>.</summary>
    public static int PointsFor(int value, IReadOnlyList<int> bands)
    {
        var points = 0;
        for (var i = 0; i < bands.Count; i++)
        {
            if (value > bands[i])
                points = i + 1;
        }
        return points;
    }

    /// <summary>The score from 1 to 5 for a total of <paramref name="points"/>.</summary>
    public static int ScoreFor(int points) => 1 + PointsFor(points, ScoreBands);

    /// <summary>The minutes for the counted lines and files, rounded up to a multiple of 5, from 5 to <see cref="MaxMinutes"/>.</summary>
    public static int MinutesFor(int lines, int files)
    {
        var raw = BaseMinutes + MinutesPerLine * Math.Max(0, lines) + MinutesPerFile * Math.Max(0, files);
        var rounded = (int)Math.Ceiling(raw / 5.0) * 5;
        return Math.Clamp(rounded, 5, MaxMinutes);
    }
}

/// <summary>
/// Estimates how much effort a reviewer needs for a pull request, from deterministic signals only: the lines and files of the change, the modules it
/// touches, whether a hotspot file changed and whether tests changed. Only the analysed files count, so a deleted file or one over the size limit adds no line. Documentation, binary, config-only, lock and generated files do not count
/// (<see cref="ChangedFileClassifier.IsSkippedForChurn"/> and <see cref="IsGenerated"/>); CI definitions and dependency manifests do. The files that
/// <c>paths.exclude</c> removed are not in the change the estimator sees.
/// </summary>
public static class ReviewEffortEstimator
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex Generated = new(
        @"(\.designer\.|\.g\.|\.g\.i\.|\.generated\.|\.pb\.go$|_pb2\.py$|\.min\.(js|css)$|\.map$|(^|/)packages\.lock\.json$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex GenericTest = new(
        @"(^|/)(tests?|__tests__|specs?)/|(^|/)test[_-][^/]*$|[._-](test|spec)\.[^/.]+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex HunkHeader = new(
        @"^@@ -\d{1,9}(?:,(\d{1,9}))? \+\d{1,9}(?:,(\d{1,9}))? @@",
        RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>The name of the PR risk dimension whose full score marks a hotspot.</summary>
    public const string HotspotDimension = "HotspotChurn";

    /// <summary>
    /// The estimate for the analysed files and diff of a run, or null when the run has no diff (no base or head commit).
    /// <paramref name="prRisk"/> supplies the hotspot signal; without it, or when its hotspot churn dimension did not reach the threshold, no hotspot is counted.
    /// </summary>
    public static ReviewEffort? Estimate(IReadOnlyList<string> changedFiles, string? unifiedDiff, PrRiskMetricsSummary? prRisk)
    {
        if (unifiedDiff == null)
            return null;

        var lines = CountLines(unifiedDiff);
        var counted = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // The analysed files only: a file that the host did not read (deleted, binary or over the size limit) is in the diff but not counted.
        foreach (var file in changedFiles)
        {
            var path = DiffAnalysisHelpers.NormalizePath(file);
            if (path.Length > 0 && seen.Add(path) && Counts(path))
                counted.Add(path);
        }
        var skipped = seen.Count - counted.Count;

        var added = 0;
        var removed = 0;
        foreach (var path in counted)
        {
            if (lines.TryGetValue(path, out var c))
            {
                added += c.Added;
                removed += c.Removed;
            }
        }

        var modules = counted.Select(ModuleOf).Distinct(StringComparer.Ordinal).Count();
        var testsChanged = counted.Any(IsTest);
        var sourceChanged = counted.Any(p => IsSourceCode(p) && !IsTest(p));
        var hotspot = counted.Count > 0 && prRisk?.DimensionScores?.Any(d => string.Equals(d.Name, HotspotDimension, StringComparison.Ordinal) && d.RawScore >= 1.0) == true;
        return Build(added, removed, counted.Count, skipped, modules, testsChanged, sourceChanged, hotspot);
    }

    /// <summary>Scores the signals. Separate from <see cref="Estimate"/> so that the bands can be tested directly.</summary>
    public static ReviewEffort Build(int added, int removed, int files, int skippedFiles, int modules, bool testsChanged, bool sourceChanged, bool hotspot)
    {
        var lines = added + removed;
        var drivers = new List<ReviewEffortDriver>();
        void Add(string signal, int points, string detail)
        {
            if (points > 0)
                drivers.Add(new ReviewEffortDriver(signal, points, detail));
        }

        Add("Lines", ReviewEffortWeights.PointsFor(lines, ReviewEffortWeights.LineBands),
            string.Create(CultureInfo.InvariantCulture, $"{lines} changed lines (+{added} -{removed})."));
        Add("Files", ReviewEffortWeights.PointsFor(files, ReviewEffortWeights.FileBands),
            string.Create(CultureInfo.InvariantCulture, $"{files} files to read."));
        Add("Modules", ReviewEffortWeights.PointsFor(modules, ReviewEffortWeights.ModuleBands),
            string.Create(CultureInfo.InvariantCulture, $"{modules} modules touched."));
        Add("Hotspot", hotspot ? ReviewEffortWeights.HotspotPoints : 0, "A changed file is a hotspot (frequent recent commits).");
        Add("NoTests", sourceChanged && !testsChanged ? ReviewEffortWeights.NoTestsPoints : 0, "Source changed without a test change.");

        var points = drivers.Sum(d => d.Points);
        return new ReviewEffort
        {
            Score = ReviewEffortWeights.ScoreFor(points),
            Minutes = ReviewEffortWeights.MinutesFor(lines, files),
            Points = points,
            LinesAdded = added,
            LinesRemoved = removed,
            Files = files,
            SkippedFiles = skippedFiles,
            Modules = modules,
            TestsChanged = testsChanged,
            Hotspot = hotspot,
            // Most points first; the order of the signals above breaks a tie.
            Drivers = drivers.Select((d, i) => (d, i)).OrderByDescending(x => x.d.Points).ThenBy(x => x.i).Select(x => x.d).ToList()
        };
    }

    /// <summary>True when the file counts towards the effort: not documentation, binary, config-only (except CI definitions and dependency manifests), a lock file or generated.</summary>
    internal static bool Counts(string path) => !ChangedFileClassifier.IsSkippedForChurn(path) && !IsGenerated(path);

    /// <summary>Generated output by its name: <c>*.Designer.*</c>, <c>*.g.*</c>, <c>*.generated.*</c>, protobuf output, minified scripts and styles, source maps and NuGet lock files.</summary>
    internal static bool IsGenerated(string path) => SafeMatch(Generated, path);

    /// <summary>A test file of any stack of <c>testExpectation.stacks</c>, or a file under a <c>test</c>, <c>tests</c>, <c>__tests__</c> or <c>spec</c> directory, or named <c>test_*</c>, <c>test-*</c>, <c>*.test.*</c> or <c>*.spec.*</c>.</summary>
    internal static bool IsTest(string path) => TestExpectationStacks.IsTest(TestExpectationStacks.All, path) || SafeMatch(GenericTest, path);

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".fs", ".vb", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".mts", ".cts", ".py", ".java", ".kt", ".kts", ".scala",
        ".go", ".rb", ".php", ".rs", ".swift", ".c", ".cc", ".cpp", ".h", ".hpp", ".sh", ".ps1"
    };

    /// <summary>A file with a source code extension. Only such a file without a test change earns <c>NoTests</c>; CI definitions and dependency manifests count as files but not as source.</summary>
    internal static bool IsSourceCode(string path) => SourceExtensions.Contains(Path.GetExtension(path));

    /// <summary>The module of a path: its first two directory levels (<c>src/orders</c> for <c>src/orders/export.ts</c>), its directory when it has one level, and <c>.</c> at the root.</summary>
    internal static string ModuleOf(string path)
    {
        var parts = path.Split('/');
        if (parts.Length <= 1)
            return ".";
        return string.Join('/', parts.Take(Math.Min(2, parts.Length - 1)));
    }

    /// <summary>Added and removed lines per file of a unified diff. A deleted file is counted under its old path. Hunks are followed by their line counts.</summary>
    internal static Dictionary<string, (int Added, int Removed)> CountLines(string? diff)
    {
        var result = new Dictionary<string, (int Added, int Removed)>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(diff))
            return result;

        string? oldPath = null;
        string? file = null;
        var oldRemaining = 0;
        var newRemaining = 0;
        foreach (var raw in diff.Split('\n'))
        {
            if (oldRemaining > 0 || newRemaining > 0)
            {
                if (raw.StartsWith("diff --git ", StringComparison.Ordinal) || SafeMatch(HunkHeader, raw))
                {
                    oldRemaining = 0;
                    newRemaining = 0;
                }
                else if (raw.StartsWith('\\'))
                {
                    continue;
                }
                else
                {
                    if (raw.StartsWith('+'))
                    {
                        newRemaining--;
                        Bump(result, file, 1, 0);
                    }
                    else if (raw.StartsWith('-'))
                    {
                        oldRemaining--;
                        Bump(result, file, 0, 1);
                    }
                    else
                    {
                        newRemaining--;
                        oldRemaining--;
                    }
                    continue;
                }
            }

            if (raw.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                oldPath = null;
                file = null;
            }
            else if (raw.StartsWith("--- ", StringComparison.Ordinal))
            {
                oldPath = HeaderPath(raw[4..], "a/");
            }
            else if (raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                file = HeaderPath(raw[4..], "b/") ?? oldPath;
            }
            else if (SafeHunk(raw) is { } m)
            {
                oldRemaining = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
                newRemaining = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 1;
            }
        }
        return result;
    }

    private static void Bump(Dictionary<string, (int Added, int Removed)> result, string? file, int added, int removed)
    {
        if (file == null)
            return;
        var current = result.GetValueOrDefault(file);
        result[file] = (current.Added + added, current.Removed + removed);
    }

    private static string? HeaderPath(string header, string prefix)
    {
        var text = header.TrimEnd('\r');
        var tab = text.IndexOf('\t');
        if (tab >= 0)
            text = text[..tab];
        text = text.Trim();
        if (text.Length == 0 || text == "/dev/null")
            return null;
        if (text.StartsWith(prefix, StringComparison.Ordinal))
            text = text[prefix.Length..];
        return DiffAnalysisHelpers.NormalizePath(text);
    }

    private static Match? SafeHunk(string line)
    {
        try
        {
            var match = HunkHeader.Match(line);
            return match.Success ? match : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static bool SafeMatch(Regex regex, string text)
    {
        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
