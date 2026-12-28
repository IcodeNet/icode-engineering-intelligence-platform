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

    /// <summary>Minutes per weighted changed line (600 source lines an hour).</summary>
    public const double MinutesPerLine = 0.1;

    /// <summary>
    /// The weight of a changed line of a test file (<see cref="ReviewEffortEstimator.IsTest"/>) against a source line. Most test lines are arrange and
    /// assert lines that repeat one pattern, so a reviewer reads them much faster than new logic. A quarter is a starting point that an evaluation of
    /// real reviews can tune; it is a constant, like the other weights, and not a policy key.
    /// </summary>
    public const double TestLineWeight = 0.25;

    /// <summary>
    /// The weight of a moved line (<see cref="ReviewEffortEstimator.SplitLines"/>): a line removed in one place and added unchanged in another place
    /// of the same change. It needs only a check that it arrived unchanged, not a fresh reading, so it weighs less than a test line. A moved line of a
    /// test file weighs this too.
    /// </summary>
    public const double MovedLineWeight = 0.2;

    /// <summary>A line needs at least this many characters, after trimming, and a letter or digit to count as moved, so braces and other punctuation-only lines never match.</summary>
    public const int MinMovedLineLength = 3;

    /// <summary>Minutes per counted file, for the switch between files.</summary>
    public const double MinutesPerFile = 1;

    /// <summary>The estimate never says more than this many minutes.</summary>
    public const int MaxMinutes = 240;

    /// <summary>The number of points that <paramref name="value"/> earns in <paramref name="bands"/>.</summary>
    public static int PointsFor(int value, IReadOnlyList<int> bands) => PointsFor((double)value, bands);

    /// <summary>The number of points that a fractional <paramref name="value"/>, such as the weighted lines, earns in <paramref name="bands"/>: 50.25 is over 50.</summary>
    public static int PointsFor(double value, IReadOnlyList<int> bands)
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

    /// <summary>
    /// The weighted lines: source lines, plus <see cref="TestLineWeight"/> per test line, plus <see cref="MovedLineWeight"/> per moved line. The result has
    /// at most two decimals (quarters and fifths), so it is rounded to two decimals to drop the binary error of 0.2.
    /// </summary>
    public static double WeightedLines(int sourceLines, int testLines, int movedLines) =>
        Math.Round(Math.Max(0, sourceLines) + TestLineWeight * Math.Max(0, testLines) + MovedLineWeight * Math.Max(0, movedLines), 2, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The minutes for the weighted lines and the counted files, rounded up to a multiple of 5, from 5 to <see cref="MaxMinutes"/>. The raw minutes are
    /// rounded to three decimals first (0.1 per line of at most two decimals gives at most three). This is a guard: should the binary form of 0.1 ever
    /// leave the raw minutes a hair over an exact multiple of 5, the step keeps that multiple instead of rounding up to the next one.
    /// </summary>
    public static int MinutesFor(double lines, int files)
    {
        var raw = Math.Round(BaseMinutes + MinutesPerLine * Math.Max(0, lines) + MinutesPerFile * Math.Max(0, files), 3, MidpointRounding.AwayFromZero);
        var rounded = (int)Math.Ceiling(raw / 5.0) * 5;
        return Math.Clamp(rounded, 5, MaxMinutes);
    }
}

/// <summary>The changed lines of the counted files: added and removed, and the same lines split into source, test and moved lines (<see cref="ReviewEffortEstimator.SplitLines"/>), so <c>Source + Test + Moved</c> equals <c>Added + Removed</c>.</summary>
public readonly record struct ReviewEffortLineSplit(int Added, int Removed, int Source, int Test, int Moved);

/// <summary>
/// Estimates how much effort a reviewer needs for a pull request, from deterministic signals only: the lines and files of the change, the modules it
/// touches, whether a hotspot file changed and whether tests changed. Only the analysed files count, so a deleted file or one over the size limit adds no line. Documentation, binary, config-only, lock and generated files do not count
/// (<see cref="ChangedFileClassifier.IsSkippedForChurn"/> and <see cref="IsGenerated"/>); CI definitions and dependency manifests do. The files that
/// <c>paths.exclude</c> removed are not in the change the estimator sees. A test line weighs <see cref="ReviewEffortWeights.TestLineWeight"/> and a moved
/// line <see cref="ReviewEffortWeights.MovedLineWeight"/> of a source line, in the minutes and in the <c>Lines</c> band (<see cref="SplitLines"/>).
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

        var counted = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // The analysed files only: a file that the host did not read (deleted, binary or over the size limit) is in the diff but not counted.
        foreach (var file in changedFiles)
        {
            var path = GitQuotedPath.Normalise(file);
            if (path.Length > 0 && seen.Add(path) && Counts(path))
                counted.Add(path);
        }
        var skipped = seen.Count - counted.Count;

        var split = SplitLines(counted, unifiedDiff);
        var modules = counted.Select(ModuleOf).Distinct(StringComparer.Ordinal).Count();
        var testsChanged = counted.Any(IsTest);
        var sourceChanged = counted.Any(p => IsSourceCode(p) && !IsTest(p));
        var hotspot = counted.Count > 0 && prRisk?.DimensionScores?.Any(d => string.Equals(d.Name, HotspotDimension, StringComparison.Ordinal) && d.RawScore >= 1.0) == true;
        return Build(split, counted.Count, skipped, modules, testsChanged, sourceChanged, hotspot);
    }

    /// <summary>Scores the signals with every changed line counted as a source line. Separate from <see cref="Estimate"/> so that the bands can be tested directly.</summary>
    public static ReviewEffort Build(int added, int removed, int files, int skippedFiles, int modules, bool testsChanged, bool sourceChanged, bool hotspot) =>
        Build(new ReviewEffortLineSplit(added, removed, added + removed, 0, 0), files, skippedFiles, modules, testsChanged, sourceChanged, hotspot);

    /// <summary>Scores the signals. The <c>Lines</c> band and the minutes read the weighted lines of <paramref name="split"/>.</summary>
    public static ReviewEffort Build(ReviewEffortLineSplit split, int files, int skippedFiles, int modules, bool testsChanged, bool sourceChanged, bool hotspot)
    {
        var lines = split.Added + split.Removed;
        var weighted = ReviewEffortWeights.WeightedLines(split.Source, split.Test, split.Moved);
        var drivers = new List<ReviewEffortDriver>();
        void Add(string signal, int points, string detail)
        {
            if (points > 0)
                drivers.Add(new ReviewEffortDriver(signal, points, detail));
        }

        Add("Lines", ReviewEffortWeights.PointsFor(weighted, ReviewEffortWeights.LineBands), LinesDetail(split, weighted));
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
            Minutes = ReviewEffortWeights.MinutesFor(weighted, files),
            Points = points,
            LinesAdded = split.Added,
            LinesRemoved = split.Removed,
            SourceLines = split.Source,
            TestLines = split.Test,
            MovedLines = split.Moved,
            WeightedLines = weighted,
            Files = files,
            SkippedFiles = skippedFiles,
            Modules = modules,
            TestsChanged = testsChanged,
            Hotspot = hotspot,
            // Most points first; the order of the signals above breaks a tie.
            Drivers = drivers.Select((d, i) => (d, i)).OrderByDescending(x => x.d.Points).ThenBy(x => x.i).Select(x => x.d).ToList()
        };
    }

    /// <summary>
    /// The sentence of the <c>Lines</c> driver. With only source lines it names the changed lines, as before the weights; with test or moved lines it
    /// names the weighted lines and the split, for example "445.5 weighted lines from 870 changed lines (+767 -103): 304 source lines, 566 test lines at a quarter."
    /// </summary>
    internal static string LinesDetail(ReviewEffortLineSplit split, double weighted)
    {
        var lines = split.Added + split.Removed;
        var changed = string.Create(CultureInfo.InvariantCulture, $"{lines} changed lines (+{split.Added} -{split.Removed})");
        if (split.Test == 0 && split.Moved == 0)
            return changed + ".";
        var parts = new List<string> { string.Create(CultureInfo.InvariantCulture, $"{split.Source} source lines") };
        if (split.Test > 0)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{split.Test} test lines at a quarter"));
        if (split.Moved > 0)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{split.Moved} moved lines at a fifth"));
        return string.Create(CultureInfo.InvariantCulture, $"{weighted:0.##} weighted lines from {changed}: {string.Join(", ", parts)}.");
    }

    /// <summary>
    /// The changed lines of the <paramref name="counted"/> files, split into source, test and moved lines. A moved line is a removed line whose trimmed
    /// text is added again in the same change, in the same file or another counted file; each such pair makes two moved lines, the removed one and the
    /// added one. Matching is exact on the text after trimming white space, so a line that only changed its indentation counts as moved too. Lines shorter
    /// than <see cref="ReviewEffortWeights.MinMovedLineLength"/> characters after trimming, or with no letter or digit (blank lines, braces, <c>});</c>),
    /// never count as moved. When a text is removed more often than it is added (or the other way round), the copies in source files are moved
    /// first and those in test files after them; among files of one kind, the first copies in the order of <paramref name="counted"/> and of the diff
    /// are the moved ones. So the result does not depend on whether a test file is listed before a source file. Every other changed line is a test line when <see cref="IsTest"/> says its file is
    /// a test file, and a source line otherwise. The rule is deterministic and reads only the diff; a common line such as <c>return result;</c> removed
    /// in one method and added in another counts as moved, which lowers the estimate a little and never touches the gate. A deleted file is not in
    /// <paramref name="counted"/>, so code moved out of a deleted file into another file is not matched and its added copies weigh as new lines.
    /// </summary>
    public static ReviewEffortLineSplit SplitLines(IReadOnlyList<string> counted, string? unifiedDiff)
    {
        var perFile = ChangedLineTexts(unifiedDiff);
        // Source files first, then test files, each in the order of counted (OrderBy is stable), so uneven copies give the moved weight to source copies first.
        var files = counted.Where(perFile.ContainsKey).Select(p => (Texts: perFile[p], IsTest: IsTest(p))).OrderBy(f => f.IsTest).ToList();
        var removedBudget = MovedBudget(files.SelectMany(f => f.Texts.Removed), files.SelectMany(f => f.Texts.Added));
        var addedBudget = new Dictionary<string, int>(removedBudget, StringComparer.Ordinal);

        var tally = new LineTally();
        foreach (var (texts, isTest) in files)
        {
            tally.Take(texts.Removed, removedBudget, isTest);
            tally.Take(texts.Added, addedBudget, isTest);
        }
        var added = files.Sum(f => f.Texts.Added.Count);
        var removed = files.Sum(f => f.Texts.Removed.Count);
        return new ReviewEffortLineSplit(added, removed, tally.Source, tally.Test, tally.Moved);
    }

    /// <summary>The number of moved copies of each text on each side: the smaller of its removed and added counts, for the texts that can count as moved.</summary>
    internal static Dictionary<string, int> MovedBudget(IEnumerable<string> removedLines, IEnumerable<string> addedLines)
    {
        var removedCount = CountKeys(removedLines);
        var addedCount = CountKeys(addedLines);
        var budget = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, removed) in removedCount)
        {
            if (addedCount.TryGetValue(key, out var addedCopies))
                budget[key] = Math.Min(removed, addedCopies);
        }
        return budget;
    }

    // How often each movable text occurs.
    private static Dictionary<string, int> CountKeys(IEnumerable<string> lines)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in lines.Select(MovedKey).OfType<string>())
            counts[key] = counts.GetValueOrDefault(key) + 1;
        return counts;
    }

    // Counts lines as moved while the budget of their text lasts, and otherwise as test or source lines by their file.
    private sealed class LineTally
    {
        public int Source { get; private set; }
        public int Test { get; private set; }
        public int Moved { get; private set; }

        public void Take(IEnumerable<string> lines, Dictionary<string, int> budget, bool isTest)
        {
            foreach (var line in lines)
            {
                if (TakeMoved(line, budget))
                    Moved++;
                else if (isTest)
                    Test++;
                else
                    Source++;
            }
        }

        private static bool TakeMoved(string line, Dictionary<string, int> budget)
        {
            if (MovedKey(line) is not { } key || !budget.TryGetValue(key, out var left) || left <= 0)
                return false;
            budget[key] = left - 1;
            return true;
        }
    }

    // The text that a moved line is matched by, or null when the line is too short or has no letter or digit to count as moved.
    internal static string? MovedKey(string line)
    {
        var trimmed = line.Trim();
        return trimmed.Length >= ReviewEffortWeights.MinMovedLineLength && trimmed.Any(char.IsLetterOrDigit) ? trimmed : null;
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
    internal static Dictionary<string, (int Added, int Removed)> CountLines(string? diff) =>
        ChangedLineTexts(diff).ToDictionary(kv => kv.Key, kv => (kv.Value.Added.Count, kv.Value.Removed.Count), StringComparer.Ordinal);

    /// <summary>The added and removed lines per file of a unified diff, without their <c>+</c> or <c>-</c>, in the order of the diff. A deleted file is listed under its old path. Hunks are followed by their line counts.</summary>
    internal static Dictionary<string, (List<string> Added, List<string> Removed)> ChangedLineTexts(string? diff)
    {
        var reader = new ChangedLineReader();
        if (!string.IsNullOrEmpty(diff))
        {
            foreach (var raw in diff.Split('\n'))
                reader.Read(raw);
        }
        return reader.Result;
    }

    /// <summary>
    /// Reads a unified diff one line at a time for <see cref="ChangedLineTexts"/>. It tracks the current file (the <c>+++</c> path, or the
    /// <c>---</c> path of a deleted file) and the old and new line counts of the current hunk. While either count is above zero a line belongs to the
    /// hunk, so an added line that starts with <c>++</c> is content, not a header; a <c>diff --git</c> line or a hunk header ends a hunk early.
    /// </summary>
    private sealed class ChangedLineReader
    {
        private string? _oldPath;
        private string? _file;
        private int _oldRemaining;
        private int _newRemaining;

        /// <summary>The added and removed lines per file, in the order of the diff.</summary>
        public Dictionary<string, (List<string> Added, List<string> Removed)> Result { get; } = new(StringComparer.Ordinal);

        private bool InHunk => _oldRemaining > 0 || _newRemaining > 0;

        /// <summary>Reads one line of the diff.</summary>
        public void Read(string raw)
        {
            if (InHunk)
            {
                if (!EndsHunk(raw))
                {
                    HunkLine(raw);
                    return;
                }
                _oldRemaining = 0;
                _newRemaining = 0;
            }
            HeaderLine(raw);
        }

        // A new file section or a new hunk header ends a hunk whose counts are not spent.
        private static bool EndsHunk(string raw) => raw.StartsWith("diff --git ", StringComparison.Ordinal) || SafeMatch(HunkHeader, raw);

        // A line inside a hunk: a "\ No newline" marker counts against neither side, an added or removed line against its side, a context line against both.
        private void HunkLine(string raw)
        {
            if (raw.StartsWith('\\'))
                return;
            if (raw.StartsWith('+'))
            {
                _newRemaining--;
                Collect(raw, added: true);
            }
            else if (raw.StartsWith('-'))
            {
                _oldRemaining--;
                Collect(raw, added: false);
            }
            else
            {
                _newRemaining--;
                _oldRemaining--;
            }
        }

        // Records the text of an added or removed line, without its sign and a trailing carriage return, under the current file.
        private void Collect(string raw, bool added)
        {
            if (_file == null)
                return;
            if (!Result.TryGetValue(_file, out var lines))
            {
                lines = (new List<string>(), new List<string>());
                Result[_file] = lines;
            }
            (added ? lines.Added : lines.Removed).Add(raw[1..].TrimEnd('\r'));
        }

        // A line outside a hunk: a section start, a "---" or "+++" header, or a hunk header that sets the line counts.
        private void HeaderLine(string raw)
        {
            if (raw.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                _oldPath = null;
                _file = null;
            }
            else if (raw.StartsWith("--- ", StringComparison.Ordinal))
            {
                _oldPath = HeaderPath(raw[4..], "a/");
            }
            else if (raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                _file = HeaderPath(raw[4..], "b/") ?? _oldPath;
            }
            else if (SafeHunk(raw) is { } m)
            {
                _oldRemaining = HunkCount(m.Groups[1]);
                _newRemaining = HunkCount(m.Groups[2]);
            }
        }

        // The line count of a hunk header side, 1 when the header leaves it out.
        private static int HunkCount(Group group) => group.Success ? int.Parse(group.Value, CultureInfo.InvariantCulture) : 1;
    }

    // The path of a "---" or "+++" header, C-quoted or not, decoded (GitQuotedPath.HeaderPath).
    private static string? HeaderPath(string header, string prefix) =>
        GitQuotedPath.HeaderPath(header, prefix) is { } path ? GitQuotedPath.Normalise(path) : null;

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
