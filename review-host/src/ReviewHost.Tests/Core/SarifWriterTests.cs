using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class SarifWriterTests : IDisposable
{
    private readonly string _outputDir;

    public SarifWriterTests()
    {
        _outputDir = Path.Combine(Path.GetTempPath(), $"eip-sarif-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_outputDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_outputDir, true); } catch { }
    }

    private string OutputPath => Path.Combine(_outputDir, "results.sarif");

    [Fact]
    public void Write_EmptyFindings_ProducesValidSarif()
    {
        SarifWriter.Write(OutputPath, Array.Empty<Finding>(), "1.0.0");

        Assert.True(File.Exists(OutputPath));
        var json = File.ReadAllText(OutputPath);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("2.1.0", doc.RootElement.GetProperty("version").GetString());
        Assert.True(doc.RootElement.TryGetProperty("$schema", out _));
        var runs = doc.RootElement.GetProperty("runs");
        Assert.Equal(1, runs.GetArrayLength());
        var run = runs[0];
        Assert.Equal("EIP", run.GetProperty("tool").GetProperty("driver").GetProperty("name").GetString());
        Assert.Equal(0, run.GetProperty("results").GetArrayLength());
    }

    [Fact]
    public void Write_SetsTheColumnKindToUtf16CodeUnits()
    {
        SarifWriter.Write(OutputPath, Array.Empty<Finding>(), "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        Assert.Equal("utf16CodeUnits", doc.RootElement.GetProperty("runs")[0].GetProperty("columnKind").GetString());
    }

    [Fact]
    public void Write_WithFindings_ProducesCorrectResults()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "F1", Severity = Severity.Blocker, Rule = "SecretScan",
                Message = "Token found", File = "src/config.ts", Category = "Security",
                Line = 10, Suggestion = "Remove the token"
            },
            new Finding
            {
                Id = "F2", Severity = Severity.Minor, Rule = "TestExpectation",
                Message = "Missing tests", File = "src/app.ts", Category = "Quality"
            }
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");

        var json = File.ReadAllText(OutputPath);
        using var doc = JsonDocument.Parse(json);
        var run = doc.RootElement.GetProperty("runs")[0];
        var results = run.GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());

        // First result: Blocker -> error
        var r1 = results[0];
        Assert.Equal("SecretScan", r1.GetProperty("ruleId").GetString());
        Assert.Equal("error", r1.GetProperty("level").GetString());
        Assert.StartsWith("Token found", r1.GetProperty("message").GetProperty("text").GetString());
        var loc = r1.GetProperty("locations")[0].GetProperty("physicalLocation");
        Assert.Equal("src/config.ts", loc.GetProperty("artifactLocation").GetProperty("uri").GetString());
        Assert.Equal(10, loc.GetProperty("region").GetProperty("startLine").GetInt32());
        // Suggestion is embedded in message text and properties (not in fixes, which requires artifactChanges)
        Assert.Contains("Suggestion: Remove the token", r1.GetProperty("message").GetProperty("text").GetString());
        Assert.False(r1.TryGetProperty("fixes", out _));
        Assert.Equal("Remove the token", r1.GetProperty("properties").GetProperty("eip/suggestion").GetString());

        // Second result: Minor -> warning, no line
        var r2 = results[1];
        Assert.Equal("TestExpectation", r2.GetProperty("ruleId").GetString());
        Assert.Equal("warning", r2.GetProperty("level").GetString());
    }

    [Fact]
    public void Write_SeverityMapping_IsCorrect()
    {
        var findings = new[]
        {
            MakeFinding("B", Severity.Blocker),
            MakeFinding("M", Severity.Major),
            MakeFinding("m", Severity.Minor),
            MakeFinding("I", Severity.Info)
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var results = doc.RootElement.GetProperty("runs")[0].GetProperty("results");

        Assert.Equal("error", results[0].GetProperty("level").GetString());   // Blocker
        Assert.Equal("error", results[1].GetProperty("level").GetString());   // Major
        Assert.Equal("warning", results[2].GetProperty("level").GetString()); // Minor
        Assert.Equal("note", results[3].GetProperty("level").GetString());    // Info
    }

    [Fact]
    public void Write_RuleDescriptors_DeduplicateByRuleId()
    {
        var findings = new[]
        {
            MakeFinding("1", Severity.Major, "SecretScan"),
            MakeFinding("2", Severity.Minor, "SecretScan"),
            MakeFinding("3", Severity.Info, "TestExpectation")
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var driver = doc.RootElement.GetProperty("runs")[0].GetProperty("tool").GetProperty("driver");
        var rules = driver.GetProperty("rules");
        Assert.Equal(2, rules.GetArrayLength()); // SecretScan + TestExpectation
    }

    [Fact]
    public void Write_WithFingerprint_IncludesPartialFingerprints()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "FP1", Severity = Severity.Major, Rule = "SecretScan",
                Message = "Token", File = "a.ts", Category = "Sec",
                Fingerprint = "abc123def456"
            }
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var r = doc.RootElement.GetProperty("runs")[0].GetProperty("results")[0];
        var fp = r.GetProperty("partialFingerprints").GetProperty("eip/v1").GetString();
        Assert.Equal("abc123def456", fp);
    }

    [Fact]
    public void Write_WithoutFingerprint_OmitsPartialFingerprints()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "NF1", Severity = Severity.Info, Rule = "PrRisk",
                Message = "Some risk", File = "a.ts", Category = "Risk"
            }
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var r = doc.RootElement.GetProperty("runs")[0].GetProperty("results")[0];
        Assert.False(r.TryGetProperty("partialFingerprints", out _));
    }

    [Fact]
    public void Write_ToolVersionMatchesInput()
    {
        SarifWriter.Write(OutputPath, Array.Empty<Finding>(), "1.0.0-custom");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var version = doc.RootElement.GetProperty("runs")[0]
            .GetProperty("tool").GetProperty("driver").GetProperty("version").GetString();
        Assert.Equal("1.0.0-custom", version);
    }

    [Fact]
    public void ArtifactWriter_Write_CreatesSarifFile()
    {
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>());

        var sarifPath = Path.Combine(_outputDir, "results.sarif");
        Assert.True(File.Exists(sarifPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(sarifPath));
        Assert.Equal("2.1.0", doc.RootElement.GetProperty("version").GetString());
    }

    private static Finding MakeFinding(string id, Severity severity, string rule = "TestRule")
    {
        return new Finding
        {
            Id = id, Severity = severity, Rule = rule,
            Message = $"Test {id}", File = "test.ts", Category = "Test"
        };
    }

    [Fact]
    public void Write_SourcePlugin_IsAResultProperty_WhenPresent()
    {
        var findings = new[]
        {
            new Finding { Id = "A", Severity = Severity.Minor, Rule = "SecretScan", Message = "m", File = "a.ts", Category = "Sec", SourcePlugin = "SecretScan", Suggestion = "fix" },
            new Finding { Id = "B", Severity = Severity.Info, Rule = "EIP-Config", Message = "m", File = "", Category = "Config" }
        };
        SarifWriter.Write(OutputPath, findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var results = doc.RootElement.GetProperty("runs")[0].GetProperty("results");
        var props = results[0].GetProperty("properties");
        Assert.Equal("SecretScan", props.GetProperty("sourcePlugin").GetString());
        Assert.Equal("fix", props.GetProperty("eip/suggestion").GetString());
        Assert.False(results[1].TryGetProperty("properties", out _));
    }


    private static Finding WithFix(FindingFix? fix, string file = "src/orders/total.ts") => new()
    {
        Id = "Custom-no-var", Severity = Severity.Minor, Rule = "Custom-no-var", Message = "Use let.", File = file, Category = "CustomRule",
        Line = fix?.StartLine, Fix = fix, SourcePlugin = "CustomRules"
    };

    private JsonElement FirstResult(JsonDocument doc) => doc.RootElement.GetProperty("runs")[0].GetProperty("results")[0];

    [Fact]
    public void Write_FindingWithFix_WritesAnArtifactChangeThatReplacesTheLines()
    {
        var fix = new FindingFix { StartLine = 4, EndLine = 4, ReplacementText = "  let sum = 0;", Description = "Declare with let." };
        SarifWriter.Write(OutputPath, new[] { WithFix(fix) }, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var fixes = FirstResult(doc).GetProperty("fixes");
        Assert.Equal(1, fixes.GetArrayLength());
        Assert.Equal("Declare with let.", fixes[0].GetProperty("description").GetProperty("text").GetString());
        var change = Assert.Single(fixes[0].GetProperty("artifactChanges").EnumerateArray());
        Assert.Equal("src/orders/total.ts", change.GetProperty("artifactLocation").GetProperty("uri").GetString());
        var replacement = Assert.Single(change.GetProperty("replacements").EnumerateArray());
        // The deleted region is the whole line with its line break: column 1 of line 4 up to column 1 of line 5.
        var region = replacement.GetProperty("deletedRegion");
        Assert.Equal(4, region.GetProperty("startLine").GetInt32());
        Assert.Equal(1, region.GetProperty("startColumn").GetInt32());
        Assert.Equal(5, region.GetProperty("endLine").GetInt32());
        Assert.Equal(1, region.GetProperty("endColumn").GetInt32());
        Assert.Equal("  let sum = 0;\n", replacement.GetProperty("insertedContent").GetProperty("text").GetString());
    }

    [Fact]
    public void Write_FixOnTheLastLineOfAFileWithoutAFinalNewline_EndsTheRegionAtTheEndOfTheLine()
    {
        var fix = new FindingFix { StartLine = 4, EndLine = 4, ReplacementText = "  let sum = 0;", FinalLineLength = 15 };
        SarifWriter.Write(OutputPath, new[] { WithFix(fix) }, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var replacement = FirstResult(doc).GetProperty("fixes")[0].GetProperty("artifactChanges")[0].GetProperty("replacements")[0];
        var region = replacement.GetProperty("deletedRegion");
        Assert.Equal(4, region.GetProperty("startLine").GetInt32());
        Assert.Equal(1, region.GetProperty("startColumn").GetInt32());
        Assert.Equal(4, region.GetProperty("endLine").GetInt32());
        Assert.Equal(16, region.GetProperty("endColumn").GetInt32());
        Assert.Equal("  let sum = 0;", replacement.GetProperty("insertedContent").GetProperty("text").GetString());
    }

    [Fact]
    public void Write_RemovingTheLastLineOfAFileWithoutAFinalNewline_InsertsNothing()
    {
        var fix = new FindingFix { StartLine = 2, EndLine = 3, ReplacementText = "", FinalLineLength = 6 };
        SarifWriter.Write(OutputPath, new[] { WithFix(fix) }, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var replacement = FirstResult(doc).GetProperty("fixes")[0].GetProperty("artifactChanges")[0].GetProperty("replacements")[0];
        var region = replacement.GetProperty("deletedRegion");
        Assert.Equal(3, region.GetProperty("endLine").GetInt32());
        Assert.Equal(7, region.GetProperty("endColumn").GetInt32());
        Assert.Equal("", replacement.GetProperty("insertedContent").GetProperty("text").GetString());
    }

    [Fact]
    public void Write_FixWithEmptyText_InsertsNothing()
    {
        SarifWriter.Write(OutputPath, new[] { WithFix(new FindingFix { StartLine = 7, EndLine = 7, ReplacementText = "" }) }, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var fixes = FirstResult(doc).GetProperty("fixes");
        var replacement = fixes[0].GetProperty("artifactChanges")[0].GetProperty("replacements")[0];
        Assert.Equal("", replacement.GetProperty("insertedContent").GetProperty("text").GetString());
        Assert.Equal(8, replacement.GetProperty("deletedRegion").GetProperty("endLine").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(fixes[0].GetProperty("description").GetProperty("text").GetString()));
    }

    [Fact]
    public void Write_MultiLineFix_CoversTheRangeAndKeepsTheLinesInTheInsertedContent()
    {
        var fix = new FindingFix { StartLine = 3, EndLine = 5, ReplacementText = "a\r\nb" };
        SarifWriter.Write(OutputPath, new[] { WithFix(fix, "src\\orders\\total.ts") }, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var change = FirstResult(doc).GetProperty("fixes")[0].GetProperty("artifactChanges")[0];
        // A finding's file is a git key, in which a backslash is part of a name, so it is encoded and not read as a folder separator.
        Assert.Equal("src%5Corders%5Ctotal.ts", change.GetProperty("artifactLocation").GetProperty("uri").GetString());
        var replacement = change.GetProperty("replacements")[0];
        Assert.Equal(6, replacement.GetProperty("deletedRegion").GetProperty("endLine").GetInt32());
        Assert.Equal("a\nb\n", replacement.GetProperty("insertedContent").GetProperty("text").GetString());
    }

    [Fact]
    public void Write_FindingWithoutFix_HasNoFixesProperty()
    {
        SarifWriter.Write(OutputPath, new[] { WithFix(null) }, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        Assert.False(FirstResult(doc).TryGetProperty("fixes", out _));
    }

    [Fact]
    public void Write_FixWithoutAFile_IsNotWritten()
    {
        SarifWriter.Write(OutputPath, new[] { WithFix(new FindingFix { StartLine = 1, EndLine = 1, ReplacementText = "x" }, "") }, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        Assert.False(FirstResult(doc).TryGetProperty("fixes", out _));
    }

    // Suppressions (SARIF 2.1.0 result.suppressions)

    private static Finding Suppressed(string source, string? reason, string rule = "Custom-no-var", Severity severity = Severity.Minor, string file = "src/orders/total.ts", string? decidedBy = null) => new()
    {
        Id = "S-" + source, Severity = severity, Rule = rule, Message = "Use let.", File = file, Category = "CustomRule", Line = 4,
        SourcePlugin = rule == "SecretScan" ? "SecretScan" : "CustomRules",
        IsSuppressed = true, SuppressionSource = source, SuppressionReason = reason, DecidedBy = decidedBy
    };

    private JsonElement WriteOne(Finding finding)
    {
        SarifWriter.Write(OutputPath, new[] { finding }, "1.0.0");
        return JsonDocument.Parse(File.ReadAllText(OutputPath)).RootElement.GetProperty("runs")[0].GetProperty("results")[0];
    }

    /// <summary>The shape SARIF 2.1.0 gives a suppression object: kind and status from their enumerations, a string justification, a property bag, nothing else.</summary>
    private static void AssertSarifSuppression(JsonElement suppression, string kind, string? justification)
    {
        Assert.Equal(JsonValueKind.Object, suppression.ValueKind);
        var allowed = new HashSet<string> { "kind", "status", "justification", "properties" };
        foreach (var member in suppression.EnumerateObject())
            Assert.Contains(member.Name, allowed);
        Assert.Contains(suppression.GetProperty("kind").GetString(), new[] { "inSource", "external" });
        Assert.Equal(kind, suppression.GetProperty("kind").GetString());
        Assert.Equal("accepted", suppression.GetProperty("status").GetString());
        if (justification == null)
            Assert.False(suppression.TryGetProperty("justification", out _));
        else
            Assert.Equal(justification, suppression.GetProperty("justification").GetString());
    }

    [Fact]
    public void Write_PolicySuppression_IsExternalAndAccepted_WithTheReason()
    {
        var result = WriteOne(Suppressed("policy", "Vendored sample, reviewed"));

        var suppressions = result.GetProperty("suppressions");
        Assert.Equal(1, suppressions.GetArrayLength());
        AssertSarifSuppression(suppressions[0], "external", "Vendored sample, reviewed");
        Assert.Equal("policy", suppressions[0].GetProperty("properties").GetProperty("eip/source").GetString());
        Assert.False(suppressions[0].GetProperty("properties").TryGetProperty("eip/decidedBy", out _));
    }

    [Fact]
    public void Write_InlineSuppression_IsInSource()
    {
        var result = WriteOne(Suppressed("inline", "Inline eip-ignore:Custom-no-var"));

        AssertSarifSuppression(result.GetProperty("suppressions")[0], "inSource", "Inline eip-ignore:Custom-no-var");
    }

    [Fact]
    public void Write_DecisionSuppression_IsExternal_AndNamesTheReviewer()
    {
        var result = WriteOne(Suppressed(BaselineDecisions.SuppressionSource, "Synthetic value in a fixture", decidedBy: "acme-reviewer"));

        var suppression = result.GetProperty("suppressions")[0];
        AssertSarifSuppression(suppression, "external", "Synthetic value in a fixture");
        Assert.Equal("decision", suppression.GetProperty("properties").GetProperty("eip/source").GetString());
        Assert.Equal("acme-reviewer", suppression.GetProperty("properties").GetProperty("eip/decidedBy").GetString());
    }

    [Fact]
    public void Write_ASuppressedResultStaysInTheRun_AndKeepsItsLevelAndLocation()
    {
        var result = WriteOne(Suppressed("policy", "ok"));

        Assert.Equal("warning", result.GetProperty("level").GetString());
        Assert.Equal("src/orders/total.ts", result.GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("artifactLocation").GetProperty("uri").GetString());
    }

    [Fact]
    public void Write_ActiveFinding_HasNoSuppressions()
    {
        var finding = Suppressed("policy", "x") with { IsSuppressed = false, SuppressionSource = null, SuppressionReason = null };

        Assert.False(WriteOne(finding).TryGetProperty("suppressions", out _));
    }

    [Fact]
    public void Write_SuppressionWithoutAReason_HasNoJustification()
    {
        AssertSarifSuppression(WriteOne(Suppressed("policy", null)).GetProperty("suppressions")[0], "external", null);
        AssertSarifSuppression(WriteOne(Suppressed("policy", "  \n\t ")).GetProperty("suppressions")[0], "external", null);
    }

    [Fact]
    public void Write_SecretScanFinding_IsNeverSuppressed()
    {
        var result = WriteOne(Suppressed("policy", "accepted", rule: "SecretScan", severity: Severity.Minor));

        Assert.False(result.TryGetProperty("suppressions", out _));
    }

    [Fact]
    public void Write_BlockerFinding_IsNeverSuppressed()
    {
        foreach (var source in new[] { "policy", "inline", "decision" })
            Assert.False(WriteOne(Suppressed(source, "accepted", severity: Severity.Blocker)).TryGetProperty("suppressions", out _));
    }

    [Fact]
    public void IsRecordedAsSuppressed_RefusesAFindingWithoutAFile()
    {
        Assert.False(SarifWriter.IsRecordedAsSuppressed(Suppressed("policy", "x", file: "")));
        Assert.True(SarifWriter.IsRecordedAsSuppressed(Suppressed("policy", "x")));
    }

    [Fact]
    public void Write_Justification_IsCutAtTheCap_OnATextElementBoundary()
    {
        var reason = new string('a', 150) + string.Concat(Enumerable.Repeat("\U0001F600", 100));
        var justification = WriteOne(Suppressed("policy", reason)).GetProperty("suppressions")[0].GetProperty("justification").GetString()!;

        Assert.True(justification.Length <= SarifWriter.MaxJustificationLength);
        Assert.EndsWith("...", justification);
        var body = justification[..^3];
        Assert.False(char.IsHighSurrogate(body[^1]), "the cut must not split a surrogate pair");
    }

    [Fact]
    public void Write_Justification_ShortReasonIsUnchanged_AndALongReasonOfTheCapIsNotCut()
    {
        var exact = new string('a', SarifWriter.MaxJustificationLength);
        Assert.Equal(exact, SarifWriter.Justification(exact));
        Assert.Equal("Reviewed and accepted", SarifWriter.Justification("  Reviewed and accepted  "));
    }

    [Fact]
    public void Write_Justification_RemovesControlAndFormatCharacters()
    {
        var reason = "line one\nline two\u202Egnp.exe\u200Bhidden\u0000end";
        var justification = WriteOne(Suppressed("policy", reason)).GetProperty("suppressions")[0].GetProperty("justification").GetString()!;

        Assert.DoesNotContain('\n', justification);
        Assert.DoesNotContain('\u202E', justification);
        Assert.DoesNotContain('\u200B', justification);
        Assert.DoesNotContain('\0', justification);
        Assert.StartsWith("line one line two", justification);
    }

    [Fact]
    public void Write_Justification_HidesCredentialShapes()
    {
        // Assembled at run time so that no file holds a credential-shaped value.
        var awsLike = "AKIA" + new string('A', 16);
        var patLike = "ghp_" + new string('b', 30);
        var longRun = "q1" + new string('z', 40);
        var reason = $"key {awsLike} and {patLike}, bearer abcdefgh12345678, password=hunter2, {longRun}";

        var justification = WriteOne(Suppressed("policy", reason)).GetProperty("suppressions")[0].GetProperty("justification").GetString()!;
        var wholeFile = File.ReadAllText(OutputPath);

        foreach (var secret in new[] { awsLike, patLike, "abcdefgh12345678", "hunter2", longRun })
        {
            Assert.DoesNotContain(secret, justification);
            Assert.DoesNotContain(secret, wholeFile);
        }
        Assert.Contains(PolicySecretMasker.Mask, justification);
    }

    [Fact]
    public void Write_Justification_ASecretCutByTheCapIsStillHidden()
    {
        var patLike = "ghp_" + new string('c', 30);
        var reason = new string('x', 190) + " " + patLike;

        var justification = SarifWriter.Justification(reason);

        Assert.DoesNotContain("ghp_", justification);
        Assert.True(justification.Length <= SarifWriter.MaxJustificationLength);
    }

    [Fact]
    public void Write_Justification_ACredentialStraddlingTheInputBoundIsHidden()
    {
        // Assembled at run time so that no file holds a credential-shaped value.
        var token = "ghp_" + new string('d', 36);
        var bound = SarifWriter.MaxJustificationInput;
        foreach (var offset in new[] { 1, 4, 10, 20, 35 })
        {
            // Zero-width characters fill the input up to the bound and vanish when the text is cleaned, so the token starts the justification
            // while the raw text has the bound `offset` characters into it.
            var padded = new string('\u200B', bound - offset) + token + " end";
            var justification = SarifWriter.Justification(padded);
            Assert.DoesNotContain("ghp_", justification);
            Assert.DoesNotContain(token[..8], justification);
            Assert.Equal(PolicySecretMasker.Mask + " end", justification);

            // Words fill the input up to the bound, so the token starts one character after a space and the bound falls `offset` characters into it.
            var prefix = string.Concat(Enumerable.Repeat("word ", bound))[..(bound - offset - 1)] + " ";
            var bounded = SarifWriter.BoundInput(prefix + token + " end");
            Assert.True(bounded.Length <= bound);
            Assert.DoesNotContain("ghp_", bounded);
        }
    }

    [Fact]
    public void BoundInput_CutsAtWhitespace_AndKeepsAShortOrCleanlyEndingText()
    {
        var bound = SarifWriter.MaxJustificationInput;
        Assert.Equal("short", SarifWriter.BoundInput("short"));
        var exact = new string('a', bound);
        Assert.Equal(exact, SarifWriter.BoundInput(exact));
        Assert.Equal(exact, SarifWriter.BoundInput(exact + " tail"));
        Assert.Equal("one two", SarifWriter.BoundInput("one two " + new string('a', bound)));
        Assert.Equal("", SarifWriter.BoundInput(new string('a', bound + 1)));
    }

    [Theory]
    [InlineData('\u00A0')]
    [InlineData('\u3000')]
    [InlineData('\u2003')]
    public void BoundInput_TreatsUnicodeWhitespaceAsABreak(char space)
    {
        var bound = SarifWriter.MaxJustificationInput;
        Assert.Equal("one two", SarifWriter.BoundInput("one two" + space + new string('a', bound)));
        var exact = new string('a', bound);
        Assert.Equal(exact, SarifWriter.BoundInput(exact + space + "tail"));
        Assert.Equal("", SarifWriter.BoundInput(space + new string('a', bound)));
    }

    [Fact]
    public void BoundInput_WithAWordLengthBound_CutsAtUnicodeWhitespaceToo()
    {
        Assert.Equal("ab", SarifWriter.BoundInput("ab\u00A0cdefgh", 5));
        Assert.Equal("ab", SarifWriter.BoundInput("ab\u3000cdefgh", 5));
    }

    [Fact]
    public void Write_Justification_AHugeReasonIsBoundedAndStillWritten()
    {
        var reason = string.Concat(Enumerable.Repeat("word ", 100_000));

        var justification = SarifWriter.Justification(reason);

        Assert.True(justification.Length <= SarifWriter.MaxJustificationLength);
        Assert.StartsWith("word word", justification);
    }

    [Fact]
    public void Write_DecidedBy_IsStrippedOfControlCharacters_AndCut()
    {
        var login = new string('u', 300) + "\n@evil";
        var result = WriteOne(Suppressed("decision", "ok", decidedBy: login));

        var written = result.GetProperty("suppressions")[0].GetProperty("properties").GetProperty("eip/decidedBy").GetString()!;
        Assert.Equal(100, written.Length);
        Assert.DoesNotContain('\n', written);
    }

    [Fact]
    public void Write_UnknownSuppressionSource_IsExternal()
    {
        AssertSarifSuppression(WriteOne(Suppressed("something-else", "r")).GetProperty("suppressions")[0], "external", "r");
        AssertSarifSuppression(WriteOne(Suppressed("", "r")).GetProperty("suppressions")[0], "external", "r");
    }

    [Fact]
    public void ArtifactWriter_WritesSuppressionsForEverySource_AndFindingsJsonAgrees()
    {
        var findings = new[]
        {
            Suppressed("policy", "Policy reason") with { Id = "P" },
            Suppressed("inline", "Inline eip-ignore:Custom-no-var") with { Id = "I" },
            Suppressed("decision", "Decision reason", decidedBy: "acme-reviewer") with { Id = "D" },
            Suppressed("policy", "Not for a secret", rule: "SecretScan") with { Id = "S" },
            Suppressed("policy", "Active") with { Id = "A", IsSuppressed = false, SuppressionSource = null, SuppressionReason = null }
        };
        ArtifactWriter.Write(_outputDir, findings);

        using var sarif = JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDir, "results.sarif")));
        var results = sarif.RootElement.GetProperty("runs")[0].GetProperty("results");
        Assert.Equal(5, results.GetArrayLength());
        var kinds = results.EnumerateArray()
            .Select(r => r.TryGetProperty("suppressions", out var s) ? s[0].GetProperty("kind").GetString() : null)
            .ToArray();
        Assert.Equal(new[] { "external", "inSource", "external", null, null }, kinds);

        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDir, "findings.json")));
        var suppressedInJson = json.RootElement.GetProperty("findings").EnumerateArray().Count(f => f.GetProperty("IsSuppressed").GetBoolean());
        Assert.Equal(4, suppressedInJson);
    }

    // A file whose valid name reads like git's quoted form of a lossy name is keyed with a leading slash (/"\377"). SARIF names it by its real name,
    // not as a path from the root, with each folder level percent-encoded so its backslash and quotes are not read as separators.
    [Fact]
    public void Write_NamesAMarkedKey_ByItsRealName()
    {
        var findings = new[]
        {
            new Finding { Id = "F1", Severity = Severity.Minor, Rule = "R", Message = "m", File = "/\"\\377\"", Category = "Quality", Line = 1 },
            new Finding { Id = "F2", Severity = Severity.Minor, Rule = "R", Message = "m", File = "/\"src/caf\\351.js\"", Category = "Quality", Line = 1 }
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var uris = doc.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray()
            .Select(r => r.GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("artifactLocation").GetProperty("uri").GetString())
            .ToArray();
        Assert.Equal(new[] { "%22%5C377%22", "%22src/caf%5C351.js%22" }, uris);
    }

    // The fix of a finding on a marked key names the same real name as its location, percent-encoded, not /"\377" nor a path with the backslash as /.
    [Fact]
    public void Write_NamesAMarkedKey_ByItsRealName_InTheFixToo()
    {
        var fix = new FindingFix { StartLine = 1, EndLine = 1, ReplacementText = "x" };
        var findings = new[] { new Finding { Id = "F1", Severity = Severity.Minor, Rule = "R", Message = "m", File = "/\"\\377\"", Category = "Quality", Line = 1, Fix = fix } };

        SarifWriter.Write(OutputPath, findings, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var result = doc.RootElement.GetProperty("runs")[0].GetProperty("results")[0];
        Assert.Equal("%22%5C377%22", result.GetProperty("fixes")[0].GetProperty("artifactChanges")[0].GetProperty("artifactLocation").GetProperty("uri").GetString());
    }

    // The artifact URI is the real name with every byte outside the unreserved characters of RFC 3986 percent-encoded and / kept between folder levels.
    // A name of only those characters is written unchanged. A backslash is part of a name, a name that is not valid UTF-8 is written as its real bytes,
    // and a key with a / in front as its real name. The fix of a finding names the same URI as its location.
    [Theory]
    [InlineData("src/app.ts", "src/app.ts")]
    [InlineData("a-b_c.d~e/F9.txt", "a-b_c.d~e/F9.txt")]
    [InlineData("src/a b.cs", "src/a%20b.cs")]
    [InlineData("src/100%.txt", "src/100%25.txt")]
    [InlineData("src/a#b?.cs", "src/a%23b%3F.cs")]
    [InlineData("src\\a.cs", "src%5Ca.cs")]
    [InlineData("src/caf\u00e9.cs", "src/caf%C3%A9.cs")]
    [InlineData("\"src/bad\\377.js\"", "src/bad%FF.js")]
    [InlineData("\"\\377\"", "%FF")]
    [InlineData("/\"\\377\"", "%22%5C377%22")]
    [InlineData("%22%5C377%22", "%2522%255C377%2522")]
    public void Write_PercentEncodesEachFolderLevel_OfTheRealName(string file, string uri)
    {
        var fix = new FindingFix { StartLine = 1, EndLine = 1, ReplacementText = "x" };
        var findings = new[] { new Finding { Id = "F1", Severity = Severity.Minor, Rule = "R", Message = "m", File = file, Category = "Quality", Line = 1, Fix = fix } };

        SarifWriter.Write(OutputPath, findings, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var result = doc.RootElement.GetProperty("runs")[0].GetProperty("results")[0];
        Assert.Equal(uri, result.GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("artifactLocation").GetProperty("uri").GetString());
        Assert.Equal(uri, result.GetProperty("fixes")[0].GetProperty("artifactChanges")[0].GetProperty("artifactLocation").GetProperty("uri").GetString());
    }
}
