using System.Text;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>Safety limits for the <c>customRules</c> policy section. The policy can come from a pull request, so every value is bounded.</summary>
public static class CustomRuleLimits
{
    /// <summary>Rules read from the policy. Later rules are ignored and reported.</summary>
    public const int MaxRules = 50;
    /// <summary>Longest accepted regular expression, in characters.</summary>
    public const int MaxPatternLength = 500;
    /// <summary>Most globs accepted in one <c>include</c> or <c>exclude</c> list.</summary>
    public const int MaxGlobsPerList = 20;
    /// <summary>Longest accepted glob, in characters.</summary>
    public const int MaxGlobLength = 200;
    /// <summary>Longest message or suggestion; longer text is cut.</summary>
    public const int MaxTextLength = 500;
    /// <summary>Longest accepted <c>replacement</c>, in characters, line breaks included.</summary>
    public const int MaxReplacementLength = 500;
    /// <summary>Most lines a <c>replacement</c> may have, and most lines a fix may have after the replacement is applied. A fix over the limit is not reported.</summary>
    public const int MaxFixLines = 10;
    /// <summary>Longest fix text, in characters. A fix over the limit is not reported.</summary>
    public const int MaxFixLength = 4000;
    /// <summary>Time one regular expression may spend on one line. A rule that exceeds it is skipped for the rest of the run.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);
    /// <summary>Findings reported per rule and file.</summary>
    public const int MaxMatchesPerRulePerFile = 20;
    /// <summary>Lines scanned per file.</summary>
    public const int MaxLinesPerFile = 20000;
    /// <summary>Characters of a line that are matched; the rest is ignored.</summary>
    public const int MaxLineLength = 2000;
    /// <summary>Custom rule findings reported per run.</summary>
    public const int MaxFindings = 500;
    /// <summary>Total time one rule may spend scanning in one run. A rule over budget is skipped for the rest of the run.</summary>
    public static readonly TimeSpan MaxRuleTime = TimeSpan.FromSeconds(5);
    /// <summary>Total time all rules may spend scanning in one run. Remaining rules are skipped when it is spent.</summary>
    public static readonly TimeSpan MaxTotalTime = TimeSpan.FromSeconds(30);
    /// <summary>Per-rule budget when the policy comes from the pull request head (policy source <c>head</c> or <c>head-fallback</c>).</summary>
    public static readonly TimeSpan HeadRuleTime = TimeSpan.FromSeconds(1);
    /// <summary>Run budget when the policy comes from the pull request head.</summary>
    public static readonly TimeSpan HeadTotalTime = TimeSpan.FromSeconds(10);
    /// <summary>Largest file read in whole-file mode, in bytes. Larger files are skipped with a note.</summary>
    public const long MaxFileBytes = SafeReadLimits.MaxFileBytes;
    /// <summary>Lines scanned between two budget checks.</summary>
    public const int BudgetCheckInterval = 256;
    /// <summary>Time one glob may spend on one path.</summary>
    public static readonly TimeSpan GlobTimeout = TimeSpan.FromMilliseconds(100);
}

/// <summary>One validated rule of the <c>customRules</c> section.</summary>
public sealed record CustomRule
{
    /// <summary>The id as written in the policy.</summary>
    public required string Id { get; init; }
    /// <summary>The compiled pattern (culture-invariant, with <see cref="CustomRuleLimits.MatchTimeout"/>).</summary>
    public required Regex Pattern { get; init; }
    /// <summary>Path globs a file must match; empty means every file.</summary>
    public IReadOnlyList<Regex> Include { get; init; } = Array.Empty<Regex>();
    /// <summary>Path globs that remove a file from the rule.</summary>
    public IReadOnlyList<Regex> Exclude { get; init; } = Array.Empty<Regex>();
    public Severity Severity { get; init; } = Severity.Minor;
    public string? Message { get; init; }
    public string? Suggestion { get; init; }
    /// <summary>
    /// Optional regular expression replacement (<c>$1</c>, <c>${name}</c>, <c>$&amp;</c> and <c>$$</c>) applied to the matched line, which gives the fix.
    /// An empty text removes the line. Null: the rule reports no fix.
    /// </summary>
    public string? Replacement { get; init; }
    /// <summary>True (default): scan the added lines of the diff. False: scan every line of the changed file.</summary>
    public bool AddedLinesOnly { get; init; } = true;

    /// <summary>The finding rule: <c>Custom-&lt;id&gt;</c>, so a custom rule cannot collide with a built-in rule or <c>EIP-Config</c>.</summary>
    public string RuleName => $"Custom-{Id}";

    /// <summary>
    /// True when <paramref name="path"/> (repository-relative, forward slashes) is in the rule's scope. For a name with more than one reading
    /// (<see cref="GitQuotedPath.Readings"/>), an <c>include</c> glob applies when it matches any reading and an <c>exclude</c> glob only when it matches every one
    /// (<see cref="CustomRuleGlob.MatchesGitPath"/>, <see cref="CustomRuleGlob.MatchesEveryReading"/>), so a rule never skips a file it would check otherwise.
    /// </summary>
    public bool AppliesTo(string path)
    {
        var readings = GitQuotedPath.Readings(path);
        if (Include.Count > 0 && !Include.Any(g => readings.Any(r => CustomRuleGlob.IsMatch(g, r))))
            return false;
        return !Exclude.Any(g => readings.All(r => CustomRuleGlob.IsMatch(g, r)));
    }
}

/// <summary>Time budgets for a custom rules run.</summary>
public sealed record CustomRuleBudget(TimeSpan RuleTime, TimeSpan TotalTime)
{
    public static CustomRuleBudget Default { get; } = new(CustomRuleLimits.MaxRuleTime, CustomRuleLimits.MaxTotalTime);
    public static CustomRuleBudget Head { get; } = new(CustomRuleLimits.HeadRuleTime, CustomRuleLimits.HeadTotalTime);
}

/// <summary>The <c>customRules</c> section after validation. <see cref="Warnings"/> describe skipped rules and ignored values.</summary>
public sealed record CustomRulesConfig
{
    public bool Enabled { get; init; }
    public IReadOnlyList<CustomRule> Rules { get; init; } = Array.Empty<CustomRule>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>Turns a path glob into a regular expression. <c>**</c> matches any number of segments, <c>*</c> and <c>?</c> stay inside one segment.</summary>
public static class CustomRuleGlob
{
    /// <summary>
    /// Compiles a glob that matches the whole repository-relative path, case-insensitively. <c>**/</c> also matches no directory,
    /// so <c>**/*.ts</c> matches <c>a.ts</c> and <c>src/a.ts</c>.
    /// </summary>
    public static Regex ToRegex(string glob) => Build(glob, true);

    /// <summary>True when <paramref name="glob"/> matches the whole <paramref name="path"/>, comparing characters exactly (ordinal). A glob that exceeds its timeout does not match.</summary>
    public static bool MatchesCaseSensitive(string glob, string path)
    {
        try
        {
            return Build(glob, false).IsMatch(path.Replace('\\', '/'));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> Cache = new();

    /// <summary>True when <paramref name="glob"/> matches the whole <paramref name="path"/>, read with back slashes as forward slashes. A glob that exceeds its timeout does not match.</summary>
    public static bool Matches(string glob, string path) => MatchesGitPath(glob, path.Replace('\\', '/'));

    /// <summary>
    /// True when <paramref name="glob"/> matches the whole <paramref name="path"/> as git writes it: only <c>/</c> separates folders, so a backslash is
    /// part of a name. A glob that exceeds its timeout does not match. A name kept as git wrote it because it is not valid UTF-8 (<see cref="GitQuotedPath.IsLossy"/>)
    /// matches when either of its readings does: the name as written or the form it reads as text (<see cref="GitQuotedPath.DisplayForm"/>), so
    /// <c>src/**</c> selects <c>"src/bad\377.js"</c>. Use it where a match selects a file for more checking; where a match hides or removes a file, use
    /// <see cref="MatchesEveryReading"/>.
    /// </summary>
    public static bool MatchesGitPath(string glob, string path)
    {
        var regex = RegexFor(glob);
        return GitQuotedPath.Readings(path).Any(reading => IsMatch(regex, reading));
    }

    /// <summary>
    /// True when <paramref name="glob"/> matches every reading of <paramref name="path"/> (<see cref="MatchesGitPath"/>): for a name that is not valid
    /// UTF-8, both the name as written and the form it reads as text, and for a key of a valid name that reads as such a name, also the real name and that
    /// text form (<see cref="GitQuotedPath.Readings"/>). Excludes and suppressions match this way, so a file is never hidden by a glob that matches only
    /// one reading: such a name is one that a different file could also be read as.
    /// </summary>
    public static bool MatchesEveryReading(string glob, string path)
    {
        var regex = RegexFor(glob);
        return GitQuotedPath.Readings(path).All(reading => IsMatch(regex, reading));
    }

    private static Regex RegexFor(string glob) => Cache.Count > 256 ? Build(glob, true) : Cache.GetOrAdd(glob, g => Build(g, true));

    // A glob that exceeds its timeout does not match.
    internal static bool IsMatch(Regex regex, string path)
    {
        try
        {
            return regex.IsMatch(path);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static Regex Build(string glob, bool ignoreCase)
    {
        var g = glob.Replace('\\', '/');
        while (g.StartsWith("./", StringComparison.Ordinal))
            g = g[2..];
        var sb = new StringBuilder("^");
        for (var i = 0; i < g.Length; i++)
            i += AppendToken(sb, g, i);
        // \z, not $: a path may end in a line feed (git writes such a name quoted), and $ would also match before it.
        sb.Append("\\z");
        // Singleline, so that the . of ** also matches a line feed in a name.
        return new Regex(sb.ToString(), (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant | RegexOptions.Singleline, CustomRuleLimits.GlobTimeout);
    }

    // Appends the pattern of the glob token at g[i] and returns how many characters after it the token also used.
    private static int AppendToken(StringBuilder sb, string g, int i)
    {
        if (g[i] == '*')
            return AppendStar(sb, g, i);
        sb.Append(g[i] == '?' ? "[^/]" : Regex.Escape(g[i].ToString()));
        return 0;
    }

    // "**/" is any number of folders (none included), "**" any text, and "*" any text inside one path segment.
    private static int AppendStar(StringBuilder sb, string g, int i)
    {
        if (i + 1 >= g.Length || g[i + 1] != '*')
        {
            sb.Append("[^/]*");
            return 0;
        }
        if (i + 2 < g.Length && g[i + 2] == '/')
        {
            sb.Append("(?:.*/)?");
            return 2;
        }
        sb.Append(".*");
        return 1;
    }
}
