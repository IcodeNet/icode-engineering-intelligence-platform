using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The change type (<see cref="ChangeTypeBuilder"/>, <see cref="ChangeTypeMarkdown"/>): the title prefix, linked issue labels and changed files as signals,
/// agreement and disagreement, the severity of the issue fixed, the AI reading, the section of report.md and the policy key <c>report.changeType.enabled</c>.
/// </summary>
public class ChangeTypeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-change-type-{Guid.NewGuid():N}");

    public ChangeTypeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static readonly string[] SourceFiles = ["src/acme-orders-web/pricing.ts"];

    private static LinkedIssueLookup Issues(params string[][] labelSets) => new()
    {
        References = labelSets
            .Select((labels, i) => new LinkedIssueCheck($"#{i + 1}", true, LinkedIssueStatus.Read, new LinkedIssueFacts(true, null, false, labels)))
            .ToList()
    };

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, $"policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Theory]
    [InlineData("fix: round totals", ChangeTypeNames.BugFix)]
    [InlineData("feat(api): export orders", ChangeTypeNames.Feature)]
    [InlineData("docs!: rewrite the guide", ChangeTypeNames.Documentation)]
    [InlineData("Perf: cache prices", ChangeTypeNames.Performance)]
    [InlineData("revert: undo the cache", ChangeTypeNames.Revert)]
    public void TitlePrefix_GivesTheType(string title, string expected)
    {
        var change = ChangeTypeBuilder.Build(title, null, SourceFiles, aiOn: false);

        Assert.Equal(expected, change.Type);
        Assert.Equal($"The title prefix says \"{expected}\".", Assert.Single(change.Signals));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Round the order totals")]
    [InlineData("wip: half done")]
    public void NoSignal_IsNotSure(string? title)
    {
        var change = ChangeTypeBuilder.Build(title, null, SourceFiles, aiOn: false);

        Assert.Equal(ChangeTypeNames.NotSure, change.Type);
        Assert.Null(change.Severity);
        Assert.Empty(change.Signals);
    }

    [Fact]
    public void LinkedIssueLabel_GivesTheType_AfterATypePrefixAndSeparators()
    {
        var change = ChangeTypeBuilder.Build("Export orders", Issues(["Type: Feature-Request"]), SourceFiles, aiOn: false);

        Assert.Equal(ChangeTypeNames.Feature, change.Type);
        Assert.Equal("A linked issue label says \"Feature\".", Assert.Single(change.Signals));
    }

    [Fact]
    public void LabelsOfAnUnreadIssueOrAPullRequest_AreNotRead()
    {
        var lookup = new LinkedIssueLookup
        {
            References =
            [
                new LinkedIssueCheck("#1", true, LinkedIssueStatus.NotFound, null),
                new LinkedIssueCheck("#2", true, LinkedIssueStatus.Read, new LinkedIssueFacts(true, null, true, ["bug"])),
            ]
        };

        Assert.Equal(ChangeTypeNames.NotSure, ChangeTypeBuilder.Build("Round totals", lookup, SourceFiles, aiOn: false).Type);
    }

    [Theory]
    [InlineData(new[] { "docs/guide.md", "README.md" }, ChangeTypeNames.Documentation, "Every changed file is documentation.")]
    [InlineData(new[] { "tests/pricing.test.ts" }, ChangeTypeNames.Tests, "Every changed file is a test.")]
    [InlineData(new[] { ".github/workflows/build.yml" }, ChangeTypeNames.BuildOrCi, "Every changed file is a CI definition.")]
    public void FilesOfOneKind_GiveTheType(string[] files, string expected, string sentence)
    {
        var change = ChangeTypeBuilder.Build(null, null, files, aiOn: false);

        Assert.Equal(expected, change.Type);
        Assert.Equal(sentence, Assert.Single(change.Signals));
    }

    [Fact]
    public void MixedFiles_GiveNoFilesSignal()
    {
        Assert.Null(ChangeTypeBuilder.FilesType(["docs/guide.md", "src/acme-orders-web/pricing.ts"]));
        Assert.Null(ChangeTypeBuilder.FilesType([]));
    }

    [Fact]
    public void SignalsThatAgree_GiveTheType()
    {
        var change = ChangeTypeBuilder.Build("fix: round totals", Issues(["bug"]), SourceFiles, aiOn: false);

        Assert.Equal(ChangeTypeNames.BugFix, change.Type);
        Assert.Equal(["The title prefix says \"Bug fix\".", "A linked issue label says \"Bug fix\"."], change.Signals);
    }

    [Fact]
    public void SignalsThatDisagree_AreNotSure_AndSayWhy()
    {
        var change = ChangeTypeBuilder.Build("feat: export orders", Issues(["bug"]), SourceFiles, aiOn: false);

        Assert.Equal(ChangeTypeNames.NotSure, change.Type);
        Assert.Null(change.Severity);
        Assert.Equal("The title and the labels disagree, so the type is not sure.", change.Signals[^1]);
    }

    [Theory]
    [InlineData("severity: high", "High")]
    [InlineData("Severity/Critical", "Critical")]
    [InlineData("sev1", "Critical")]
    [InlineData("S1", "Critical")]
    [InlineData("severity: 1", "Critical")]
    [InlineData("sev-2", "High")]
    [InlineData("critical", "Critical")]
    [InlineData("high", "High")]
    [InlineData("P2", "Medium")]
    [InlineData("priority-low", "Low")]
    [InlineData("p1", "High")]
    [InlineData("priority: 1", "High")]
    [InlineData("p0", "Critical")]
    public void BugFix_ReadsTheSeverityFromTheLabels(string label, string expected)
    {
        var change = ChangeTypeBuilder.Build("fix: round totals", Issues(["bug", label]), SourceFiles, aiOn: false);

        Assert.Equal(expected, change.Severity);
    }

    [Fact]
    public void BugFix_WithNoSeverityLabel_IsNotStated_AndLabelsThatDisagree_AreNotSure()
    {
        Assert.Equal(ChangeTypeNames.NotStated, ChangeTypeBuilder.Build("fix: round totals", Issues(["bug"]), SourceFiles, aiOn: false).Severity);
        Assert.Equal(ChangeTypeNames.NotSure, ChangeTypeBuilder.Build("fix: round totals", Issues(["severity: high"], ["severity: low"]), SourceFiles, aiOn: false).Severity);
    }

    [Fact]
    public void PriorityOne_AndP1_AreTheSameLevel_AndASeverityLabelWinsOverAPriorityLabel()
    {
        Assert.Equal(ChangeTypeBuilder.PriorityOf("p1"), ChangeTypeBuilder.PriorityOf(ChangeTypeBuilder.NormaliseLabel("priority: 1")));
        Assert.Equal("High", ChangeTypeBuilder.Severity(["p1"]));
        Assert.Equal("High", ChangeTypeBuilder.Severity(["priority: 1"]));
        Assert.Equal("Critical", ChangeTypeBuilder.Severity(["sev1", "p3"]));
        Assert.Equal(ChangeTypeNames.NotSure, ChangeTypeBuilder.Severity(["p1", "p3"]));
        Assert.Null(ChangeTypeBuilder.SeverityOf("bug"));
        Assert.Null(ChangeTypeBuilder.PriorityOf("perf"));
    }

    [Fact]
    public void BugFix_WhenTheLinkedIssueLookupDidNotRun_IsNotChecked()
    {
        Assert.Equal(ChangeTypeNames.NotChecked, ChangeTypeBuilder.Build("fix: round totals", null, SourceFiles, aiOn: false).Severity);
    }

    [Theory]
    [InlineData("fix(docs): typo in the guide", new[] { "README.md" }, ChangeTypeNames.BugFix)]
    [InlineData("chore(ci): bump the runner", new[] { ".github/workflows/build.yml" }, ChangeTypeNames.Chore)]
    [InlineData("docs: rewrite the guide", new[] { "docs/guide.md" }, ChangeTypeNames.Documentation)]
    public void AFilesOnlySignal_ConfirmsTheTitle_AndNeverMakesItNotSure(string title, string[] files, string expected)
    {
        var change = ChangeTypeBuilder.Build(title, null, files, aiOn: false);

        Assert.Equal(expected, change.Type);
        Assert.Equal(2, change.Signals.Count);
    }

    [Theory]
    [InlineData("charts/orders/values.yaml")]
    [InlineData("k8s/deployment.yaml")]
    [InlineData("deploy/orders.yml")]
    [InlineData("docker-compose.yml")]
    [InlineData("package.json")]
    [InlineData("src/acme-orders-web/acme-orders-web.csproj")]
    public void DeploymentAndPackageFiles_AreNotCi(string path)
    {
        Assert.False(ChangeTypeBuilder.IsCiFile(path));
        Assert.NotEqual(ChangeTypeNames.BuildOrCi, ChangeTypeBuilder.Build(null, null, [path], aiOn: false).Type);
    }

    [Theory]
    [InlineData(".github/workflows/build.yml")]
    [InlineData(".github/actions/setup/action.yml")]
    [InlineData(".gitlab-ci.yml")]
    [InlineData("azure-pipelines.yml")]
    [InlineData("Jenkinsfile")]
    [InlineData(".circleci/config.yml")]
    public void PipelineFiles_AreCi(string path) => Assert.True(ChangeTypeBuilder.IsCiFile(path));

    [Fact]
    public void APackageJsonOnlyChange_IsNotBuildOrCi_AndGivesNoFilesSentence()
    {
        var change = ChangeTypeBuilder.Build(null, null, ["package.json"], aiOn: false);
        Assert.Equal(ChangeTypeNames.NotSure, change.Type);
        Assert.DoesNotContain("Every changed file is a CI definition.", change.Signals);
    }

    [Theory]
    [InlineData("Revert \"feat: export orders\"")]
    [InlineData("revert: undo the export")]
    public void ARevertTitle_IsRevert(string title) => Assert.Equal(ChangeTypeNames.Revert, ChangeTypeBuilder.TitleType(title));

    [Theory]
    [InlineData("type:bug", "bug")]
    [InlineData("Type: Bug", "bug")]
    [InlineData("kind/feature", "feature")]
    [InlineData("🐛 bug", "bug")]
    [InlineData("✨ Feature-Request", "feature request")]
    [InlineData(":bug:", "bug")]
    public void Labels_AreNormalised(string label, string expected) => Assert.Equal(expected, ChangeTypeBuilder.NormaliseLabel(label));

    [Fact]
    public void AnEmojiLabel_GivesItsType()
    {
        Assert.Equal(ChangeTypeNames.BugFix, ChangeTypeBuilder.Build("Round totals", Issues(["🐛 bug", "type:bug"]), SourceFiles, aiOn: false).Type);
    }

    [Fact]
    public void ASeverityLabel_DoesNotApplyToAnotherType()
    {
        Assert.Null(ChangeTypeBuilder.Build("feat: export orders", Issues(["severity: high"]), SourceFiles, aiOn: false).Severity);
    }

    [Fact]
    public void AiReading_IsNotChecked_WithAiOffOrOn()
    {
        Assert.Equal(ChangeTypeNames.AiOff, ChangeTypeBuilder.Build("fix: x", null, SourceFiles, aiOn: false).AiReading);
        Assert.Equal(ChangeTypeNames.AiNotBuilt, ChangeTypeBuilder.Build("fix: x", null, SourceFiles, aiOn: true).AiReading);
        Assert.Contains("not checked", ChangeTypeNames.AiNotBuilt, StringComparison.Ordinal);
    }

    [Fact]
    public void Section_IsFoldedBetweenItsMarkers_WithTheLineSignalsAndAiReading()
    {
        var lines = new List<string>();
        ChangeTypeMarkdown.AppendSection(lines, ChangeTypeBuilder.Build("fix: round totals", Issues(["bug", "severity: high"]), SourceFiles, aiOn: false));

        Assert.Equal(ChangeTypeMarkdown.StartMarker, lines[0]);
        Assert.Equal("<summary><strong>Change type: Bug fix</strong> · severity of the issue fixed: High</summary>", lines[2]);
        Assert.Contains("- A linked issue label says \"Bug fix\".", lines);
        Assert.Contains(ChangeTypeNames.AiOff, lines);
        Assert.Equal(ChangeTypeMarkdown.EndMarker, lines[^2]);
        Assert.Equal("", lines[^1]);
    }

    [Fact]
    public void Section_WithNoSignal_SaysSo_AndNullWritesNothing()
    {
        var lines = new List<string>();
        ChangeTypeMarkdown.AppendSection(lines, ChangeTypeBuilder.Build("Round totals", null, SourceFiles, aiOn: false));
        Assert.Contains(lines, l => l.StartsWith("- No signal:", StringComparison.Ordinal));
        Assert.Equal("<strong>Change type: not sure</strong>", ChangeTypeMarkdown.Line(ChangeTypeBuilder.Build("Round totals", null, SourceFiles, aiOn: false)));

        var none = new List<string>();
        ChangeTypeMarkdown.AppendSection(none, null);
        Assert.Empty(none);
    }

    [Fact]
    public void ReportMd_CarriesTheSection_AfterTheMergeRiskAndBeforeThePreMergeChecks()
    {
        var change = ChangeTypeBuilder.Build("docs: fix a typo", null, ["docs/guide.md"], aiOn: false);
        ArtifactWriter.Write(_dir, [], changeType: change);
        var report = File.ReadAllText(Path.Combine(_dir, "report.md"));

        Assert.Contains("<summary><strong>Change type: Documentation</strong></summary>", report, StringComparison.Ordinal);
        Assert.True(report.IndexOf(ChangeTypeMarkdown.StartMarker, StringComparison.Ordinal) < report.IndexOf("No findings.", StringComparison.Ordinal));

        ArtifactWriter.Write(_dir, []);
        Assert.DoesNotContain(ChangeTypeMarkdown.StartMarker, File.ReadAllText(Path.Combine(_dir, "report.md")), StringComparison.Ordinal);
    }

    [Fact]
    public void PolicyKey_IsOnByDefault_AndOffOnlyForAFalseSpelling()
    {
        Assert.True(PolicyLoader.LoadReportChangeType(Path.Combine(_dir, "missing.yml")).Enabled);
        Assert.True(PolicyLoader.LoadReportChangeType("").Enabled);
        Assert.True(PolicyLoader.LoadReportChangeType(Write("gate:\n  failThreshold: Major\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportChangeType(Write("report:\n  changeType: {}\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportChangeType(Write("report:\n  changeType:\n    enabled: false\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportChangeType(Write("report:\n  changeType:\n    enabled: off\n")).Enabled);
    }

    [Fact]
    public void PolicyKey_WithAnUnrecognisedValue_KeepsTheDefault_WithAWarning()
    {
        var path = Write("report:\n  changeType:\n    enabled: maybe\n");

        Assert.True(PolicyLoader.LoadReportChangeType(path).Enabled);
        Assert.Equal("report.changeType.enabled: 'maybe' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
        Assert.Empty(PolicyValidator.Validate(Write("report:\n  changeType:\n    enabled: false\n")));
    }
}
