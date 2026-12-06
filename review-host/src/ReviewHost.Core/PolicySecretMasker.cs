using System.Text.RegularExpressions;
using ReviewHost.Core;

namespace ReviewHost;

/// <summary>
/// Hides what looks like a credential before a policy value is printed: the value of a key whose name says it holds one, a known token shape, a credential in a URL or a connection string,
/// and a long mixed run of letters and digits. It also strips control characters and cuts long text. It is for display only; the policy itself is never changed. The text of a SARIF suppression justification goes through <see cref="Hide"/> too.
/// </summary>
public static class PolicySecretMasker
{
    /// <summary>What replaces a hidden value.</summary>
    public const string Mask = "***";

    /// <summary>The longest text printed for one value, in characters.</summary>
    public const int MaxLength = 200;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // These shapes are separate from the secretScan patterns on purpose. The masker hides values of a policy that is being printed (--explain-policy) and of the notes about it,
    // including a policy that is invalid or whose secretScan section is not loaded, so it cannot depend on that section. It also masks shapes the scan does not look for
    // (connection strings, credentials in a URL, a bearer token, a long mixed run) and is deliberately broader than the patterns: a false mask costs a display value, a miss prints a credential.
    private static readonly Regex[] Shapes =
    [
        new(@"AKIA[0-9A-Z]{16}", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"gh[pousr]_[A-Za-z0-9]{20,}", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"github_pat_[A-Za-z0-9_]{20,}", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"xox[abprs]-[A-Za-z0-9-]{10,}", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"(?<![A-Za-z0-9])sk-[A-Za-z0-9_-]{16,}", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"bearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout),
        new(@"(accountkey|sharedaccesskey|password|pwd|secret)\s*=\s*[^;\s]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout),
        new(@"(?<=://)[^/@\s]+(?=@)", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"(?<=[?&](token|access_token|key|apikey|api_key|sig|signature|code|password)=)[^&\s#]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout)
    ];

    // A long run of letters and digits is hidden when it holds at least one of each. The run is matched on its own and the mix is checked in code, so the work is linear in the
    // length of the text; lookaheads that scan the rest of the run from every start position would make it quadratic.
    private static readonly Regex LongRun = new(@"[A-Za-z0-9]{32,}", RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex KeyLike = new(
        @"(secret|passw(or)?d|credential|connectionstring|api[-_]?key|access[-_]?key|private[-_]?key|(token|key|pat)$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex NotSecret = new(@"^(true|false|yes|no|on|off|null|\d+([.,]\d+)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>
    /// The text to print for <paramref name="value"/> under the key <paramref name="keyName"/> (the last segment; empty for a key or a plain note). A key whose name says it holds a credential
    /// hides any value but a boolean or a number.
    /// </summary>
    public static string Clean(string keyName, string value)
    {
        try
        {
            var text = TextNormaliser.StripUnsafeCharacters(value).Trim();
            if (text.Length > 0 && KeyLike.IsMatch(keyName) && !NotSecret.IsMatch(text))
                return Mask;
            text = ReplaceShapes(text);
            return text.Length <= MaxLength ? text : text[..MaxLength] + "...";
        }
        catch (RegexMatchTimeoutException)
        {
            return Mask;
        }
    }

    /// <summary>A note or message with invisible and control characters stripped (<see cref="TextNormaliser.StripInvisibleCharacters"/> first) and credential shapes hidden; the text is not cut.</summary>
    public static string Hide(string text)
    {
        try
        {
            return ReplaceShapes(TextNormaliser.StripUnsafeCharacters(TextNormaliser.StripInvisibleCharacters(text)));
        }
        catch (RegexMatchTimeoutException)
        {
            return Mask;
        }
    }

    private static string ReplaceShapes(string text)
    {
        foreach (var shape in Shapes)
            text = shape.Replace(text, Mask);
        return LongRun.Replace(text, match => IsMixed(match.ValueSpan) ? Mask : match.Value);
    }

    /// <summary>True when the run holds at least one digit and at least one letter.</summary>
    /// <remarks>
    /// Every character that is not an ASCII digit counts as a letter. That is valid only because the run comes from <c>LongRun</c>,
    /// which matches ASCII letters and digits and nothing else, so a non-digit in the run is always an ASCII letter.
    /// </remarks>
    private static bool IsMixed(ReadOnlySpan<char> run)
    {
        bool digit = false, letter = false;
        foreach (var c in run)
        {
            if (char.IsAsciiDigit(c))
                digit = true;
            else
                letter = true;
            if (digit && letter)
                return true;
        }
        return false;
    }
}
