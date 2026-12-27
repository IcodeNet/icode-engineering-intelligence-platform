// Change type: the kind of change and, for a bug fix, the severity of the issue it fixes, from fixed rules. Display only: it never changes a finding or the gate.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Skills;

/// <summary>
/// Works out the change type of a pull request from three signals, each of which may give a type:
/// <list type="bullet">
/// <item><b>Title:</b> a conventional-commit prefix such as <c>fix:</c>, <c>feat(api):</c> or <c>docs!:</c>.</item>
/// <item><b>Linked issues:</b> the labels of the issues the pull request closes that the host read, such as <c>bug</c>, <c>enhancement</c> or <c>documentation</c>.</item>
/// <item><b>Files:</b> a change of only documentation, only tests, or only CI definitions.</item>
/// </list>
/// The type is the one the signals agree on, or "not sure" when they disagree or none gives a type. For a bug fix, the severity of the issue fixed comes from
/// the linked issue labels (<c>critical</c>, <c>sev1</c>, <c>p0</c> and the like); "not stated" when no label gives one, "not sure" when they disagree.
/// </summary>
public static class ChangeTypeBuilder
{
    private static readonly Regex TitlePrefix = new(@"^\s*([A-Za-z]+)(\([^)\r\n]{0,100}\))?!?\s*:", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    private static readonly Dictionary<string, string> PrefixTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fix"] = ChangeTypeNames.BugFix, ["bugfix"] = ChangeTypeNames.BugFix, ["hotfix"] = ChangeTypeNames.BugFix,
        ["feat"] = ChangeTypeNames.Feature, ["feature"] = ChangeTypeNames.Feature,
        ["perf"] = ChangeTypeNames.Performance,
        ["refactor"] = ChangeTypeNames.Refactor,
        ["docs"] = ChangeTypeNames.Documentation, ["doc"] = ChangeTypeNames.Documentation,
        ["test"] = ChangeTypeNames.Tests, ["tests"] = ChangeTypeNames.Tests,
        ["build"] = ChangeTypeNames.BuildOrCi, ["ci"] = ChangeTypeNames.BuildOrCi,
        ["chore"] = ChangeTypeNames.Chore, ["deps"] = ChangeTypeNames.Chore,
        ["style"] = ChangeTypeNames.Style,
        ["revert"] = ChangeTypeNames.Revert,
    };

    private static readonly Dictionary<string, string> LabelTypes = new(StringComparer.Ordinal)
    {
        ["bug"] = ChangeTypeNames.BugFix, ["defect"] = ChangeTypeNames.BugFix, ["regression"] = ChangeTypeNames.BugFix, ["fix"] = ChangeTypeNames.BugFix,
        ["enhancement"] = ChangeTypeNames.Feature, ["feature"] = ChangeTypeNames.Feature, ["feature request"] = ChangeTypeNames.Feature,
        ["documentation"] = ChangeTypeNames.Documentation, ["docs"] = ChangeTypeNames.Documentation,
        ["performance"] = ChangeTypeNames.Performance, ["perf"] = ChangeTypeNames.Performance,
        ["refactor"] = ChangeTypeNames.Refactor, ["refactoring"] = ChangeTypeNames.Refactor, ["tech debt"] = ChangeTypeNames.Refactor,
        ["test"] = ChangeTypeNames.Tests, ["tests"] = ChangeTypeNames.Tests, ["testing"] = ChangeTypeNames.Tests,
        ["ci"] = ChangeTypeNames.BuildOrCi, ["build"] = ChangeTypeNames.BuildOrCi,
        ["chore"] = ChangeTypeNames.Chore, ["maintenance"] = ChangeTypeNames.Chore, ["dependencies"] = ChangeTypeNames.Chore,
    };

    // Severity words of a label, after "severity", "sev", "priority" and "prio" prefixes and separators are taken off. Highest first.
    private static readonly (string Severity, string[] Words)[] SeverityWords =
    [
        ("Critical", ["critical", "blocker", "urgent", "1", "0", "p0", "s0", "s1", "sev1", "sev0"]),
        ("High", ["high", "major", "2", "p1", "s2", "sev2", "important"]),
        ("Medium", ["medium", "moderate", "normal", "3", "p2", "s3", "sev3"]),
        ("Low", ["low", "minor", "trivial", "4", "p3", "p4", "s4", "sev4"]),
    ];

    private static readonly Regex LabelPrefix = new(@"^(severity|sev|priority|prio|impact)\s*[:/=\-_ ]\s*", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    /// <summary>
    /// Builds the change type. <paramref name="title"/> is the pull request title (null on a merge queue run), <paramref name="linkedIssues"/> the host's
    /// lookup of the closing references (null when it did not run), <paramref name="changedFiles"/> every changed file, and <paramref name="aiOn"/> whether
    /// AI review is on for the run.
    /// </summary>
    public static ChangeTypeSummary Build(string? title, LinkedIssueLookup? linkedIssues, IReadOnlyList<string> changedFiles, bool aiOn)
    {
        var signals = new List<string>();
        var types = new List<string>();

        if (TitleType(title) is { } titleType)
        {
            types.Add(titleType);
            signals.Add($"The title prefix says {titleType}.");
        }

        var labels = (linkedIssues?.References ?? [])
            .Where(r => r.Status == LinkedIssueStatus.Read && r.Issue is { IsPullRequest: false })
            .SelectMany(r => r.Issue!.Labels)
            .Select(NormaliseLabel)
            .ToList();
        foreach (var labelType in labels.Select(l => LabelTypes.GetValueOrDefault(l)).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            types.Add(labelType);
            signals.Add($"A linked issue label says {labelType}.");
        }

        if (FilesType(changedFiles) is { } filesType)
        {
            types.Add(filesType);
            signals.Add(FilesSentence(filesType));
        }

        var distinct = types.Distinct(StringComparer.Ordinal).ToList();
        var type = distinct.Count == 1 ? distinct[0] : ChangeTypeNames.NotSure;
        if (distinct.Count > 1)
            signals.Add("The signals disagree, so the type is not sure.");
        var severity = type == ChangeTypeNames.BugFix ? Severity(labels) : null;
        return new ChangeTypeSummary(type, severity, signals, aiOn ? ChangeTypeNames.AiNotBuilt : ChangeTypeNames.AiOff);
    }

    /// <summary>The type of a conventional-commit prefix of the title, or null when the title has none that this rule knows.</summary>
    internal static string? TitleType(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;
        try
        {
            var match = TitlePrefix.Match(title);
            return match.Success ? PrefixTypes.GetValueOrDefault(match.Groups[1].Value) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>Documentation, Tests or Build or CI when every changed file is of that kind; null otherwise or for no files.</summary>
    internal static string? FilesType(IReadOnlyList<string> changedFiles)
    {
        if (changedFiles.Count == 0)
            return null;
        if (changedFiles.All(f => ChangedFileClassifier.Classify(f) == ChangedFileKind.Documentation))
            return ChangeTypeNames.Documentation;
        if (changedFiles.All(ReviewEffortEstimator.IsTest))
            return ChangeTypeNames.Tests;
        if (changedFiles.All(IsCiFile))
            return ChangeTypeNames.BuildOrCi;
        return null;
    }

    private static bool IsCiFile(string path)
    {
        var p = path.Replace('\\', '/');
        return p.StartsWith(".github/workflows/", StringComparison.Ordinal) || p.StartsWith(".github/actions/", StringComparison.Ordinal)
            || ChangedFileClassifier.IsPipelineOrDependencyFile(p) && !p.EndsWith("package.json", StringComparison.OrdinalIgnoreCase) && !p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
    }

    private static string FilesSentence(string type) => type switch
    {
        ChangeTypeNames.Documentation => "Every changed file is documentation.",
        ChangeTypeNames.Tests => "Every changed file is a test.",
        _ => "Every changed file is a CI definition.",
    };

    /// <summary>A label in lower case with its separators as spaces: "Type: Bug" stays "type: bug", "feature-request" becomes "feature request".</summary>
    private static string NormaliseLabel(string label)
    {
        var lower = label.Trim().ToLowerInvariant().Replace('-', ' ').Replace('_', ' ');
        foreach (var prefix in new[] { "type: ", "type/", "kind/", "kind: " })
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
                return lower[prefix.Length..].Trim();
        }
        return lower;
    }

    /// <summary>The severity of the issue fixed from the labels: the one level they give, "not stated" when none gives one, "not sure" when they disagree.</summary>
    internal static string Severity(IReadOnlyList<string> labels)
    {
        var found = labels.Select(SeverityOf).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return found.Count switch
        {
            0 => ChangeTypeNames.NotStated,
            1 => found[0],
            _ => ChangeTypeNames.NotSure,
        };
    }

    private static string? SeverityOf(string label)
    {
        string rest;
        try
        {
            var prefix = LabelPrefix.Match(label);
            if (!prefix.Success && !Regex.IsMatch(label, @"^(p[0-4]|s[0-4]|sev[0-4])$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)))
                return null;
            rest = prefix.Success ? label[prefix.Length..].Trim() : label;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        return SeverityWords.FirstOrDefault(s => s.Words.Contains(rest, StringComparer.Ordinal)).Severity;
    }
}
