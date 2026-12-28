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

    // A type declaration file only describes types, and a Storybook story only shows a component: neither is a component, under a component folder or by
    // an extension indicator.
    [Theory]
    [InlineData("web/src/components/orderWidget.d.ts")]
    [InlineData("web/src/components/orderWidget.d.mts")]
    [InlineData("web/src/components/orderWidget.d.cts")]
    [InlineData("web/src/components/OrderWidget.stories.tsx")]
    [InlineData("web/src/components/OrderWidget.stories.ts")]
    [InlineData("src/app/OrderWidget.Stories.jsx")]
    [InlineData("web/src/components/OrderWidget.story.tsx")]
    public void ATypeDeclarationOrAStory_IsNotAComponent(string path)
    {
        var result = Analyze(path);

        Assert.Equal(Summary(0, 0), result.Summary);
    }

    [Theory]
    [InlineData("web/src/components/storiesList.tsx")]
    [InlineData("web/src/components/storyCard.tsx")]
    [InlineData("web/src/components/stories/OrderWidget.tsx")]
    [InlineData("web/src/components/d.ts/orderWidget.ts")]
    public void AComponentWhosePathOnlyHoldsTheWordsStoriesOrDts_IsStillAComponent(string path)
    {
        var result = Analyze(path);

        Assert.Equal(Summary(1, ComponentComplexityAnalyzer.PointsPerComponentFile + SourceKeywords), result.Summary);
    }

    // A deleted file: its header says so and its hunk holds only removed lines.
    private static IEnumerable<string> DeletedFile(string path) =>
        new[] { $"diff --git a/{path} b/{path}", "deleted file mode 100644", $"--- a/{path}", "+++ /dev/null", $"@@ -1,{SourceLines.Length} +0,0 @@" }
            .Concat(SourceLines.Select(l => "-" + l));

    // A deleted component file adds neither keywords nor the points per file, also when the changed file list still names it.
    [Fact]
    public void ADeletedComponentFile_AddsNoPoints()
    {
        var diff = string.Join('\n', NewFile("src/components/OrderWidget.tsx", SourceLines).Concat(DeletedFile("src/components/OldWidget.tsx"))) + "\n";

        var result = new ComponentComplexityAnalyzer().Analyze(
            new ReviewContext { RepoRoot = "/tmp", ChangedFiles = ["src/components/OrderWidget.tsx", "src/components/OldWidget.tsx"], UnifiedDiff = diff });

        Assert.Equal(Summary(1, ComponentComplexityAnalyzer.PointsPerComponentFile + SourceKeywords), result.Summary);
    }

    // A name that is not valid UTF-8 is the one kind of deleted file that the host's file filter keeps, because it never opens such a name.
    [Fact]
    public void ADeletedComponentWhoseNameIsNotValidUtf8_AddsNoPoints()
    {
        const string key = "\"src/app/bad\\377.tsx\"";
        var diff = string.Join('\n', new[] { "diff --git \"a/src/app/bad\\377.tsx\" \"b/src/app/bad\\377.tsx\"", "deleted file mode 100644",
            "--- \"a/src/app/bad\\377.tsx\"", "+++ /dev/null", "@@ -1,1 +0,0 @@", "-if (a) return b;" }) + "\n";

        var result = new ComponentComplexityAnalyzer().Analyze(new ReviewContext { RepoRoot = "/tmp", ChangedFiles = [key], UnifiedDiff = diff });

        Assert.Equal(Summary(0, 0), result.Summary);
    }

    // A type change, such as a link replaced by a regular file, is written as two blocks: the path is deleted and then added again, so it still counts.
    [Fact]
    public void APathDeletedAndAddedAgain_StillCounts()
    {
        const string path = "src/components/W.tsx";
        var diff = string.Join('\n',
            $"diff --git a/{path} b/{path}", "deleted file mode 120000", $"--- a/{path}", "+++ /dev/null", "@@ -1 +0,0 @@", "-../x",
            $"diff --git a/{path} b/{path}", "new file mode 100644", "--- /dev/null", $"+++ b/{path}", "@@ -0,0 +1 @@", "+if (a) { return b; }") + "\n";

        var result = new ComponentComplexityAnalyzer().Analyze(new ReviewContext { RepoRoot = "/tmp", ChangedFiles = [path], UnifiedDiff = diff });

        // 2 keywords: if and return.
        Assert.Equal(Summary(1, ComponentComplexityAnalyzer.PointsPerComponentFile + 2), result.Summary);
    }

    // A file that is only renamed has no added lines but is still a changed component file.
    [Fact]
    public void ARenamedComponentFile_StillAddsThePointsPerFile()
    {
        var diff = string.Join('\n', "diff --git a/src/components/Old.tsx b/src/components/New.tsx", "similarity index 100%",
            "rename from src/components/Old.tsx", "rename to src/components/New.tsx") + "\n";

        var result = new ComponentComplexityAnalyzer().Analyze(
            new ReviewContext { RepoRoot = "/tmp", ChangedFiles = ["src/components/New.tsx"], UnifiedDiff = diff });

        Assert.Equal(Summary(1, ComponentComplexityAnalyzer.PointsPerComponentFile), result.Summary);
    }

    [Fact]
    public void TheDefaultIndicators_AreTheFrontEndConventions()
    {
        Assert.Equal([".tsx", ".jsx", ".vue", ".svelte", "components"], new PrRiskConfig().ComponentPathIndicators);
    }
}
