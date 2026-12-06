using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// The one test for a finding that reports a secret, and the rules that decide whether an ingested scanner result is one.
/// A secret finding is the built-in <c>SecretScan</c> check or a result of a dedicated secret scanner read through SARIF ingest
/// (<see cref="Finding.IsSecret"/>). A secret finding is never dismissed by a recorded decision, is never written as a SARIF suppression,
/// is not suppressed by a file-level marker, takes no fix on its line, and is exempt from <c>gate.newFindingsOnly</c>.
/// </summary>
public static class SecretFindings
{
    /// <summary>Source and tool names that mark a secret scanner, compared after lower-casing and removing everything but letters and digits: <c>gitleaks</c>, <c>trufflehog</c> and any name that contains <c>secret</c> (<c>detect-secrets</c>, GitHub secret scanning, <c>secretlint</c>).</summary>
    private static readonly string[] SecretScannerNameParts = ["gitleaks", "trufflehog", "secret"];

    /// <summary>True for a finding of the secret scan or an ingested finding marked as a secret.</summary>
    public static bool IsSecret(Finding f) =>
        f.IsSecret
        || string.Equals(f.Rule, GateLogic.SecretScanPluginName, StringComparison.Ordinal)
        || string.Equals(f.SourcePlugin, GateLogic.SecretScanPluginName, StringComparison.Ordinal);

    /// <summary>True when <paramref name="name"/>, an ingest source name or the SARIF tool driver name, is that of a known secret scanner.</summary>
    public static bool IsSecretScannerName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        var normalised = new string(name.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        return SecretScannerNameParts.Any(part => normalised.Contains(part, StringComparison.Ordinal));
    }

    /// <summary>
    /// True when one of <paramref name="tags"/> contains <c>secret</c> once it is normalised the way names are: letters and digits only, lower-case
    /// (SARIF <c>properties.tags</c> of a rule or a result). Invisible characters, separators and case therefore do not hide the word.
    /// </summary>
    public static bool HasSecretTag(IEnumerable<string> tags) =>
        tags.Any(tag => Normalise(tag).Contains("secret", StringComparison.Ordinal));

    private static string Normalise(string text) =>
        new(text.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
