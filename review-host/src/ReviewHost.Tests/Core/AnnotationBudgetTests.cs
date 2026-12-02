using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>The annotation budget: which findings reach results.sarif (Code Scanning), the policy key that sets it, and the note in report.md.</summary>
public class AnnotationBudgetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-annotation-budget-{Guid.NewGuid():N}");

    public AnnotationBudgetTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static Finding Make(string id, Severity severity, string file = "src/app.ts", string rule = "TestRule") => new()
    {
        Id = id, Severity = severity, Rule = rule, Message = $"Message {id}", File = file, Category = "Test"
    };

    /// <summary>One finding of each severity at a file, and a Minor PR level signal that has no file.</summary>
    private static Finding[] MixedFindings() => new[]
    {
        Make("B", Severity.Blocker, rule: "SecretScan"),
        Make("M", Severity.Major, rule: "ArchitectureBoundary"),
        Make("m", Severity.Minor, rule: "TestExpectation"),
        Make("I", Severity.Info, rule: "Custom-todo"),
        Make("R", Severity.Minor, file: "", rule: "PrRisk")
    };

    private string WritePolicy(string yaml)
    {
        var path = Path.Combine(_dir, $"policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    private JsonElement WriteArtefacts(IReadOnlyList<Finding> findings, out string report, out JsonDocument keepAlive, Severity? minSeverity = null)
    {
        var outDir = Path.Combine(_dir, "out-" + Guid.NewGuid().ToString("N"));
        if (minSeverity.HasValue)
            ArtifactWriter.Write(outDir, findings, minAnnotationSeverity: minSeverity.Value);
        else
            ArtifactWriter.Write(outDir, findings);
        report = File.ReadAllText(Path.Combine(outDir, "report.md"));
        keepAlive = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "results.sarif")));
        return keepAlive.RootElement.GetProperty("runs")[0];
    }

    // --- The filter ---

    [Fact]
    public void TheDefault_IsMinor()
    {
        Assert.Equal(Severity.Minor, AnnotationBudget.DefaultMinSeverity);
        Assert.Equal(Severity.Minor, new ReportAnnotationsConfig().MinSeverity);
    }

    [Theory]
    [InlineData(Severity.Info, Severity.Info, true)]
    [InlineData(Severity.Info, Severity.Minor, false)]
    [InlineData(Severity.Minor, Severity.Minor, true)]
    [InlineData(Severity.Minor, Severity.Major, false)]
    [InlineData(Severity.Major, Severity.Major, true)]
    [InlineData(Severity.Major, Severity.Blocker, false)]
    [InlineData(Severity.Blocker, Severity.Blocker, true)]
    [InlineData(Severity.Blocker, Severity.Info, true)]
    public void IsAnnotated_SeverityAtOrAboveTheMinimum(Severity severity, Severity minimum, bool expected)
    {
        Assert.Equal(expected, AnnotationBudget.IsAnnotated(Make("x", severity), minimum));
    }

    [Theory]
    [InlineData(Severity.Info)]
    [InlineData(Severity.Minor)]
    [InlineData(Severity.Major)]
    [InlineData(Severity.Blocker)]
    public void IsAnnotated_AFindingWithoutAFile_IsNeverAnnotated(Severity minimum)
    {
        foreach (var severity in Enum.GetValues<Severity>())
            Assert.False(AnnotationBudget.IsAnnotated(Make("x", severity, file: ""), minimum), $"{severity} at {minimum}");
    }

    [Fact]
    public void Select_KeepsTheOrder_AndCountsWhatIsHeldBack()
    {
        var selection = AnnotationBudget.Select(MixedFindings(), Severity.Minor);

        Assert.Equal(new[] { "B", "M", "m" }, selection.Annotated.Select(f => f.Id).ToArray());
        Assert.Equal(2, selection.HeldBack);
        Assert.Equal(Severity.Minor, selection.MinSeverity);
    }

    [Fact]
    public void Select_InfoKeepsEveryFindingThatNamesAFile()
    {
        var selection = AnnotationBudget.Select(MixedFindings(), Severity.Info);

        Assert.Equal(new[] { "B", "M", "m", "I" }, selection.Annotated.Select(f => f.Id).ToArray());
        Assert.Equal(1, selection.HeldBack);
    }

    [Fact]
    public void Select_NoFindings_HoldsNothingBack()
    {
        var selection = AnnotationBudget.Select(Array.Empty<Finding>(), Severity.Minor);

        Assert.Empty(selection.Annotated);
        Assert.Equal(0, selection.HeldBack);
    }

    // --- results.sarif, findings.json and report.md ---

    [Fact]
    public void ArtifactWriter_Default_LeavesInfoAndPrLevelSignalsOutOfSarif()
    {
        var findings = MixedFindings();
        var run = WriteArtefacts(findings, out _, out var doc);
        using (doc)
        {
            var results = run.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("ruleId").GetString()!).ToArray();
            Assert.Equal(new[] { "SecretScan", "ArchitectureBoundary", "TestExpectation" }, results);

            var budget = run.GetProperty("properties").GetProperty("eip/annotationBudget");
            Assert.Equal("Minor", budget.GetProperty("minSeverity").GetString());
            Assert.Equal(2, budget.GetProperty("heldBack").GetInt32());
        }
    }

    [Fact]
    public void ArtifactWriter_SarifRules_ListOnlyTheRulesOfTheAnnotatedFindings()
    {
        var run = WriteArtefacts(MixedFindings(), out _, out var doc);
        using (doc)
        {
            var rules = run.GetProperty("tool").GetProperty("driver").GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("id").GetString()!).ToArray();
            Assert.Equal(new[] { "SecretScan", "ArchitectureBoundary", "TestExpectation" }, rules);
        }
    }

    [Theory]
    [InlineData(Severity.Info, 4, 1)]
    [InlineData(Severity.Minor, 3, 2)]
    [InlineData(Severity.Major, 2, 3)]
    [InlineData(Severity.Blocker, 1, 4)]
    public void ArtifactWriter_MinSeverity_SetsTheSarifResults(Severity minimum, int resultCount, int heldBack)
    {
        var run = WriteArtefacts(MixedFindings(), out _, out var doc, minimum);
        using (doc)
        {
            Assert.Equal(resultCount, run.GetProperty("results").GetArrayLength());
            var budget = run.GetProperty("properties").GetProperty("eip/annotationBudget");
            Assert.Equal(minimum.ToString(), budget.GetProperty("minSeverity").GetString());
            Assert.Equal(heldBack, budget.GetProperty("heldBack").GetInt32());
        }
    }

    [Fact]
    public void ArtifactWriter_HeldBackFindings_StayInFindingsJsonAndReportMd()
    {
        var outDir = Path.Combine(_dir, "out-all");
        var findings = MixedFindings();
        ArtifactWriter.Write(outDir, findings);

        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "findings.json")));
        var ids = json.RootElement.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("Id").GetString()!).ToArray();
        Assert.Equal(new[] { "B", "M", "m", "I", "R" }, ids);

        var report = File.ReadAllText(Path.Combine(outDir, "report.md"));
        Assert.Contains("**Findings count:** 5", report);
        Assert.Contains("Custom-todo", report);
        Assert.Contains("PrRisk", report);
    }

    [Fact]
    public void Report_SaysHowManyFindingsAreInTheReportOnly()
    {
        WriteArtefacts(MixedFindings(), out var report, out var doc);
        using (doc)
        {
            Assert.Contains("2 lower-severity findings are in this report only", report);
            Assert.Contains("`report.annotations.minSeverity`", report);
            Assert.True(report.IndexOf("in this report only", StringComparison.Ordinal) < report.IndexOf("Findings (", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Report_OneHeldBackFinding_UsesTheSingular()
    {
        WriteArtefacts(new[] { Make("M", Severity.Major), Make("I", Severity.Info) }, out var report, out var doc);
        using (doc)
            Assert.Contains("1 lower-severity finding is in this report only", report);
    }

    [Fact]
    public void Report_NothingHeldBack_HasNoNote()
    {
        WriteArtefacts(new[] { Make("M", Severity.Major), Make("m", Severity.Minor) }, out var report, out var doc);
        using (doc)
            Assert.DoesNotContain("in this report only", report);

        WriteArtefacts(Array.Empty<Finding>(), out var empty, out var emptyDoc);
        using (emptyDoc)
            Assert.DoesNotContain("in this report only", empty);
    }

    [Fact]
    public void Report_InfoMinimum_CountsOnlyTheFindingsWithoutAFile()
    {
        WriteArtefacts(MixedFindings(), out var report, out var doc, Severity.Info);
        using (doc)
            Assert.Contains("1 lower-severity finding is in this report only", report);
    }

    [Fact]
    public void SarifWriter_WithoutABudget_WritesEveryFinding_AndNoRunProperties()
    {
        var path = Path.Combine(_dir, "direct.sarif");
        SarifWriter.Write(path, MixedFindings(), "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var run = doc.RootElement.GetProperty("runs")[0];
        Assert.Equal(5, run.GetProperty("results").GetArrayLength());
        Assert.False(run.TryGetProperty("properties", out _));
    }

    [Fact]
    public void ArtifactWriter_AllFindingsAnnotated_RecordsZeroHeldBack()
    {
        var run = WriteArtefacts(new[] { Make("M", Severity.Major) }, out _, out var doc);
        using (doc)
            Assert.Equal(0, run.GetProperty("properties").GetProperty("eip/annotationBudget").GetProperty("heldBack").GetInt32());
    }

    // --- The policy key ---

    [Fact]
    public void Loader_MissingFileSectionOrKey_UsesMinor()
    {
        Assert.Equal(Severity.Minor, PolicyLoader.LoadReportAnnotations(Path.Combine(_dir, "missing.yml")).MinSeverity);
        Assert.Equal(Severity.Minor, PolicyLoader.LoadReportAnnotations(WritePolicy("gate:\n  failThreshold: Major\n")).MinSeverity);
        Assert.Equal(Severity.Minor, PolicyLoader.LoadReportAnnotations(WritePolicy("report: {}\n")).MinSeverity);
        Assert.Equal(Severity.Minor, PolicyLoader.LoadReportAnnotations(WritePolicy("report:\n  annotations: {}\n")).MinSeverity);

        var none = PolicyLoader.LoadReportAnnotations(WritePolicy("report:\n  annotations: {}\n"));
        Assert.Empty(none.Warnings);
    }

    [Theory]
    [InlineData("Info", Severity.Info)]
    [InlineData("Minor", Severity.Minor)]
    [InlineData("Major", Severity.Major)]
    [InlineData("Blocker", Severity.Blocker)]
    [InlineData("info", Severity.Info)]
    [InlineData("MAJOR", Severity.Major)]
    [InlineData("'  blocker '", Severity.Blocker)]
    public void Loader_ReadsTheSeverityNameInAnyCase(string value, Severity expected)
    {
        var config = PolicyLoader.LoadReportAnnotations(WritePolicy($"report:\n  annotations:\n    minSeverity: {value}\n"));

        Assert.Equal(expected, config.MinSeverity);
        Assert.Empty(config.Warnings);
    }

    [Theory]
    [InlineData("Critical")]
    [InlineData("2")]
    [InlineData("'-1'")]
    [InlineData("'Major,Blocker'")]
    [InlineData("''")]
    public void Loader_ARejectedValue_UsesMinor_AndWarns(string value)
    {
        var config = PolicyLoader.LoadReportAnnotations(WritePolicy($"report:\n  annotations:\n    minSeverity: {value}\n"));

        Assert.Equal(Severity.Minor, config.MinSeverity);
        var warning = Assert.Single(config.Warnings);
        Assert.StartsWith("report.annotations.minSeverity: '", warning);
        Assert.EndsWith("is not Info, Minor, Major or Blocker; using Minor", warning);
    }

    [Fact]
    public void Loader_AWarningNamesTheValue()
    {
        var config = PolicyLoader.LoadReportAnnotations(WritePolicy("report:\n  annotations:\n    minSeverity: Critical\n"));

        Assert.Equal("report.annotations.minSeverity: 'Critical' is not Info, Minor, Major or Blocker; using Minor", Assert.Single(config.Warnings));
    }

    [Fact]
    public void Loader_AWrongShape_UsesMinor_AndLeavesTheReportToTheValidator()
    {
        Assert.Equal(Severity.Minor, PolicyLoader.LoadReportAnnotations(WritePolicy("report:\n  annotations: Info\n")).MinSeverity);
        Assert.Equal(Severity.Minor, PolicyLoader.LoadReportAnnotations(WritePolicy("report:\n  annotations:\n    minSeverity: [Info]\n")).MinSeverity);
        Assert.Empty(PolicyLoader.LoadReportAnnotations(WritePolicy("report:\n  annotations:\n    minSeverity: [Info]\n")).Warnings);
    }

    [Fact]
    public void Validator_AcceptsTheKey_AndReportsUnknownKeysAndWrongShapes()
    {
        Assert.Empty(PolicyValidator.Validate(WritePolicy("report:\n  annotations:\n    minSeverity: Info\n")));
        Assert.Equal("report.annotations.minSeveritty: unknown key; ignored", Assert.Single(PolicyValidator.Validate(WritePolicy("report:\n  annotations:\n    minSeveritty: Info\n"))));
        Assert.Equal("report.annotations: expected a map, found a single value; using the default", Assert.Single(PolicyValidator.Validate(WritePolicy("report:\n  annotations: Info\n"))));
        Assert.Equal("report.annotation: unknown key; ignored", Assert.Single(PolicyValidator.Validate(WritePolicy("report:\n  annotation:\n    minSeverity: Info\n"))));
    }

    [Fact]
    public void ReportIsAPolicySection_ThatTheOverlayReplacesAsAWhole()
    {
        Assert.Contains("report", PolicySchema.SectionNames);

        var basePath = WritePolicy("report:\n  annotations:\n    minSeverity: Major\n");
        var repoPath = WritePolicy("report:\n  annotations:\n    minSeverity: Info\n");
        var effective = PolicyLoader.GetEffectivePolicyPath(basePath, repoPath, true, null);
        Assert.Equal(Severity.Info, PolicyLoader.LoadReportAnnotations(effective).MinSeverity);

        var withoutSection = PolicyLoader.GetEffectivePolicyPath(basePath, WritePolicy("gate:\n  failThreshold: Major\n"), true, null);
        Assert.Equal(Severity.Major, PolicyLoader.LoadReportAnnotations(withoutSection).MinSeverity);
    }

    [Fact]
    public void TheSchemaFile_ListsTheSeverityNamesAsTheEnum()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "policy", "policy.schema.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var minSeverity = doc.RootElement.GetProperty("properties").GetProperty("report").GetProperty("properties")
            .GetProperty("annotations").GetProperty("properties").GetProperty("minSeverity");

        Assert.Equal("string", minSeverity.GetProperty("type").GetString());
        Assert.Equal(Enum.GetNames<Severity>(), minSeverity.GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    [Fact]
    public void TheBasePolicy_SetsNoAnnotationBudget_SoTheCodeDefaultApplies()
    {
        var basePolicy = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");

        Assert.Equal(Severity.Minor, PolicyLoader.LoadReportAnnotations(basePolicy).MinSeverity);
        Assert.Empty(PolicyLoader.LoadReportAnnotations(basePolicy).Warnings);
    }
}
