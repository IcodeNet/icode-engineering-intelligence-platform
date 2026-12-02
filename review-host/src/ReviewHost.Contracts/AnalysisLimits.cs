using System.Text;

namespace ReviewHost.Contracts;

/// <summary>The kinds of <see cref="AnalysisLimit"/>, as written to <c>run-summary.json</c> and <c>report.md</c>.</summary>
public static class AnalysisLimitKinds
{
    /// <summary>A fixed limit (a file count, a commit count, a result count) stopped further work; what was read is a lower bound or a sample.</summary>
    public const string Cap = "cap";

    /// <summary>A part of the analysis, or some files, were not analysed at all (a dimension left out of the time budget, a file too large to read).</summary>
    public const string Skip = "skip";

    /// <summary>A time limit stopped the work.</summary>
    public const string Timeout = "timeout";

    /// <summary>An input or an output was cut to fit a length limit (the diff sent to the AI review, a scanner file with more results than are read).</summary>
    public const string Truncated = "truncated";

    /// <summary>Files were left out of the analysis on purpose, by the policy (<c>paths.exclude</c>).</summary>
    public const string Excluded = "excluded";

    /// <summary>Every kind, in the order the documentation lists them.</summary>
    public static IReadOnlyList<string> All { get; } = [Cap, Skip, Timeout, Truncated, Excluded];
}

/// <summary>
/// One place where the analysis of a run was limited: a cap that was reached, a part that was skipped, a time limit that stopped work,
/// an input that was cut, or files that the policy excludes.
/// </summary>
/// <param name="Area">The part of the analysis, for example <c>PrRisk.BlastRadius</c> or <c>SarifIngest</c>.</param>
/// <param name="Kind">One of <see cref="AnalysisLimitKinds"/>.</param>
/// <param name="Detail">One sentence that says what was limited and what that means for the result. Never holds file content, a credential or a prompt.</param>
/// <param name="Count">How many items were affected (files, results, commits) when that number is known; otherwise null.</param>
public sealed record AnalysisLimit(string Area, string Kind, string Detail, int? Count = null);

/// <summary>
/// Collects the places where the analysis of one run was limited, so that <c>report.md</c> and <c>run-summary.json</c> can say that a result
/// is incomplete. One instance belongs to one run: it is created with the <see cref="ReviewContext"/> and shared by every plugin of the run,
/// which record into it while they run in parallel. It is not a static, so two runs in one process (parallel tests) never see each other's entries.
/// Safe to share between threads. An identical entry is recorded once. A snapshot lists at most <see cref="MaxEntries"/> entries, the last one
/// included: when more distinct entries were recorded, the snapshot keeps the first ones in the fixed order and ends with one entry that counts the rest.
/// </summary>
public sealed class AnalysisLimits
{
    /// <summary>The most entries a snapshot lists, the overflow entry included.</summary>
    public const int MaxEntries = 50;

    /// <summary>The most distinct entries the collector stores. A further new entry is counted without being stored, so a plugin that records one entry per file cannot grow the memory of a run without bound.</summary>
    public const int MaxStoredEntries = 10_000;

    /// <summary>The longest <see cref="AnalysisLimit.Area"/>, in characters.</summary>
    public const int MaxAreaLength = 64;

    /// <summary>The longest <see cref="AnalysisLimit.Detail"/>, in characters; a longer text is cut.</summary>
    public const int MaxDetailLength = 400;

    private readonly object _gate = new();
    private readonly HashSet<AnalysisLimit> _entries = new();
    private int _uncounted;

    /// <summary>The number of distinct entries recorded, the ones a snapshot does not list and the ones beyond <see cref="MaxStoredEntries"/> (counted, not stored; a repeat of such an entry is counted again) included.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count + _uncounted;
        }
    }

    /// <summary>True when nothing was limited.</summary>
    public bool IsEmpty => Count == 0;

    /// <summary>
    /// Records one limit. <paramref name="area"/> and <paramref name="detail"/> are flattened to one line and cut to their length limits;
    /// <paramref name="kind"/> is one of <see cref="AnalysisLimitKinds"/> (any other value is recorded as <see cref="AnalysisLimitKinds.Cap"/>).
    /// Never throws.
    /// </summary>
    public void Record(string area, string kind, string detail, int? count = null)
    {
        var entry = new AnalysisLimit(
            Clean(area, MaxAreaLength, "Host"),
            NormaliseKind(kind),
            Clean(detail, MaxDetailLength, "The analysis was limited."),
            count is < 0 ? null : count);
        lock (_gate)
        {
            if (_entries.Count >= MaxStoredEntries && !_entries.Contains(entry))
                _uncounted++;
            else
                _entries.Add(entry);
        }
    }

    /// <summary>
    /// The entries in a fixed order (area, kind, detail, count), so that the output does not depend on which plugin finished first,
    /// and, when more than <see cref="MaxEntries"/> distinct entries were recorded (the ones beyond <see cref="MaxStoredEntries"/> are only counted), the first ones of that order followed by one last entry in the
    /// area <c>Limits</c> that says how many were left out, so that the list holds <see cref="MaxEntries"/> entries and the same ones survive on every run.
    /// </summary>
    public IReadOnlyList<AnalysisLimit> Snapshot()
    {
        List<AnalysisLimit> copy;
        int beyond;
        lock (_gate)
        {
            copy = new List<AnalysisLimit>(_entries);
            beyond = _uncounted;
        }

        var ordered = copy
            .OrderBy(e => e.Area, StringComparer.Ordinal)
            .ThenBy(e => e.Kind, StringComparer.Ordinal)
            .ThenBy(e => e.Detail, StringComparer.Ordinal)
            .ThenBy(e => e.Count ?? -1)
            .ToList();
        if (ordered.Count + beyond > MaxEntries)
        {
            var kept = MaxEntries - 1;
            var dropped = ordered.Count + beyond - kept;
            ordered.RemoveRange(kept, ordered.Count - kept);
            ordered.Add(new AnalysisLimit("Limits", AnalysisLimitKinds.Cap, $"{dropped} further limit(s) are not listed (at most {MaxEntries} entries are listed, this one included).", dropped));
        }
        return ordered;
    }

    private static string NormaliseKind(string? kind)
    {
        foreach (var known in AnalysisLimitKinds.All)
        {
            if (string.Equals(known, kind, StringComparison.OrdinalIgnoreCase))
                return known;
        }
        return AnalysisLimitKinds.Cap;
    }

    /// <summary>Zero-width and bidirectional formatting characters, which can reorder or hide text in a report.</summary>
    private static bool IsInvisibleFormat(char c) =>
        c is >= '\u200B' and <= '\u200F' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\uFEFF';

    private static string Clean(string? text, int maxLength, string fallback)
    {
        if (string.IsNullOrWhiteSpace(text))
            return fallback;

        var sb = new StringBuilder(Math.Min(text.Length, maxLength + 3));
        var previousWasBreak = false;
        foreach (var c in text)
        {
            if (IsInvisibleFormat(c))
                continue;
            if (char.IsControl(c))
            {
                if (!previousWasBreak)
                    sb.Append(' ');
                previousWasBreak = true;
                continue;
            }
            previousWasBreak = false;
            sb.Append(c);
            if (sb.Length > maxLength + 1)
                break;
        }

        var flat = sb.ToString().Trim();
        if (flat.Length <= maxLength)
            return flat.Length == 0 ? fallback : flat;

        var cut = maxLength - 3;
        if (cut > 0 && char.IsHighSurrogate(flat[cut - 1]))
            cut--;
        return flat[..cut].TrimEnd() + "...";
    }
}
