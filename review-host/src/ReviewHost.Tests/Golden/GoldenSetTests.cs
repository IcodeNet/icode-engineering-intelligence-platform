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
}
