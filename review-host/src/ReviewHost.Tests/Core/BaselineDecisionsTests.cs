using System.Text.Json;
using System.Text.Json.Nodes;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>The baseline decisions file: which dismissals take effect, how the run reports the rest, and what a dismissed finding looks like.</summary>
public class BaselineDecisionsTests : IDisposable
{
    private const string Fp = "0123456789abcdef0123456789abcdef";
    private const string OtherFp = "fedcba9876543210fedcba9876543210";
    private const string HeadSha = "1111111111111111111111111111111111111111";
    private static readonly DateTime Today = new(2030, 6, 30);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-decisions-{Guid.NewGuid():N}");
    private readonly string _checkout;
    private readonly string _outside;

    public BaselineDecisionsTests()
    {
        _checkout = Path.Combine(_root, "checkout");
        _outside = Path.Combine(_root, "runner-temp");
        Directory.CreateDirectory(_checkout);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static JsonObject Entry(string fingerprint = Fp, string decision = "dismissed", string? reason = "Synthetic key in a test fixture", string? expires = null)
    {
        var entry = new JsonObject
        {
            ["fingerprint"] = fingerprint,
            ["decision"] = decision,
            ["reason"] = reason,
            ["rule"] = "Custom-no-console-log",
            ["decidedBy"] = "dev-user",
            ["sourcePullRequest"] = 7,
            ["sourceHeadSha"] = HeadSha,
            ["recordedAt"] = "2030-01-02T03:04:05Z"
        };
        if (expires != null)
            entry["expires"] = expires;
        return entry;
    }

    private string WriteFile(params JsonObject[] entries) => WriteText(new JsonObject
    {
        ["schemaVersion"] = "1.1",
        ["kind"] = "eip-baseline-decisions",
        ["decisions"] = new JsonArray(entries.Select(e => (JsonNode)e).ToArray())
    }.ToJsonString());

    private string WriteText(string text, string? directory = null)
    {
        var path = Path.Combine(directory ?? _outside, "baseline-decisions.json");
        File.WriteAllText(path, text);
        return path;
    }

    private BaselineDecisionsResult Load(string path, string? policySource = "base") => BaselineDecisions.Load(path, policySource, _checkout, Today);

    private static Finding Finding(string fingerprint = Fp, string? sourcePlugin = "CustomRules", bool alwaysGates = false) => new()
    {
        Id = "Custom-no-console-log", Severity = Severity.Major, Rule = "Custom-no-console-log", Message = "console.log is not allowed.",
        File = "src/server/debug.ts", Category = "Custom", Line = 3, FingerprintV2 = fingerprint, SourcePlugin = sourcePlugin, AlwaysGates = alwaysGates
    };

    private static readonly GateConfig MajorGate = new() { FailThreshold = Severity.Major, AdvisoryOnly = false };

    [Fact]
    public void ADismissal_SuppressesTheMatchingFinding_WithItsReasonAndDecider()
    {
        var result = Load(WriteFile(Entry()));

        Assert.True(result.Read);
        Assert.Empty(result.Notes);
        var applied = BaselineDecisions.Apply([Finding(), Finding(OtherFp)], result.Dismissals, out _);
        var dismissed = applied[0];
        Assert.True(dismissed.IsSuppressed);
        Assert.Equal(BaselineDecisions.SuppressionSource, dismissed.SuppressionSource);
        Assert.Equal("Synthetic key in a test fixture", dismissed.SuppressionReason);
        Assert.Equal("dev-user", dismissed.DecidedBy);
        Assert.False(applied[1].IsSuppressed);
        Assert.Null(applied[1].DecidedBy);
    }

    [Fact]
    public void TheGate_FailsWithoutTheDecision_AndPassesWithIt()
    {
        var findings = new[] { Finding() };
        Assert.False(GateLogic.Passes(findings, MajorGate));

        var withDecision = BaselineDecisions.Apply(findings, Load(WriteFile(Entry())).Dismissals, out _);
        Assert.True(GateLogic.Passes(withDecision, MajorGate));
    }

    [Fact]
    public void AnAcceptedEntry_HasNoEffectOnTheFindingOrTheGate()
    {
        var result = Load(WriteFile(Entry(decision: "accepted", reason: null)));

        Assert.True(result.Read);
        Assert.Empty(result.Dismissals);
        Assert.Empty(result.Notes);
        var applied = BaselineDecisions.Apply([Finding()], result.Dismissals, out _);
        Assert.False(applied[0].IsSuppressed);
        Assert.False(GateLogic.Passes(applied, MajorGate));
    }

    [Fact]
    public void AnExpiredDismissal_IsNotApplied_AndTheRunGetsANoteWithTheCount()
    {
        var result = Load(WriteFile(Entry(expires: "2030-06-29"), Entry(OtherFp, expires: "2030-01-01")));

        Assert.True(result.Read);
        Assert.Empty(result.Dismissals);
        Assert.Equal(2, result.Expired);
        var note = Assert.Single(result.Notes);
        Assert.StartsWith("Baseline decisions: 2 dismissals have passed their expires date", note, StringComparison.Ordinal);
        Assert.False(GateLogic.Passes(BaselineDecisions.Apply([Finding()], result.Dismissals, out _), MajorGate));
    }

    [Fact]
    public void ADismissal_AppliesUpToAndIncludingItsExpiresDay()
    {
        var result = Load(WriteFile(Entry(expires: "2030-06-30")));

        Assert.Equal(0, result.Expired);
        Assert.Equal(new DateTime(2030, 6, 30), Assert.Single(result.Dismissals).Value.Expires);
    }

    [Fact]
    public void ADismissalWithoutAReason_OrWithAnImpossibleDate_IsSkippedWithANote()
    {
        var result = Load(WriteFile(Entry(reason: null), Entry(OtherFp, reason: "   "), Entry("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", expires: "2030-02-30")));

        Assert.True(result.Read);
        Assert.Empty(result.Dismissals);
        Assert.Equal(3, result.Skipped);
        Assert.Contains(result.Notes, n => n.Contains("3 dismissals lack a valid fingerprint, reason, sourceHeadSha or expires date", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"schemaVersion":"2.0","kind":"eip-baseline-decisions","decisions":[]}""")]
    [InlineData("""{"schemaVersion":"1.1","kind":"eip-baseline","decisions":[]}""")]
    [InlineData("""{"schemaVersion":"1.1","kind":"eip-baseline-decisions"}""")]
    [InlineData("""{"schemaVersion":"1.1","kind":"eip-baseline-decisions","decisions":{}}""")]
    public void AnInvalidTopLevel_VoidsTheFileWithOneNote_AndNoFindingChanges(string text)
    {
        var result = Load(WriteText(text));

        Assert.False(result.Read);
        Assert.Empty(result.Dismissals);
        var note = Assert.Single(result.Notes);
        Assert.StartsWith("Baseline decisions: ", note, StringComparison.Ordinal);
        Assert.Contains("no decision is applied", note, StringComparison.Ordinal);
        Assert.False(BaselineDecisions.Apply([Finding()], result.Dismissals, out _)[0].IsSuppressed);
    }

    [Theory]
    [InlineData("""{"fingerprint":"0123456789ABCDEF0123456789ABCDEF","decision":"dismissed","reason":"x","decidedBy":"dev-user","sourceHeadSha":"1111111111111111111111111111111111111111"}""")]
    [InlineData("""{"fingerprint":"0123456789abcdef0123456789abcdef","decision":"dismissed","reason":"x","decidedBy":"dev-user","sourceHeadSha":"1111111111111111111111111111111111111111","expries":"2030-01-01"}""")]
    [InlineData("""{"fingerprint":"0123456789abcdef0123456789abcdef","decision":"ignored","reason":"x","decidedBy":"dev-user","sourceHeadSha":"1111111111111111111111111111111111111111"}""")]
    [InlineData("""{"fingerprint":"0123456789abcdef0123456789abcdef","decision":"dismissed","reason":"x","decidedBy":"dev-user"}""")]
    [InlineData("""{"fingerprint":"0123456789abcdef0123456789abcdef","decision":"dismissed","reason":"x","decidedBy":"evil <script>","sourceHeadSha":"1111111111111111111111111111111111111111"}""")]
    [InlineData("42")]
    public void AnInvalidEntry_IsSkippedAndNamedByPositionOnly_AndTheValidEntriesStillApply(string invalidEntry)
    {
        var text = $$"""{"schemaVersion":"1.1","kind":"eip-baseline-decisions","decisions":[{{Entry(OtherFp).ToJsonString()}},{{invalidEntry}}]}""";

        var result = Load(WriteText(text));

        Assert.True(result.Read);
        Assert.Equal(1, result.InvalidEntries);
        Assert.Equal(OtherFp, Assert.Single(result.Dismissals).Key);
        var note = Assert.Single(result.Notes);
        Assert.Equal("Baseline decisions: 1 entry does not match schemas/baseline-decisions.schema.json and is skipped: $.decisions[1]", note);
        Assert.DoesNotContain("expries", note, StringComparison.Ordinal);
        Assert.DoesNotContain("script", note, StringComparison.Ordinal);
        var applied = BaselineDecisions.Apply([Finding(), Finding(OtherFp)], result.Dismissals, out _);
        Assert.False(applied[0].IsSuppressed);
        Assert.True(applied[1].IsSuppressed);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("head-fallback")]
    [InlineData("HEAD")]
    public void APolicyFromThePullRequest_IgnoresTheDecisions_WithANote(string policySource)
    {
        var result = Load(WriteFile(Entry()), policySource);

        Assert.False(result.Read);
        Assert.Empty(result.Dismissals);
        Assert.Contains("policy-source head", Assert.Single(result.Notes), StringComparison.Ordinal);
    }

    [Fact]
    public void AFileInsideTheCheckout_IsRefused()
    {
        var result = Load(WriteText(WriteFileText(), _checkout));

        Assert.False(result.Read);
        Assert.Contains("inside the pull request checkout", Assert.Single(result.Notes), StringComparison.Ordinal);
    }

    [SymlinkFact]
    public void AFileInsideTheCheckout_NamedThroughAnAliasOfTheCheckout_IsRefused()
    {
        var path = WriteText(WriteFileText(), _checkout);
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, _checkout);

        var result = BaselineDecisions.Load(path, "base", alias, Today);

        Assert.False(result.Read);
        Assert.Contains("inside the pull request checkout", Assert.Single(result.Notes), StringComparison.Ordinal);
    }

    private string WriteFileText() => File.ReadAllText(WriteFile(Entry()));

    [Fact]
    public void AMissingFile_IsANote_AndNoPathIsNothing()
    {
        Assert.Contains("not found", Assert.Single(Load(Path.Combine(_outside, "absent.json")).Notes), StringComparison.Ordinal);
        var none = BaselineDecisions.Load("", "base", _checkout, Today);
        Assert.False(none.Read);
        Assert.Empty(none.Notes);
    }

    [Fact]
    public void AiConfigAndAlwaysGatingFindings_AreNeverDismissed_AndASuppressedFindingKeepsItsSuppression()
    {
        var dismissals = Load(WriteFile(Entry())).Dismissals;
        var policySuppressed = Finding() with { IsSuppressed = true, SuppressionSource = "policy", SuppressionReason = "Accepted until the split." };
        var findings = new[]
        {
            Finding(sourcePlugin: AIPluginNames.AICodeReview),
            Finding(alwaysGates: true),
            Finding() with { Rule = GateLogic.ConfigurationRule },
            policySuppressed
        };

        var applied = BaselineDecisions.Apply(findings, dismissals, out _);

        Assert.All(applied.Take(3), f => Assert.False(f.IsSuppressed));
        Assert.Equal("policy", applied[3].SuppressionSource);
        Assert.Null(applied[3].DecidedBy);
    }

    [Fact]
    public void ADismissedFinding_IsListedAsDismissedInTheReport_AndCarriesDecidedByInFindingsJson()
    {
        var applied = BaselineDecisions.Apply([Finding(), Finding(OtherFp)], Load(WriteFile(Entry(reason: "Local debug helper | not shipped"))).Dismissals, out _);
        var output = Path.Combine(_root, "out");

        ArtifactWriter.Write(output, applied);

        var report = File.ReadAllText(Path.Combine(output, "report.md"));
        Assert.Contains("**Dismissed findings:** 1", report, StringComparison.Ordinal);
        Assert.Contains("  Dismissed by `dev-user`: Local debug helper \\| not shipped", report, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "findings.json")));
        var findings = doc.RootElement.GetProperty("findings");
        Assert.Equal("dev-user", findings[0].GetProperty("decidedBy").GetString());
        Assert.Equal("decision", findings[0].GetProperty("SuppressionSource").GetString());
        Assert.True(findings[0].GetProperty("IsSuppressed").GetBoolean());
        Assert.False(findings[1].TryGetProperty("decidedBy", out _));
    }

    private static Finding NeverDismissedFinding(string kind) => kind switch
    {
        "secret" => Finding(sourcePlugin: GateLogic.SecretScanPluginName) with { Rule = "SecretScan", File = "cfg/settings.py", Severity = Severity.Major },
        "blocker" => Finding() with { Severity = Severity.Blocker },
        // An out-of-scope finding names a file and is Minor, so only its id and rule keep a dismissal from applying.
        "out-of-scope" => Finding(sourcePlugin: "PrHygiene") with { Id = "PrHygiene-OutOfScope", Rule = "PrHygiene-Scope", Severity = Severity.Major, File = "src/billing/invoice.ts", Category = "Governance" },
        _ => Finding(sourcePlugin: "TestExpectation") with { Rule = "TestExpectation", File = "", Line = null },
    };

    [Theory]
    [InlineData("secret")]
    [InlineData("blocker")]
    [InlineData("pull-request-level")]
    [InlineData("out-of-scope")]
    public void ADismissal_NeverAppliesToASecretABlockerAPullRequestLevelOrAnOutOfScopeFinding_AndIsCountedForANote(string kind)
    {
        var applied = BaselineDecisions.Apply([NeverDismissedFinding(kind)], Load(WriteFile(Entry())).Dismissals, out var refused);

        Assert.False(applied[0].IsSuppressed, kind);
        Assert.Null(applied[0].DecidedBy);
        Assert.Equal(1, refused);
        Assert.Equal("Baseline decisions: 1 dismissal matches a secret, Blocker, pull-request-level or out-of-scope finding and is not applied; use a policy suppression",
            BaselineDecisions.RefusedNote(refused));
        Assert.False(GateLogic.Passes(applied, MajorGate));
    }

    [Theory]
    [InlineData("PrHygiene-OutOfScope", true)]
    [InlineData("prhygiene-outofscope", true)]
    [InlineData("PRHYGIENE-OUTOFSCOPE", true)]
    [InlineData("  PrHygiene-OutOfScope\t", true)]
    [InlineData("PrHygiene-Out\u200bOfScope", true)]
    [InlineData("PrHygiene\u00ad-OutOfScope", true)]
    [InlineData("\ufeffPrHygiene-OutOfScope", true)]
    [InlineData("PrHygiene_Out_Of_Scope", true)]
    [InlineData("pr hygiene . out of scope", true)]
    [InlineData("\uff30\uff52Hygiene-OutOfScope", true)]
    [InlineData("PrHygiene-Scope", true)]
    [InlineData("PrHygiene-ScopeUnknownArea", false)]
    [InlineData("PrHygiene-Title", false)]
    [InlineData("", false)]
    public void TheOutOfScopeId_IsRecognisedWhateverTheLetterCaseWhiteSpaceInvisibleCharactersOrSeparators(string id, bool expected)
    {
        Assert.Equal(expected, PrHygieneScopeIds.IsOutOfScope(id, null));
        Assert.Equal(expected, PrHygieneScopeIds.IsOutOfScope(null, id));
        var finding = Finding(sourcePlugin: "PrHygiene") with { Id = id, Rule = "Other-Rule", Severity = Severity.Major, File = "src/billing/invoice.ts" };
        Assert.Equal(expected, BaselineDecisions.IsNeverDismissed(finding));
    }

    [Fact]
    public void ADismissalOfAnOutOfScopeFinding_InTheFile_IsIgnored_ButADismissalOfAnotherFindingStillApplies()
    {
        var outOfScope = NeverDismissedFinding("out-of-scope") with { FingerprintV2 = Fp };
        var other = Finding(OtherFp);

        var applied = BaselineDecisions.Apply([outOfScope, other], Load(WriteFile(Entry(), Entry(OtherFp))).Dismissals, out var refused);

        Assert.False(applied[0].IsSuppressed);
        Assert.Null(applied[0].DecidedBy);
        Assert.True(applied[1].IsSuppressed);
        Assert.Equal(1, refused);
        Assert.False(GateLogic.Passes([applied[0]], MajorGate));
    }

    [Fact]
    public void ADismissedSecret_DoesNotCoverADifferentSecretWithTheSameFingerprint()
    {
        // The v2 fingerprint has no line and no content: a new key in the same file has the fingerprint of the dismissed one.
        var newKey = Finding(sourcePlugin: GateLogic.SecretScanPluginName) with
        {
            Rule = "SecretScan", File = "cfg/settings.py", Severity = Severity.Blocker, Message = "Possible AWS access key.", Line = 40
        };
        var gate = new GateConfig { FailThreshold = Severity.Blocker, AdvisoryOnly = false };

        var applied = BaselineDecisions.Apply([newKey], Load(WriteFile(Entry())).Dismissals, out var refused);

        Assert.False(GateLogic.Passes(applied, gate));
        Assert.Equal(1, refused);
        Assert.Equal("Baseline decisions: 2 dismissals match a secret, Blocker, pull-request-level or out-of-scope finding and are not applied; use a policy suppression",
            BaselineDecisions.RefusedNote(2));
        Assert.Null(BaselineDecisions.RefusedNote(0));
    }

    [Fact]
    public void TheEmbeddedSchema_IsThePublishedFile()
    {
        var published = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", "baseline-decisions.schema.json"));
        using var stream = typeof(BaselineDecisions).Assembly.GetManifestResourceStream("ReviewHost.Core.baseline-decisions.schema.json");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        Assert.Equal(published, reader.ReadToEnd());
        using var schema = JsonDocument.Parse(published);
        Assert.Empty(new MiniJsonSchema(schema.RootElement).UnsupportedKeywords());
    }
}
