using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Core;

public class SuppressionEngineTests : IDisposable
{
    private readonly string _repoRoot;

    public SuppressionEngineTests()
    {
        _repoRoot = Path.Combine(Path.GetTempPath(), $"eip-supp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_repoRoot, true); } catch { }
    }

    private void WriteFile(string relPath, string content)
    {
        var full = Path.Combine(_repoRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static Finding MakeFinding(string rule, string file, int? line = null) => new()
    {
        Id = $"{rule}-1", Severity = Severity.Major, Rule = rule,
        Message = $"Finding from {rule}", File = file, Category = "Test",
        Line = line
    };

    // --- Unsafe changed files ---

    [SymlinkFact]
    public void InlineSuppression_SymlinkedChangedFile_IsNotReadAndIsCounted()
    {
        WriteFile("real.ts", "const secret = 'key'; // eip-ignore:SecretScan\n");
        File.CreateSymbolicLink(Path.Combine(_repoRoot, "link.ts"), Path.Combine(_repoRoot, "real.ts"));
        File.CreateSymbolicLink(Path.Combine(_repoRoot, "link2.ts"), Path.Combine(_repoRoot, "real.ts"));
        var findings = new[] { MakeFinding("SecretScan", "link.ts", 1) };

        var skips = new SafeReadSkips();

        var result = SuppressionEngine.Apply(findings, _repoRoot, ["link.ts", "link2.ts"], [], readSkips: skips);

        Assert.False(result.First(f => f.Rule == "SecretScan").IsSuppressed);
        Assert.DoesNotContain(result, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Equal(2, skips.SymbolicLinks);
    }

    [SymlinkFact]
    public void InlineSuppressionsDisabled_SymlinkedChangedFile_IsNotCounted()
    {
        WriteFile("real.ts", "// eip-ignore:SecretScan\n");
        File.CreateSymbolicLink(Path.Combine(_repoRoot, "link.ts"), Path.Combine(_repoRoot, "real.ts"));

        var skips = new SafeReadSkips();

        var result = SuppressionEngine.Apply([], _repoRoot, ["link.ts"], [], allowInline: false, readSkips: skips);

        Assert.Empty(result);
        Assert.Equal(1, skips.SymbolicLinks);
    }

    [Fact]
    public void InlineSuppression_OversizeChangedFile_IsNotRead()
    {
        WriteFile("big.ts", "// eip-ignore:SecretScan\n" + new string('x', (int)CustomRuleLimits.MaxFileBytes + 10));
        var findings = new[] { MakeFinding("SecretScan", "big.ts", 1) };

        var skips = new SafeReadSkips();

        var result = SuppressionEngine.Apply(findings, _repoRoot, ["big.ts"], [], readSkips: skips);

        Assert.False(result.First(f => f.Rule == "SecretScan").IsSuppressed);
        Assert.DoesNotContain(result, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Equal(1, skips.TooLarge);
    }

    // --- Inline suppression tests ---

    [Fact]
    public void InlineSuppression_SameLine_SuppressesFinding()
    {
        WriteFile("src/app.ts", "const secret = 'key'; // eip-ignore:SecretScan\n");
        var findings = new[] { MakeFinding("SecretScan", "src/app.ts", 1) };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "src/app.ts" },
            Array.Empty<PolicySuppression>());

        Assert.Single(result);
        Assert.True(result[0].IsSuppressed);
        Assert.Equal("inline", result[0].SuppressionSource);
        Assert.Contains("eip-ignore:SecretScan", result[0].SuppressionReason);
    }

    [Fact]
    public void InlineSuppression_LineAbove_SuppressesFinding()
    {
        WriteFile("src/app.ts", "// eip-ignore:SecretScan\nconst secret = 'key';\n");
        var findings = new[] { MakeFinding("SecretScan", "src/app.ts", 2) };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "src/app.ts" },
            Array.Empty<PolicySuppression>());

        Assert.Single(result);
        Assert.True(result[0].IsSuppressed);
    }

    [Fact]
    public void InlineSuppression_HashComment_SuppressesFinding()
    {
        WriteFile("config.yml", "password: hunter2 # eip-ignore:SecretScan\n");
        var findings = new[] { MakeFinding("SecretScan", "config.yml", 1) };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "config.yml" },
            Array.Empty<PolicySuppression>());

        Assert.Single(result);
        Assert.True(result[0].IsSuppressed);
    }

    [Fact]
    public void InlineSuppression_Wildcard_SuppressesAllRules()
    {
        WriteFile("src/app.ts", "const x = 1; // eip-ignore:*\n");
        var findings = new[]
        {
            MakeFinding("SecretScan", "src/app.ts", 1),
            MakeFinding("PrRisk", "src/app.ts", 1)
        };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "src/app.ts" },
            Array.Empty<PolicySuppression>());

        Assert.Equal(2, result.Count);
        Assert.All(result, f => Assert.True(f.IsSuppressed));
    }

    [Fact]
    public void InlineSuppression_WrongRule_DoesNotSuppress()
    {
        WriteFile("src/app.ts", "const x = 1; // eip-ignore:PrRisk\n");
        var findings = new[] { MakeFinding("SecretScan", "src/app.ts", 1) };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "src/app.ts" },
            Array.Empty<PolicySuppression>());

        Assert.Single(result);
        Assert.False(result[0].IsSuppressed);
    }

    [Fact]
    public void InlineSuppression_NoLine_NotSuppressed()
    {
        WriteFile("src/app.ts", "// eip-ignore:SecretScan\nconst secret = 'key';\n");
        var findings = new[] { MakeFinding("SecretScan", "src/app.ts", line: null) };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "src/app.ts" },
            Array.Empty<PolicySuppression>());

        Assert.Single(result);
        Assert.False(result[0].IsSuppressed);
    }

    // --- Policy-level suppression tests ---

    [Fact]
    public void PolicySuppression_ExactRule_SuppressesFinding()
    {
        var findings = new[] { MakeFinding("SecretScan", "src/config.ts", 5) };
        var policy = new[]
        {
            new PolicySuppression { Rule = "SecretScan", Reason = "Known false positive" }
        };

        var result = SuppressionEngine.Apply(findings, _repoRoot, Array.Empty<string>(), policy);

        Assert.Single(result);
        Assert.True(result[0].IsSuppressed);
        Assert.Equal("policy", result[0].SuppressionSource);
        Assert.Equal("Known false positive", result[0].SuppressionReason);
    }

    [Fact]
    public void PolicySuppression_WithFileGlob_MatchesCorrectFiles()
    {
        var findings = new[]
        {
            MakeFinding("SecretScan", "docs/examples/config.yml", 1),
            MakeFinding("SecretScan", "src/real-config.yml", 1)
        };
        var policy = new[]
        {
            new PolicySuppression { Rule = "SecretScan", FileGlob = "docs/examples/**", Reason = "Example creds" }
        };

        var result = SuppressionEngine.Apply(findings, _repoRoot, Array.Empty<string>(), policy);

        Assert.Equal(2, result.Count);
        Assert.True(result[0].IsSuppressed);   // docs/examples matches
        Assert.False(result[1].IsSuppressed);   // src/real-config does not
    }

    [Fact]
    public void PolicySuppression_Expired_DoesNotSuppress()
    {
        var findings = new[] { MakeFinding("SecretScan", "config.yml", 1) };
        var policy = new[]
        {
            new PolicySuppression
            {
                Rule = "SecretScan",
                Reason = "Temporary",
                Expires = new DateTime(2029, 1, 1)
            }
        };

        var result = SuppressionEngine.Apply(findings, _repoRoot, Array.Empty<string>(), policy,
            referenceDate: new DateTime(2030, 1, 1));

        Assert.Single(result);
        Assert.False(result[0].IsSuppressed);
    }

    [Fact]
    public void PolicySuppression_NotExpired_SuppressesFinding()
    {
        var findings = new[] { MakeFinding("SecretScan", "config.yml", 1) };
        var policy = new[]
        {
            new PolicySuppression
            {
                Rule = "SecretScan",
                Reason = "Temporary",
                Expires = new DateTime(2031, 6, 1)
            }
        };

        var result = SuppressionEngine.Apply(findings, _repoRoot, Array.Empty<string>(), policy,
            referenceDate: new DateTime(2030, 1, 1));

        Assert.Single(result);
        Assert.True(result[0].IsSuppressed);
    }

    [Fact]
    public void PolicySuppression_WildcardRule_SuppressesAllRules()
    {
        var findings = new[]
        {
            MakeFinding("SecretScan", "test.ts", 1),
            MakeFinding("PrRisk", "test.ts", 1)
        };
        var policy = new[]
        {
            new PolicySuppression { Rule = "*", FileGlob = "test.ts", Reason = "Test file" }
        };

        var result = SuppressionEngine.Apply(findings, _repoRoot, Array.Empty<string>(), policy);

        Assert.All(result, f => Assert.True(f.IsSuppressed));
    }

    // --- Priority: inline over policy ---

    [Fact]
    public void InlineSuppression_TakesPriorityOverPolicy()
    {
        WriteFile("src/app.ts", "const x = 1; // eip-ignore:SecretScan\n");
        var findings = new[] { MakeFinding("SecretScan", "src/app.ts", 1) };
        var policy = new[]
        {
            new PolicySuppression { Rule = "SecretScan", Reason = "Policy reason" }
        };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "src/app.ts" }, policy);

        Assert.Single(result);
        Assert.True(result[0].IsSuppressed);
        Assert.Equal("inline", result[0].SuppressionSource); // inline wins
    }

    // --- Gate logic integration ---

    [Fact]
    public void GateLogic_IgnoresSuppressedFindings()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "S1", Severity = Severity.Blocker, Rule = "SecretScan",
                Message = "Token", File = "a.ts", Category = "Sec",
                IsSuppressed = true, SuppressionReason = "test", SuppressionSource = "policy"
            }
        };
        var gate = new GateConfig { FailThreshold = Severity.Blocker, AdvisoryOnly = false };

        Assert.True(GateLogic.Passes(findings, gate));
    }

    [Fact]
    public void GateLogic_ActiveFindingsStillFail()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "S1", Severity = Severity.Blocker, Rule = "SecretScan",
                Message = "Token", File = "a.ts", Category = "Sec"
            }
        };
        var gate = new GateConfig { FailThreshold = Severity.Blocker, AdvisoryOnly = false };

        Assert.False(GateLogic.Passes(findings, gate));
    }

    // --- Empty cases ---

    [Fact]
    public void EmptyFindings_ReturnsEmpty()
    {
        var result = SuppressionEngine.Apply(Array.Empty<Finding>(), _repoRoot,
            Array.Empty<string>(), Array.Empty<PolicySuppression>());

        Assert.Empty(result);
    }

    [Fact]
    public void NoSuppressions_FindingsUnchanged()
    {
        var findings = new[] { MakeFinding("SecretScan", "a.ts", 1) };

        var result = SuppressionEngine.Apply(findings, _repoRoot,
            Array.Empty<string>(), Array.Empty<PolicySuppression>());

        Assert.Single(result);
        Assert.False(result[0].IsSuppressed);
    }

    // --- Inline suppressions switch ---

    [Fact]
    public void AllowInlineTrue_MarkerSuppresses_NoConfigNote()
    {
        WriteFile("src/app.ts", "const secret = 'key'; // eip-ignore:SecretScan\n");
        var findings = new[] { MakeFinding("SecretScan", "src/app.ts", 1) };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "src/app.ts" },
            Array.Empty<PolicySuppression>(), allowInline: true);

        Assert.Single(result);
        Assert.True(result[0].IsSuppressed);
        Assert.DoesNotContain(result, f => f.Rule == GateLogic.ConfigurationRule);
    }

    [Fact]
    public void AllowInlineFalse_MarkerIgnored_FindingStaysAndConfigNoteAppears()
    {
        WriteFile("src/app.ts", "// eip-ignore:SecretScan\nconst secret = 'key'; // eip-ignore:SecretScan\n");
        var findings = new[] { MakeFinding("SecretScan", "src/app.ts", 2) };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "src/app.ts" },
            Array.Empty<PolicySuppression>(), allowInline: false);

        Assert.Equal(2, result.Count);
        Assert.False(result[0].IsSuppressed);
        var note = Assert.Single(result, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Equal(Severity.Info, note.Severity);
        Assert.Contains("2 eip-ignore marker(s)", note.Message);
    }

    [Fact]
    public void AllowInlineFalse_NoMarkers_NoConfigNote()
    {
        WriteFile("src/app.ts", "const x = 1;\n");
        var findings = new[] { MakeFinding("SecretScan", "src/app.ts", 1) };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "src/app.ts" },
            Array.Empty<PolicySuppression>(), allowInline: false);

        Assert.Single(result);
        Assert.False(result[0].IsSuppressed);
    }

    [Fact]
    public void AllowInlineFalse_MarkersButNoFindings_StillEmitsConfigNote()
    {
        WriteFile("src/app.ts", "// eip-ignore:*\n");

        var result = SuppressionEngine.Apply(Array.Empty<Finding>(), _repoRoot, new[] { "src/app.ts" },
            Array.Empty<PolicySuppression>(), allowInline: false);

        var note = Assert.Single(result);
        Assert.Equal(GateLogic.ConfigurationRule, note.Rule);
        Assert.Contains("1 eip-ignore marker(s)", note.Message);
    }

    [Fact]
    public void AllowInlineFalse_PolicySuppressionsStillApply()
    {
        WriteFile("src/app.ts", "const secret = 'key'; // eip-ignore:SecretScan\n");
        var findings = new[] { MakeFinding("SecretScan", "src/app.ts", 1) };
        var policy = new[] { new PolicySuppression { Rule = "SecretScan", FileGlob = "src/**", Reason = "Fixture" } };

        var result = SuppressionEngine.Apply(findings, _repoRoot, new[] { "src/app.ts" }, policy, allowInline: false);

        Assert.True(result[0].IsSuppressed);
        Assert.Equal("policy", result[0].SuppressionSource);
    }

    [Theory]
    [InlineData("inlineSuppressions:\n  enabled: false\n", false)]
    [InlineData("inlineSuppressions:\n  enabled: true\n", true)]
    [InlineData("inlineSuppressions: {}\n", true)]
    [InlineData("gate:\n  advisoryOnly: true\n", true)]
    public void LoadInlineSuppressionsEnabled_ReadsSection_DefaultsToTrue(string yaml, bool expected)
    {
        var path = Path.Combine(_repoRoot, "policy.yml");
        File.WriteAllText(path, yaml);

        Assert.Equal(expected, PolicyLoader.LoadInlineSuppressionsEnabled(path));
    }

    [Fact]
    public void LoadInlineSuppressionsEnabled_MissingFile_IsTrue()
    {
        Assert.True(PolicyLoader.LoadInlineSuppressionsEnabled(Path.Combine(_repoRoot, "absent.yml")));
    }

    [Fact]
    public void LoadInlineSuppressionsEnabled_ListSuppressionsKeepWorking()
    {
        var path = Path.Combine(_repoRoot, "policy.yml");
        File.WriteAllText(path, "suppressions:\n  - rule: SecretScan\n    reason: Fixture\ninlineSuppressions:\n  enabled: false\n");

        Assert.False(PolicyLoader.LoadInlineSuppressionsEnabled(path));
        Assert.Single(PolicyLoader.LoadSuppressions(path));
    }

    // --- File-level markers ---

    private IReadOnlyList<Finding> ApplyFile(string content, Finding[] findings, bool allowInline = true, PolicySuppression[]? policy = null, string file = "src/a.ts")
    {
        WriteFile(file, content);
        return SuppressionEngine.Apply(findings, _repoRoot, [file], policy ?? [], allowInline: allowInline);
    }

    [Fact]
    public void FileMarker_SuppressesFindingsWithoutALine()
    {
        var findings = new[] { MakeFinding("ArchitectureBoundary", "src/a.ts"), MakeFinding("TestExpectation", "src/a.ts") };

        var result = ApplyFile("// eip-ignore-file: ArchitectureBoundary, TestExpectation\nconst a = 1;\n", findings);

        Assert.All(result, f => Assert.True(f.IsSuppressed));
        Assert.All(result, f => Assert.Equal("inline", f.SuppressionSource));
        Assert.Equal("Inline eip-ignore-file:ArchitectureBoundary", result[0].SuppressionReason);
    }

    [Fact]
    public void FileMarker_SuppressesFindingsOnAnyLine_ForTheListedRulesOnly()
    {
        var findings = new[] { MakeFinding("Custom-no-console-log", "src/a.ts", 400), MakeFinding("PrRisk", "src/a.ts", 400) };

        var result = ApplyFile("# eip-ignore-file: Custom-no-console-log\nconst a = 1;\n", findings);

        Assert.True(result.First(f => f.Rule == "Custom-no-console-log").IsSuppressed);
        Assert.False(result.First(f => f.Rule == "PrRisk").IsSuppressed);
    }

    [Fact]
    public void FileMarker_DoesNotSuppressOtherFiles()
    {
        WriteFile("src/b.ts", "const b = 1;\n");
        var findings = new[] { MakeFinding("ArchitectureBoundary", "src/b.ts") };
        WriteFile("src/a.ts", "// eip-ignore-file: ArchitectureBoundary\n");

        var result = SuppressionEngine.Apply(findings, _repoRoot, ["src/a.ts", "src/b.ts"], []);

        Assert.False(result[0].IsSuppressed);
    }

    [Fact]
    public void FileMarker_OnTheTenthLineCounts_OnTheEleventhDoesNot()
    {
        var pad = string.Concat(Enumerable.Repeat("x\n", 9));
        var findings = new[] { MakeFinding("TestExpectation", "src/a.ts") };

        Assert.True(ApplyFile(pad + "// eip-ignore-file: TestExpectation\n", findings)[0].IsSuppressed);
        Assert.False(ApplyFile(pad + "x\n// eip-ignore-file: TestExpectation\n", findings)[0].IsSuppressed);
    }

    [Fact]
    public void FileMarker_AcceptsBlockCommentsAndCaseInsensitiveRules()
    {
        var findings = new[] { MakeFinding("TestExpectation", "src/a.ts") };

        var result = ApplyFile("/* eip-ignore-file: testexpectation */\n", findings);

        Assert.True(result[0].IsSuppressed);
    }

    [Fact]
    public void FileMarker_Wildcard_IsNotAnId_AndSuppressesNothing()
    {
        var findings = new[] { MakeFinding("ArchitectureBoundary", "src/a.ts"), MakeFinding("SecretScan", "src/a.ts", 2) };

        var result = ApplyFile("// eip-ignore-file: *\n", findings);

        Assert.All(result, f => Assert.False(f.IsSuppressed));
    }

    [Fact]
    public void FileMarker_InvalidIdsAreDropped_ValidOnesStillApply()
    {
        var findings = new[] { MakeFinding("TestExpectation", "src/a.ts"), MakeFinding("ArchitectureBoundary", "src/a.ts") };

        var result = ApplyFile("// eip-ignore-file: *, 9bad, Test Expectation, TestExpectation,, \n", findings);

        Assert.True(result.First(f => f.Rule == "TestExpectation").IsSuppressed);
        Assert.False(result.First(f => f.Rule == "ArchitectureBoundary").IsSuppressed);
    }

    [Theory]
    [InlineData("9Rule", false)]
    [InlineData("Rule With Space", false)]
    [InlineData("Custom-no-console.log_2", true)]
    public void ParseFileMarkerRules_ValidatesLikeCustomRuleIds(string text, bool valid)
    {
        Assert.Equal(valid ? 1 : 0, SuppressionEngine.ParseFileMarkerRules(text).Count);
    }

    [Fact]
    public void ParseFileMarkerRules_ReadsAListAndStopsAtTheCommentEnd()
    {
        var ids = SuppressionEngine.ParseFileMarkerRules(" SecretScan , Custom-x,PrRisk */ trailing, Other");

        Assert.Equal(new[] { "SecretScan", "Custom-x", "PrRisk" }, ids.ToArray());
    }

    [Fact]
    public void FileMarker_DoesNotSuppressFindingsWithoutAFile()
    {
        var result = ApplyFile("// eip-ignore-file: EIP-Config\n", [MakeFinding("EIP-Config", "")]);

        Assert.False(result[0].IsSuppressed);
    }

    [Fact]
    public void FileMarker_WorksWithCrlf_AndAppliesOnlyToItsOwnFile()
    {
        // The marker is in src/a.ts; src\a.ts is another file (git separates folders with / only), so its finding stays.
        var result = ApplyFile("// eip-ignore-file: TestExpectation\r\nx\r\n",
            [MakeFinding("TestExpectation", "src/a.ts"), MakeFinding("TestExpectation", "src\\a.ts")]);

        Assert.True(result[0].IsSuppressed);
        Assert.False(result[1].IsSuppressed);
    }

    [Fact]
    public void PolicySuppression_DoesNotTakeABackslashForAFolder()
    {
        PolicySuppression[] policy = [new() { Rule = "*", FileGlob = "test/fixtures/**", Reason = "fixtures" }];
        var findings = new[] { MakeFinding("SecretScan", "test\\fixtures\\leak.js", 1), MakeFinding("SecretScan", "test/fixtures/leak.js", 1) };

        var result = SuppressionEngine.Apply(findings, _repoRoot, [], policy);

        Assert.False(result.Single(f => f.File == "test\\fixtures\\leak.js").IsSuppressed);
        Assert.True(result.Single(f => f.File == "test/fixtures/leak.js").IsSuppressed);
        Assert.False(SuppressionEngine.GlobMatches("test/fixtures/**", "test\\fixtures\\leak.js"));
    }

    [Fact]
    public void InlineMarker_InABackslashName_AppliesOnlyToThatFile()
    {
        if (OperatingSystem.IsWindows())
            return; // On Windows a backslash separates folders; CI runs on Linux.
        File.WriteAllText(Path.Combine(_repoRoot, "x\\a.ts"), "y // eip-ignore:PrRisk\n");
        Directory.CreateDirectory(Path.Combine(_repoRoot, "x"));
        File.WriteAllText(Path.Combine(_repoRoot, "x", "a.ts"), "y\n");
        var findings = new[] { MakeFinding("PrRisk", "x\\a.ts", 1), MakeFinding("PrRisk", "x/a.ts", 1) };

        var result = SuppressionEngine.Apply(findings, _repoRoot, ["x\\a.ts", "x/a.ts"], []);

        Assert.True(result[0].IsSuppressed);
        Assert.False(result[1].IsSuppressed);
    }

    [Fact]
    public void FileMarker_InlineSuppressionsDisabled_IsIgnoredAndCounted()
    {
        var findings = new[] { MakeFinding("TestExpectation", "src/a.ts") };

        var result = ApplyFile("// eip-ignore-file: TestExpectation\n// eip-ignore:PrRisk\n", findings, allowInline: false);

        Assert.False(result.First(f => f.Rule == "TestExpectation").IsSuppressed);
        var note = Assert.Single(result, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Contains("2 eip-ignore marker(s)", note.Message);
    }

    [Fact]
    public void FileMarker_BeyondTheWindow_IsNotCountedWhenDisabled()
    {
        var content = string.Concat(Enumerable.Repeat("x\n", 10)) + "// eip-ignore-file: TestExpectation\n";

        var result = ApplyFile(content, [], allowInline: false);

        Assert.DoesNotContain(result, f => f.Rule == GateLogic.ConfigurationRule);
    }

    [Fact]
    public void FileMarker_InlineSuppressionsDisabled_PolicySuppressionStillApplies()
    {
        var policy = new[] { new PolicySuppression { Rule = "TestExpectation", FileGlob = "src/**", Reason = "Covered elsewhere" } };

        var result = ApplyFile("// eip-ignore-file: TestExpectation\n", [MakeFinding("TestExpectation", "src/a.ts")], allowInline: false, policy: policy);

        var finding = result.First(f => f.Rule == "TestExpectation");
        Assert.True(finding.IsSuppressed);
        Assert.Equal("policy", finding.SuppressionSource);
    }

    [Fact]
    public void FileMarker_WinsOverAPolicySuppression_WhenBothMatch()
    {
        var policy = new[] { new PolicySuppression { Rule = "TestExpectation", Reason = "Covered elsewhere" } };

        var result = ApplyFile("// eip-ignore-file: TestExpectation\n", [MakeFinding("TestExpectation", "src/a.ts")], policy: policy);

        Assert.Equal("inline", result[0].SuppressionSource);
    }

    [Fact]
    public void FileMarker_AndALineMarker_BothApplyInOneFile()
    {
        var findings = new[] { MakeFinding("TestExpectation", "src/a.ts"), MakeFinding("SecretScan", "src/a.ts", 3) };

        var result = ApplyFile("// eip-ignore-file: TestExpectation\nconst a = 1;\nconst k = 'x'; // eip-ignore:SecretScan\n", findings);

        Assert.All(result, f => Assert.True(f.IsSuppressed));
    }

    [Fact]
    public void FileMarker_SecretScan_IsNotHonoured_AndIsReported()
    {
        var findings = new[] { MakeFinding("SecretScan", "src/a.ts", 400), MakeFinding("TestExpectation", "src/a.ts") };

        var result = ApplyFile("// eip-ignore-file: SecretScan, TestExpectation\n", findings);

        Assert.False(result.First(f => f.Rule == "SecretScan").IsSuppressed);
        Assert.True(result.First(f => f.Rule == "TestExpectation").IsSuppressed);
        var note = Assert.Single(result, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Equal(Severity.Info, note.Severity);
        Assert.Contains("SecretScan", note.Message);
        Assert.Contains("policy suppression", note.Message);
    }

    [Fact]
    public void FileMarker_SecretScan_PolicySuppressionStillApplies()
    {
        var policy = new[] { new PolicySuppression { Rule = "SecretScan", FileGlob = "src/**", Reason = "Fixture" } };

        var result = ApplyFile("// eip-ignore-file: secretscan\n", [MakeFinding("SecretScan", "src/a.ts", 3)], policy: policy);

        Assert.Equal("policy", result.First(f => f.Rule == "SecretScan").SuppressionSource);
    }

    [Fact]
    public void FileMarker_NamingAnIngestedSecretRule_HasNoEffect_AndIsReported()
    {
        var secret = MakeFinding("gitleaks.generic-api-key", "src/a.ts", 2) with { IsSecret = true, Category = "Ingest" };
        var findings = new[] { secret, MakeFinding("TestExpectation", "src/a.ts") };

        var result = ApplyFile("// eip-ignore-file: gitleaks.generic-api-key, TestExpectation\n", findings);

        Assert.False(result.First(f => f.Rule == "gitleaks.generic-api-key").IsSuppressed);
        Assert.True(result.First(f => f.Rule == "TestExpectation").IsSuppressed);
        var note = Assert.Single(result, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Equal(Severity.Info, note.Severity);
        Assert.Equal("", note.File);
        Assert.Contains("1 eip-ignore-file entry(ies) named the rule of an ingested secret-scanner finding", note.Message);
        Assert.Contains("no effect", note.Message);
        Assert.Contains("policy suppression", note.Message);
        Assert.DoesNotContain("gitleaks.generic-api-key", note.Message);
    }

    [Fact]
    public void FileMarker_NamingAnIngestedSecretRule_CountsEachFileAndRuleOnce()
    {
        var findings = new[]
        {
            MakeFinding("gitleaks.aws-key", "src/a.ts", 2) with { IsSecret = true },
            MakeFinding("gitleaks.aws-key", "src/a.ts", 3) with { IsSecret = true },
            MakeFinding("gitleaks.jwt", "src/a.ts", 4) with { IsSecret = true }
        };

        var result = ApplyFile("// eip-ignore-file: GITLEAKS.AWS-KEY, gitleaks.jwt\n", findings);

        Assert.All(result.Where(f => f.Rule != GateLogic.ConfigurationRule), f => Assert.False(f.IsSuppressed));
        var note = Assert.Single(result, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Contains("2 eip-ignore-file entry(ies) named the rule of an ingested secret-scanner finding", note.Message);
    }

    [Fact]
    public void FileMarker_NamingAnIngestedSecretRule_InAnotherFile_ProducesNoNote()
    {
        WriteFile("src/b.ts", "const b = 1;\n");
        var secret = MakeFinding("gitleaks.aws-key", "src/b.ts", 1) with { IsSecret = true };

        WriteFile("src/a.ts", "// eip-ignore-file: gitleaks.aws-key\n");
        var result = SuppressionEngine.Apply([secret], _repoRoot, ["src/a.ts", "src/b.ts"], []);

        Assert.DoesNotContain(result, f => f.Rule == GateLogic.ConfigurationRule);
    }

    [Fact]
    public void FileMarker_NamingTheRuleOfAFindingThatIsNotASecret_ProducesNoNote()
    {
        var result = ApplyFile("// eip-ignore-file: semgrep.no-eval\n", [MakeFinding("semgrep.no-eval", "src/a.ts", 2)]);

        Assert.True(result.Single().IsSuppressed);
        Assert.DoesNotContain(result, f => f.Rule == GateLogic.ConfigurationRule);
    }

    [Fact]
    public void FileMarker_NamingAnIngestedSecretRule_IsNotReportedWhenInlineSuppressionsAreDisabled()
    {
        var secret = MakeFinding("gitleaks.aws-key", "src/a.ts", 2) with { IsSecret = true };

        var result = ApplyFile("// eip-ignore-file: gitleaks.aws-key\n", [secret], allowInline: false);

        var note = Assert.Single(result, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Contains("Inline suppressions are disabled", note.Message);
        Assert.DoesNotContain("secret-scanner", note.Message);
    }

    [Fact]
    public void FileMarker_DroppedEntry_IsReportedWithAHintAboutTheReason()
    {
        var result = ApplyFile("// eip-ignore-file: TestExpectation because the module is a prototype\n", [MakeFinding("TestExpectation", "src/a.ts")]);

        Assert.False(result.First(f => f.Rule == "TestExpectation").IsSuppressed);
        var note = Assert.Single(result, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Contains("1 eip-ignore-file entry(ies) were not valid rule ids", note.Message);
        Assert.Contains("own comment line", note.Message);
    }

    [Fact]
    public void FileMarker_ValidMarker_ProducesNoNote()
    {
        var result = ApplyFile("// eip-ignore-file: TestExpectation, PrRisk\n", [MakeFinding("TestExpectation", "src/a.ts")]);

        Assert.DoesNotContain(result, f => f.Rule == GateLogic.ConfigurationRule);
    }

    [Fact]
    public void FileMarker_DoesNotCountAsALineMarker()
    {
        var findings = new[] { MakeFinding("SecretScan", "src/a.ts", 1) };

        var result = ApplyFile("// eip-ignore-file: TestExpectation\n", findings);

        Assert.False(result[0].IsSuppressed);
    }

    // --- Glob matching ---

    [Theory]
    [InlineData("docs/**", "docs/examples/config.yml", true)]
    [InlineData("docs/**", "src/config.yml", false)]
    [InlineData("*.yml", "config.yml", true)]
    [InlineData("*.yml", "src/config.yml", false)]
    [InlineData("src/**/*.ts", "src/deep/app.ts", true)]
    [InlineData("src/**/*.ts", "lib/app.ts", false)]
    [InlineData("src/**/*.ts", "src/app.ts", true)]
    [InlineData("**/*.yml", "config.yml", true)]
    [InlineData("src/?.ts", "src/a.ts", true)]
    [InlineData("src/?.ts", "src/?.ts", true)]
    [InlineData("src/?.ts", "src/ab.ts", false)]
    [InlineData("./docs/**", "docs/a.md", true)]
    public void GlobMatches_CorrectBehavior(string pattern, string path, bool expected)
    {
        Assert.Equal(expected, SuppressionEngine.GlobMatches(pattern, path));
    }
}
