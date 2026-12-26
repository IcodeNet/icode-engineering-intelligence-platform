using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Plugins;

/// <summary>
/// The host-side check of AI findings, whatever the provider and the response format. A model reply is untrusted text: a finding is kept only
/// when it names a file that the diff changes and, when it gives a line, a line inside one of that file's changed hunks (a finding without a line is
/// a file-level finding and stays). A kept finding has its severity limited to <see cref="MaxSeverity"/> (AI review is advisory, so a model
/// cannot raise a blocker), its texts limited to fixed lengths, its confidence limited to 0 to 1, a rule id that matches <see cref="RulePattern"/>
/// (else <see cref="DefaultRule"/>) and a category (else <see cref="DefaultCategory"/>). Properties the model adds are never read. Ids are renumbered
/// <c>AICodeReview-0</c>, <c>-1</c> and so on over the kept findings.
/// When the parser could not follow the hunks of a file (<see cref="AddedLines.UnparsedFiles"/>), a line in that file is not checked.
/// </summary>
internal sealed class AiFindingValidator
{
    /// <summary>The highest severity an AI finding keeps.</summary>
    public const Severity MaxSeverity = Severity.Major;

    public const int MaxRuleLength = 64;
    public const int MaxCategoryLength = 40;
    public const int MaxMessageLength = 1000;
    public const int MaxSuggestionLength = 1000;

    public const string DefaultRule = "AI-General";
    public const string DefaultCategory = "AI";

    /// <summary>A rule id: letters, digits and <c>. _ : -</c>, starting with a letter or a digit.</summary>
    private static readonly Regex RulePattern = new(@"^[A-Za-z0-9][A-Za-z0-9._:-]*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private readonly AddedLines _diff;

    public AiFindingValidator(string? unifiedDiff)
    {
        _diff = UnifiedDiffLines.ParseAddedLines(unifiedDiff);
    }

    /// <summary>Checks and normalises <paramref name="findings"/>. <paramref name="malformed"/> is the count of entries the parser skipped; it is added to the result.</summary>
    public AiValidationResult Validate(IReadOnlyList<Finding> findings, int malformed = 0)
    {
        var kept = new List<Finding>(findings.Count);
        int fileNotInDiff = 0, lineNotInDiff = 0, severityCapped = 0, textShortened = 0;

        foreach (var finding in findings)
        {
            var file = ResolveFile(finding.File);
            if (file == null)
            {
                fileNotInDiff++;
                continue;
            }

            if (finding.Line is { } line && !LineIsChanged(file, line))
            {
                lineNotInDiff++;
                continue;
            }

            var severity = finding.Severity;
            if (severity > MaxSeverity)
            {
                severity = MaxSeverity;
                severityCapped++;
            }

            var shortened = false;
            var message = Cap(finding.Message.Trim(), MaxMessageLength, ref shortened);
            var suggestion = string.IsNullOrWhiteSpace(finding.Suggestion) ? null : Cap(finding.Suggestion.Trim(), MaxSuggestionLength, ref shortened);
            var category = string.IsNullOrWhiteSpace(finding.Category) ? DefaultCategory : Cap(finding.Category.Trim(), MaxCategoryLength, ref shortened);
            if (shortened)
                textShortened++;

            kept.Add(finding with
            {
                Id = $"AICodeReview-{kept.Count}",
                File = file,
                Severity = severity,
                Rule = IsValidRule(finding.Rule) ? finding.Rule : DefaultRule,
                Message = message,
                Suggestion = suggestion,
                Category = category,
                Confidence = finding.Confidence is { } c ? Math.Clamp(c, 0.0, 1.0) : null
            });
        }

        return new AiValidationResult(kept, new AiValidationCounts(malformed, fileNotInDiff, lineNotInDiff, severityCapped, textShortened));
    }

    /// <summary>The file as the diff names it, or null when the diff does not change it. A leading <c>./</c> or <c>b/</c> and backslashes are tolerated.</summary>
    private string? ResolveFile(string? file)
    {
        if (string.IsNullOrWhiteSpace(file))
            return null;

        // The path as given first, so a real name with a space at its end or a backslash is found; then trimmed, with forward slashes.
        return Lookup(file) ?? Lookup(file.Trim().Replace('\\', '/'));
    }

    private string? Lookup(string path)
    {
        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];

        if (_diff.Files.TryGetValue(path, out var actual))
            return actual;
        if ((path.StartsWith("b/", StringComparison.Ordinal) || path.StartsWith("a/", StringComparison.Ordinal))
            && _diff.Files.TryGetValue(path[2..], out actual))
            return actual;
        return null;
    }

    private bool LineIsChanged(string file, int line)
    {
        if (_diff.UnparsedFiles.Contains(file))
            return true;
        if (!_diff.Hunks.TryGetValue(file, out var ranges))
            return false;
        foreach (var range in ranges)
        {
            if (line >= range.Start && line <= range.End)
                return true;
        }

        return false;
    }

    private static bool IsValidRule(string? rule)
    {
        if (string.IsNullOrEmpty(rule) || rule.Length > MaxRuleLength)
            return false;
        try
        {
            return RulePattern.IsMatch(rule);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>The text cut to <paramref name="max"/> characters, ending in <c>...</c>; <paramref name="shortened"/> is set when it was cut.</summary>
    private static string Cap(string text, int max, ref bool shortened)
    {
        if (text.Length <= max)
            return text;

        shortened = true;
        var keep = max - 3;
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1]))
            keep--;
        return text[..keep] + "...";
    }
}

/// <summary>The findings that passed <see cref="AiFindingValidator"/> and what it dropped and changed.</summary>
internal sealed record AiValidationResult(IReadOnlyList<Finding> Findings, AiValidationCounts Counts);
