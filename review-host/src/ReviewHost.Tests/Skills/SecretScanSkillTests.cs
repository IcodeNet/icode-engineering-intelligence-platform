using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class SecretScanSkillTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-skill-secret-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    [Fact]
    public void NoPolicyPath_ReturnsEmpty()
    {
        var skill = new SecretScanSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = null };
        Assert.False(skill.IsApplicable(ctx));
        Assert.Empty(skill.Evaluate(ctx));
    }

    [Fact]
    public void SecretInDiff_ReturnsFinding()
    {
        var policy = WriteTempPolicy("""
            secretScan:
              enabled: true
              severity: Blocker
              patterns:
                - id: AwsKey
                  regex: "AKIA[0-9A-Z]{16}"
            """);
        var diff = """
            +++ b/src/config.ts
            @@ -0,0 +1,1 @@
            +const key = "AKIA1234567890ABCDEF";
            """;
        var skill = new SecretScanSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            UnifiedDiff = diff,
            ChangedFiles = new[] { "src/config.ts" }
        };
        var findings = skill.Evaluate(ctx);
        Assert.Single(findings);
        Assert.Equal("SecretScan-AwsKey", findings[0].Id);
        Assert.Equal(Severity.Blocker, findings[0].Severity);
    }

    private const string AwsPolicy = """
        secretScan:
          enabled: true
          severity: Blocker
          patterns:
            - id: AwsKey
              regex: "AKIA[0-9A-Z]{16}"
        """;

    private IReadOnlyList<Finding> Scan(string diff, params string[] files)
    {
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = WriteTempPolicy(AwsPolicy), UnifiedDiff = diff, ChangedFiles = files };
        return new SecretScanSkill().Evaluate(ctx);
    }

    [Fact]
    public void SecretInAModifiedFile_ReportsTheLineInTheFileAtTheHead()
    {
        var diff = string.Join("\n",
            "diff --git a/src/config.ts b/src/config.ts",
            "--- a/src/config.ts",
            "+++ b/src/config.ts",
            "@@ -118,3 +118,4 @@ export const config = {",
            "   timeoutMs: 5000,",
            "-  region: 'eu-west-1',",
            "+  region: 'eu-west-2',",
            "+  key: 'AKIA1234567890ABCDEF',",
            "   retries: 3,",
            "");

        var finding = Assert.Single(Scan(diff, "src/config.ts"));

        Assert.Equal("src/config.ts", finding.File);
        Assert.Equal(120, finding.Line);
    }

    [Fact]
    public void SecretsInSeveralHunksAndFiles_EachGetTheirOwnLine()
    {
        var diff = string.Join("\n",
            "--- a/a.ts", "+++ b/a.ts", "@@ -1,1 +1,2 @@", " head", "+k1 AKIA1234567890ABCDEF",
            "@@ -50,1 +51,2 @@", " mid", "+k2 AKIA1234567890ABCDEF",
            "--- /dev/null", "+++ b/b.ts", "@@ -0,0 +1,1 @@", "+k3 AKIA1234567890ABCDEF",
            "");

        var lines = Scan(diff, "a.ts", "b.ts").Select(f => (f.File, f.Line)).ToArray();

        Assert.Equal(new (string, int?)[] { ("a.ts", 2), ("a.ts", 52), ("b.ts", 1) }, lines);
    }

    [Fact]
    public void SecretOnACrLfLineWithNoNewlineMarker_ReportsTheRightLine()
    {
        var diff = "--- a/a.ts\r\n+++ b/a.ts\r\n@@ -3,1 +3,2 @@\r\n ctx\r\n+key AKIA1234567890ABCDEF\r\n\\ No newline at end of file\r\n";

        var finding = Assert.Single(Scan(diff, "a.ts"));

        Assert.Equal(4, finding.Line);
    }

    [Fact]
    public void ASecretThatAlreadyExisted_IsNotReported()
    {
        var diff = string.Join("\n", "--- a/a.ts", "+++ b/a.ts", "@@ -1,2 +1,3 @@", " key AKIA1234567890ABCDEF", " ctx", "+safe", "");

        Assert.Empty(Scan(diff, "a.ts"));
    }

    private IReadOnlyList<Finding> ScanWithFiles(string diff, Dictionary<string, string> files)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-skill-secret-unparsed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var (name, content) in files)
                File.WriteAllText(Path.Combine(dir, name), content);
            var ctx = new ReviewContext { RepoRoot = dir, PolicyPath = WriteTempPolicy(AwsPolicy), UnifiedDiff = diff, ChangedFiles = files.Keys.ToArray() };
            return new SecretScanSkill().Evaluate(ctx);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void CombinedDiff_StillFindsTheSecret_ByReadingTheWholeFile()
    {
        var diff = string.Join("\n", "diff --cc a.ts", "--- a/a.ts", "+++ b/a.ts", "@@@ -1,2 -1,2 +1,3 @@@", "  c", "++key AKIA1234567890ABCDEF", "  d", "");

        var finding = Assert.Single(ScanWithFiles(diff, new() { ["a.ts"] = "c\nkey AKIA1234567890ABCDEF\nd\n" }));

        Assert.Equal("a.ts", finding.File);
        Assert.Equal(2, finding.Line);
    }

    [Fact]
    public void HunkCountOneTooLarge_StillFindsASecretInTheNextFile()
    {
        var diff = string.Join("\n",
            "diff --git a/a.ts b/a.ts", "--- a/a.ts", "+++ b/a.ts", "@@ -1,1 +1,3 @@", " c", "+safe",
            "diff --git a/b.ts b/b.ts", "--- a/b.ts", "+++ b/b.ts", "@@ -1,1 +1,2 @@", " c", "+key AKIA1234567890ABCDEF", "");

        var findings = ScanWithFiles(diff, new() { ["a.ts"] = "c\nsafe\n", ["b.ts"] = "c\nkey AKIA1234567890ABCDEF\n" });

        var finding = Assert.Single(findings);
        Assert.Equal("b.ts", finding.File);
        Assert.Equal(2, finding.Line);
    }

    [Fact]
    public void TruncatedDiff_StillFindsTheSecret_AndDoesNotReportItTwice()
    {
        var diff = string.Join("\n", "--- a/a.ts", "+++ b/a.ts", "@@ -1,1 +1,9 @@", " c", "+key AKIA1234567890ABCDEF", "");

        var finding = Assert.Single(ScanWithFiles(diff, new() { ["a.ts"] = "c\nkey AKIA1234567890ABCDEF\n" }));

        Assert.Equal(2, finding.Line);
    }

    private static string FallbackPolicy(string dir)
    {
        var path = Path.Combine(dir, "policy.yml");
        File.WriteAllText(path, "secretScan:\n  enabled: true\n  severity: Blocker\n  patterns:\n    - id: AwsKey\n      regex: \"AKIA[0-9A-Z]{16}\"\n");
        return path;
    }

    [Fact]
    public void NoDiffFallback_ReadsASmallFile_AndSkipsOneOverTwoMegabytes_RecordingTheSkip()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-skill-secret-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "small.ts"), "const key = \"AKIA1234567890ABCDEF\";\n");
            File.WriteAllText(Path.Combine(dir, "big.ts"), "const key = \"AKIA1234567890ABCDEF\";\n" + new string('x', (int)SafeReadLimits.MaxFileBytes));
            var ctx = new ReviewContext
            {
                RepoRoot = dir,
                PolicyPath = FallbackPolicy(dir),
                ChangedFiles = ["small.ts", "big.ts"]
            };

            var findings = new SecretScanSkill().Evaluate(ctx);

            var finding = Assert.Single(findings);
            Assert.Equal("small.ts", finding.File);
            Assert.Equal(1, ctx.ReadSkips.TooLarge);
            Assert.Equal("Safe file reads: 1 changed file(s) were not read (larger than 2 MB: 1)", ctx.ReadSkips.ToNote("Safe file reads"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [SymlinkFact]
    public void NoDiffFallback_SkipsASymlink_RecordingTheSkip()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-skill-secret-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "real.ts"), "const key = \"AKIA1234567890ABCDEF\";\n");
            File.CreateSymbolicLink(Path.Combine(dir, "link.ts"), Path.Combine(dir, "real.ts"));
            var ctx = new ReviewContext { RepoRoot = dir, PolicyPath = FallbackPolicy(dir), ChangedFiles = ["link.ts"] };

            Assert.Empty(new SecretScanSkill().Evaluate(ctx));

            Assert.Equal(1, ctx.ReadSkips.SymbolicLinks);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }


    [Fact]
    public void SecretFindings_NeverCarryAFix()
    {
        // A fix would repeat the line that holds the secret, so the secret scan never offers one.
        var policy = WriteTempPolicy("""
            secretScan:
              enabled: true
              severity: Blocker
              patterns:
                - id: AwsKey
                  regex: "AKIA[0-9A-Z]{16}"
            """);
        var diff = """
            +++ b/src/config.ts
            @@ -0,0 +1,2 @@
            +const key = "AKIA1234567890ABCDEF";
            +const other = "AKIA0987654321FEDCBA";
            """;
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, UnifiedDiff = diff, ChangedFiles = new[] { "src/config.ts" } };

        var findings = new SecretScanSkill().Evaluate(ctx);

        Assert.Equal(2, findings.Count);
        Assert.All(findings, f => Assert.Null(f.Fix));
    }
}
