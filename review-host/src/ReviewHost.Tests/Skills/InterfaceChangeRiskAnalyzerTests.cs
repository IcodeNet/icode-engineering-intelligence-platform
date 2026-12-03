using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

public class InterfaceChangeRiskAnalyzerTests
{
    private static string FileDiff(string path, int startLine, params string[] added)
    {
        var sb = new StringBuilder();
        sb.Append($"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -{startLine},0 +{startLine},{added.Length} @@\n");
        foreach (var line in added)
            sb.Append('+').Append(line).Append('\n');
        return sb.ToString();
    }

    private static string[] Exports(int count, string prefix = "Thing") =>
        Enumerable.Range(0, count).Select(i => $"export interface {prefix}{i} {{ id: string; }}").ToArray();

    private static (DimensionResult Result, AnalysisLimits Limits) Run(string diff)
    {
        var limits = new AnalysisLimits();
        var result = new InterfaceChangeRiskAnalyzer().Analyze(new ReviewContext { RepoRoot = ".", UnifiedDiff = diff, Limits = limits });
        return (result, limits);
    }

    [Fact]
    public void BelowThreshold_RaisesNoFinding()
    {
        var (result, _) = Run(FileDiff("src/api/orders.ts", 1, Exports(4)));

        Assert.Empty(result.Findings);
        Assert.Equal("4 public interface/API change(s) detected.", result.Summary);
    }

    [Fact]
    public void OneFile_FindingNamesTheFileAndTheFirstChangedLine()
    {
        var diff = FileDiff("src/api/orders.ts", 10, Exports(6));

        var finding = Assert.Single(Run(diff).Result.Findings);

        Assert.Equal("PrRisk-InterfaceChangeRisk", finding.Id);
        Assert.Equal("src/api/orders.ts", finding.File);
        Assert.Equal(10, finding.Line);
        Assert.Contains("Changes 6 public interface/API surface(s) here, the first at line 10", finding.Message);
        Assert.Contains("the PR changes 6 in 1 file(s)", finding.Message);
    }

    [Fact]
    public void LineCountsContextLinesBeforeTheChange()
    {
        var diff = "diff --git a/src/api/orders.ts b/src/api/orders.ts\n--- a/src/api/orders.ts\n+++ b/src/api/orders.ts\n" +
                   "@@ -20,3 +20,9 @@\n context one\n context two\n+export interface A { }\n+export interface B { }\n+export interface C { }\n+export interface D { }\n+export interface E { }\n";

        var finding = Assert.Single(Run(diff).Result.Findings);

        Assert.Equal(22, finding.Line);
    }

    [Fact]
    public void SeveralFiles_GetOneFindingEachWithTheirOwnLine()
    {
        var diff = FileDiff("src/api/orders.ts", 3, Exports(3)) + FileDiff("src/api/customers.ts", 40, Exports(2, "Customer"));

        var findings = Run(diff).Result.Findings;

        Assert.Equal(2, findings.Count);
        var orders = Assert.Single(findings, f => f.File == "src/api/orders.ts");
        var customers = Assert.Single(findings, f => f.File == "src/api/customers.ts");
        Assert.Equal(3, orders.Line);
        Assert.Equal(40, customers.Line);
        Assert.All(findings, f => Assert.Contains("the PR changes 5 in 2 file(s)", f.Message));
    }

    [Fact]
    public void MoreFilesThanTheCap_ListsTheBusiestFirstAndRecordsALimit()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 8; i++)
            sb.Append(FileDiff($"src/api/m{i}.ts", 1, Exports(i == 7 ? 3 : 1, $"M{i}")));

        var (result, limits) = Run(sb.ToString());

        Assert.Equal(InterfaceChangeRiskAnalyzer.MaxFileFindings, result.Findings.Count);
        Assert.Equal("src/api/m7.ts", result.Findings[0].File);
        Assert.Equal(new[] { "src/api/m7.ts", "src/api/m0.ts", "src/api/m1.ts", "src/api/m2.ts", "src/api/m3.ts" }, result.Findings.Select(f => f.File));
        Assert.EndsWith("3 more file(s) with interface changes are not listed.", result.Summary);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal("PrRisk.InterfaceChangeRisk", limit.Area);
        Assert.Equal(AnalysisLimitKinds.Cap, limit.Kind);
    }

    [Fact]
    public void ScoreAndThresholdUseThePrTotal()
    {
        // Three files with two changes each: no single file reaches the threshold, the PR total does.
        var diff = FileDiff("a.ts", 1, Exports(2, "A")) + FileDiff("b.ts", 1, Exports(2, "B")) + FileDiff("c.ts", 1, Exports(2, "C"));

        var (result, limits) = Run(diff);

        Assert.Equal(3, result.Findings.Count);
        Assert.Equal(1.0, result.RawScore);
        Assert.True(limits.IsEmpty);
    }

    [Fact]
    public void ADiffWithoutFileHeaders_GivesOneFindingWithNoFileOrLine()
    {
        var diff = string.Join('\n', Exports(6).Select(l => "+" + l));

        var finding = Assert.Single(Run(diff).Result.Findings);

        Assert.Equal("", finding.File);
        Assert.Null(finding.Line);
    }

    [Fact]
    public void ADeletedFile_AddsNoChange()
    {
        var diff = "diff --git a/src/old.ts b/src/old.ts\n--- a/src/old.ts\n+++ /dev/null\n@@ -1,2 +0,0 @@\n-export interface Gone { }\n-export interface Gone2 { }\n";

        Assert.Equal(0, InterfaceChangeRiskAnalyzer.CountInterfaceChanges(diff));
    }

    [Fact]
    public void TheCountMatchesTheNumberOfChanges()
    {
        var diff = FileDiff("a.ts", 1, Exports(2)) + FileDiff("b.ts", 1, Exports(3));

        Assert.Equal(5, InterfaceChangeRiskAnalyzer.CountInterfaceChanges(diff));
        Assert.Equal(0, InterfaceChangeRiskAnalyzer.CountInterfaceChanges(null));
    }

    [Fact]
    public void AFindingKeepsItsFingerprintWhenTheCountsAndLinesMove()
    {
        var before = Run(FileDiff("src/api/orders.ts", 10, Exports(6))).Result.Findings;
        var after = Run(FileDiff("src/api/orders.ts", 55, Exports(8)) + FileDiff("src/api/other.ts", 1, Exports(1, "O"))).Result.Findings;

        var a = FingerprintHelper.PopulateFingerprintsV2(before).Single();
        var b = FingerprintHelper.PopulateFingerprintsV2(after).Single(f => f.File == "src/api/orders.ts");

        Assert.Equal(a.FingerprintV2, b.FingerprintV2);
    }

    [Fact]
    public void FindingsOfDifferentFilesHaveDifferentFingerprints()
    {
        var findings = Run(FileDiff("a.ts", 1, Exports(3, "A")) + FileDiff("b.ts", 1, Exports(3, "B"))).Result.Findings;

        var fingerprints = FingerprintHelper.PopulateFingerprintsV2(findings).Select(f => f.FingerprintV2).Distinct().ToList();

        Assert.Equal(2, fingerprints.Count);
    }
}
