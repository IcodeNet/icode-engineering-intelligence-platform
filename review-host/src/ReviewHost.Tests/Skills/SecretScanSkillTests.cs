using ReviewHost.Contracts;
using ReviewHost.Core;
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

    // --- paths.exclude and secretScan.excludePaths ---

    private const string TwoFileDiff =
        "diff --git a/dist/config.js b/dist/config.js\n--- a/dist/config.js\n+++ b/dist/config.js\n@@ -0,0 +1,1 @@\n+const key = \"AKIA1234567890ABCDEF\";\n" +
        "diff --git a/docs/samples/config.md b/docs/samples/config.md\n--- a/docs/samples/config.md\n+++ b/docs/samples/config.md\n@@ -0,0 +1,1 @@\n+key: AKIA1234567890ABCDEF\n";

    [Fact]
    public void PathsExclude_DoesNotHideASecretInAnExcludedFile()
    {
        var policy = WriteTempPolicy(AwsPolicy);
        var context = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            UnifiedDiff = TwoFileDiff,
            ChangedFiles = new[] { "dist/config.js", "docs/samples/config.md" }
        };

        var applied = PathExclusion.Apply(context, PathExclusion.DefaultExclude);

        Assert.Equal(new[] { "docs/samples/config.md" }, applied.ChangedFiles.ToArray());
        var findings = new SecretScanSkill().Evaluate(applied);
        Assert.Equal(new[] { "dist/config.js", "docs/samples/config.md" }, findings.Select(f => f.File).OrderBy(f => f, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void ExcludePaths_RemovesAFileFromTheScan()
    {
        var policy = WriteTempPolicy(AwsPolicy + "\n  excludePaths:\n    - \"docs/samples/**\"\n");
        var context = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, UnifiedDiff = TwoFileDiff, ChangedFiles = new[] { "dist/config.js", "docs/samples/config.md" } };

        var findings = new SecretScanSkill().Evaluate(context);

        var finding = Assert.Single(findings);
        Assert.Equal("dist/config.js", finding.File);
    }

    [Fact]
    public void ExcludePaths_ThatCoverTheWholeDiff_DoNotFallBackToReadingFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-secret-exclude-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "docs", "samples"));
        try
        {
            File.WriteAllText(Path.Combine(root, "docs", "samples", "config.md"), "key: AKIA1234567890ABCDEF\n");
            var policy = WriteTempPolicy(AwsPolicy + "\n  excludePaths:\n    - \"docs/samples/**\"\n");
            var diff = "diff --git a/docs/samples/config.md b/docs/samples/config.md\n--- a/docs/samples/config.md\n+++ b/docs/samples/config.md\n@@ -0,0 +1,1 @@\n+key: AKIA1234567890ABCDEF\n";
            var context = new ReviewContext { RepoRoot = root, PolicyPath = policy, UnifiedDiff = diff, ChangedFiles = new[] { "docs/samples/config.md" } };

            Assert.Empty(new SecretScanSkill().Evaluate(context));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void WithoutADiff_TheScanReadsFilesThatPathsExcludeRemoved_UnlessExcludePathsNamesThem()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-secret-nodiff-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "dist"));
        Directory.CreateDirectory(Path.Combine(root, "docs"));
        try
        {
            File.WriteAllText(Path.Combine(root, "dist", "config.js"), "const key = \"AKIA1234567890ABCDEF\";\n");
            File.WriteAllText(Path.Combine(root, "docs", "config.md"), "key: AKIA1234567890ABCDEF\n");
            var files = new[] { "dist/config.js", "docs/config.md" };

            var open = new ReviewContext { RepoRoot = root, PolicyPath = WriteTempPolicy(AwsPolicy), ChangedFiles = files };
            var applied = PathExclusion.Apply(open, PathExclusion.DefaultExclude);
            Assert.Equal(new[] { "docs/config.md" }, applied.ChangedFiles.ToArray());
            Assert.Equal(2, new SecretScanSkill().Evaluate(applied).Count);

            var narrowed = applied with { PolicyPath = WriteTempPolicy(AwsPolicy + "\n  excludePaths:\n    - \"dist/**\"\n") };
            var finding = Assert.Single(new SecretScanSkill().Evaluate(narrowed));
            Assert.Equal("docs/config.md", finding.File);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void APatternThatTimesOut_IsRecordedOncePerPattern_AsAnAnalysisLimit_NotAsAFindingPerLine()
    {
        // ^(a+)+$ backtracks exponentially on a run of "a" that ends in another character, so the one-second match timeout stops it.
        var policy = WriteTempPolicy("""
            secretScan:
              enabled: true
              severity: Blocker
              patterns:
                - id: slow-pattern
                  regex: "^(a+)+$"
                - id: AwsKey
                  regex: "AKIA[0-9A-Z]{16}"
            """);
        var slow = new string('a', 45) + "!";
        var diff = string.Join("\n",
            "--- /dev/null", "+++ b/src/a.ts", "@@ -0,0 +1,3 @@",
            "+" + slow,
            "+const key = \"AKIA" + new string('Q', 16) + "\";",
            "+" + slow,
            "");
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, UnifiedDiff = diff, ChangedFiles = new[] { "src/a.ts" } };

        var findings = new SecretScanSkill().Evaluate(ctx);

        var finding = Assert.Single(findings);
        Assert.Equal("SecretScan-AwsKey", finding.Id);
        Assert.Equal(2, finding.Line);
        var limit = Assert.Single(ctx.Limits.Snapshot());
        Assert.Equal("SecretScan", limit.Area);
        Assert.Equal(AnalysisLimitKinds.Timeout, limit.Kind);
        Assert.Equal(2, limit.Count);
        Assert.Contains("'slow-pattern'", limit.Detail);
        Assert.DoesNotContain("aaaa", limit.Detail);
    }

    [Fact]
    public void WhenNoPatternTimesOut_NoLimitIsRecorded()
    {
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = WriteTempPolicy(AwsPolicy),
            UnifiedDiff = "--- /dev/null\n+++ b/a.ts\n@@ -0,0 +1,1 @@\n+const key = \"AKIA" + new string('Q', 16) + "\";\n",
            ChangedFiles = new[] { "a.ts" }
        };

        Assert.Single(new SecretScanSkill().Evaluate(ctx));
        Assert.True(ctx.Limits.IsEmpty);
    }

    [Fact]
    public void AnInvalidCustomRegex_FailsTheScan_BeforeAnyLineIsRead()
    {
        var policy = WriteTempPolicy("""
            secretScan:
              enabled: true
              patterns:
                - id: broken
                  regex: "(unclosed"
            """);
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, UnifiedDiff = "", ChangedFiles = Array.Empty<string>() };

        Assert.ThrowsAny<ArgumentException>(() => new SecretScanSkill().Evaluate(ctx));
    }

    // A file whose diff cannot be followed is read whole by its own name: src\x.js is a file of its own on Linux, so the read never opens src/x.js.
    [Fact]
    public void AnUnparsedBackslashName_IsReadUnderItsOwnName()
    {
        if (OperatingSystem.IsWindows())
            return; // On Windows a backslash separates folders; CI runs on Linux.
        var dir = Path.Combine(Path.GetTempPath(), $"eip-skill-secret-alias-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        try
        {
            // The fake key is built at run time, so no key-shaped text is in the source.
            var fakeKey = "AKIA" + new string('7', 16);
            File.WriteAllText(Path.Combine(dir, "src", "x.js"), "c\nkey " + fakeKey + "\n");
            File.WriteAllText(Path.Combine(dir, "src\\x.js"), "c\nsafe\n");
            // A truncated hunk, so src\x.js is in UnparsedFiles and read whole.
            var diff = string.Join("\n", "diff --git \"a/src\\\\x.js\" \"b/src\\\\x.js\"", "--- \"a/src\\\\x.js\"", "+++ \"b/src\\\\x.js\"", "@@ -1,1 +1,9 @@", " c", "+safe", "");
            var ctx = new ReviewContext { RepoRoot = dir, PolicyPath = WriteTempPolicy(AwsPolicy), UnifiedDiff = diff, ChangedFiles = ["src\\x.js"] };

            Assert.Contains("src\\x.js", UnifiedDiffLines.ParseAddedLines(diff).UnparsedFiles);
            Assert.Empty(new SecretScanSkill().Evaluate(ctx));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
