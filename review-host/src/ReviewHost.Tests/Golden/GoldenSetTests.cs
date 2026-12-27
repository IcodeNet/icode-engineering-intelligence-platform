using ReviewHost.Contracts;
using ReviewHost.Tests.Golden;

namespace ReviewHost.Tests.Golden;

/// <summary>
/// Runs the golden test set: for each case, runs EIP and compares findings to manually
/// verified expected findings. Reports precision (and recall); use to catch regressions
/// and measure false positive rate as the set grows with real PRs.
/// </summary>
public class GoldenSetTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose() => GoldenCaseEngine.Cleanup(_tempFiles);

    [Fact]
    public void GoldenCasesExist_AndCopyToOutput()
    {
        var basePath = GoldenTestRunner.GetGoldenBasePath();
        Assert.True(Directory.Exists(basePath),
            $"Golden cases dir not found at {basePath}. Ensure Golden/Cases is copied to output (see ReviewHost.Tests.csproj).");
        var names = GoldenTestRunner.DiscoverCaseNames().ToList();
        Assert.NotEmpty(names);
    }

    [Fact]
    public void NoTwoGoldenCaseFolders_ShareANumber()
    {
        // case-<number>-<name>: the number names the case in the docs, so two folders with one number would make a doc mention ambiguous.
        var numbers = GoldenTestRunner.DiscoverCaseNames()
            .Select(name => System.Text.RegularExpressions.Regex.Match(name, @"^case-(\d+)-"))
            .Where(m => m.Success)
            .GroupBy(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}: {string.Join(", ", g.Select(m => m.Value))}")
            .ToList();
        Assert.True(numbers.Count == 0, "Golden case numbers used more than once:\n" + string.Join("\n", numbers));
    }

    [Fact]
    public void EachGoldenCase_MeetsMinimumPrecision()
    {
        const double minPrecision = 0.5; // Allow low at first; raise as set is curated (e.g. 0.8)
        var casesDir = GoldenTestRunner.GetGoldenBasePath();
        if (!Directory.Exists(casesDir))
            return;

        var names = GoldenTestRunner.DiscoverCaseNames().ToList();
        var failures = new List<string>();
        foreach (var name in names)
        {
            var result = GoldenTestRunner.RunOne(name, _tempFiles);
            if (result == null)
            {
                failures.Add($"{name}: failed to load case");
                continue;
            }
            if (result.Precision < minPrecision)
                failures.Add($"{name}: precision {result.Precision:F2} < {minPrecision} (TP={result.TruePositives}, FP={result.FalsePositives}, FN={result.FalseNegatives})");
        }

        Assert.False(failures.Count > 0, "Golden set precision failures:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EachGoldenCase_MatchesExpectedFindingsAndGate()
    {
        // The golden cases are synthetic and curated, so every case must match exactly:
        // no unexpected findings, no missing findings, and the expected gate result.
        var failures = new List<string>();
        foreach (var name in GoldenTestRunner.DiscoverCaseNames())
        {
            var result = GoldenTestRunner.RunOne(name, _tempFiles);
            if (result == null)
            {
                failures.Add($"{name}: failed to load case");
                continue;
            }
            if (result.FalsePositives > 0 || result.FalseNegatives > 0)
                failures.Add($"{name}: TP={result.TruePositives}, FP={result.FalsePositives}, FN={result.FalseNegatives}; actual=[{string.Join(", ", result.ActualIds)}]");
            if (!result.GateMatches)
                failures.Add($"{name}: gate passed={result.GatePassed}, expected {result.ExpectedGatePass}");
            if (!result.SuppressedMatches)
                failures.Add($"{name}: suppressed={result.Suppressed}, expected {result.ExpectedSuppressed}");
        }

        Assert.False(failures.Count > 0, "Golden set mismatches:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EachGoldenCaseWithAnExpectedWalkthrough_MatchesIt()
    {
        // A case with expected_walkthrough.md must produce exactly that walkthrough section of report.md (an empty file: no section).
        var checkedCases = 0;
        var failures = new List<string>();
        foreach (var name in GoldenTestRunner.DiscoverCaseNames())
        {
            if (GoldenTestRunner.LoadExpectedWalkthrough(name) is not { } expected)
                continue;
            var loaded = GoldenTestRunner.LoadCase(name) ?? throw new InvalidOperationException($"{name} is missing");
            var actual = GoldenTestRunner.NormaliseSnapshot(GoldenCaseEngine.Run(loaded.Input, _tempFiles).Walkthrough);
            checkedCases++;
            if (actual != expected)
                failures.Add($"{name}: walkthrough differs.\n--- expected\n{expected}--- actual\n{actual}");
        }

        Assert.True(checkedCases >= 3, $"Only {checkedCases} golden case(s) carry an expected walkthrough.");
        Assert.False(failures.Count > 0, "Golden walkthrough mismatches:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EachGoldenCaseWithAnExpectedCallView_MatchesIt()
    {
        // A case with expected_call_view.md must produce exactly that call view section of report.md (and its Report.CallView limit lines).
        var checkedCases = 0;
        var failures = new List<string>();
        foreach (var name in GoldenTestRunner.DiscoverCaseNames())
        {
            if (GoldenTestRunner.LoadExpectedCallView(name) is not { } expected)
                continue;
            var loaded = GoldenTestRunner.LoadCase(name) ?? throw new InvalidOperationException($"{name} is missing");
            var actual = GoldenTestRunner.NormaliseSnapshot(GoldenCaseEngine.Run(loaded.Input, _tempFiles).CallView);
            checkedCases++;
            if (actual != expected)
                failures.Add($"{name}: call view differs.\n--- expected\n{expected}--- actual\n{actual}");
        }

        Assert.True(checkedCases >= 4, $"Only {checkedCases} golden case(s) carry an expected call view.");
        Assert.False(failures.Count > 0, "Golden call view mismatches:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EachGoldenCaseWithExpectedRelatedPullRequests_MatchesThem()
    {
        // A case with expected_related_prs.md must produce exactly that related pull requests section of report.md (and its limit lines).
        var checkedCases = 0;
        var failures = new List<string>();
        foreach (var name in GoldenTestRunner.DiscoverCaseNames())
        {
            if (GoldenTestRunner.LoadExpectedRelatedPullRequests(name) is not { } expected)
                continue;
            var loaded = GoldenTestRunner.LoadCase(name) ?? throw new InvalidOperationException($"{name} is missing");
            var actual = GoldenTestRunner.NormaliseSnapshot(GoldenCaseEngine.Run(loaded.Input, _tempFiles).RelatedPullRequests);
            checkedCases++;
            if (actual != expected)
                failures.Add($"{name}: related pull requests differ.\n--- expected\n{expected}--- actual\n{actual}");
        }

        Assert.True(checkedCases >= 2, $"Only {checkedCases} golden case(s) carry expected related pull requests.");
        Assert.False(failures.Count > 0, "Golden related pull request mismatches:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EachGoldenCaseWithExpectedAgentPrompt_MatchesIt()
    {
        // A case with expected_agent_prompt.md must produce exactly that "Prompt for AI agents" block of report.md (an empty file: no block).
        var checkedCases = 0;
        var failures = new List<string>();
        foreach (var name in GoldenTestRunner.DiscoverCaseNames())
        {
            if (GoldenTestRunner.LoadExpectedAgentPrompt(name) is not { } expected)
                continue;
            var loaded = GoldenTestRunner.LoadCase(name) ?? throw new InvalidOperationException($"{name} is missing");
            var actual = GoldenTestRunner.NormaliseSnapshot(GoldenCaseEngine.Run(loaded.Input, _tempFiles).AgentPrompt);
            checkedCases++;
            if (actual != expected)
                failures.Add($"{name}: agent prompt differs.\n--- expected\n{expected}--- actual\n{actual}");
        }

        Assert.True(checkedCases >= 2, $"Only {checkedCases} golden case(s) carry an expected agent prompt.");
        Assert.False(failures.Count > 0, "Golden agent prompt mismatches:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EachGoldenCaseWithExpectedReviewDetails_MatchesThem()
    {
        // A case with expected_review_details.md must produce exactly that "Review details" block of report.md (an empty file: no block).
        var checkedCases = 0;
        var failures = new List<string>();
        foreach (var name in GoldenTestRunner.DiscoverCaseNames())
        {
            if (GoldenTestRunner.LoadExpectedReviewDetails(name) is not { } expected)
                continue;
            var loaded = GoldenTestRunner.LoadCase(name) ?? throw new InvalidOperationException($"{name} is missing");
            var actual = GoldenTestRunner.NormaliseSnapshot(GoldenCaseEngine.Run(loaded.Input, _tempFiles).ReviewDetails);
            checkedCases++;
            if (actual != expected)
                failures.Add($"{name}: review details differ.\n--- expected\n{expected}--- actual\n{actual}");
        }

        Assert.True(checkedCases >= 2, $"Only {checkedCases} golden case(s) carry expected review details.");
        Assert.False(failures.Count > 0, "Golden review details mismatches:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EachGoldenCaseWithAnExpectedSecuritySurface_MatchesIt()
    {
        // A case with expected_security_surface.md must produce exactly that security surface section of report.md.
        var checkedCases = 0;
        var failures = new List<string>();
        foreach (var name in GoldenTestRunner.DiscoverCaseNames())
        {
            if (GoldenTestRunner.LoadExpectedSecuritySurface(name) is not { } expected)
                continue;
            var loaded = GoldenTestRunner.LoadCase(name) ?? throw new InvalidOperationException($"{name} is missing");
            var actual = GoldenTestRunner.NormaliseSnapshot(GoldenCaseEngine.Run(loaded.Input, _tempFiles).SecuritySurface);
            checkedCases++;
            if (actual != expected)
                failures.Add($"{name}: security surface differs.\n--- expected\n{expected}--- actual\n{actual}");
        }

        Assert.True(checkedCases >= 2, $"Only {checkedCases} golden case(s) carry an expected security surface.");
        Assert.False(failures.Count > 0, "Golden security surface mismatches:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EachGoldenCaseWithAnExpectedChangeType_MatchesIt()
    {
        // A case with expected_change_type.md must produce exactly that change type line of report.md (an empty file: no line).
        var checkedCases = 0;
        var failures = new List<string>();
        foreach (var name in GoldenTestRunner.DiscoverCaseNames())
        {
            if (GoldenTestRunner.LoadExpectedChangeType(name) is not { } expected)
                continue;
            var loaded = GoldenTestRunner.LoadCase(name) ?? throw new InvalidOperationException($"{name} is missing");
            var actual = GoldenTestRunner.NormaliseSnapshot(GoldenCaseEngine.Run(loaded.Input, _tempFiles).ChangeType);
            checkedCases++;
            if (actual != expected)
                failures.Add($"{name}: change type differs.\n--- expected\n{expected}--- actual\n{actual}");
        }

        Assert.True(checkedCases >= 2, $"Only {checkedCases} golden case(s) carry an expected change type.");
        Assert.False(failures.Count > 0, "Golden change type mismatches:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EachGoldenCaseWithExpectedPreMergeChecks_MatchesThem()
    {
        // A case with expected_pre_merge_checks.md must produce exactly that "Pre-merge checks" block of report.md (an empty file: no block).
        var checkedCases = 0;
        var failures = new List<string>();
        foreach (var name in GoldenTestRunner.DiscoverCaseNames())
        {
            if (GoldenTestRunner.LoadExpectedPreMergeChecks(name) is not { } expected)
                continue;
            var loaded = GoldenTestRunner.LoadCase(name) ?? throw new InvalidOperationException($"{name} is missing");
            var actual = GoldenTestRunner.NormaliseSnapshot(GoldenCaseEngine.Run(loaded.Input, _tempFiles).PreMergeChecks);
            checkedCases++;
            if (actual != expected)
                failures.Add($"{name}: pre-merge checks differ.\n--- expected\n{expected}--- actual\n{actual}");
        }

        Assert.True(checkedCases >= 2, $"Only {checkedCases} golden case(s) carry expected pre-merge checks.");
        Assert.False(failures.Count > 0, "Golden pre-merge checks mismatches:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EveryGoldenCase_NamesOnlyKnownSkills()
    {
        foreach (var name in GoldenTestRunner.DiscoverCaseNames())
        {
            if (GoldenTestRunner.LoadCase(name) is not { } loaded)
            {
                Assert.Fail($"{name}: failed to load case");
                continue;
            }
            foreach (var skill in loaded.Input.Skills)
                Assert.Contains(skill, GoldenCaseEngine.KnownSkills);
        }
    }

    [Fact]
    public void RunAllGoldenCases_ReportPrecisionAndRecall()
    {
        var names = GoldenTestRunner.DiscoverCaseNames().ToList();
        if (names.Count == 0)
            return;

        double totalPrec = 0, totalRec = 0;
        int n = 0;
        foreach (var name in names)
        {
            var result = GoldenTestRunner.RunOne(name, _tempFiles);
            if (result == null) continue;
            totalPrec += result.Precision;
            totalRec += result.Recall;
            n++;
        }
        if (n == 0) return;

        var avgPrecision = totalPrec / n;
        var avgRecall = totalRec / n;
        // The synthetic golden set is curated to match exactly, so both averages must be 1.0.
        Assert.Equal(1.0, avgPrecision, precision: 6);
        Assert.Equal(1.0, avgRecall, precision: 6);
    }

    [Fact]
    public void LineShiftCase_KeepsTheV2FingerprintWhileTheLineAndV1Move()
    {
        // case-18: the same invented secret at line 42 (case.json) and at line 45 (case.shifted.json).
        var caseDir = Path.Combine(GoldenTestRunner.GetGoldenBasePath(), "case-18-line-shift-fingerprint");
        var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        Finding Run(string file)
        {
            var input = System.Text.Json.JsonSerializer.Deserialize<GoldenCaseInput>(File.ReadAllText(Path.Combine(caseDir, file)), options)!;
            var findings = GoldenCaseEngine.Run(input, _tempFiles).Findings;
            var one = Assert.Single(findings);
            var withV1 = ReviewHost.Core.FingerprintHelper.PopulateFingerprints(new[] { one });
            return ReviewHost.Core.FingerprintHelper.PopulateFingerprintsV2(withV1)[0];
        }

        var original = Run("case.json");
        var shifted = Run("case.shifted.json");

        Assert.Equal(42, original.Line);
        Assert.Equal(45, shifted.Line);
        Assert.NotEqual(original.Fingerprint, shifted.Fingerprint);
        Assert.Equal(original.FingerprintV2, shifted.FingerprintV2);
    }


    [Fact]
    public void ReplacementCase_CarriesTheExpectedPatchInFindingsJsonAndSarif()
    {
        // case-27: two rules with a replacement (a rewrite that keeps the indentation, and a removal) and one rule without.
        var loaded = GoldenTestRunner.LoadCase("case-27-custom-rule-replacement") ?? throw new InvalidOperationException("case-27 is missing");
        var findings = GoldenCaseEngine.Run(loaded.Input, _tempFiles).Findings;
        var outDir = Path.Combine(Path.GetTempPath(), $"eip-golden-out-{Guid.NewGuid():N}");
        _tempFiles.Add(outDir);
        // The patch check covers every finding of the case, the Info one included, so the annotation budget is set to Info.
        ReviewHost.Core.ArtifactWriter.Write(outDir, findings, minAnnotationSeverity: ReviewHost.Contracts.Severity.Info);

        using var findingsDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "findings.json")));
        using var sarifDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "results.sarif")));
        var jsonFindings = findingsDoc.RootElement.GetProperty("findings").EnumerateArray().ToList();
        var sarifResults = sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(loaded.Expected.Length, jsonFindings.Count);
        Assert.Equal(loaded.Expected.Length, sarifResults.Count);

        var patched = 0;
        foreach (var expected in loaded.Expected)
        {
            var json = jsonFindings.Single(f => f.GetProperty("Id").GetString() == expected.Id);
            var sarif = sarifResults.Single(r => r.GetProperty("ruleId").GetString() == expected.Id);
            if (expected.Fix == null)
            {
                Assert.False(json.TryGetProperty("fix", out _), expected.Id);
                Assert.False(sarif.TryGetProperty("fixes", out _), expected.Id);
                continue;
            }

            patched++;
            var fix = json.GetProperty("fix");
            Assert.Equal(expected.Fix.StartLine, fix.GetProperty("startLine").GetInt32());
            Assert.Equal(expected.Fix.EndLine, fix.GetProperty("endLine").GetInt32());
            Assert.Equal(expected.Fix.ReplacementText, fix.GetProperty("replacementText").GetString());

            var replacement = sarif.GetProperty("fixes")[0].GetProperty("artifactChanges")[0].GetProperty("replacements")[0];
            var region = replacement.GetProperty("deletedRegion");
            Assert.Equal(expected.Fix.StartLine, region.GetProperty("startLine").GetInt32());
            Assert.Equal(expected.Fix.EndLine + 1, region.GetProperty("endLine").GetInt32());
            var inserted = expected.Fix.ReplacementText.Length == 0 ? "" : expected.Fix.ReplacementText + "\n";
            Assert.Equal(inserted, replacement.GetProperty("insertedContent").GetProperty("text").GetString());
        }
        Assert.Equal(2, patched);
    }

    [Fact]
    public void EveryExpectedPatch_IsCheckedAgainstTheActualFinding()
    {
        var finding = new Finding { Id = "Custom-x", Severity = Severity.Minor, Rule = "Custom-x", Message = "m", File = "a.ts", Category = "CustomRule", Line = 4,
            Fix = new FindingFix { StartLine = 4, EndLine = 4, ReplacementText = "let a = 1;" } };

        ExpectedFinding Expect(ExpectedFix? fix) => new() { Id = "Custom-x", File = "a.ts", Line = 4, Fix = fix };

        Assert.True(Expect(null).Matches(finding));
        Assert.True(Expect(new ExpectedFix { StartLine = 4, EndLine = 4, ReplacementText = "let a = 1;" }).Matches(finding));
        Assert.False(Expect(new ExpectedFix { StartLine = 4, EndLine = 4, ReplacementText = "let b = 1;" }).Matches(finding));
        Assert.False(Expect(new ExpectedFix { StartLine = 5, EndLine = 5, ReplacementText = "let a = 1;" }).Matches(finding));
        Assert.False(Expect(new ExpectedFix { StartLine = 4, EndLine = 4, ReplacementText = "let a = 1;" }).Matches(finding with { Fix = null }));
    }
}
