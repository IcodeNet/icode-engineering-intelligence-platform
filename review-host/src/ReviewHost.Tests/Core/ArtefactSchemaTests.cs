using System.Text.Json;
using System.Text.Json.Nodes;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// Contract tests for the published JSON Schemas under <c>schemas/</c> (docs/artefact-schemas.md). Each test writes real artefacts with the
/// host's writers and checks them against the schema file: the output validates, the schema describes every property the writer emits
/// (a strict pass that rejects unlisted properties), and every property the schema lists is emitted by at least one of the samples.
/// </summary>
public class ArtefactSchemaTests : IDisposable
{
    private const string RawBase = "https://raw.githubusercontent.com/IcodeNet/icode-engineering-intelligence-platform/master/schemas/";
    private static readonly DateTime RunTime = new(2030, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-schema-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static string SchemaPath(string name) => Path.Combine(AppContext.BaseDirectory, "schemas", name);

    private string Sample(string kind) => Path.Combine(_root, kind);

    private static JsonDocument ReadJson(string path) => JsonDocument.Parse(File.ReadAllText(path));

    private static List<Finding> RichFindings() => new()
    {
        new Finding
        {
            Id = "SecretScan-1", Severity = Severity.Blocker, Rule = "SecretScan", Message = "Possible credential in source.",
            File = "src/Config.cs", Category = "Security", Line = 12, Suggestion = "Read it from a secret store.",
            Fingerprint = "fp-1", FingerprintV2 = "v2-1", RuleDocUrl = "https://example.invalid/rules/secret-scan",
            SourcePlugin = "SecretScan", Status = FindingStatus.New,
            Fix = new FindingFix { StartLine = 12, EndLine = 12, ReplacementText = "var key = Environment.GetEnvironmentVariable(\"KEY\");", Description = "Read the key from the environment." }
        },
        new Finding
        {
            Id = "Arch-1", Severity = Severity.Major, Rule = "ArchitectureBoundary", Message = "Controller reaches into the data layer.",
            File = "src/Api/OrdersController.cs", Category = "Architecture", Line = 40, Fingerprint = "fp-2", FingerprintV2 = "v2-2",
            SourcePlugin = "Architecture", Status = FindingStatus.Existing, IsSuppressed = true, SuppressionReason = "Accepted until the split.", SuppressionSource = "policy"
        },
        new Finding
        {
            Id = "AI-1", Severity = Severity.Minor, Rule = "AI-NullCheck", Message = "The coupon can be null here.",
            File = "src/Orders.cs", Category = "Quality", Line = 7, Confidence = 0.8, FingerprintV2 = "v2-3", SourcePlugin = "AICodeReview"
        },
        new Finding
        {
            Id = "Custom-no-console-log", Severity = Severity.Major, Rule = "Custom-no-console-log", Message = "console.log is not allowed.",
            File = "src/server/debug.ts", Category = "Custom", Line = 3, FingerprintV2 = "0123456789abcdef0123456789abcdef", SourcePlugin = "CustomRules",
            Status = FindingStatus.New, IsSuppressed = true, SuppressionReason = "Local debug helper", SuppressionSource = "decision", DecidedBy = "dev-user"
        },
        new Finding
        {
            Id = "SarifIngest-gitleaks.generic-api-key", Severity = Severity.Major, Rule = "gitleaks.generic-api-key", Message = "Possible credential.",
            File = "src/Config.cs", Category = "Ingest", Line = 3, FingerprintV2 = "fedcba9876543210fedcba9876543210", SourcePlugin = "SarifIngest",
            Status = FindingStatus.New, IsSecret = true
        },
        new Finding
        {
            Id = "PrHygiene-TitleTooShort", Severity = Severity.Minor, Rule = "PrHygiene-Title", Message = "The pull request title has 3 characters; the policy asks for at least 10.",
            File = "", Category = "Governance", Confidence = 1.0, FingerprintV2 = "abcdefabcdefabcdefabcdefabcdef01", SourcePlugin = "PrHygiene", Status = FindingStatus.New, BlocksAtAnySeverity = true
        }
    };

    private static ArtifactMetadata RichMetadata() => new()
    {
        RunId = "1001", Repository = "acme-co/acme-orders-web", PullRequestNumber = 42, Timestamp = RunTime,
        BaseSha = "0000000000000000000000000000000000000001", HeadSha = "0000000000000000000000000000000000000002", Branch = "feature/address-form",
        ChangedFiles = new[] { "src/Config.cs", "src/Orders.cs" }, ChangedFileCount = 3, AnalysedFileCount = 2, DiffLineCount = 120, ExecutionDurationMs = 1500,
        PluginOutcomes = new List<PluginOutcome> { new() { Name = "SecretScan", Status = "success", FindingCount = 1, DurationMs = 20 } },
        PrRiskMetrics = new PrRiskMetricsSummary
        {
            RiskScore = 55, RiskTier = "Medium", ActivePrRiskFindings = 1, TriggeredSignals = new[] { "large-diff" },
            SignalCounts = new Dictionary<string, int> { ["large-diff"] = 1 }, ChangedFileCount = 3, DiffLineCount = 120, HasTestImpactGap = true,
            DimensionScores = new[] { new DimensionScoreEntry { Name = "Complexity", RawScore = 2.5, Level = "Medium", Summary = "One function is over its limit." } }
        },
        Stamp = new RunStamp(new PolicyStamp("aa11", "base", "bb22"), new EipStamp("1.2.0+abc123", "abc123")),
        SuggestionsEnabled = true
    };

    private static AiAudit RichAi() => new()
    {
        Enabled = true, Status = AiAuditStatus.Completed, Reason = null, Provider = "azure-openai", Model = "review-model",
        PromptVersion = "1", PromptSha256 = "cc33", InputTokens = 1200, OutputTokens = 300, CachedInputTokens = 100,
        EstimatedCost = 0.0123m, Currency = "USD", Truncated = false, Redactions = new AiRedactionCounts(1, 0, 0, 2, 0),
        FindingsReturned = 2, FindingsKept = 1, MinConfidence = 0.6, FindingsBelowMinConfidence = 1, Attempts = 1, ResponseFormat = "json-schema",
        ResponseFormatFallback = false, FinishReason = "stop", OutputTruncated = false, Validation = new AiValidationCounts(0, 1, 0, 0, 0),
        Chain = new[] { new AiChainEntry("azure-openai", "review-model", "completed") }
    };

    private static PreMergeChecksSummary RichPreMergeChecks() => new()
    {
        CheckRunsEnabled = true,
        Checks =
        [
            new PreMergeCheckEntry("title", "PR title", "error", "fail", "The title is shorter than the policy minimum, so it blocks the merge."),
            new PreMergeCheckEntry("description", "PR description", "warning", "pass", "The description is not empty."),
            new PreMergeCheckEntry("linked-work-item", "Linked work item", "off", "off", PreMergeCheckCodes.OffReason)
        ]
    };

    private static MergeRiskSummary RichMergeRisk() => new()
    {
        Level = "High",
        Sha = "0123456789abcdef0123456789abcdef01234567",
        Reasons =
        [
            new MergeRiskReason(MergeRiskCodes.BlockingFindings, "1 active finding blocks the merge gate."),
            new MergeRiskReason(MergeRiskCodes.CheckFailed, "The PR title check failed, so it blocks the merge."),
            new MergeRiskReason(MergeRiskCodes.RiskTierMedium, "PR risk tier is Medium (score 64 of 100).")
        ]
    };

    private static SecuritySurfaceSummary RichSecuritySurface() => new()
    {
        Level = "High",
        Signals =
        [
            new SecuritySurfaceSignal(SecuritySurfaceCodes.OwnershipOrPolicy, "High", 1, "1 CODEOWNERS or policy file changes, so who reviews or what EIP checks may change."),
            new SecuritySurfaceSignal(SecuritySurfaceCodes.SensitivePaths, "Medium", 2, "2 changed files have a path about auth, crypto, secrets or permissions.")
        ],
        CallerImpact = new CallerImpactSummary
        {
            Changes = [new CallerImpactChange(CallerImpactCodes.RequiredInput, 1, "1 new required input of an action or reusable workflow")],
            AiReading = CallerImpactMarkdown.AiOff
        }
    };

    private static TemplatesDriftSummary RichTemplates() => new()
    {
        Status = TemplateDriftStatus.Unknown,
        Files =
        [
            new TemplateFileDrift(".github/pull_request_template.md", TemplateFileKinds.PullRequestTemplate, TemplateDrift.RepoFileSource, TemplateDriftStatus.Drifted, TemplateDriftReasons.NoRequiredSection),
            new TemplateFileDrift(".github/ISSUE_TEMPLATE/bug.yml", TemplateFileKinds.IssueForm, TemplateDrift.PolicySource, TemplateDriftStatus.Missing),
            new TemplateFileDrift(".github/ISSUE_TEMPLATE/feature.yml", TemplateFileKinds.IssueForm, TemplateDrift.PolicySource, TemplateDriftStatus.Unknown, TemplateDriftReasons.BaseUnavailable)
        ]
    };

    private static OverrideEvaluation RichOverrides() => new()
    {
        Entries =
        [
            new OverrideEntry { Check = "scope", By = "rita-reviewer", CommentId = 1001, CommentUrl = "https://github.com/acme-co/acme-orders-web/pull/7#issuecomment-1001", HeadSha = "0123456789abcdef0123456789abcdef01234567", Status = OverrideCodes.StatusApplied },
            new OverrideEntry { Check = "description", By = "sam-author", CommentId = 1002, CommentUrl = null, HeadSha = "0123456789abcdef0123456789abcdef01234567", Status = OverrideCodes.StatusRefused, ReasonCode = OverrideCodes.IsAuthor }
        ]
    };

    private static AnalysisLimit[] RichLimits() =>
    [
        new AnalysisLimit("PrRisk.BlastRadius", AnalysisLimitKinds.Cap, "The importer scan stopped at its limit of 20000 source files; the blast radius count is a lower bound.", 20000),
        new AnalysisLimit("PrRisk.HotspotChurn", AnalysisLimitKinds.Truncated, "The checkout is shallow; churn counts cover only the history that was fetched.")
    ];

    private void WriteRich()
    {
        var dir = Sample("rich");
        var findings = RichFindings();
        var metadata = RichMetadata();
        var routing = new RoutingResult
        {
            SuggestedReviewers = new[] { new SuggestedReviewer { Login = "alice" }, new SuggestedReviewer { Team = "acme-co/platform" } }
        };
        var limits = RichLimits();
        ArtifactWriter.Write(dir, findings, metadata, routing, limits: limits);
        BaselineStore.Write(dir, findings, metadata);
        var baseline = new BaselineSummary { Provided = true, NewFindings = 1, ExistingFindings = 1, ResolvedCount = 1, ResolvedFingerprints = new[] { "v2-9" } };
        var organisation = new OrgPolicySummary
        {
            Applied = true, Source = "acme-co/eip-policy@abc123:policy.yml", Sha256 = "dd44", LockViolation = "warn",
            LockPresets = new[] { "security" }, Locked = new[] { "gate" }, LockViolations = new[] { "gate.advisoryOnly" }
        };
        var summary = RunSummaryWriter.Build(findings, metadata, gatePassed: false, RichAi(), baseline, organisation, limits,
            new RunCost { HostDurationMs = 2300, JobStartedAt = "2030-01-01T09:58:00Z", JobElapsedMsAtHostEnd = 125000, ArtefactBytes = 48213 },
            ReviewHost.Skills.Dimensions.ReviewEffortEstimator.Build(added: 300, removed: 120, files: 9, skippedFiles: 2, modules: 2, testsChanged: false, sourceChanged: true, hotspot: true),
            RichPreMergeChecks(),
            RichMergeRisk(),
            RichTemplates(),
            RichOverrides(),
            RichSecuritySurface());
        RunSummaryWriter.Write(dir, summary);
        DashboardRecordWriter.Write(dir, DashboardRecordWriter.Build(summary, findings, advisory: false, includeDetails: true, baseRef: "main", runAttempt: "2", eventName: "pull_request"));
    }

    private void WriteMinimal()
    {
        var dir = Sample("minimal");
        var none = Array.Empty<Finding>();
        ArtifactWriter.Write(dir, none);
        // The host writes routing.json on every run; this is the no-match case, an empty suggestedReviewers.
        ArtifactWriter.WriteRoutingJson(Path.Combine(dir, "routing.json"), new RoutingResult());
        BaselineStore.Write(dir, none, null);
        var summary = RunSummaryWriter.Build(none, null, gatePassed: true);
        RunSummaryWriter.Write(dir, summary);
        DashboardRecordWriter.Write(dir, DashboardRecordWriter.Build(summary, none, advisory: true, includeDetails: false));
    }

    public static IEnumerable<object[]> Artefacts() => new[]
    {
        new object[] { "findings.json", "findings.schema.json" },
        new object[] { "run-summary.json", "run-summary.schema.json" },
        new object[] { "routing.json", "routing.schema.json" },
        new object[] { "baseline.json", "baseline.schema.json" },
        new object[] { "dashboard-record.json", "dashboard-record.schema.json" }
    };

    [Theory]
    [MemberData(nameof(Artefacts))]
    public void SchemaFile_IsDraft2020_WithAnIdAndOnlySupportedKeywords(string artefact, string schemaFile)
    {
        using var doc = ReadJson(SchemaPath(schemaFile));
        var root = doc.RootElement;
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", root.GetProperty("$schema").GetString());
        Assert.Equal(RawBase + schemaFile, root.GetProperty("$id").GetString());
        Assert.True(root.GetProperty("additionalProperties").GetBoolean(), $"{schemaFile}: the top level stays open so that later minor versions validate");
        Assert.Empty(new MiniJsonSchema(root).UnsupportedKeywords());
        Assert.Contains(artefact, root.GetProperty("description").GetString());
    }

    [Fact]
    public void SchemaVersions_AreTheWritersConstants()
    {
        var summary = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true);
        var expected = new Dictionary<string, string>
        {
            ["findings.schema.json"] = ArtifactWriter.SchemaVersion,
            ["routing.schema.json"] = ArtifactWriter.SchemaVersion,
            ["run-summary.schema.json"] = summary.SchemaVersion,
            ["baseline.schema.json"] = BaselineStore.SchemaVersion,
            ["dashboard-record.schema.json"] = DashboardRecordWriter.SchemaVersion
        };
        foreach (var (file, version) in expected)
        {
            using var doc = ReadJson(SchemaPath(file));
            Assert.Equal(version, doc.RootElement.GetProperty("x-eip-schemaVersion").GetString());
        }
    }

    [Theory]
    [MemberData(nameof(Artefacts))]
    public void WriterOutput_ValidatesAgainstTheSchema_AndTheSchemaDescribesEveryEmittedProperty(string artefact, string schemaFile)
    {
        WriteRich();
        WriteMinimal();
        using var schemaDoc = ReadJson(SchemaPath(schemaFile));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);
        foreach (var kind in new[] { "rich", "minimal" })
        {
            using var instance = ReadJson(Path.Combine(Sample(kind), artefact));
            Assert.Empty(schema.Validate(instance.RootElement, rejectUndescribed: true));
        }
    }

    [Theory]
    [MemberData(nameof(Artefacts))]
    public void EveryPropertyTheSchemaDescribes_IsEmittedByTheWriter(string artefact, string schemaFile)
    {
        WriteRich();
        WriteMinimal();
        using var schemaDoc = ReadJson(SchemaPath(schemaFile));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kind in new[] { "rich", "minimal" })
        {
            using var instance = ReadJson(Path.Combine(Sample(kind), artefact));
            MiniJsonSchema.CollectEmittedPaths(instance.RootElement, "$", emitted);
        }
        var neverEmitted = schema.DescribedPaths().Where(p => !emitted.Contains(p)).OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (neverEmitted.Count > 0)
            Assert.Fail($"{schemaFile} describes properties that no writer sample emits: {string.Join(", ", neverEmitted)}");
    }

    [Fact]
    public void WrittenSchemaVersion_MatchesTheSchemaMajor()
    {
        WriteRich();
        foreach (var (artefact, property) in new[] { ("findings.json", "schemaVersion"), ("routing.json", "schemaVersion"), ("baseline.json", "schemaVersion"), ("run-summary.json", "SchemaVersion"), ("dashboard-record.json", "schemaVersion") })
        {
            var schemaFile = artefact.Replace(".json", ".schema.json", StringComparison.Ordinal);
            using var schemaDoc = ReadJson(SchemaPath(schemaFile));
            using var instance = ReadJson(Path.Combine(Sample("rich"), artefact));
            Assert.Equal(schemaDoc.RootElement.GetProperty("x-eip-schemaVersion").GetString(), instance.RootElement.GetProperty(property).GetString());
        }
    }

    [Fact]
    public void RunSummary_WithAiDisabled_ValidatesWithTheDisabledBlock()
    {
        WriteMinimal();
        using var instance = ReadJson(Path.Combine(Sample("minimal"), "run-summary.json"));
        Assert.Equal("disabled", instance.RootElement.GetProperty("Ai").GetProperty("Status").GetString());
        Assert.Equal(JsonValueKind.Null, instance.RootElement.GetProperty("Baseline").ValueKind);
    }

    [Fact]
    public void RunSummary_LimitsArray_IsWrittenOnEveryRun_AndMatchesTheEntryShape()
    {
        WriteRich();
        WriteMinimal();
        using var rich = ReadJson(Path.Combine(Sample("rich"), "run-summary.json"));
        using var minimal = ReadJson(Path.Combine(Sample("minimal"), "run-summary.json"));
        Assert.Equal(2, rich.RootElement.GetProperty("Limits").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, rich.RootElement.GetProperty("Limits")[1].GetProperty("Count").ValueKind);
        Assert.Equal(JsonValueKind.Array, minimal.RootElement.GetProperty("Limits").ValueKind);
        Assert.Equal(0, minimal.RootElement.GetProperty("Limits").GetArrayLength());
    }

    [Fact]
    public void RunSummary_CostBlock_IsWrittenOnEveryRun_AndTheJobFieldsAreNullWithoutAJobStart()
    {
        WriteRich();
        WriteMinimal();
        using var rich = ReadJson(Path.Combine(Sample("rich"), "run-summary.json"));
        using var minimal = ReadJson(Path.Combine(Sample("minimal"), "run-summary.json"));
        var cost = rich.RootElement.GetProperty("Cost");
        Assert.Equal(2300, cost.GetProperty("HostDurationMs").GetInt64());
        Assert.Equal("2030-01-01T09:58:00Z", cost.GetProperty("JobStartedAt").GetString());
        Assert.Equal(125000, cost.GetProperty("JobElapsedMsAtHostEnd").GetInt64());
        Assert.Equal(48213, cost.GetProperty("ArtefactBytes").GetInt64());
        var bare = minimal.RootElement.GetProperty("Cost");
        Assert.Equal(JsonValueKind.Null, bare.GetProperty("JobStartedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, bare.GetProperty("JobElapsedMsAtHostEnd").ValueKind);
        Assert.Equal(0, bare.GetProperty("HostDurationMs").GetInt64());
    }

    [Fact]
    public void Validator_RejectsACostWithATextDuration_ATextArtefactSize_OrAJobStartThatIsNotUtc()
    {
        WriteRich();
        using var schemaDoc = ReadJson(SchemaPath("run-summary.schema.json"));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);

        var wrongDuration = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        wrongDuration["Cost"]!.AsObject()["HostDurationMs"] = "fast";
        using (var doc = JsonDocument.Parse(wrongDuration.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("Cost.HostDurationMs", StringComparison.Ordinal));

        var text = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        text["Cost"]!.AsObject()["ArtefactBytes"] = "big";
        using (var doc = JsonDocument.Parse(text.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("Cost.ArtefactBytes", StringComparison.Ordinal));

        var offset = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        offset["Cost"]!.AsObject()["JobStartedAt"] = "2030-01-01T09:58:00+02:00";
        using (var doc = JsonDocument.Parse(offset.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("Cost.JobStartedAt", StringComparison.Ordinal));
    }

    [Fact]
    public void RunSummary_ReviewEffort_IsWrittenWhenEstimated_AndNullOtherwise()
    {
        WriteRich();
        WriteMinimal();
        using var rich = ReadJson(Path.Combine(Sample("rich"), "run-summary.json"));
        using var minimal = ReadJson(Path.Combine(Sample("minimal"), "run-summary.json"));
        var effort = rich.RootElement.GetProperty("ReviewEffort");
        Assert.Equal(3, effort.GetProperty("Score").GetInt32());
        Assert.Equal(60, effort.GetProperty("Minutes").GetInt32());
        Assert.Equal("Lines", effort.GetProperty("Drivers")[0].GetProperty("Signal").GetString());
        // Since 1.16: the line split and the weighted lines. The sample counts every line as a source line.
        Assert.Equal(420, effort.GetProperty("SourceLines").GetInt32());
        Assert.Equal(0, effort.GetProperty("TestLines").GetInt32());
        Assert.Equal(0, effort.GetProperty("MovedLines").GetInt32());
        Assert.Equal(420.0, effort.GetProperty("WeightedLines").GetDouble());
        Assert.Equal(JsonValueKind.Null, minimal.RootElement.GetProperty("ReviewEffort").ValueKind);
    }

    [Fact]
    public void RunSummary_PreMergeChecks_IsWrittenOnEveryRun_AndTheSwitchIsOffByDefault()
    {
        WriteRich();
        WriteMinimal();
        using var rich = ReadJson(Path.Combine(Sample("rich"), "run-summary.json"));
        using var minimal = ReadJson(Path.Combine(Sample("minimal"), "run-summary.json"));
        var checks = rich.RootElement.GetProperty("PreMergeChecks");
        Assert.True(checks.GetProperty("CheckRunsEnabled").GetBoolean());
        Assert.Equal(new[] { "title", "description", "linked-work-item" }, checks.GetProperty("Checks").EnumerateArray().Select(c => c.GetProperty("Id").GetString()).ToArray());
        var first = checks.GetProperty("Checks")[0];
        Assert.Equal("PR title", first.GetProperty("Title").GetString());
        Assert.Equal("error", first.GetProperty("Mode").GetString());
        Assert.Equal("fail", first.GetProperty("Result").GetString());
        Assert.EndsWith("so it blocks the merge.", first.GetProperty("Reason").GetString(), StringComparison.Ordinal);
        var bare = minimal.RootElement.GetProperty("PreMergeChecks");
        Assert.Equal(JsonValueKind.Object, bare.ValueKind);
        Assert.False(bare.GetProperty("CheckRunsEnabled").GetBoolean());
        Assert.Equal(0, bare.GetProperty("Checks").GetArrayLength());
    }

    [Fact]
    public void Validator_RejectsPreMergeChecksWithATextSwitch_ACheckWithoutAnId_OrAnIdWithCapitals()
    {
        WriteRich();
        using var schemaDoc = ReadJson(SchemaPath("run-summary.schema.json"));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);

        var text = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        text["PreMergeChecks"]!.AsObject()["CheckRunsEnabled"] = "yes";
        using (var doc = JsonDocument.Parse(text.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("PreMergeChecks.CheckRunsEnabled", StringComparison.Ordinal));

        var noId = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        noId["PreMergeChecks"]!["Checks"]![0]!.AsObject().Remove("Id");
        using (var doc = JsonDocument.Parse(noId.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("Id", StringComparison.Ordinal));

        var capitals = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        capitals["PreMergeChecks"]!["Checks"]![0]!.AsObject()["Id"] = "PR title";
        using (var doc = JsonDocument.Parse(capitals.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("Id", StringComparison.Ordinal));

        var noChecks = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        noChecks["PreMergeChecks"]!.AsObject().Remove("Checks");
        using (var doc = JsonDocument.Parse(noChecks.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("Checks", StringComparison.Ordinal));
    }

    [Fact]
    public void RunSummary_MergeRisk_HasTheLevelShaAndReasons_AndIsNullWhenNotGiven()
    {
        WriteRich();
        WriteMinimal();
        using var rich = ReadJson(Path.Combine(Sample("rich"), "run-summary.json"));
        using var minimal = ReadJson(Path.Combine(Sample("minimal"), "run-summary.json"));
        var risk = rich.RootElement.GetProperty("MergeRisk");
        Assert.Equal(new[] { "Level", "Sha", "Reasons" }, risk.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("High", risk.GetProperty("Level").GetString());
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", risk.GetProperty("Sha").GetString());
        Assert.Equal(new[] { "Code", "Text" }, risk.GetProperty("Reasons")[0].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("blocking-findings", risk.GetProperty("Reasons")[0].GetProperty("Code").GetString());
        Assert.Equal(JsonValueKind.Null, minimal.RootElement.GetProperty("MergeRisk").ValueKind);

        using var record = ReadJson(Path.Combine(Sample("rich"), "dashboard-record.json"));
        var recordRisk = record.RootElement.GetProperty("mergeRisk");
        Assert.Equal(new[] { "level", "sha" }, recordRisk.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("High", recordRisk.GetProperty("level").GetString());
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", recordRisk.GetProperty("sha").GetString());
        using var bareRecord = ReadJson(Path.Combine(Sample("minimal"), "dashboard-record.json"));
        Assert.Equal(JsonValueKind.Null, bareRecord.RootElement.GetProperty("mergeRisk").ValueKind);
    }

    [Fact]
    public void RunSummary_SecuritySurface_HasTheLevelAndSignals_AndIsNullWhenNotGiven()
    {
        WriteRich();
        WriteMinimal();
        using var rich = ReadJson(Path.Combine(Sample("rich"), "run-summary.json"));
        using var minimal = ReadJson(Path.Combine(Sample("minimal"), "run-summary.json"));
        var surface = rich.RootElement.GetProperty("SecuritySurface");
        Assert.Equal(new[] { "Level", "Signals", "CallerImpact" }, surface.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("High", surface.GetProperty("Level").GetString());
        // Since 1.17: whether callers and operators need to change anything.
        var impact = surface.GetProperty("CallerImpact");
        Assert.Equal(new[] { "Changes", "Total", "AiReading" }, impact.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(1, impact.GetProperty("Total").GetInt32());
        Assert.Equal(new[] { "Code", "Count", "Text" }, impact.GetProperty("Changes")[0].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("action-required-input", impact.GetProperty("Changes")[0].GetProperty("Code").GetString());
        Assert.Equal(CallerImpactMarkdown.AiOff, impact.GetProperty("AiReading").GetString());
        Assert.Equal(new[] { "Code", "Level", "Count", "Text" }, surface.GetProperty("Signals")[0].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("ownership-or-policy", surface.GetProperty("Signals")[0].GetProperty("Code").GetString());
        Assert.Equal(JsonValueKind.Null, minimal.RootElement.GetProperty("SecuritySurface").ValueKind);
    }

    [Fact]
    public void Validator_RejectsAMergeRiskWithAnUnknownLevel_AShortSha_OrAReasonWithoutACode()
    {
        WriteRich();
        using var schemaDoc = ReadJson(SchemaPath("run-summary.schema.json"));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);

        var level = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        level["MergeRisk"]!.AsObject()["Level"] = "Severe";
        using (var doc = JsonDocument.Parse(level.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("MergeRisk.Level", StringComparison.Ordinal));

        var sha = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        sha["MergeRisk"]!.AsObject()["Sha"] = "0123456";
        using (var doc = JsonDocument.Parse(sha.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("MergeRisk.Sha", StringComparison.Ordinal));

        var code = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        code["MergeRisk"]!["Reasons"]![0]!.AsObject().Remove("Code");
        using (var doc = JsonDocument.Parse(code.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("Code", StringComparison.Ordinal));

        using var recordSchemaDoc = ReadJson(SchemaPath("dashboard-record.schema.json"));
        var recordSchema = new MiniJsonSchema(recordSchemaDoc.RootElement);
        var record = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "dashboard-record.json")))!.AsObject();
        record["mergeRisk"]!.AsObject()["level"] = "Severe";
        using (var doc = JsonDocument.Parse(record.ToJsonString()))
            Assert.Contains(recordSchema.Validate(doc.RootElement, false), e => e.Contains("mergeRisk.level", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_RejectsACallerImpactCountBelowOne_AndANegativeTotal()
    {
        WriteRich();
        using var schemaDoc = ReadJson(SchemaPath("run-summary.schema.json"));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);

        // A kind of change is listed only when it counts at least one thing.
        var count = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        count["SecuritySurface"]!["CallerImpact"]!["Changes"]![0]!.AsObject()["Count"] = 0;
        using (var doc = JsonDocument.Parse(count.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("CallerImpact.Changes[0].Count", StringComparison.Ordinal));

        // A total of 0 means no change needed, and is valid; a total below 0 is not.
        var zero = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        zero["SecuritySurface"]!["CallerImpact"]!.AsObject()["Changes"] = new JsonArray();
        zero["SecuritySurface"]!["CallerImpact"]!.AsObject()["Total"] = 0;
        using (var doc = JsonDocument.Parse(zero.ToJsonString()))
            Assert.Empty(schema.Validate(doc.RootElement, false));
        zero["SecuritySurface"]!["CallerImpact"]!.AsObject()["Total"] = -1;
        using (var doc = JsonDocument.Parse(zero.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("CallerImpact.Total", StringComparison.Ordinal));
    }

    [Fact]
    public void Templates_IsWrittenOnEveryRun_InBothRecords_AndNotUsedWithoutASection()
    {
        WriteRich();
        WriteMinimal();
        using var rich = ReadJson(Path.Combine(Sample("rich"), "run-summary.json"));
        using var minimal = ReadJson(Path.Combine(Sample("minimal"), "run-summary.json"));
        var templates = rich.RootElement.GetProperty("Templates");
        Assert.Equal("Unknown", templates.GetProperty("Status").GetString());
        Assert.Equal(3, templates.GetProperty("Files").GetArrayLength());
        Assert.Equal("no-required-section", templates.GetProperty("Files")[0].GetProperty("Reason").GetString());
        Assert.Equal("NotUsed", minimal.RootElement.GetProperty("Templates").GetProperty("Status").GetString());
        Assert.Equal(0, minimal.RootElement.GetProperty("Templates").GetProperty("Files").GetArrayLength());

        using var record = ReadJson(Path.Combine(Sample("rich"), "dashboard-record.json"));
        var recordTemplates = record.RootElement.GetProperty("templates");
        Assert.Equal(new[] { "status", "files" }, recordTemplates.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(new[] { "path", "kind", "source", "status", "reason" }, recordTemplates.GetProperty("files")[0].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("issue-form", recordTemplates.GetProperty("files")[1].GetProperty("kind").GetString());
        using var bareRecord = ReadJson(Path.Combine(Sample("minimal"), "dashboard-record.json"));
        Assert.Equal("NotUsed", bareRecord.RootElement.GetProperty("templates").GetProperty("status").GetString());
    }

    [Fact]
    public void FindingsSchema_NamesOverrideAsASuppressionSource()
    {
        using var schemaDoc = ReadJson(SchemaPath("findings.schema.json"));
        var description = schemaDoc.RootElement.GetProperty("$defs").GetProperty("finding").GetProperty("properties")
            .GetProperty("SuppressionSource").GetProperty("description").GetString();
        foreach (var source in new[] { "inline", "policy", "decision", "override" })
            Assert.Contains(source, description, StringComparison.Ordinal);
    }

    [Fact]
    public void Overrides_IsWrittenOnEveryRun_WithOnlyCheckedValues_AndIsEmptyWithoutAnOverride()
    {
        WriteRich();
        WriteMinimal();
        using var rich = ReadJson(Path.Combine(Sample("rich"), "run-summary.json"));
        using var minimal = ReadJson(Path.Combine(Sample("minimal"), "run-summary.json"));
        var overrides = rich.RootElement.GetProperty("Overrides");
        Assert.Equal(2, overrides.GetArrayLength());
        Assert.Equal(new[] { "Check", "By", "CommentId", "CommentUrl", "HeadSha", "Status", "ReasonCode" }, overrides[0].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("applied", overrides[0].GetProperty("Status").GetString());
        Assert.Equal(JsonValueKind.Null, overrides[0].GetProperty("ReasonCode").ValueKind);
        Assert.Equal("is-author", overrides[1].GetProperty("ReasonCode").GetString());
        Assert.Equal(JsonValueKind.Null, overrides[1].GetProperty("CommentUrl").ValueKind);
        Assert.Equal(0, minimal.RootElement.GetProperty("Overrides").GetArrayLength());
    }

    [Fact]
    public void Validator_RejectsAnOverrideWithAnUppercaseCheck_ALongHead_OrAMissingStatus()
    {
        WriteRich();
        using var schemaDoc = ReadJson(SchemaPath("run-summary.schema.json"));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);
        foreach (var (edit, expected) in new (Action<JsonObject>, string)[]
        {
            (o => o["Check"] = "Scope", "Check"),
            (o => o["HeadSha"] = "0123456789ab", "HeadSha"),
            (o => o["By"] = "not a login", "By"),
            (o => o.Remove("Status"), "Status")
        })
        {
            var root = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
            edit(root["Overrides"]![0]!.AsObject());
            using var doc = JsonDocument.Parse(root.ToJsonString());
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains(expected, StringComparison.Ordinal));
        }

        var valid = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        using (var doc = JsonDocument.Parse(valid.ToJsonString()))
            Assert.Empty(schema.Validate(doc.RootElement, false));
    }

    [Fact]
    public void Validator_RejectsTemplatesWithAnUnknownStatus_KindOrReason_OrWithoutFiles()
    {
        WriteRich();
        using var schemaDoc = ReadJson(SchemaPath("run-summary.schema.json"));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);

        foreach (var (edit, expected) in new (Action<JsonObject>, string)[]
        {
            (t => t["Status"] = "Stale", "Templates.Status"),
            (t => t["Files"]![0]!.AsObject()["Kind"] = "readme", "Kind"),
            (t => t["Files"]![0]!.AsObject()["Status"] = "NotUsed", "Status"),
            (t => t["Files"]![0]!.AsObject()["Reason"] = "offline", "Reason"),
            (t => t.Remove("Files"), "Files")
        })
        {
            var root = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
            edit(root["Templates"]!.AsObject());
            using var doc = JsonDocument.Parse(root.ToJsonString());
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains(expected, StringComparison.Ordinal));
        }

        using var recordSchemaDoc = ReadJson(SchemaPath("dashboard-record.schema.json"));
        var recordSchema = new MiniJsonSchema(recordSchemaDoc.RootElement);
        var record = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "dashboard-record.json")))!.AsObject();
        record["templates"]!.AsObject()["status"] = "Stale";
        using (var doc = JsonDocument.Parse(record.ToJsonString()))
            Assert.Contains(recordSchema.Validate(doc.RootElement, false), e => e.Contains("templates.status", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_RejectsAReviewEffortWithATextScore_OrADriverWithoutASignal()
    {
        WriteRich();
        using var schemaDoc = ReadJson(SchemaPath("run-summary.schema.json"));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);

        var text = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        text["ReviewEffort"]!.AsObject()["Score"] = "high";
        using (var doc = JsonDocument.Parse(text.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("ReviewEffort.Score", StringComparison.Ordinal));

        var driver = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        driver["ReviewEffort"]!["Drivers"]![0]!.AsObject().Remove("Signal");
        using (var doc = JsonDocument.Parse(driver.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("Signal", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_RejectsALimitWithoutADetail_OrWithACountThatIsNotAnInteger()
    {
        WriteRich();
        using var schemaDoc = ReadJson(SchemaPath("run-summary.schema.json"));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);

        var withoutDetail = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        withoutDetail["Limits"]!.AsArray()[0]!.AsObject().Remove("Detail");
        using (var doc = JsonDocument.Parse(withoutDetail.ToJsonString()))
        {
            var errors = schema.Validate(doc.RootElement, false);
            Assert.Contains(errors, e => e.Contains("Limits[0]", StringComparison.Ordinal) && e.Contains("required property 'Detail' is missing", StringComparison.Ordinal));
        }

        var wrongCount = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "run-summary.json")))!.AsObject();
        wrongCount["Limits"]!.AsArray()[0]!.AsObject()["Count"] = "many";
        using (var doc = JsonDocument.Parse(wrongCount.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("Limits[0].Count", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_RejectsAMissingRequiredProperty_AWrongType_AndAWrongConstant()
    {
        WriteRich();
        using var schemaDoc = ReadJson(SchemaPath("findings.schema.json"));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);
        var findings = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "findings.json")))!.AsObject();
        findings.Remove("findings");
        using (var withoutFindings = JsonDocument.Parse(findings.ToJsonString()))
            Assert.Contains(schema.Validate(withoutFindings.RootElement, false), e => e.Contains("'findings' is missing", StringComparison.Ordinal));

        var wrongType = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "findings.json")))!.AsObject();
        wrongType["findings"]!.AsArray()[0]!.AsObject()["Line"] = "twelve";
        using (var doc = JsonDocument.Parse(wrongType.ToJsonString()))
            Assert.Contains(schema.Validate(doc.RootElement, false), e => e.Contains("findings[0].Line", StringComparison.Ordinal));

        using var baselineSchemaDoc = ReadJson(SchemaPath("baseline.schema.json"));
        var baselineSchema = new MiniJsonSchema(baselineSchemaDoc.RootElement);
        var baseline = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "baseline.json")))!.AsObject();
        baseline["kind"] = "something-else";
        using (var doc = JsonDocument.Parse(baseline.ToJsonString()))
            Assert.Contains(baselineSchema.Validate(doc.RootElement, false), e => e.Contains("$.kind", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_AcceptsAnUnknownTopLevelProperty_UnlessStrict()
    {
        WriteRich();
        using var schemaDoc = ReadJson(SchemaPath("findings.schema.json"));
        var schema = new MiniJsonSchema(schemaDoc.RootElement);
        var findings = JsonNode.Parse(File.ReadAllText(Path.Combine(Sample("rich"), "findings.json")))!.AsObject();
        findings["addedInALaterMinorVersion"] = true;
        using var doc = JsonDocument.Parse(findings.ToJsonString());
        Assert.Empty(schema.Validate(doc.RootElement, rejectUndescribed: false));
        Assert.Contains(schema.Validate(doc.RootElement, rejectUndescribed: true), e => e.Contains("addedInALaterMinorVersion", StringComparison.Ordinal));
    }
}
