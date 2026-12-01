using System.Text.RegularExpressions;
using ReviewHost.Core;

namespace ReviewHost.Plugins;

/// <summary>The redacted text and the number of replacements made.</summary>
public readonly record struct RedactionResult(string Text, int Count);

/// <summary>
/// Redacts secrets and PII from diff content before sending to AI models.
/// Uses the repo's secretScan.patterns from policy plus built-in PII patterns.
/// </summary>
public static class SecretRedactionService
{
    private static readonly (string Id, string Pattern)[] BuiltInPiiPatterns =
    [
        ("email", @"[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}"),
        ("ipv4", @"\b(?:\d{1,3}\.){3}\d{1,3}\b"),
    ];

    public static string Redact(string content, IReadOnlyList<SecretPattern> secretPatterns) =>
        RedactCounted(content, secretPatterns).Text;

    /// <summary>Redacts like <see cref="Redact"/> and counts every replacement, across the policy patterns and the built-in PII patterns.</summary>
    public static RedactionResult RedactCounted(string content, IReadOnlyList<SecretPattern> secretPatterns)
    {
        if (string.IsNullOrEmpty(content))
            return new RedactionResult(content ?? "", 0);

        var result = content;
        var count = 0;

        foreach (var pattern in secretPatterns)
        {
            var id = pattern.Id;
            var replaced = 0;
            try
            {
                result = Regex.Replace(result, pattern.Regex, _ => { replaced++; return $"[REDACTED:{id}]"; },
                    RegexOptions.None, TimeSpan.FromSeconds(2));
                count += replaced;
            }
            catch (RegexMatchTimeoutException) { }
        }

        foreach (var (id, regex) in BuiltInPiiPatterns)
        {
            var replacement = $"[REDACTED:{id}]";
            var replaced = 0;
            try
            {
                result = Regex.Replace(result, regex, _ => { replaced++; return replacement; },
                    RegexOptions.None, TimeSpan.FromSeconds(2));
                count += replaced;
            }
            catch (RegexMatchTimeoutException) { }
        }

        return new RedactionResult(result, count);
    }
}
