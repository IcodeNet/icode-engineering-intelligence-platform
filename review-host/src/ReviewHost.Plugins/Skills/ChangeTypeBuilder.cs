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
/// Works out the change type of a pull request from three signals:
/// <list type="bullet">
/// <item><b>Title:</b> a type prefix such as <c>fix:</c>, <c>feat(api):</c> or <c>docs!:</c> (a conventional-commit prefix), or git's <c>Revert "…"</c>.</item>
/// <item><b>Linked issues:</b> the labels of the issues the pull request closes that the host read, such as <c>bug</c>, <c>type:feature</c> or <c>🐛 bug</c>.</item>
/// <item><b>Files:</b> a change of only documentation, only tests, or only CI definitions. It confirms the title and labels: it gives the type only when they give
/// none, and never makes the type "not sure".</item>
/// </list>
/// The type is the one the title and labels agree on (or the files type when they give none), or "not sure" when they disagree or nothing gives a type. For a
/// bug fix, the severity of the issue fixed comes from the linked issue labels (<see cref="Severity"/>); "not checked" when the lookup did not run.
/// </summary>
public static class ChangeTypeBuilder
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex TitlePrefix = new(@"^\s*([A-Za-z]+)(\([^)\r\n]{0,100}\))?!?\s*:", RegexOptions.CultureInvariant, MatchTimeout);

    // git's default title for a revert: Revert "<original title>".
    private static readonly Regex GitRevert = new(@"^\s*Revert\s+""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);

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

    private static readonly Regex LabelTypePrefix = new(@"^(type|kind)\s*[:/]\s*", RegexOptions.CultureInvariant, MatchTimeout);

    // The severity words, alone or after a severity or priority prefix ("critical", "severity: high", "priority/low").
    private static readonly Dictionary<string, string> SeverityWords = new(StringComparer.Ordinal)
    {
        ["critical"] = "Critical", ["blocker"] = "Critical", ["urgent"] = "Critical",
        ["high"] = "High", ["major"] = "High",
        ["medium"] = "Medium", ["moderate"] = "Medium", ["normal"] = "Medium",
        ["low"] = "Low", ["minor"] = "Low", ["trivial"] = "Low",
    };

    // A severity label: "sev1", "s2", "severity: 3", "severity/high", "high". A priority label: "p1", "priority: 1", "prio-low".
    private static readonly Regex SeverityLabel = new(@"^(?:(?:severity|sev|s)\s*[:/=\- ]?\s*([0-4])|(?:severity|sev)\s*[:/=\- ]\s*([a-z]+)|([a-z]+))$", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex PriorityLabel = new(@"^(?:priority|prio|p)\s*[:/=\- ]?\s*(?:([0-4])|([a-z]+))$", RegexOptions.CultureInvariant, MatchTimeout);

    // Severity numbers: 0 and 1 are the most severe (as in incident severity "sev1"). Priority numbers: 0 is the most urgent and 1 is high (as in "p1").
    private static readonly string[] SeverityNumbers = ["Critical", "Critical", "High", "Medium", "Low"];
    private static readonly string[] PriorityNumbers = ["Critical", "High", "Medium", "Low", "Low"];

    // CI definitions only: build pipelines, not deployment files (Helm charts, Kubernetes manifests, docker-compose) or package manifests.
    private static readonly string[] CiPrefixes = [".github/workflows/", ".github/actions/", ".circleci/", ".buildkite/", ".gitlab/ci/", ".azure-pipelines/"];
    private static readonly HashSet<string> CiFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitlab-ci.yml", "azure-pipelines.yml", "azure-pipelines.yaml", "Jenkinsfile", "bitbucket-pipelines.yml", ".travis.yml", "appveyor.yml", ".drone.yml"
    };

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
            signals.Add($"The title prefix says \"{titleType}\".");
        }

        var labels = ReadLabels(linkedIssues);
        foreach (var labelType in labels.Select(l => LabelTypes.GetValueOrDefault(l)).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            types.Add(labelType);
            signals.Add($"A linked issue label says \"{labelType}\".");
        }

        var distinct = types.Distinct(StringComparer.Ordinal).ToList();
        if (FilesType(changedFiles) is { } filesType)
        {
            signals.Add(FilesSentence(filesType));
            if (distinct.Count == 0)
                distinct.Add(filesType);
        }

        var type = distinct.Count == 1 ? distinct[0] : ChangeTypeNames.NotSure;
        if (distinct.Count > 1)
            signals.Add("The title and the labels disagree, so the type is not sure.");
        var severity = type != ChangeTypeNames.BugFix ? null : linkedIssues == null ? ChangeTypeNames.NotChecked : Severity(labels);
        return new ChangeTypeSummary(type, severity, signals, aiOn ? ChangeTypeNames.AiNotBuilt : ChangeTypeNames.AiOff);
    }

    // The normalised labels of the linked issues that the lookup read and that are not pull requests.
    private static List<string> ReadLabels(LinkedIssueLookup? linkedIssues) =>
        (linkedIssues?.References ?? [])
            .Where(r => r.Status == LinkedIssueStatus.Read && r.Issue is { IsPullRequest: false })
            .SelectMany(r => r.Issue!.Labels)
            .Select(NormaliseLabel)
            .Where(l => l.Length > 0)
            .ToList();

    /// <summary>The type of the title's prefix (<c>fix:</c>, <c>feat(api):</c>) or of git's <c>Revert "…"</c>, or null when the title has none that this rule knows.</summary>
    internal static string? TitleType(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;
        try
        {
            if (GitRevert.IsMatch(title))
                return ChangeTypeNames.Revert;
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

    /// <summary>True for a CI definition: a file under <c>.github/workflows/</c>, <c>.github/actions/</c> and the like, or a pipeline file such as <c>.gitlab-ci.yml</c>.</summary>
    internal static bool IsCiFile(string path)
    {
        var p = path.Replace('\\', '/');
        var name = p[(p.LastIndexOf('/') + 1)..];
        return CiPrefixes.Any(prefix => p.StartsWith(prefix, StringComparison.Ordinal)) || CiFileNames.Contains(name);
    }

    private static string FilesSentence(string type) => type switch
    {
        ChangeTypeNames.Documentation => "Every changed file is documentation.",
        ChangeTypeNames.Tests => "Every changed file is a test.",
        _ => "Every changed file is a CI definition.",
    };

    /// <summary>
    /// A label in lower case, with leading and trailing emoji or symbols taken off, <c>-</c> and <c>_</c> as spaces, and a <c>type:</c>, <c>type/</c>,
    /// <c>kind:</c> or <c>kind/</c> prefix taken off: "Type: Bug", "type:bug" and "🐛 bug" all become "bug".
    /// </summary>
    internal static string NormaliseLabel(string label)
    {
        var lower = label.ToLowerInvariant().Replace('-', ' ').Replace('_', ' ');
        var start = 0;
        while (start < lower.Length && !char.IsLetterOrDigit(lower[start]))
            start++;
        var end = lower.Length;
        while (end > start && !char.IsLetterOrDigit(lower[end - 1]))
            end--;
        var trimmed = lower[start..end];
        try
        {
            var prefix = LabelTypePrefix.Match(trimmed);
            return prefix.Success ? trimmed[prefix.Length..] : trimmed;
        }
        catch (RegexMatchTimeoutException)
        {
            return trimmed;
        }
    }

    /// <summary>
    /// The severity of the issue fixed from the labels. Severity labels (<c>sev1</c>, <c>severity: high</c> or a bare <c>critical</c>) decide; priority labels
    /// (<c>p1</c>, <c>priority: 1</c>) decide only when no severity label is present. One level gives it, none gives "not stated", and levels that disagree
    /// give "not sure".
    /// </summary>
    internal static string Severity(IReadOnlyList<string> labels)
    {
        var severities = labels.Select(SeverityOf).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var found = severities.Count > 0 ? severities : labels.Select(PriorityOf).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return found.Count switch
        {
            0 => ChangeTypeNames.NotStated,
            1 => found[0],
            _ => ChangeTypeNames.NotSure,
        };
    }

    /// <summary>The level of a severity label: a number on the severity scale or a severity word; null for any other label.</summary>
    internal static string? SeverityOf(string label)
    {
        var match = SafeMatch(SeverityLabel, label);
        if (match == null)
            return null;
        if (match.Groups[1].Success)
            return SeverityNumbers[match.Groups[1].Value[0] - '0'];
        var word = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
        return SeverityWords.GetValueOrDefault(word);
    }

    /// <summary>The level of a priority label: a number on the priority scale or a severity word; null for any other label.</summary>
    internal static string? PriorityOf(string label)
    {
        var match = SafeMatch(PriorityLabel, label);
        if (match == null)
            return null;
        return match.Groups[1].Success ? PriorityNumbers[match.Groups[1].Value[0] - '0'] : SeverityWords.GetValueOrDefault(match.Groups[2].Value);
    }

    private static Match? SafeMatch(Regex regex, string text)
    {
        try
        {
            var match = regex.Match(text);
            return match.Success ? match : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
