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
/// (<c>https://&lt;host&gt;/&lt;org&gt;/&lt;repo&gt;/issues/123</c>, optionally ending in a comment anchor such as <c>#issuecomment-456</c>) on the run's GitHub server
/// (<c>GITHUB_SERVER_URL</c>, default <c>https://github.com</c>; the host is compared without regard to case, and the host must be ASCII, checked after the match (plain English letters,
/// digits, <c>.</c>, <c>:</c> and <c>-</c>), so no case-folding rule can make a look-alike letter such as the Turkish dotless <c>ı</c> match; a host with an underscore
/// or an IPv6 address in square brackets is not read). A URL on another host, a mention without a keyword
/// (<c>see #12</c>), a number in other than the ASCII digits 0 to 9 (such as <c>#١٢</c>), a number of more than 9 digits, issue number 0 and a repository named <c>.</c> or <c>..</c> are not closing references. Callers remove HTML comments first.
/// </summary>
public static class LinkedIssueReferenceParser
{
    private static readonly Regex Closing = new(
        @"(?<![\w-])(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?):?\s+(?:" +
        @"https?://(?<uhost>[A-Za-z0-9.:-]+)/(?<uowner>[A-Za-z0-9][A-Za-z0-9-]{0,38})/(?<urepo>[A-Za-z0-9._-]{1,100})/issues/(?<unum>[0-9]{1,9})(?!\p{Nd})(?:\#issuecomment-[0-9]{1,12}(?!\p{Nd}))?" +
        @"|(?<owner>[A-Za-z0-9][A-Za-z0-9-]{0,38})/(?<repo>[A-Za-z0-9._-]{1,100})#(?<num>[0-9]{1,9})(?!\p{Nd})" +
        @"|#(?<bnum>[0-9]{1,9})(?!\p{Nd})" +
        @")(?![\w/#-])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));

    // The pattern takes only the ASCII digits 0 to 9 (in .NET, \d also matches other scripts' digits, such as the Arabic-Indic ١٢), and at most 9 of them, so the
    // number always fits an int. (?!\p{Nd}) after each number rejects a number that goes on in other digits, such as #1٢, rather than reading its ASCII start;
    // TryParse still guards it, and a value it cannot read gives 0, which is not a reference.
    private static int Number(Group group) =>
        int.TryParse(group.ValueSpan, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0;

    /// <summary>The server whose issue URLs count when the run does not name one (<c>GITHUB_SERVER_URL</c> not set).</summary>
    public const string DefaultServerUrl = "https://github.com";

    /// <summary>The host (with its port, when it has one) of <paramref name="serverUrl"/>, or of <see cref="DefaultServerUrl"/> when it is null, blank or not an absolute URL.</summary>
    internal static string ServerAuthority(string? serverUrl) =>
        !string.IsNullOrWhiteSpace(serverUrl) && Uri.TryCreate(serverUrl.Trim(), UriKind.Absolute, out var uri) && uri.Authority.Length > 0
            ? uri.Authority
            : new Uri(DefaultServerUrl).Authority;

    /// <summary>The reference of one match, or null for issue number 0, a repository named <c>.</c> or <c>..</c>, or an issue URL on another host than <paramref name="serverAuthority"/>.</summary>
    private static LinkedIssueReference? ToReference(Match m, string serverAuthority)
    {
        // The host must be ASCII. The pattern asks for ASCII letters, but under IgnoreCase .NET may also let a look-alike such as the Kelvin sign (U+212A)
        // match k, so the value is checked again here before the compare.
        if (m.Groups["uhost"].Success && (!System.Text.Ascii.IsValid(m.Groups["uhost"].ValueSpan)
            || !string.Equals(m.Groups["uhost"].Value, serverAuthority, StringComparison.OrdinalIgnoreCase)))
            return null;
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
    /// <paramref name="thisRepository"/> count as one reference. <paramref name="serverUrl"/> is the run's <c>GITHUB_SERVER_URL</c>; only issue URLs on its host count.
    /// A match that times out ends the scan with the references found so far.
    /// </summary>
    public static IReadOnlyList<LinkedIssueReference> Parse(string? text, string? thisRepository, string? serverUrl = null)
    {
        var serverAuthority = ServerAuthority(serverUrl);
        var result = new List<LinkedIssueReference>();
        if (string.IsNullOrWhiteSpace(text))
            return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (Match m in Closing.Matches(text))
            {
                var reference = ToReference(m, serverAuthority);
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
