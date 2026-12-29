using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// Characterisation tests: the exact texts and order of the config notes that <see cref="PolicyLoader.GetBooleanWarnings"/> and
/// <see cref="PolicyLoader.LoadPrHygiene"/> give for a deliberately bad policy, so a change to how the loader is organised cannot change them.
/// </summary>
public class PolicyLoaderWarningSnapshotTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch (IOException) { }
        }
    }

    private string Policy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-warning-snapshot-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    // Every place that GetBooleanWarnings reads, each with its own wrong value, so the order of the notes shows the order of the reads.
    // gate.newFindingsOnly and plugins.Skipped hold a list, which is left to PolicyValidator and gives no note here.
    private const string BadBooleans = """
        gate:
          advisoryOnly: b01
          newFindingsOnly: [b02]
        secretScan:
          enabled: b03
        inlineSuppressions:
          enabled: b04
        dashboard:
          details: b05
        review:
          suggestions:
            enabled: b06
        ai:
          enabled: b07
          autofix:
            enabled: b08
        report:
          checkRuns:
            enabled: b09
          walkthrough:
            enabled: b10
        templates:
          issueForms:
            enabled: b11
        prHygiene:
          docstrings: { enabled: b12 }
          title: { enabled: b13 }
          linkedIssue: { enabled: b14, allowClosedCompleted: b15, requireClosingReference: b16 }
          scope: { enabled: b17, requireDeclared: b18 }
          overrides: { enabled: b19 }
        plugins:
          SecretScan: { enabled: b20, advisoryOnly: b21 }
          Skipped: [b22]
          Complexity: { advisoryOnly: b23 }
        prRisk:
          enabled: b24
          dimensions:
            analyzers:
              size: { enabled: b25 }
              churn: { enabled: b26 }
        """;

    [Fact]
    public void GetBooleanWarnings_ForABadPolicy_GivesTheseNotesInThisOrder()
    {
        var warnings = PolicyLoader.GetBooleanWarnings(Policy(BadBooleans));

        Assert.Equal(
        [
            "gate.advisoryOnly: 'b01' is not a boolean; using true",
            "secretScan.enabled: 'b03' is not a boolean; using true",
            "prRisk.enabled: 'b24' is not a boolean; using true",
            "inlineSuppressions.enabled: 'b04' is not a boolean; using false",
            "ai.enabled: 'b07' is not a boolean; using false",
            "dashboard.details: 'b05' is not a boolean; using true",
            "review.suggestions.enabled: 'b06' is not a boolean; using false",
            "ai.autofix.enabled: 'b08' is not a boolean; using false",
            "report.walkthrough.enabled: 'b10' is not a boolean; using true",
            "report.checkRuns.enabled: 'b09' is not a boolean; using false",
            "templates.issueForms.enabled: 'b11' is not a boolean; using false",
            "prHygiene.title.enabled: 'b13' is not a boolean; using false",
            "prHygiene.linkedIssue.enabled: 'b14' is not a boolean; using false",
            "prHygiene.scope.enabled: 'b17' is not a boolean; using false",
            "prHygiene.docstrings.enabled: 'b12' is not a boolean; using false",
            "prHygiene.linkedIssue.allowClosedCompleted: 'b15' is not a boolean; using false",
            "prHygiene.linkedIssue.requireClosingReference: 'b16' is not a boolean; using true",
            "prHygiene.scope.requireDeclared: 'b18' is not a boolean; using false",
            "prHygiene.overrides.enabled: 'b19' is not a boolean; using false",
            "plugins.SecretScan.enabled: 'b20' is not a boolean; using true",
            "plugins.SecretScan.advisoryOnly: 'b21' is not a boolean; using false",
            "plugins.Complexity.advisoryOnly: 'b23' is not a boolean; using false",
            "prRisk.dimensions.analyzers.size.enabled: 'b25' is not a boolean; using true",
            "prRisk.dimensions.analyzers.churn.enabled: 'b26' is not a boolean; using true",
        ], warnings);
    }

    [Fact]
    public void LoadPrHygiene_ForABadPolicy_GivesTheseNotesInThisOrder()
    {
        var requiredLines = string.Join("\n", new[] { "      - \"\"", $"      - \"{new string('x', 201)}\"" }
            .Concat(Enumerable.Range(1, 20).Select(i => $"      - \"Line {i}\"")));
        var patterns = string.Join("\n", new[] { "      - \"(\"" }.Concat(Enumerable.Range(1, 10).Select(i => $"      - \"ABC{i}-\\\\d+\"")));
        var yaml = $"""
            prHygiene:
              title:
                mode: warning
                minLength: lots
                pattern: "("
                severity: Huge
              description:
                mode: error
                minLength: -3
                requiredLines:
            {requiredLines}
                severity: Tiny
              linkedWorkItem:
                mode: warning
                patterns:
            {patterns}
                severity: Odd
              linkedIssue:
                mode: warning
                allowedRepositories: ["not a repo"]
                requiredLabel: "{new string('l', 101)}"
                severity: Rare
              scope:
                mode: warning
                heading: ""
                sources: [elsewhere]
                maxFiles: none
              docstrings:
                mode: warning
                minCoverage: 101
                excludePaths: "tests/**"
                severity: Odd
              overrides:
                enabled: true
                checks: [NotACheck]
                allowedUsers: ["not a login!"]
            """;

        var config = PolicyLoader.LoadPrHygiene(Policy(yaml));

        Assert.Equal(ExpectedHygieneNotes, config.Warnings);
    }

    private static readonly string[] ExpectedHygieneNotes =
    [
        "prHygiene.title.pattern: not a valid regular expression (InsufficientClosingParentheses); ignored",
        "prHygiene.title.minLength: 'lots' is not a whole number from 0 to 2000; using 10",
        "prHygiene.title.severity: 'Huge' is not Info, Minor, Major or Blocker; using Minor",
        "prHygiene.description.requiredLines[0]: empty; ignored",
        "prHygiene.description.requiredLines[1]: longer than 200 characters; ignored",
        "prHygiene.description.requiredLines: more than 20 lines; the lines from number 21 onward are ignored",
        "prHygiene.description.minLength: '-3' is not a whole number from 0 to 2000; using 20",
        "prHygiene.description.severity: 'Tiny' is not Info, Minor, Major or Blocker; using Minor",
        "prHygiene.linkedWorkItem.patterns[0]: not a valid regular expression (InsufficientClosingParentheses); ignored",
        "prHygiene.linkedWorkItem.patterns: more than 10 patterns; the patterns from number 11 onward are ignored",
        "prHygiene.linkedWorkItem.severity: 'Odd' is not Info, Minor, Major or Blocker; using Minor",
        "prHygiene.linkedIssue.allowedRepositories[0]: 'not a repo' is not of the form <org>/<repo>; ignored",
        "prHygiene.linkedIssue.requiredLabel: longer than 50 characters; ignored, so no label is checked",
        "prHygiene.linkedIssue.severity: 'Rare' is not Info, Minor, Major or Blocker; using Minor",
        "prHygiene.scope.heading: not a heading of 1 to 80 characters; using 'Scope'",
        "prHygiene.scope.sources: 'elsewhere' is not description or linkedIssue; ignored",
        "prHygiene.scope.sources: no usable source; using description and linkedIssue",
        "prHygiene.scope.maxFiles: 'none' is not a whole number from 1 to 100; using 10",
        "prHygiene.docstrings.minCoverage: '101' is not a whole number from 0 to 100; using 80",
        "prHygiene.docstrings.excludePaths: expected a list of globs; using the default",
        "prHygiene.docstrings.severity: 'Odd' is not Info, Minor, Major or Blocker; using Minor",
        "prHygiene.overrides.checks[0]: 'NotACheck' is not a pre-merge check id (title, description, linked-work-item, linked-issue, scope, docstrings); ignored",
        "prHygiene.overrides.allowedUsers[0]: 'not a login!' is not a GitHub login; ignored",
    ];
}
