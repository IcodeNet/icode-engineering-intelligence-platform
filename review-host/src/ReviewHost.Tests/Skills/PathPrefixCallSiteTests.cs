using ReviewHost.Contracts;
using ReviewHost.Skills;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// Checks that each caller of <c>PathPrefix.Matches</c> compares whole path segments: a path under the prefix or
/// equal to it matches, and a sibling that only shares a stem with the prefix does not.
/// </summary>
public class PathPrefixCallSiteTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try
            {
                if (File.Exists(p)) File.Delete(p);
                else if (Directory.Exists(p)) Directory.Delete(p, recursive: true);
            }
            catch { }
        }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-prefix-callsite-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    private string CreateTempRepoWithFile(string relativePath, string content)
    {
        var repoRoot = Path.Combine(Path.GetTempPath(), $"eip-prefix-repo-{Guid.NewGuid():N}");
        var fullPath = Path.Combine(repoRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
        _tempPaths.Add(repoRoot);
        return repoRoot;
    }

    private static string DeleteDiff(string file) =>
        $"--- a/{file}\n+++ /dev/null\n-export const x = 1;\n";

    // CrossRepoBoundarySkill (fromPrefix)

    [Theory]
    [InlineData("src/security/x.cs", true)]
    [InlineData("src/security", true)]
    [InlineData("src/security-legacy/x.cs", false)]
    public void CrossRepo_FromPrefix_MatchesWholeSegmentsOnly(string changedFile, bool expectFinding)
    {
        var policy = WriteTempPolicy("""
            crossRepo:
              enabled: true
              forbiddenCrossings:
                - fromPrefix: src/security
                  toPrefix: orders-api/
            """);
        var repoRoot = CreateTempRepoWithFile(changedFile, "uses orders-api/client");
        var ctx = new ReviewContext { RepoRoot = repoRoot, PolicyPath = policy, ChangedFiles = [changedFile] };

        var findings = new CrossRepoBoundarySkill().Evaluate(ctx);

        Assert.Equal(expectFinding, findings.Any(f => f.Rule == "CrossRepo-BoundaryViolation" && f.File == changedFile));
    }

    // DiffAnalysisHelpers.MatchesAnyPrefix: prRisk criticalPathPrefixes (RiskUnknownsAnalyzer)

    [Theory]
    [InlineData("src/security/x.cs", true)]
    [InlineData("src/security", true)]
    [InlineData("src/security-legacy/x.cs", false)]
    public void CriticalPathPrefixes_MatchWholeSegmentsOnly(string changedFile, bool expectCritical)
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              criticalPathPrefixes: [src/security]
            """);
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, ChangedFiles = [changedFile] };

        var result = new RiskUnknownsAnalyzer().Analyze(ctx);

        var message = string.Join("\n", result.Findings.Select(f => f.Message));
        Assert.Equal(expectCritical, message.Contains("Critical path(s) touched", StringComparison.Ordinal));
    }

    // DiffAnalysisHelpers.MatchesAnyPrefix: testExpectation watchPathPrefixes (TestImpactAnalyzer)

    [Theory]
    [InlineData("src/security/x.cs", true)]
    [InlineData("src/security-legacy/x.cs", false)]
    public void TestImpactWatchPrefixes_MatchWholeSegmentsOnly(string changedFile, bool expectGap)
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
            testExpectation:
              enabled: true
              watchPathPrefixes: [src/security]
              testPathPrefixes: [tests/security]
            """);
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, ChangedFiles = [changedFile] };

        var result = new TestImpactAnalyzer().Analyze(ctx);

        Assert.Equal(expectGap, result.Findings.Any(f => f.Id == "PrRisk-TestImpactGap"));
    }

    // HasDeletesUnderPath: FilesTouchedAnalyzer

    [Theory]
    [InlineData("src/security", "src/security/old.cs", true)]
    [InlineData("src/security/old.cs", "src/security/old.cs", true)]
    [InlineData("src/security", "src/security-legacy/old.cs", false)]
    public void FilesTouched_DeletesUnderPath_MatchesWholeSegmentsOnly(string prefix, string deletedFile, bool expectFinding)
    {
        var policy = WriteTempPolicy($"""
            prRisk:
              enabled: true
              warnIfDeletesUnderPaths: [{prefix}]
            """);
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            UnifiedDiff = DeleteDiff(deletedFile),
            ChangedFiles = [deletedFile]
        };

        var result = new FilesTouchedAnalyzer().Analyze(ctx);

        Assert.Equal(expectFinding, result.Findings.Any(f => f.Id == "PrRisk-DeletesUnderPath"));
    }

    // HasDeletesUnderPath: RiskUnknownsAnalyzer

    [Theory]
    [InlineData("src/security", "src/security/old.cs", true)]
    [InlineData("src/security/old.cs", "src/security/old.cs", true)]
    [InlineData("src/security", "src/security-legacy/old.cs", false)]
    public void RiskUnknowns_DeletesUnderPath_MatchesWholeSegmentsOnly(string prefix, string deletedFile, bool expectDeleteSignal)
    {
        var policy = WriteTempPolicy($"""
            prRisk:
              enabled: true
              warnIfDeletesUnderPaths: [{prefix}]
            """);
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            UnifiedDiff = DeleteDiff(deletedFile),
            ChangedFiles = [deletedFile]
        };

        var result = new RiskUnknownsAnalyzer().Analyze(ctx);

        var message = string.Join("\n", result.Findings.Select(f => f.Message));
        Assert.Equal(expectDeleteSignal, message.Contains("Sensitive deletes under", StringComparison.Ordinal));
    }

    // A policy prefix written in quotes with spaces at its ends still matches: the spaces are trimmed from a prefix, though a file name keeps its own.
    [Fact]
    public void APaddedPrefixInQuotes_StillMatches()
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              criticalPathPrefixes: ["  src/security  "]
              warnIfDeletesUnderPaths: ["  src/security  "]
            testExpectation:
              enabled: true
              watchPathPrefixes: ["  src/security  "]
              testPathPrefixes: [tests/security]
            """);
        var changed = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, ChangedFiles = ["src/security/x.cs"] };
        var deleted = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, UnifiedDiff = DeleteDiff("src/security/old.cs"), ChangedFiles = ["src/security/old.cs"] };

        Assert.Contains(new RiskUnknownsAnalyzer().Analyze(changed).Findings, f => f.Message.Contains("Critical path(s) touched", StringComparison.Ordinal));
        Assert.Contains(new TestImpactAnalyzer().Analyze(changed).Findings, f => f.Id == "PrRisk-TestImpactGap");
        Assert.Contains(new FilesTouchedAnalyzer().Analyze(deleted).Findings, f => f.Id == "PrRisk-DeletesUnderPath");
    }
}
