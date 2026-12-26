using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class FingerprintHelperTests
{
    private static Finding MakeFinding(string rule = "TestRule", string file = "src/app.ts",
        int? line = 10, string message = "Test message") => new()
    {
        Id = "F1", Severity = Severity.Major, Rule = rule,
        Message = message, File = file, Category = "Test", Line = line
    };

    [Fact]
    public void Compute_ProducesConsistentFingerprint()
    {
        var f = MakeFinding();
        var fp1 = FingerprintHelper.Compute(f);
        var fp2 = FingerprintHelper.Compute(f);

        Assert.Equal(fp1, fp2);
        Assert.Equal(32, fp1.Length);
        Assert.Matches("^[0-9a-f]{32}$", fp1);
    }

    [Fact]
    public void Compute_DifferentRules_ProduceDifferentFingerprints()
    {
        var f1 = MakeFinding(rule: "SecretScan");
        var f2 = MakeFinding(rule: "PrRisk");

        Assert.NotEqual(FingerprintHelper.Compute(f1), FingerprintHelper.Compute(f2));
    }

    [Fact]
    public void Compute_DifferentFiles_ProduceDifferentFingerprints()
    {
        var f1 = MakeFinding(file: "src/a.ts");
        var f2 = MakeFinding(file: "src/b.ts");

        Assert.NotEqual(FingerprintHelper.Compute(f1), FingerprintHelper.Compute(f2));
    }

    [Fact]
    public void Compute_DifferentLines_ProduceDifferentFingerprints()
    {
        var f1 = MakeFinding(line: 10);
        var f2 = MakeFinding(line: 20);

        Assert.NotEqual(FingerprintHelper.Compute(f1), FingerprintHelper.Compute(f2));
    }

    [Fact]
    public void Compute_NullLine_StillProducesFingerprint()
    {
        var f = MakeFinding(line: null);
        var fp = FingerprintHelper.Compute(f);

        Assert.Equal(32, fp.Length);
    }

    [Fact]
    public void Compute_KeepsABackslash_AsPartOfTheName()
    {
        // Git separates folders with / only, so src\app.ts is another file than src/app.ts, and a baselined finding on one never hides the other.
        var f1 = MakeFinding(file: "src/app.ts");
        var f2 = MakeFinding(file: "src\\app.ts");

        Assert.NotEqual(FingerprintHelper.Compute(f1), FingerprintHelper.Compute(f2));
    }

    [Fact]
    public void Compute_ExistingFingerprint_ReturnsExisting()
    {
        var f = MakeFinding() with { Fingerprint = "existing-fingerprint" };
        Assert.Equal("existing-fingerprint", FingerprintHelper.Compute(f));
    }

    [Fact]
    public void StabilizeMessage_ReplacesNumbers()
    {
        var result = FingerprintHelper.StabilizeMessage("Found 42 issues in line 123", 100);
        Assert.Equal("Found X issues in line X", result);
    }

    [Fact]
    public void StabilizeMessage_ReplacesHexStrings()
    {
        var result = FingerprintHelper.StabilizeMessage("Commit abc1234 has issues", 100);
        Assert.Equal("Commit X has issues", result);
    }

    [Fact]
    public void StabilizeMessage_ReplacesGUIDs()
    {
        var result = FingerprintHelper.StabilizeMessage("ID: 550e8400-e29b-41d4-a716-446655440000", 100);
        Assert.Equal("ID: X", result);
    }

    [Fact]
    public void StabilizeMessage_TruncatesLongMessages()
    {
        var longMsg = new string('A', 200);
        var result = FingerprintHelper.StabilizeMessage(longMsg, 100);
        Assert.Equal(100, result.Length);
    }

    [Fact]
    public void StabilizeMessage_EmptyString_ReturnsEmpty()
    {
        Assert.Equal("", FingerprintHelper.StabilizeMessage("", 100));
    }

    [Fact]
    public void PopulateFingerprints_SetsOnAllFindings()
    {
        var findings = new[]
        {
            MakeFinding(rule: "A"),
            MakeFinding(rule: "B")
        };

        var result = FingerprintHelper.PopulateFingerprints(findings);

        Assert.All(result, f => Assert.False(string.IsNullOrEmpty(f.Fingerprint)));
        Assert.NotEqual(result[0].Fingerprint, result[1].Fingerprint);
    }

    [Fact]
    public void PopulateFingerprints_PreservesExistingFingerprints()
    {
        var findings = new[]
        {
            MakeFinding() with { Fingerprint = "custom-fp" },
            MakeFinding(rule: "Other")
        };

        var result = FingerprintHelper.PopulateFingerprints(findings);

        Assert.Equal("custom-fp", result[0].Fingerprint);
        Assert.NotNull(result[1].Fingerprint);
        Assert.NotEqual("custom-fp", result[1].Fingerprint);
    }

    [Fact]
    public void PopulateFingerprints_EmptyList_ReturnsEmpty()
    {
        var result = FingerprintHelper.PopulateFingerprints(Array.Empty<Finding>());
        Assert.Empty(result);
    }

    [Fact]
    public void Compute_SameMessageWithDifferentNumbers_ProducesSameFingerprint()
    {
        var f1 = MakeFinding(message: "Found 10 violations in module 5");
        var f2 = MakeFinding(message: "Found 20 violations in module 8");

        Assert.Equal(FingerprintHelper.Compute(f1), FingerprintHelper.Compute(f2));
    }
}
