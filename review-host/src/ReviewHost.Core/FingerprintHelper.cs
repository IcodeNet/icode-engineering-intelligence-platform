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

        // The path as written: a backslash is part of a file name from git, and a SARIF location is turned into forward slashes when it is read.
        var normalizedFile = finding.File ?? "";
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
    /// Populate <see cref="Finding.FingerprintV2"/> on every finding (the list order is kept).
    /// Algorithm: SHA256("v2:" + rule + ":" + normalisedFile + ":" + SHA256(normalisedMatchedText) + ":" + occurrenceIndex),
    /// truncated to 32 hex chars. It has no line number, so a finding keeps its fingerprint when lines shift.
    /// The matched text is the finding message with the position of an unnamed function, numbers, hashes and GUIDs replaced and whitespace collapsed
    /// (never a source snippet, so a secret value cannot enter the input), and it is hashed before it is combined.
    /// The occurrence index is the zero-based position of the finding among findings with the same rule, file and
    /// normalised text, ordered by line (findings without a line first), then by the column of an unnamed function
    /// (<see cref="AnonymousColumn"/>, compared as a number, so two unnamed callbacks on one line count left to right), and then
    /// by their order in the list, so identical findings in one file stay distinct.
    /// </summary>
    public static IReadOnlyList<Finding> PopulateFingerprintsV2(IReadOnlyList<Finding> findings)
    {
        var order = Enumerable.Range(0, findings.Count)
            .OrderBy(i => findings[i].Line ?? -1)
            .ThenBy(i => AnonymousColumn(findings[i].Message))
            .ThenBy(i => i)
            .ToList();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new Finding[findings.Count];
        foreach (var i in order)
        {
            var f = findings[i];
            var file = f.File ?? "";
            var textHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormaliseText(f.Message)))).ToLowerInvariant();
            var key = $"{f.Rule}:{file}:{textHash}";
            // Occurrences are counted with backslashes read as /, as on master, so for the same findings in the same order every occurrence index
            // is the one master gives (an earlier matching finding on src\x.js still moves src/x.js from 0 to 1, as on master); the hash takes
            // the path as written, so src\x.js and src/x.js never share a fingerprint.
            var group = $"{f.Rule}:{file.Replace('\\', '/')}:{textHash}";
            seen.TryGetValue(group, out var occurrence);
            seen[group] = occurrence + 1;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"v2:{key}:{occurrence}"));
            result[i] = f with { FingerprintV2 = Convert.ToHexString(hash)[..32].ToLowerInvariant() };
        }
        return result;
    }

    /// <summary>
    /// The position in the name of a function with no name of its own, <c>&lt;anonymous&gt;@L12:C17</c> (line 12, column 17), which the
    /// number pattern leaves alone because a letter comes right before each number. Only the v2 text replaces it.
    /// </summary>
    private static readonly Regex AnonymousPositionPattern = new(@"<anonymous>@L\d+:C\d+", RegexOptions.Compiled);

    /// <summary>Finds the name of an unnamed function, <c>&lt;anonymous&gt;@L12:C17</c>, and captures its column (17 here).</summary>
    private static readonly Regex AnonymousColumnPattern = new(@"<anonymous>@L\d+:C(\d+)", RegexOptions.Compiled);

    /// <summary>
    /// The column of the unnamed function a message names, from its <c>&lt;anonymous&gt;@L12:C17</c> (17 here); 0 when the message names
    /// none, so every other finding keeps its order. The occurrence index uses it to count unnamed callbacks on one line left to right.
    /// </summary>
    public static long AnonymousColumn(string? message)
    {
        var match = AnonymousColumnPattern.Match(message ?? "");
        return match.Success && long.TryParse(match.Groups[1].Value, out var column) ? column : 0;
    }

    /// <summary>What <see cref="AnonymousPositionPattern"/> is replaced with.</summary>
    public const string AnonymousPositionToken = "<anonymous>@L_:C_";

    /// <summary>
    /// Normalised matched text for v2: the position of an unnamed function (<c>&lt;anonymous&gt;@L12:C17</c> becomes
    /// <see cref="AnonymousPositionToken"/>), numbers, hashes and GUIDs replaced, whitespace collapsed, at most 200 characters.
    /// So the fingerprint of a finding on an unnamed callback stays the same when the callback moves; the occurrence index keeps two such
    /// findings in one file apart.
    /// </summary>
    public static string NormaliseText(string? message)
    {
        var positionless = AnonymousPositionPattern.Replace(message ?? "", AnonymousPositionToken);
        var text = Regex.Replace(StabilizeMessage(positionless, 400), @"\s+", " ").Trim();
        return text.Length > 200 ? text[..200] : text;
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
