using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>Tests for <c>dashboard-record.json</c> (<see cref="DashboardRecordWriter"/>) and the <c>dashboard.details</c> policy key.</summary>
public class DashboardRecordWriterTests : IDisposable
{
    private static readonly DateTime RunTime = new(2030, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-dashboard-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static Finding F(string id, Severity severity, string rule, string file, int? line, string plugin, string category = "Quality",
        string status = FindingStatus.New, bool suppressed = false, string? source = null, bool secret = false, string message = "A synthetic message.") => new()
    {
        Id = id, Severity = severity, Rule = rule, Message = message, File = file, Category = category, Line = line,
        FingerprintV2 = $"{id}-v2", Status = status, IsSuppressed = suppressed, SuppressionSource = source, SourcePlugin = plugin, IsSecret = secret
    };

    private static List<Finding> SyntheticRun() =>
    [
        F("Arch-1", Severity.Major, "ArchitectureBoundary", "src/ui/OrderForm.tsx", 12, "ArchitectureBoundary", "Architecture"),
        F("SecretScan-1", Severity.Blocker, "SecretScan", "src/config.ts", 3, "SecretScan", "Security", message: "Possible key ***"),
        F("SarifIngest-gitleaks.generic-api-key", Severity.Major, "gitleaks.generic-api-key", "src/settings.ts", 9, "SarifIngest", "Ingest", secret: true),
        F("Custom-no-console-log", Severity.Minor, "Custom-no-console-log", "src/server/debug.ts", 4, "CustomRules", "Custom", status: FindingStatus.Existing),
        F("Custom-no-console-log-2", Severity.Minor, "Custom-no-console-log", "src/server/debug.ts", 8, "CustomRules", "Custom", suppressed: true, source: "inline"),
        F("Custom-no-todo", Severity.Info, "Custom-no-todo", "src/orders.ts", 1, "CustomRules", "Custom", status: FindingStatus.Existing, suppressed: true, source: "decision"),
        new Finding { Id = "EIP-Config-1", Severity = Severity.Info, Rule = "EIP-Config", Message = "A configuration note.", File = "", Category = "Configuration" }
    ];

    private static ArtifactMetadata Metadata() => new()
    {
        RunId = "1001", Repository = "acme-co/acme-orders-web", PullRequestNumber = 42, Timestamp = RunTime,
        HeadSha = "0000000000000000000000000000000000000002", Branch = "feature/address-form",
        Stamp = new RunStamp(new PolicyStamp("aa11", "base"), new EipStamp("1.2.0+abc123", "abc123"))
    };

    private static DashboardRecord Build(IReadOnlyList<Finding> findings, bool details = true, bool advisory = false, bool gatePassed = false) =>
        DashboardRecordWriter.Build(RunSummaryWriter.Build(findings, Metadata(), gatePassed), findings, advisory, details, baseRef: "main", runAttempt: "2", eventName: "pull_request");

    private JsonDocument WriteAndRead(DashboardRecord record)
    {
        DashboardRecordWriter.Write(_root, record);
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, DashboardRecordWriter.FileName)));
    }

    private static MiniJsonSchema Schema() =>
        new(JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", "dashboard-record.schema.json"))).RootElement.Clone());

    [Fact]
    public void Record_CarriesTheRunFields_AndValidatesStrictly()
    {
        using var doc = WriteAndRead(Build(SyntheticRun()));
        var root = doc.RootElement;
        Assert.Empty(Schema().Validate(root, rejectUndescribed: true));
        Assert.Equal(DashboardRecordWriter.SchemaVersion, root.GetProperty("schemaVersion").GetString());
        Assert.Equal("acme-co/acme-orders-web", root.GetProperty("repository").GetString());
        Assert.Equal(42, root.GetProperty("pullRequest").GetInt32());
        Assert.Equal("main", root.GetProperty("baseRef").GetString());
        Assert.Equal(2, root.GetProperty("runAttempt").GetInt32());
        Assert.Equal("1.2.0+abc123", root.GetProperty("eipVersion").GetString());
        Assert.Equal("base", root.GetProperty("policySource").GetString());
        Assert.Equal("fail", root.GetProperty("gate").GetProperty("result").GetString());
        Assert.Equal("pull_request", root.GetProperty("event").GetString());
        Assert.Equal("disabled", root.GetProperty("ai").GetProperty("status").GetString());
    }

    [Fact]
    public void DetailsOff_WritesCountsOnly_AndStillValidates()
    {
        using var doc = WriteAndRead(Build(SyntheticRun(), details: false));
        Assert.Empty(Schema().Validate(doc.RootElement, rejectUndescribed: true));
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("details").ValueKind);
        Assert.Equal(7, doc.RootElement.GetProperty("counts").GetProperty("totalFindings").GetInt32());
        Assert.DoesNotContain("A synthetic message.", File.ReadAllText(Path.Combine(_root, DashboardRecordWriter.FileName)), StringComparison.Ordinal);
    }

    [Fact]
    public void DetailsOn_ListsEveryFinding_WithItsSuppression()
    {
        var details = Build(SyntheticRun()).Details!;
        Assert.Equal(7, details.Count);
        Assert.Equal("inline", details.Single(d => d.Id == "Custom-no-console-log-2").Suppression);
        Assert.Equal("decision", details.Single(d => d.Id == "Custom-no-todo").Suppression);
        Assert.Null(details.Single(d => d.Id == "Arch-1").Suppression);
        Assert.Equal("Arch-1-v2", details.Single(d => d.Id == "Arch-1").Fingerprint);
        Assert.Equal("A synthetic message.", details.Single(d => d.Id == "Arch-1").Message);
    }

    [Fact]
    public void SecretFindings_HaveNoMessage()
    {
        var details = Build(SyntheticRun()).Details!;
        Assert.Null(details.Single(d => d.Rule == "SecretScan").Message);
        Assert.Null(details.Single(d => d.Rule == "gitleaks.generic-api-key").Message);
        using var doc = WriteAndRead(Build(SyntheticRun()));
        Assert.DoesNotContain("Possible key", doc.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void Counts_MatchFindingsJson()
    {
        var findings = SyntheticRun();
        ArtifactWriter.Write(_root, findings, Metadata());
        using var doc = WriteAndRead(Build(findings));
        using var findingsJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "findings.json")));
        var all = findingsJson.RootElement.GetProperty("findings").EnumerateArray().ToList();
        var active = all.Where(f => !f.GetProperty("IsSuppressed").GetBoolean()).ToList();
        var counts = doc.RootElement.GetProperty("counts");

        Assert.Equal(all.Count, counts.GetProperty("totalFindings").GetInt32());
        Assert.Equal(active.Count, counts.GetProperty("activeFindings").GetInt32());
        Assert.Equal(all.Count - active.Count, counts.GetProperty("suppressedFindings").GetInt32());
        Assert.Equal(all.Count(f => f.GetProperty("SuppressionSource").GetString() == "decision"), counts.GetProperty("dismissedFindings").GetInt32());
        Assert.False(counts.GetProperty("baselineProvided").GetBoolean());
        Assert.Equal(JsonValueKind.Null, counts.GetProperty("newFindings").ValueKind);
        Assert.Equal(JsonValueKind.Null, counts.GetProperty("existingFindings").ValueKind);
        foreach (var group in active.GroupBy(f => f.GetProperty("severity").GetString()!))
            Assert.Equal(group.Count(), counts.GetProperty("countsBySeverity").GetProperty(group.Key).GetInt32());
        foreach (var group in active.GroupBy(f => f.GetProperty("sourcePlugin").GetString() ?? DashboardRecordWriter.HostPlugin))
            Assert.Equal(group.Count(), counts.GetProperty("countsByPlugin").GetProperty(group.Key).GetInt32());
        foreach (var group in active.GroupBy(f => f.GetProperty("Category").GetString()!))
            Assert.Equal(group.Count(), counts.GetProperty("countsByCategory").GetProperty(group.Key).GetInt32());
        Assert.Equal(all.Count, doc.RootElement.GetProperty("details").GetArrayLength());
    }

    [Fact]
    public void NewAndExisting_FollowTheRunSummaryBaseline_WithoutConfigAndAiFindings()
    {
        var findings = SyntheticRun().Append(F("AI-1", Severity.Minor, "AI-NullCheck", "src/orders.ts", 2, "AICodeReview")).ToList();
        var baseline = new HashSet<string>(StringComparer.Ordinal) { "Custom-no-console-log-v2" };
        var (statusFindings, baselineSummary) = BaselineStore.Apply(findings, baseline);
        var summary = RunSummaryWriter.Build(statusFindings, Metadata(), false, baseline: baselineSummary);
        var record = DashboardRecordWriter.Build(summary, statusFindings, false, true);

        Assert.True(record.Counts.BaselineProvided);
        Assert.Equal(summary.Baseline!.NewFindings, record.Counts.NewFindings);
        Assert.Equal(summary.Baseline.ExistingFindings, record.Counts.ExistingFindings);
        var counted = statusFindings.Where(f => !f.IsSuppressed && BaselineStore.IsBaselined(f)).ToList();
        Assert.Equal(counted.Count(f => f.Status == FindingStatus.Existing), record.Counts.ExistingFindings);
        Assert.Equal(1, record.Counts.ExistingFindings);
        // The EIP-Config and AI findings are active and new but are not counted, as in run-summary.json.
        Assert.Equal(record.Counts.ActiveFindings - 3, record.Counts.NewFindings);

        var noBaseline = DashboardRecordWriter.Build(RunSummaryWriter.Build(statusFindings, Metadata(), false, baseline: BaselineStore.Apply(findings, null).Summary), statusFindings, false, true);
        Assert.False(noBaseline.Counts.BaselineProvided);
        Assert.Null(noBaseline.Counts.NewFindings);
        Assert.Null(noBaseline.Counts.ExistingFindings);
    }

    [Theory]
    [InlineData("pull_request", "pull_request")]
    [InlineData("pull_request_target", "pull_request")]
    [InlineData("merge_group", "merge_group")]
    [InlineData("push", "other")]
    [InlineData(null, "other")]
    public void Event_IsPullRequestMergeGroupOrOther(string? eventName, string expected)
    {
        var findings = SyntheticRun();
        Assert.Equal(expected, DashboardRecordWriter.Build(RunSummaryWriter.Build(findings, Metadata(), true), findings, false, false, eventName: eventName).Event);
    }

    [Fact]
    public void Output_IsDeterministic_WhateverTheFindingOrder()
    {
        var findings = SyntheticRun();
        var reversed = Enumerable.Reverse(findings).ToList();
        string Json(IReadOnlyList<Finding> list)
        {
            DashboardRecordWriter.Write(_root, Build(list));
            return File.ReadAllText(Path.Combine(_root, DashboardRecordWriter.FileName));
        }
        Assert.Equal(Json(findings), Json(reversed));

        var details = Build(reversed).Details!;
        Assert.Equal("src/config.ts", details[0].File);
        Assert.Null(details[^1].File);
        Assert.Equal(new[] { 4, 8 }, details.Where(d => d.File == "src/server/debug.ts").Select(d => d.Line!.Value));
        using var doc = WriteAndRead(Build(findings));
        var keys = doc.RootElement.GetProperty("counts").GetProperty("countsByPlugin").EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal(keys.OrderBy(k => k, StringComparer.Ordinal), keys);
    }

    [Theory]
    [InlineData(false, true, "pass")]
    [InlineData(false, false, "fail")]
    [InlineData(true, false, "advisory")]
    [InlineData(true, true, "advisory")]
    public void GateResult_IsPassFailOrAdvisory(bool advisory, bool passed, string expected)
    {
        var record = Build(SyntheticRun(), advisory: advisory, gatePassed: passed);
        Assert.Equal(expected, record.Gate.Result);
        Assert.Equal(passed, record.Gate.GatePassed);
    }

    [Fact]
    public void Strings_AreNormalisedToOneLine()
    {
        var hostile = new List<Finding> { F("Arch-9", Severity.Major, "Arch\u200Bitecture", "src/a\u202Eb.ts", 1, "Architecture", message: "line one\nline two\u2028end\u0007") };
        var detail = Build(hostile).Details!.Single();
        Assert.Equal("Architecture", detail.Rule);
        Assert.Equal("src/ab.ts", detail.File);
        Assert.Equal("line one line twoend", detail.Message);
        Assert.Null(DashboardRecordWriter.Build(RunSummaryWriter.Build(hostile, Metadata(), true), hostile, false, false, baseRef: " \u200B ", runAttempt: "x").BaseRef);
    }

    [Fact]
    public void Record_HasNoPullRequestTextOrAuthor()
    {
        using var doc = WriteAndRead(Build(SyntheticRun()));
        var names = new List<string>();
        void Collect(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
                foreach (var p in e.EnumerateObject()) { names.Add(p.Name); Collect(p.Value); }
            else if (e.ValueKind == JsonValueKind.Array)
                foreach (var item in e.EnumerateArray()) Collect(item);
        }
        Collect(doc.RootElement);
        Assert.DoesNotContain(names, n => n.Contains("title", StringComparison.OrdinalIgnoreCase)
            || n.Contains("body", StringComparison.OrdinalIgnoreCase)
            || n.Contains("description", StringComparison.OrdinalIgnoreCase)
            || n.Contains("author", StringComparison.OrdinalIgnoreCase)
            || n.Contains("decidedBy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Ai_And_ReviewEffort_AreTakenFromTheRunSummary()
    {
        var findings = SyntheticRun();
        var ai = new AiAudit { Enabled = true, Status = AiAuditStatus.Completed, Provider = "azure-openai", Model = "review-model", InputTokens = 1200, OutputTokens = 300, EstimatedCost = 0.0123m, Currency = "USD" };
        var effort = ReviewHost.Skills.Dimensions.ReviewEffortEstimator.Build(added: 300, removed: 120, files: 9, skippedFiles: 2, modules: 2, testsChanged: false, sourceChanged: true, hotspot: true);
        var record = DashboardRecordWriter.Build(RunSummaryWriter.Build(findings, Metadata(), true, ai, reviewEffort: effort), findings, false, true);
        Assert.Equal("azure-openai", record.Ai.Provider);
        Assert.Equal(1200, record.Ai.InputTokens);
        Assert.Equal(0.0123m, record.Ai.EstimatedCost);
        Assert.Equal(effort.Score, record.ReviewEffort!.Score);
        Assert.Equal(effort.Minutes, record.ReviewEffort.Minutes);
        Assert.Null(record.RunAttempt);
        Assert.Null(record.BaseRef);
    }

    private string Policy(string yaml)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, $"policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Theory]
    [InlineData("gate:\n  failThreshold: Blocker\n", true)]
    [InlineData("dashboard:\n  details: true\n", true)]
    [InlineData("dashboard:\n  details: false\n", false)]
    [InlineData("dashboard:\n  details: off\n", false)]
    [InlineData("dashboard:\n  details: maybe\n", true)]
    public void DashboardDetails_DefaultsToTrue(string yaml, bool expected)
    {
        Assert.Equal(expected, PolicyLoader.LoadDashboard(Policy(yaml)).Details);
        Assert.True(PolicyLoader.LoadDashboard(Path.Combine(_root, "missing.yml")).Details);
    }

    [Fact]
    public void DashboardDetails_UnrecognisedValue_Warns()
    {
        var warnings = PolicyLoader.GetBooleanWarnings(Policy("dashboard:\n  details: maybe\n"));
        Assert.Contains("dashboard.details: 'maybe' is not a boolean; using true", warnings);
        Assert.Empty(PolicyLoader.GetBooleanWarnings(Policy("dashboard:\n  details: no\n")));
    }

    [Fact]
    public void DashboardSection_PassesThePolicyValidator()
    {
        Assert.DoesNotContain(PolicyValidator.Validate(Policy("schemaVersion: \"1.0\"\ndashboard:\n  details: false\n")), m => m.Contains("dashboard", StringComparison.Ordinal));
    }
}
