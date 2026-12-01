using System.Text.RegularExpressions;
using ReviewHost.Core;

namespace ReviewHost.Plugins;

/// <summary>The redacted text, the number of replacements made and the number of patterns that timed out.</summary>
/// <param name="Text">The redacted text. When a pattern times out this is <see cref="SecretRedactionService.TimeoutMarker"/> alone.</param>
/// <param name="Count">Replacements made.</param>
/// <param name="Timeouts">Patterns whose match timed out; each one replaces the whole input.</param>
public readonly record struct RedactionResult(string Text, int Count, int Timeouts = 0);

/// <summary>
/// Redacts secrets and PII from diff content before sending to AI models.
/// Uses the repo's secretScan.patterns from policy plus built-in PII patterns.
/// A pattern whose match times out fails safe: the whole input is replaced by <see cref="TimeoutMarker"/>, so text that the
/// pattern could not be checked against is never sent.
/// </summary>
public static class SecretRedactionService
{
    /// <summary>Replaces the whole input when a pattern times out.</summary>
    public const string TimeoutMarker = "[REDACTED:timeout]";

    /// <summary>Time allowed for one pattern over one input.</summary>
    public static readonly TimeSpan DefaultMatchTimeout = TimeSpan.FromSeconds(2);

    private static readonly (string Id, string Pattern)[] BuiltInPiiPatterns =
    [
        ("email", @"[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}"),
        ("ipv4", @"\b(?:\d{1,3}\.){3}\d{1,3}\b"),
    ];

    public static string Redact(string content, IReadOnlyList<SecretPattern> secretPatterns) =>
        RedactCounted(content, secretPatterns).Text;

    /// <summary>
    /// Redacts like <see cref="Redact"/> and counts every replacement, across the policy patterns and the built-in PII patterns.
    /// A pattern that times out replaces the whole input with <see cref="TimeoutMarker"/> and counts one timeout.
    /// </summary>
    public static RedactionResult RedactCounted(string content, IReadOnlyList<SecretPattern> secretPatterns) =>
        RedactCounted(content, secretPatterns, DefaultMatchTimeout);

    /// <summary>As <see cref="RedactCounted(string, IReadOnlyList{SecretPattern})"/> with an explicit per-pattern match timeout.</summary>
    public static RedactionResult RedactCounted(string content, IReadOnlyList<SecretPattern> secretPatterns, TimeSpan matchTimeout)
    {
        if (string.IsNullOrEmpty(content))
            return new RedactionResult(content ?? "", 0);

        var result = content;
        var count = 0;

        var patterns = secretPatterns
            .Select(p => (p.Id, Pattern: p.Regex))
            .Concat(BuiltInPiiPatterns);

        foreach (var (id, regex) in patterns)
        {
            var replacement = $"[REDACTED:{id}]";
            var replaced = 0;
            try
            {
                result = Regex.Replace(result, regex, _ => { replaced++; return replacement; }, RegexOptions.None, matchTimeout);
                count += replaced;
            }
            catch (RegexMatchTimeoutException)
            {
                // The pattern could not be applied, so any secret it targets may remain: send nothing of this text.
                Console.WriteLine($"SecretRedaction: pattern '{id}' timed out; the whole text is replaced.");
                return new RedactionResult(TimeoutMarker, count, 1);
            }
        }

        return new RedactionResult(result, count);
    }
}
