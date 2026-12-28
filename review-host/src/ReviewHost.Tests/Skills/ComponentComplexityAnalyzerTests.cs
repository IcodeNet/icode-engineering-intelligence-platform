using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The component complexity dimension (<see cref="ComponentComplexityAnalyzer"/>) counts UI component files by their front-end conventions, not by the
/// word "component" anywhere in a path, and adds only the keywords of the added lines of those component files, never of tests, other source files
/// or documentation.
/// </summary>
public class ComponentComplexityAnalyzerTests
{
    // Source with 2 conditionals (if, &&) and 2 branches (return, throw): 4 keywords.
    private static readonly string[] SourceLines = ["if (a && b) {", "  return x;", "}", "throw new Error();"];
    private const int SourceKeywords = 4;

    private static IEnumerable<string> NewFile(string path, IReadOnlyCollection<string> lines) =>
        new[] { $"diff --git a/{path} b/{path}", "new file mode 100644", "--- /dev/null", $"+++ b/{path}", $"@@ -0,0 +1,{lines.Count} @@" }
            .Concat(lines.Select(l => "+" + l));

    private static string Diff(params string[] paths) => string.Join('\n', paths.SelectMany(p => NewFile(p, SourceLines))) + "\n";

    private static DimensionResult Analyze(params string[] paths) =>
        new ComponentComplexityAnalyzer().Analyze(new ReviewContext { RepoRoot = "/tmp", ChangedFiles = paths, UnifiedDiff = Diff(paths) });

    private static string Summary(int files, int score) => $"{files} component file(s), complexity signal {score}.";

    [Theory]
    [InlineData("review-host/src/ReviewHost.Plugins/Skills/Dimensions/ComponentComplexityAnalyzer.cs")]
    [InlineData("src/Orders/Components/OrderComponent.cs")]
    [InlineData("src/components/README.txt")]
    [InlineData("services/component_registry.py")]
    public void ABackendFile_WithComponentInItsPath_IsNotAComponent(string path)
    {
        var result = Analyze(path);

        Assert.Equal(Summary(0, 0), result.Summary);
        Assert.Equal(0, result.RawScore);
        Assert.Empty(result.Findings);
    }

    [Theory]
    [InlineData("src/app/OrderWidget.tsx")]
    [InlineData("src/app/OrderWidget.jsx")]
    [InlineData("src/app/OrderWidget.vue")]
    [InlineData("src/app/OrderWidget.svelte")]
    [InlineData("web/src/components/orderWidget.ts")]
    [InlineData("web/src/Components/forms/orderForm.js")]
    public void ARealComponent_CountsTheFile_AndItsKeywords(string path)
    {
        var result = Analyze(path);

        Assert.Equal(Summary(1, ComponentComplexityAnalyzer.PointsPerComponentFile + SourceKeywords), result.Summary);
    }

    [Fact]
    public void AChangeToAComponentAndItsTest_CountsOnlyTheComponent()
    {
        var result = Analyze("src/components/OrderWidget.tsx", "src/components/OrderWidget.test.tsx", "src/__tests__/OrderList.tsx");

        Assert.Equal(Summary(1, ComponentComplexityAnalyzer.PointsPerComponentFile + SourceKeywords), result.Summary);
    }

    [Fact]
    public void KeywordsOfOtherSourceFiles_DoNotRaiseTheScore()
    {
        var result = Analyze("src/components/OrderWidget.tsx", "src/server/OrderService.cs", "scripts/build.sh");

        Assert.Equal(Summary(1, ComponentComplexityAnalyzer.PointsPerComponentFile + SourceKeywords), result.Summary);
    }

    [Fact]
    public void AChangeWithNoComponent_ScoresZero_WhateverItsKeywords()
    {
        var result = Analyze("src/server/OrderService.cs", "src/server/OrderServiceTests.cs");

        Assert.Equal(Summary(0, 0), result.Summary);
    }

    // A new file whose name git writes in quotes (a backslash, or a byte that is not valid UTF-8), with the same source lines.
    private static IEnumerable<string> QuotedNewFile(string quoted) =>
        new[] { $"diff --git \"a/{quoted}\" \"b/{quoted}\"", "new file mode 100644", "--- /dev/null", $"+++ \"b/{quoted}\"", $"@@ -0,0 +1,{SourceLines.Length} @@" }
            .Concat(SourceLines.Select(l => "+" + l));

    // A name that is not valid UTF-8 (the byte 0xFF) is keyed as git quotes it, closing quote included; its extension is read from the name as text.
    [Fact]
    public void AComponentWhoseNameIsNotValidUtf8_IsStillAComponent()
    {
        const string key = "\"src/app/bad\\377.tsx\"";
        var diff = string.Join('\n', QuotedNewFile("src/app/bad\\377.tsx")) + "\n";

        var result = new ComponentComplexityAnalyzer().Analyze(new ReviewContext { RepoRoot = "/tmp", ChangedFiles = [key], UnifiedDiff = diff });

        Assert.Equal(Summary(1, ComponentComplexityAnalyzer.PointsPerComponentFile + SourceKeywords), result.Summary);
    }

    // git allows a backslash in a file name, so src/Card.tsx and src\Card.tsx are two files on Linux; each counts, with its own keywords.
    [Fact]
    public void TwoFilesThatDifferOnlyBySlashAndBackslash_AreTwoComponents()
    {
        var diff = string.Join('\n', NewFile("src/Card.tsx", SourceLines).Concat(QuotedNewFile("src\\\\Card.tsx"))) + "\n";

        var result = new ComponentComplexityAnalyzer().Analyze(
            new ReviewContext { RepoRoot = "/tmp", ChangedFiles = ["src/Card.tsx", "src\\Card.tsx"], UnifiedDiff = diff });

        Assert.Equal(Summary(2, 2 * (ComponentComplexityAnalyzer.PointsPerComponentFile + SourceKeywords)), result.Summary);
    }

    [Theory]
    [InlineData("src/widgets/card.ts", true)]
    [InlineData("src/app/widgets/card.vue", true)]
    [InlineData("src/widgets/Card.cs", false)]
    [InlineData("src/mywidgets/card.ts", false)]
    [InlineData("src/app/card.razor", true)]
    [InlineData("src/app/card.tsx", false)]
    [InlineData("src/widgets/card.spec.ts", false)]
    public void APolicyIndicator_IsAnExtensionWithADot_OrAFolderName(string path, bool expected)
    {
        IReadOnlyList<string> indicators = ["widgets/", ".razor"];

        Assert.Equal(expected, ComponentComplexityAnalyzer.IsComponentFile(path, indicators));
    }

    [Fact]
    public void TheDefaultIndicators_AreTheFrontEndConventions()
    {
        Assert.Equal([".tsx", ".jsx", ".vue", ".svelte", "components"], new PrRiskConfig().ComponentPathIndicators);
    }
}
