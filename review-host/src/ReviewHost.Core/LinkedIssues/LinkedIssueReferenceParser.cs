// Finds the GitHub issues that pull request text says it closes (Closes #123), for the prHygiene.linkedIssue rule.

using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>One closing reference: the repository it names (null for a bare <c>#123</c>, which means this repository) and the issue number.</summary>
/// <param name="Owner">The organisation or user of an <c>&lt;org&gt;/&lt;repo&gt;#123</c> reference or an issue URL; null for <c>#123</c>.</param>
/// <param name="Repo">The repository of an <c>&lt;org&gt;/&lt;repo&gt;#123</c> reference or an issue URL; null for <c>#123</c>.</param>
/// <param name="Number">The issue number, 1 or more.</param>
public sealed record LinkedIssueReference(string? Owner, string? Repo, int Number)
{
    /// <summary>The repository as <c>&lt;org&gt;/&lt;repo&gt;</c>, or null for a bare <c>#123</c>.</summary>
    public string? Repository => Owner == null ? null : $"{Owner}/{Repo}";
}

/// <summary>
/// Reads the closing references of pull request text: a closing keyword (<c>close</c>, <c>closes</c>, <c>closed</c>, <c>fix</c>, <c>fixes</c>, <c>fixed</c>,
/// <c>resolve</c>, <c>resolves</c>, <c>resolved</c>, in any case, optionally followed by a colon) and then <c>#123</c>, <c>&lt;org&gt;/&lt;repo&gt;#123</c> or a full issue URL
/// (<c>https://&lt;host&gt;/&lt;org&gt;/&lt;repo&gt;/issues/123</c>). A mention without a keyword (<c>see #12</c>) is not a closing reference. Callers remove HTML comments first.
/// </summary>
public static class LinkedIssueReferenceParser
{
    private static readonly Regex Closing = new(
        @"(?<![\w-])(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?):?\s+(?:" +
        @"https?://[^/\s]+/(?<uowner>[A-Za-z0-9][A-Za-z0-9-]{0,38})/(?<urepo>[A-Za-z0-9._-]{1,100})/issues/(?<unum>\d{1,9})" +
        @"|(?<owner>[A-Za-z0-9][A-Za-z0-9-]{0,38})/(?<repo>[A-Za-z0-9._-]{1,100})#(?<num>\d{1,9})" +
        @"|#(?<bnum>\d{1,9})" +
        @")(?![\w/#-])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));

    private static int Number(Group group) => int.Parse(group.Value, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The reference of one match, or null for issue number 0 or a repository named <c>.</c> or <c>..</c>.</summary>
    private static LinkedIssueReference? ToReference(Match m)
    {
        LinkedIssueReference reference;
        if (m.Groups["bnum"].Success)
            reference = new LinkedIssueReference(null, null, Number(m.Groups["bnum"]));
        else if (m.Groups["num"].Success)
            reference = new LinkedIssueReference(m.Groups["owner"].Value, m.Groups["repo"].Value, Number(m.Groups["num"]));
        else
            reference = new LinkedIssueReference(m.Groups["uowner"].Value, m.Groups["urepo"].Value, Number(m.Groups["unum"]));
        return reference.Number < 1 || reference.Repo is "." or ".." ? null : reference;
    }

    /// <summary>
    /// The distinct closing references of <paramref name="text"/>, in the order of their first place in it. <c>#123</c> and <c>&lt;org&gt;/&lt;repo&gt;#123</c> naming
    /// <paramref name="thisRepository"/> count as one reference. A match that times out ends the scan with the references found so far.
    /// </summary>
    public static IReadOnlyList<LinkedIssueReference> Parse(string? text, string? thisRepository)
    {
        var result = new List<LinkedIssueReference>();
        if (string.IsNullOrWhiteSpace(text))
            return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (Match m in Closing.Matches(text))
            {
                var reference = ToReference(m);
                if (reference != null && seen.Add($"{reference.Repository ?? thisRepository ?? ""}#{reference.Number}"))
                    result.Add(reference);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Keep what was found before the time-out.
        }
        return result;
    }
}
