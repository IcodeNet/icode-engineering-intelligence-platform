// Detects issue and work item references in pull request text. Shared by WorkItemLinkage and the prHygiene linked work item rule.

using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>Finds references to an issue or work item in pull request text (title and description).</summary>
public static class WorkItemReferences
{
    // GitHub #123 (also owner/repo#123 and a closing keyword such as "Closes #123") and Azure DevOps AB#123: a '#' followed by the ASCII digits 0 to 9
    // (in .NET, \d also matches other scripts' digits, such as the Arabic-Indic ١٢, which make no reference). A number that goes on in other digits, such as #1٢,
    // is not a reference either: (?!\p{Nd}) rejects it rather than reading its ASCII start.
    private static readonly Regex NumberedRef = new(@"#[0-9]+(?!\p{Nd})", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // A GitHub closing keyword followed by an issue URL: "Fixes https://github.com/acme-co/acme-orders-web/issues/12".
    private static readonly Regex ClosingKeywordUrl = new(
        @"\b(close[sd]?|fix(e[sd])?|resolve[sd]?)\b:?\s+https?://\S+/issues/[0-9]+(?!\p{Nd})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));

    /// <summary>True when the text holds a numbered reference: <c>#123</c>, <c>owner/repo#123</c> or <c>AB#123</c>. The check of <c>WorkItemLinkage</c>.</summary>
    public static bool HasNumberedReference(string? text) =>
        !string.IsNullOrWhiteSpace(text) && SafeIsMatch(NumberedRef, text);

    /// <summary>True when the text holds a GitHub closing keyword (close, closes, closed, fix, fixes, fixed, resolve, resolves, resolved) followed by an issue URL.</summary>
    public static bool HasClosingKeywordUrl(string? text) =>
        !string.IsNullOrWhiteSpace(text) && SafeIsMatch(ClosingKeywordUrl, text);

    /// <summary>True when the text holds any built-in reference form: <see cref="HasNumberedReference"/> or <see cref="HasClosingKeywordUrl"/>.</summary>
    public static bool HasBuiltInReference(string? text) => HasNumberedReference(text) || HasClosingKeywordUrl(text);

    private static bool SafeIsMatch(Regex regex, string text)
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
