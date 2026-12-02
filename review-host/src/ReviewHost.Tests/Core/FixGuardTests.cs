using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class FixGuardTests
{
    private static FindingFix Patch(int line, string text = "patched") => new() { StartLine = line, EndLine = line, ReplacementText = text };

    private static Finding Custom(string file, int line, string? plugin = "CustomRules") => new()
    {
        Id = "Custom-x", Severity = Severity.Minor, Rule = "Custom-x", Message = "m", File = file, Line = line, Category = "CustomRule",
        SourcePlugin = plugin, Fix = Patch(line)
    };

    private static Finding Secret(string file, int? line, bool suppressed = false, string? plugin = "SecretScan") => new()
    {
        Id = "SecretScan-token", Severity = Severity.Blocker, Rule = "SecretScan", Message = "m", File = file, Line = line, Category = "Security",
        SourcePlugin = plugin, IsSuppressed = suppressed
    };

    [Fact]
    public void NoFixes_ReturnsTheSameList()
    {
        var findings = new[] { Secret("src/a.ts", 3) };

        Assert.Same(findings, FixGuard.RemoveFixesOnSecretLines(findings));
    }

    [Fact]
    public void NoSecretFindings_KeepsEveryFix()
    {
        var findings = new[] { Custom("src/a.ts", 3), Custom("src/b.ts", 9) };

        var result = FixGuard.RemoveFixesOnSecretLines(findings);

        Assert.Same(findings, result);
        Assert.All(result, f => Assert.NotNull(f.Fix));
    }

    [Fact]
    public void FixOnALineThatTheSecretScanFlagged_IsRemoved_OtherLinesKeepTheirs()
    {
        var findings = new[] { Custom("src/a.ts", 3), Custom("src/a.ts", 4), Custom("src/b.ts", 3), Secret("src/a.ts", 3) };

        var result = FixGuard.RemoveFixesOnSecretLines(findings);

        Assert.Null(result[0].Fix);
        Assert.NotNull(result[1].Fix);
        Assert.NotNull(result[2].Fix);
        Assert.Equal(3, result.Count(f => f.Rule == "Custom-x"));
    }

    [Fact]
    public void SuppressedSecretFinding_StillProtectsItsLine()
    {
        var result = FixGuard.RemoveFixesOnSecretLines(new[] { Custom("src/a.ts", 3), Secret("src/a.ts", 3, suppressed: true) });

        Assert.Null(result[0].Fix);
    }

    [Fact]
    public void SecretFindingWithoutALine_ProtectsItsWholeFile()
    {
        var result = FixGuard.RemoveFixesOnSecretLines(new[] { Custom("src/a.ts", 3), Custom("src/a.ts", 50), Custom("src/b.ts", 3), Secret("src/a.ts", null) });

        Assert.Null(result[0].Fix);
        Assert.Null(result[1].Fix);
        Assert.NotNull(result[2].Fix);
    }

    [Fact]
    public void PathsAreComparedWithoutCaseOrSeparatorDifferences()
    {
        var result = FixGuard.RemoveFixesOnSecretLines(new[] { Custom("src\\A.ts", 3), Secret("SRC/a.ts", 3) });

        Assert.Null(result[0].Fix);
    }

    [Fact]
    public void SecretFindingIsRecognisedByRuleOrByPlugin()
    {
        Assert.True(FixGuard.IsSecretFinding(Secret("a", 1, plugin: null)));
        Assert.True(FixGuard.IsSecretFinding(Custom("a", 1, plugin: "SecretScan") with { Rule = "Other" }));
        Assert.False(FixGuard.IsSecretFinding(Custom("a", 1)));
    }

    [Fact]
    public void AMultiLineFix_IsRemovedWhenAnyOfItsLinesIsFlagged()
    {
        var multi = Custom("src/a.ts", 5) with { Fix = new FindingFix { StartLine = 5, EndLine = 7, ReplacementText = "x" } };

        var result = FixGuard.RemoveFixesOnSecretLines(new[] { multi, Secret("src/a.ts", 7) });

        Assert.Null(result[0].Fix);
    }

    [Fact]
    public void FindingsThemselvesAreKept()
    {
        var result = FixGuard.RemoveFixesOnSecretLines(new[] { Custom("src/a.ts", 3), Secret("src/a.ts", 3) });

        Assert.Equal(2, result.Count);
        Assert.Equal("Custom-x", result[0].Id);
        Assert.Equal(3, result[0].Line);
    }
}
