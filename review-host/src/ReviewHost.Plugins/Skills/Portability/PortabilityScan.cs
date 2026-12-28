// Runs the regular expressions of the portability check and counts the ones that run past their time limit.

using System.Text.RegularExpressions;

namespace ReviewHost.Skills.Portability;

/// <summary>
/// Matches the patterns of one run of the portability check. A pattern that runs past its time limit counts as no match and is counted in
/// <see cref="Timeouts"/>, which the check records in one Analysis limits entry.
/// </summary>
internal sealed class PortabilityScan
{
    /// <summary>How many matches ran past their time limit.</summary>
    public int Timeouts { get; private set; }

    /// <summary>True when <paramref name="regex"/> matches; false when it does not or runs past its time limit.</summary>
    public bool IsMatch(Regex regex, string text)
    {
        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            Timeouts++;
            return false;
        }
    }
}
