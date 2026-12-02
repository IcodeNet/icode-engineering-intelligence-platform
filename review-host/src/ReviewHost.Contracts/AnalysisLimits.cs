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
/// Safe to share between threads. An identical entry is recorded once. At most <see cref="MaxEntries"/> entries are kept; the number of those
/// that did not fit is added to the snapshot as one last entry.
/// </summary>
public sealed class AnalysisLimits
{
    /// <summary>The most entries one run keeps.</summary>
    public const int MaxEntries = 50;

    /// <summary>The longest <see cref="AnalysisLimit.Area"/>, in characters.</summary>
    public const int MaxAreaLength = 64;

    /// <summary>The longest <see cref="AnalysisLimit.Detail"/>, in characters; a longer text is cut.</summary>
    public const int MaxDetailLength = 400;

    private readonly object _gate = new();
    private readonly List<AnalysisLimit> _entries = new();
    private int _overflow;

    /// <summary>The number of entries recorded, the ones that did not fit included.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count + _overflow;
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
            if (_entries.Contains(entry))
                return;
            if (_entries.Count >= MaxEntries)
            {
                _overflow++;
                return;
            }
            _entries.Add(entry);
        }
    }

    /// <summary>
    /// The entries in a fixed order (area, kind, detail, count), so that the output does not depend on which plugin finished first,
    /// and, when some did not fit, one last entry in the area <c>Limits</c> that says how many.
    /// </summary>
    public IReadOnlyList<AnalysisLimit> Snapshot()
    {
        List<AnalysisLimit> copy;
        int overflow;
        lock (_gate)
        {
            copy = new List<AnalysisLimit>(_entries);
            overflow = _overflow;
        }

        var ordered = copy
            .OrderBy(e => e.Area, StringComparer.Ordinal)
            .ThenBy(e => e.Kind, StringComparer.Ordinal)
            .ThenBy(e => e.Detail, StringComparer.Ordinal)
            .ThenBy(e => e.Count ?? -1)
            .ToList();
        if (overflow > 0)
            ordered.Add(new AnalysisLimit("Limits", AnalysisLimitKinds.Cap, $"{overflow} further limit(s) are not listed (at most {MaxEntries} are listed).", overflow));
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

    private static string Clean(string? text, int maxLength, string fallback)
    {
        if (string.IsNullOrWhiteSpace(text))
            return fallback;

        var sb = new StringBuilder(Math.Min(text.Length, maxLength + 3));
        var previousWasBreak = false;
        foreach (var c in text)
        {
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
