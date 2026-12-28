using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class FingerprintV2Tests
{
    private static Finding Make(string rule = "SecretScan", string file = "src/app.ts", int? line = 10, string message = "Potential secret detected (pattern: acme-key).") => new()
    {
        Id = "F", Severity = Severity.Major, Rule = rule, Message = message, File = file, Category = "Test", Line = line
    };

    private static string V2(Finding f) => FingerprintHelper.PopulateFingerprintsV2(new[] { f })[0].FingerprintV2!;

    [Fact]
    public void V2_HasThirtyTwoHexCharacters_AndIsRepeatable()
    {
        var a = V2(Make());
        Assert.Matches("^[0-9a-f]{32}$", a);
        Assert.Equal(a, V2(Make()));
    }

    [Fact]
    public void V2_IsStableWhenTheLineShifts_ButV1Moves()
    {
        var a = Make(line: 10);
        var b = Make(line: 55);
        Assert.Equal(V2(a), V2(b));
        Assert.NotEqual(FingerprintHelper.Compute(a), FingerprintHelper.Compute(b));
    }

    [Fact]
    public void V2_IgnoresNumbersAndWhitespaceInTheMessage()
    {
        Assert.Equal(V2(Make(message: "Complexity 12 over  limit 10")), V2(Make(message: "Complexity 31 over limit 25")));
    }

    [Fact]
    public void NormaliseText_ReplacesThePositionOfAnUnnamedFunction_AndNothingElseThatLooksLikeIt()
    {
        Assert.Equal("Function `<anonymous>@L_:C_` is over its per-function limits: cyclomatic complexity X (limit X).",
            FingerprintHelper.NormaliseText("Function `<anonymous>@L12:C17` is over its per-function limits: cyclomatic complexity 21 (limit 15)."));
        // Without the <anonymous> prefix the text is not the name of an unnamed function, so it keeps its letters and numbers as before.
        Assert.Equal("see user@L12:C17", FingerprintHelper.NormaliseText("see user@L12:C17"));
    }

    [Fact]
    public void V2_DiffersByRuleFileAndMessage()
    {
        var baseV2 = V2(Make());
        Assert.NotEqual(baseV2, V2(Make(rule: "PrRisk")));
        Assert.NotEqual(baseV2, V2(Make(file: "src/other.ts")));
        Assert.NotEqual(baseV2, V2(Make(message: "Something else.")));
    }

    [Fact]
    public void V2_KeepsABackslash_AsPartOfTheName()
    {
        Assert.NotEqual(V2(Make(file: "src/a/b.ts")), V2(Make(file: "src\\a\\b.ts")));
    }

    [Fact]
    public void V2_DistinguishesIdenticalFindingsInOneFile_ByOccurrenceIndex()
    {
        var list = new[] { Make(line: 30), Make(line: 5), Make(line: 18) };
        var result = FingerprintHelper.PopulateFingerprintsV2(list);
        Assert.Equal(3, result.Select(f => f.FingerprintV2).Distinct().Count());
        // Occurrence follows line order, not list order, and the result keeps the list order.
        Assert.Equal(30, result[0].Line);

        var shifted = FingerprintHelper.PopulateFingerprintsV2(new[] { Make(line: 40), Make(line: 15), Make(line: 28) });
        Assert.Equal(result.Select(f => f.FingerprintV2), shifted.Select(f => f.FingerprintV2));
    }

    [Fact]
    public void V2_CountsUnnamedFunctionsOnOneLine_LeftToRight_WhateverTheListOrder()
    {
        // C98 comes after C428 as text but before it as a number; the occurrence index follows the number, not the list order.
        var leftFirst = FingerprintHelper.PopulateFingerprintsV2(new[] { Make(line: 2, message: "Function `<anonymous>@L2:C98` is over."), Make(line: 2, message: "Function `<anonymous>@L2:C428` is over.") });
        var rightFirst = FingerprintHelper.PopulateFingerprintsV2(new[] { Make(line: 2, message: "Function `<anonymous>@L2:C428` is over."), Make(line: 2, message: "Function `<anonymous>@L2:C98` is over.") });

        Assert.Equal(leftFirst[0].FingerprintV2, rightFirst[1].FingerprintV2);
        Assert.Equal(leftFirst[1].FingerprintV2, rightFirst[0].FingerprintV2);
        Assert.Equal(0, FingerprintHelper.AnonymousColumn("Function `Total` is over."));
    }

    [Fact]
    public void V2_DoesNotUseTheLine_WhenTheLineIsMissing()
    {
        Assert.Equal(V2(Make(line: null)), V2(Make(line: 7)));
    }

    [Fact]
    public void V2_IsDerivedFromAHashOfTheText_NotTheTextItself()
    {
        // The fingerprint is a hash, so a value in the message cannot be read back from it.
        var f = V2(Make(message: "acme_live_Q7xT2mWk9LpR4vZs8NbY3cHd"));
        Assert.DoesNotContain("acme", f);
        Assert.Equal(32, f.Length);
    }

    // The occurrence index is counted with backslashes read as /, as on master: for the same findings in the same order, src/x.js gets the index
    // (and so the fingerprint) that master gives it, here 1 after the earlier src\x.js finding; the two findings still get different fingerprints.
    [Fact]
    public void V2_ABackslashTwin_DoesNotMoveTheOccurrenceOfTheSlashPath()
    {
        var withTwin = FingerprintHelper.PopulateFingerprintsV2(new[] { Make(file: "src\\x.js", line: 1), Make(file: "src/x.js", line: 2) });
        var slashOnly = FingerprintHelper.PopulateFingerprintsV2(new[] { Make(file: "src/x.js", line: 1), Make(file: "src/x.js", line: 2) });

        Assert.Equal(slashOnly[1].FingerprintV2, withTwin[1].FingerprintV2);
        Assert.NotEqual(slashOnly[0].FingerprintV2, withTwin[0].FingerprintV2);
        Assert.NotEqual(withTwin[0].FingerprintV2, withTwin[1].FingerprintV2);
    }
}
