using System.Text.RegularExpressions;
using ReviewHost.Core;

namespace ReviewHost.Plugins;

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

    public static string Redact(string content, IReadOnlyList<SecretPattern> secretPatterns)
    {
        if (string.IsNullOrEmpty(content))
            return content;

        var result = content;

        foreach (var pattern in secretPatterns)
        {
            try
            {
                result = Regex.Replace(result, pattern.Regex, $"[REDACTED:{pattern.Id}]",
                    RegexOptions.None, TimeSpan.FromSeconds(2));
            }
            catch (RegexMatchTimeoutException) { }
        }

        foreach (var (id, regex) in BuiltInPiiPatterns)
        {
            try
            {
                result = Regex.Replace(result, regex, $"[REDACTED:{id}]",
                    RegexOptions.None, TimeSpan.FromSeconds(2));
            }
            catch (RegexMatchTimeoutException) { }
        }

        return result;
    }
}
