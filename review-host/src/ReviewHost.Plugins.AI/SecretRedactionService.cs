using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using ReviewHost.Core;

namespace ReviewHost.Plugins;

/// <summary>The redacted text, the number of replacements made and the number of texts that were replaced whole after a timeout.</summary>
/// <param name="Text">The redacted text. When a pattern times out, or the time budget is used up, this is <see cref="SecretRedactionService.TimeoutMarker"/> alone.</param>
/// <param name="Count">Replacements made in the text that is returned. It is 0 when the text is the timeout marker, because nothing of the original text remains.</param>
/// <param name="Timeouts">1 when the whole text was replaced by the marker (a pattern timed out or the budget was used up), else 0.</param>
public readonly record struct RedactionResult(string Text, int Count, int Timeouts = 0);

/// <summary>
/// The wall-clock time one review run may spend redacting, shared by every text of the run (the diff, the title, the body and each
/// work-item field). When the time is used up, every text that is still to be redacted is replaced by
/// <see cref="SecretRedactionService.TimeoutMarker"/>. One instance belongs to one run.
/// </summary>
public sealed class RedactionBudget
{
    /// <summary>Total time for one run.</summary>
    public static readonly TimeSpan DefaultTotal = TimeSpan.FromSeconds(10);

    private readonly long _startTimestamp = Stopwatch.GetTimestamp();
    private readonly TimeSpan _total;
    private volatile bool _exhausted;

    public RedactionBudget(TimeSpan total)
    {
        _total = total > TimeSpan.Zero ? total : TimeSpan.Zero;
    }

    /// <summary>Time left; <see cref="TimeSpan.Zero"/> once the budget is used up.</summary>
    public TimeSpan Remaining
    {
        get
        {
            if (_exhausted)
                return TimeSpan.Zero;
            var left = _total - Stopwatch.GetElapsedTime(_startTimestamp);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Marks the budget as used up. A match that was limited to the time left and timed out has used all of it, even when the timer
    /// that ended the match ran a little ahead of the clock that measures the budget.
    /// </summary>
    internal void Exhaust() => _exhausted = true;
}

/// <summary>
/// Redacts secrets and PII from diff content before sending to AI models.
/// Uses the repo's secretScan.patterns from policy plus built-in PII patterns.
/// A pattern whose match times out fails safe: the whole input is replaced by <see cref="TimeoutMarker"/>, so text that the
/// pattern could not be checked against is never sent. A <see cref="RedactionBudget"/> bounds the time of a whole run the same way.
/// </summary>
public static class SecretRedactionService
{
    /// <summary>Replaces the whole input when a pattern times out or the run's time budget is used up.</summary>
    public const string TimeoutMarker = "[REDACTED:timeout]";

    /// <summary>Time allowed for one pattern over one input.</summary>
    public static readonly TimeSpan DefaultMatchTimeout = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan MinimumMatchTimeout = TimeSpan.FromMilliseconds(1);

    private static readonly (string Id, string Pattern)[] BuiltInPiiPatterns =
    [
        ("email", @"[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}"),
        ("ipv4", @"\b(?:\d{1,3}\.){3}\d{1,3}\b"),
    ];

    /// <summary>
    /// The most patterns kept built. One run uses its policy's secret patterns and the built-in PII patterns, well under this; the
    /// cap only stops a long-lived process that loads many different policies from growing without end.
    /// </summary>
    internal const int MaxCachedPatterns = 256;

    // Each pattern is built once and reused for every text, keyed by the pattern and its match timeout. .NET's shared cache for the
    // static Regex methods holds only 15 entries, fewer than the secret patterns and the PII patterns together, so without this every
    // call built every pattern again. A pattern whose timeout was cut to the time left in the budget is built for that call only,
    // because that timeout is different each time.
    private static readonly ConcurrentDictionary<(string Pattern, TimeSpan Timeout), Regex> BuiltPatterns = new();

    /// <summary>Whether a pattern is kept built for a match timeout (for tests).</summary>
    internal static bool IsBuilt(string pattern, TimeSpan timeout) => BuiltPatterns.ContainsKey((pattern, timeout));

    private static Regex Build(string pattern, TimeSpan timeout, bool reuse)
    {
        if (!reuse)
            return new Regex(pattern, RegexOptions.None, timeout);
        if (BuiltPatterns.TryGetValue((pattern, timeout), out var built))
            return built;
        var regex = new Regex(pattern, RegexOptions.None, timeout);
        return BuiltPatterns.Count < MaxCachedPatterns ? BuiltPatterns.GetOrAdd((pattern, timeout), regex) : regex;
    }

    public static string Redact(string content, IReadOnlyList<SecretPattern> secretPatterns) =>
        RedactCounted(content, secretPatterns).Text;

    /// <summary>
    /// Strips the Unicode format characters (<see cref="TextNormaliser.StripInvisibleCharacters"/>), redacts like <see cref="Redact"/> and counts every replacement, across the policy patterns and the built-in PII patterns.
    /// A pattern that times out replaces the whole input with <see cref="TimeoutMarker"/>; the result then has a count of 0 and one timeout.
    /// </summary>
    public static RedactionResult RedactCounted(string content, IReadOnlyList<SecretPattern> secretPatterns) =>
        RedactCounted(content, secretPatterns, DefaultMatchTimeout);

    /// <summary>
    /// As <see cref="RedactCounted(string, IReadOnlyList{SecretPattern})"/> with an explicit per-pattern match timeout and an optional
    /// time budget shared by the texts of one run. A pattern runs for at most the smaller of the match timeout and the time left in
    /// the budget. With no time left the whole input is replaced by <see cref="TimeoutMarker"/> without a match.
    /// </summary>
    public static RedactionResult RedactCounted(string content, IReadOnlyList<SecretPattern> secretPatterns, TimeSpan matchTimeout, RedactionBudget? budget = null)
    {
        if (string.IsNullOrEmpty(content))
            return new RedactionResult(content ?? "", 0);

        // Normalise first: a secret split by a format character (zero-width space, word joiner, soft hyphen, a bidirectional control) matches no pattern otherwise.
        var result = TextNormaliser.StripInvisibleCharacters(content);
        var count = 0;

        var patterns = secretPatterns
            .Select(p => (p.Id, Pattern: p.Regex))
            .Concat(BuiltInPiiPatterns);

        foreach (var (id, regex) in patterns)
        {
            if (!TryGetTimeout(matchTimeout, budget, out var timeout, out var limitedByBudget))
            {
                // Time is up for the whole run: this text cannot be checked, so none of it is sent.
                Console.WriteLine("SecretRedaction: the redaction time budget is used up; the whole text is replaced.");
                return TimedOut();
            }

            if (!TryReplace(ref result, id, regex, timeout, reuse: !limitedByBudget && timeout == matchTimeout, out var replaced))
            {
                // The pattern could not be applied, so any secret it targets may remain: send nothing of this text.
                // Earlier replacements are discarded with the text, so they are not counted.
                if (limitedByBudget)
                    budget?.Exhaust();
                Console.WriteLine($"SecretRedaction: pattern '{PolicyLoader.SanitiseForMessage(id)}' timed out; the whole text is replaced.");
                return TimedOut();
            }

            count += replaced;
        }

        return new RedactionResult(result, count);
    }

    private static RedactionResult TimedOut() => new(TimeoutMarker, 0, 1);

    /// <summary>
    /// The timeout for one pattern: the match timeout, or the time left in the budget when that is shorter (then
    /// <paramref name="limitedByBudget"/> is true), and never below <see cref="MinimumMatchTimeout"/>. False when the budget is used up.
    /// </summary>
    private static bool TryGetTimeout(TimeSpan matchTimeout, RedactionBudget? budget, out TimeSpan timeout, out bool limitedByBudget)
    {
        timeout = matchTimeout;
        limitedByBudget = false;
        if (budget != null)
        {
            var remaining = budget.Remaining;
            if (remaining <= TimeSpan.Zero)
                return false;

            if (remaining < timeout)
            {
                timeout = remaining;
                limitedByBudget = true;
            }
        }

        if (timeout < MinimumMatchTimeout)
            timeout = MinimumMatchTimeout;
        return true;
    }

    /// <summary>Replaces every match of one pattern with <c>[REDACTED:&lt;id&gt;]</c>. False when the match timed out; the text is then unchanged.</summary>
    private static bool TryReplace(ref string text, string id, string pattern, TimeSpan timeout, bool reuse, out int replaced)
    {
        var replacement = $"[REDACTED:{id}]";
        var made = 0;
        try
        {
            text = Build(pattern, timeout, reuse).Replace(text, _ => { made++; return replacement; });
            replaced = made;
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            replaced = 0;
            return false;
        }
    }
}
