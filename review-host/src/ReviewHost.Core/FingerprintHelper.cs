using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Computes stable fingerprints for findings to enable deduplication and trend tracking.
/// Algorithm: SHA256(rule + ":" + normalizedFile + ":" + line ?? "" + ":" + stableMessageFragment)
/// truncated to 32 hex chars.
/// </summary>
public static class FingerprintHelper
{
    /// <summary>Regex to replace variable parts of messages (numbers, hashes, GUIDs) with placeholders.
    /// GUID pattern must come first so it matches before hex-segment pattern splits it.</summary>
    private static readonly Regex VariablePartsPattern = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|\b[0-9a-fA-F]{7,40}\b|(?<!\w)\d+(?!\w)",
        RegexOptions.Compiled);

    /// <summary>
    /// Compute a fingerprint for a finding. If the finding already has a fingerprint set, returns it unchanged.
    /// </summary>
    public static string Compute(Finding finding)
    {
        if (!string.IsNullOrEmpty(finding.Fingerprint))
            return finding.Fingerprint;

        var normalizedFile = (finding.File ?? "").Replace('\\', '/');
        var line = finding.Line.HasValue ? finding.Line.Value.ToString() : "";
        var stableMessage = StabilizeMessage(finding.Message, 100);

        var input = $"{finding.Rule}:{normalizedFile}:{line}:{stableMessage}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    /// <summary>
    /// Populate fingerprints on all findings that don't already have one.
    /// Returns a new list with fingerprints set.
    /// </summary>
    public static IReadOnlyList<Finding> PopulateFingerprints(IReadOnlyList<Finding> findings)
    {
        var result = new List<Finding>(findings.Count);
        foreach (var f in findings)
        {
            if (string.IsNullOrEmpty(f.Fingerprint))
            {
                result.Add(f with { Fingerprint = Compute(f) });
            }
            else
            {
                result.Add(f);
            }
        }
        return result;
    }

    /// <summary>
    /// Stabilize a message by replacing variable parts (numbers, hex strings, GUIDs) with placeholders,
    /// then truncating to maxLength.
    /// </summary>
    public static string StabilizeMessage(string message, int maxLength)
    {
        if (string.IsNullOrEmpty(message))
            return "";

        var stabilized = VariablePartsPattern.Replace(message, "X");
        if (stabilized.Length > maxLength)
            stabilized = stabilized[..maxLength];

        return stabilized;
    }
}
