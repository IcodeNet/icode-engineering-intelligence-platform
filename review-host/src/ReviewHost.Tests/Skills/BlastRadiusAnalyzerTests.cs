using System.Runtime.Versioning;
using ReviewHost.Contracts;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

public class BlastRadiusAnalyzerTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var d in _tempDirs) try { Directory.Delete(d, recursive: true); } catch { }
    }

    private string CreateWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-blast-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _tempDirs.Add(root);
        return root;
    }

    private static void WriteFile(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Summary(string root) =>
        new BlastRadiusAnalyzer().Analyze(new ReviewContext
        {
            RepoRoot = root,
            ChangedFiles = new[] { "src/acme-orders-web.ts" }
        }).Summary;

    private static void WriteImporter(string root, string relative) =>
        WriteFile(root, relative, "import { x } from './acme-orders-web';\n");

    [Fact]
    public void CountsImportersInWorkspace()
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");

        Assert.Equal("~1 downstream importer(s) of changed modules.", Summary(root));
    }

    [Theory]
    [InlineData(".eip-repo")]
    [InlineData(".eip-out")]
    [InlineData("node_modules")]
    [InlineData(".git")]
    [InlineData("bin")]
    [InlineData("obj")]
    public void SkipsExcludedDirectories(string dirName)
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");
        WriteImporter(root, $"{dirName}/nested/a.ts");
        WriteImporter(root, $"{dirName}/b.ts");

        Assert.Equal("~1 downstream importer(s) of changed modules.", Summary(root));
    }

    [SymlinkFact]
    public void DoesNotFollowSymlinkedDirectory()
    {
        var root = CreateWorkspace();
        var external = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");
        WriteImporter(external, "lib/a.ts");
        WriteImporter(external, "lib/b.ts");

        Directory.CreateSymbolicLink(Path.Combine(root, "linked-eip"), external);

        Assert.Equal("~1 downstream importer(s) of changed modules.", Summary(root));
    }

    [SymlinkFact]
    public void DoesNotFollowEipRepoSymlink()
    {
        var root = CreateWorkspace();
        var external = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");
        WriteImporter(external, "review-host/a.ts");

        Directory.CreateSymbolicLink(Path.Combine(root, ".eip-repo"), external);

        Assert.Equal("~1 downstream importer(s) of changed modules.", Summary(root));
    }

    [Fact]
    public void OmitsSkippedNoteWhenAllDirectoriesAreReadable()
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");

        Assert.DoesNotContain("could not be read", Summary(root));
    }

    [UnreadableDirectoryFact]
    [UnsupportedOSPlatform("windows")]
    public void ReportsDirectoriesSkippedBecauseTheyCannotBeRead()
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");
        WriteImporter(root, "locked/a.ts");
        var locked = Path.Combine(root, "locked");

        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Assert.Equal(
                "~1 downstream importer(s) of changed modules. 1 directory could not be read and was skipped.",
                Summary(root));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static string SummaryOf(string root, string content)
    {
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteFile(root, "src/checkout.ts", content);
        return Summary(root);
    }

    [Theory]
    [InlineData("import { x } from './acme-orders-web';\n", 1)]
    [InlineData("import { x } from './ACME-Orders-WEB';\n", 1)]
    [InlineData("const a = require ( './acme-orders-web' );\n", 1)]
    [InlineData("using Acme.Acme-Orders-Web;\n", 0)]
    [InlineData("import './acme-orders-web';\n", 1)]
    [InlineData("const m = await import('./acme-orders-web');\n", 1)]
    [InlineData("import { x } from './acme-orders-web.js';\n", 1)]
    [InlineData("import { x } from '../src/acme-orders-web';\n", 1)]
    [InlineData("export * from \"./acme-orders-web\";\n", 1)]
    [InlineData("// see acme-orders-web, then import x\n", 0)]
    [InlineData("import { y } from './other';\nconst n = 'acme-orders-web';\n", 0)]
    [InlineData("const n = 'acme-orders-web';\n", 0)]
    [InlineData("important acme-orders-web\n", 0)]
    [InlineData("first line\nimport { x } from './acme-orders-web';\n", 1)]
    public void MatchesAnImportKeywordFollowedByAChangedModuleOnTheSameLine(string content, int expected)
    {
        var root = CreateWorkspace();

        Assert.Equal($"~{expected} downstream importer(s) of changed modules.", SummaryOf(root, content));
    }

    [Fact]
    public void ManyChangedFilesDoNotChangeWhichFilesImportThem()
    {
        var root = CreateWorkspace();
        var changed = Enumerable.Range(0, 500).Select(i => $"src/mod{i}.ts").ToArray();
        WriteFile(root, "src/consumer.ts", "import { x } from './mod321';\n");
        WriteFile(root, "src/other.ts", "import { x } from './lodash';\n");

        var summary = new BlastRadiusAnalyzer().Analyze(new ReviewContext { RepoRoot = root, ChangedFiles = changed }).Summary;

        Assert.Equal("~1 downstream importer(s) of changed modules.", summary);
    }

    [Fact]
    public void StopsAtTheFileLimitAndSaysTheCountIsALowerBound()
    {
        var root = CreateWorkspace();
        for (var i = 0; i < 10; i++)
            WriteImporter(root, $"src/importer{i}.ts");

        var summary = new BlastRadiusAnalyzer(maxFiles: 4).Analyze(new ReviewContext
        {
            RepoRoot = root,
            ChangedFiles = new[] { "src/acme-orders-web.ts" }
        }).Summary;

        Assert.Equal(
            "~4 downstream importer(s) of changed modules. The scan stopped at its limit of 4 source files, so the count is a lower bound.",
            summary);
    }

    [Fact]
    public void TheFileLimit_IsRecordedAsALimit()
    {
        var root = CreateWorkspace();
        for (var i = 0; i < 10; i++)
            WriteImporter(root, $"src/importer{i}.ts");
        var context = new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/acme-orders-web.ts" } };

        new BlastRadiusAnalyzer(maxFiles: 4).Analyze(context);

        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("PrRisk.BlastRadius", limit.Area);
        Assert.Equal("cap", limit.Kind);
        Assert.Equal(4, limit.Count);
        Assert.Contains("limit of 4 source files", limit.Detail);
        Assert.Contains("lower bound", limit.Detail);
    }

    [Fact]
    public void TheTimeBudget_IsRecordedAsATimeout()
    {
        var root = CreateWorkspace();
        WriteImporter(root, "src/checkout.ts");
        var context = new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/acme-orders-web.ts" } };

        new BlastRadiusAnalyzer(timeBudget: TimeSpan.Zero).Analyze(context);

        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("PrRisk.BlastRadius", limit.Area);
        Assert.Equal("timeout", limit.Kind);
        Assert.Equal(0, limit.Count);
        Assert.Contains("time budget after 0 source file(s)", limit.Detail);
    }

    [Fact]
    public void ASourceFileOverTheSizeLimit_IsRecordedAsASkippedFile()
    {
        var root = CreateWorkspace();
        WriteImporter(root, "src/checkout.ts");
        WriteFile(root, "src/generated-bundle.ts", new string('x', 600 * 1024));
        var context = new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/acme-orders-web.ts" } };

        var summary = new BlastRadiusAnalyzer().Analyze(context).Summary;

        Assert.Equal("~1 downstream importer(s) of changed modules.", summary);
        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("skip", limit.Kind);
        Assert.Equal(1, limit.Count);
        Assert.Contains("larger than 512 KB", limit.Detail);
    }

    [Fact]
    public void AScanThatIsNotLimited_RecordsNothing()
    {
        var root = CreateWorkspace();
        WriteImporter(root, "src/checkout.ts");
        var context = new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/acme-orders-web.ts" } };

        new BlastRadiusAnalyzer().Analyze(context);

        Assert.True(context.Limits.IsEmpty);
    }

    [Fact]
    public void StopsAtTheTimeBudgetAndSaysTheCountIsALowerBound()
    {
        var root = CreateWorkspace();
        WriteImporter(root, "src/checkout.ts");

        var summary = new BlastRadiusAnalyzer(timeBudget: TimeSpan.Zero).Analyze(new ReviewContext
        {
            RepoRoot = root,
            ChangedFiles = new[] { "src/acme-orders-web.ts" }
        }).Summary;

        Assert.Equal(
            "~0 downstream importer(s) of changed modules. The scan stopped at its time budget after 0 source file(s), so the count is a lower bound.",
            summary);
    }

    [Fact]
    public void ARunBudgetThatIsUsedUpSkipsTheDimension()
    {
        var root = CreateWorkspace();
        WriteImporter(root, "src/checkout.ts");

        var result = new BlastRadiusAnalyzer().Analyze(
            new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/acme-orders-web.ts" } },
            new AnalysisBudget(TimeSpan.Zero));

        Assert.Equal("Blast radius skipped (time budget).", result.Summary);
        Assert.Equal(1.2, result.Weight);
        Assert.Equal("time budget", result.SkippedReason);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("PrRisk-DimensionSkipped", finding.Id);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Contains("Blast radius did not run (time budget)", finding.Message);
    }

    [Fact]
    public void NoNoteAppearsWhenTheScanIsNotCapped()
    {
        var root = CreateWorkspace();
        WriteImporter(root, "src/checkout.ts");

        Assert.DoesNotContain("lower bound", Summary(root));
    }

    private static DimensionResult Analyze(string root, params string[] changed) =>
        new BlastRadiusAnalyzer().Analyze(new ReviewContext { RepoRoot = root, ChangedFiles = changed });

    [Fact]
    public void AMatchOnTheBaseNameAloneIsReportedAndNotCounted()
    {
        var root = CreateWorkspace();
        for (var i = 0; i < 25; i++)
            WriteFile(root, $"src/low{i}.ts", "import { x } from 'acme-orders-web';\n");

        var result = Analyze(root, "src/acme-orders-web.ts");

        Assert.Equal(
            "~0 downstream importer(s) of changed modules. Confidence: 0 resolved by path (high), 0 by qualified name (medium). 25 more file(s) match by base name only (low confidence) and are not counted.",
            result.Summary);
        Assert.Equal(0.0, result.RawScore);
        Assert.Equal(DimensionSeverityLevel.Low, result.Level);
        Assert.Empty(result.Findings);
        Assert.Null(result.SkippedReason);
    }

    [Fact]
    public void AQualifiedNameCountsAndIsReportedAsMediumConfidence()
    {
        var root = CreateWorkspace();
        WriteFile(root, "web/page.ts", "import { x } from 'lib/acme-orders-web';\n");
        WriteFile(root, "web/other.ts", "import { x } from './lib/acme-orders-web';\n");

        var result = Analyze(root, "src/lib/acme-orders-web.ts");

        Assert.Equal(
            "~1 downstream importer(s) of changed modules. Confidence: 0 resolved by path (high), 1 by qualified name (medium).",
            result.Summary);
        Assert.Equal(1.0 / 20, result.RawScore, 3);
    }

    [Fact]
    public void ThePathResolvedImportersAreCountedOncePerFileAtTheirBestConfidence()
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/checkout.ts", "import { a } from 'acme-orders-web';\nimport { b } from './acme-orders-web';\n");

        var result = Analyze(root, "src/acme-orders-web.ts");

        Assert.Equal("~1 downstream importer(s) of changed modules.", result.Summary);
    }

    [Fact]
    public void ACommonFileNameDoesNotMatchEveryImport()
    {
        var root = CreateWorkspace();
        for (var i = 0; i < 25; i++)
            WriteFile(root, $"src/consumers/c{i}.ts", "import { total } from '../billing/index';\nimport { u } from '../billing/utils';\nimport t from 'types';\n");

        var result = Analyze(root, "src/orders/index.ts", "src/orders/utils.ts", "src/orders/types.ts");

        Assert.Equal("~0 downstream importer(s) of changed modules.", result.Summary);
        Assert.Equal(0.0, result.RawScore);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public void AnIndexFileIsFoundByItsDirectory()
    {
        var root = CreateWorkspace();
        for (var i = 0; i < 20; i++)
            WriteFile(root, $"src/consumers/c{i}.ts", "import { orders } from '../orders';\n");

        var result = Analyze(root, "src/orders/index.ts");

        Assert.Equal("~20 downstream importer(s) of changed modules.", result.Summary);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("PrRisk-BlastRadius", finding.Id);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal(
            "Estimated blast radius: 20 file(s) import changed modules (20 resolved by path, 0 by qualified name); threshold is 20.",
            finding.Message);
        Assert.Equal(1.0, result.RawScore);
    }

    [Fact]
    public void APythonImporterIsFoundByTheDottedModulePath()
    {
        var root = CreateWorkspace();
        WriteFile(root, "app/main.py", "from acme.orders import place\n");
        WriteFile(root, "app/other.py", "from acme.billing import place\n");
        WriteFile(root, "app/types_user.py", "from types import SimpleNamespace\n");

        var result = Analyze(root, "acme/orders.py", "acme/types.py");

        Assert.Equal("~1 downstream importer(s) of changed modules.", result.Summary);
    }

    [Fact]
    public void ACSharpImporterIsFoundByTheDeclaredNamespaceAndTypeName()
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/Acme/Orders/Checkout.cs", "namespace Acme.Orders;\n\npublic static class Checkout { }\n");
        WriteFile(root, "src/Web/Page.cs", "using static Acme.Orders.Checkout;\n");
        WriteFile(root, "src/Web/Other.cs", "using Acme.Billing;\nusing static Acme.Billing.Invoices;\n");

        var result = Analyze(root, "src/Acme/Orders/Checkout.cs");

        Assert.Equal("~1 downstream importer(s) of changed modules.", result.Summary);
    }

    [Fact]
    public void DocumentationAndConfigFilesAreSkippedAndCounted()
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");

        var result = Analyze(root, "README.md", "docs/guide.md", "package.json", "assets/logo.png", "src/acme-orders-web.ts");

        Assert.Equal(
            "~1 downstream importer(s) of changed modules. 4 changed file(s) skipped as documentation, config or binary.",
            result.Summary);
    }

    [Fact]
    public void AChangeOfDocumentationOnlyHasNothingToMeasureAndIsNotASkippedDimension()
    {
        var root = CreateWorkspace();
        WriteImporter(root, "src/checkout.ts");

        var result = Analyze(root, "README.md", "config/acme-orders-web.json");

        Assert.Equal(
            "~0 downstream importer(s) of changed modules. 2 changed file(s) skipped as documentation, config or binary.",
            result.Summary);
        Assert.Equal(0.0, result.RawScore);
        Assert.Null(result.SkippedReason);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public void ASkippedDimensionStillNeverLowersTheScoreWhileADocumentationOnlyChangeScoresZero()
    {
        var root = CreateWorkspace();
        var other = new DimensionResult { Dimension = "Other", RawScore = 0.9, Weight = 1.0 };
        var skipped = new BlastRadiusAnalyzer().Analyze(
            new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/acme-orders-web.ts" } }, new AnalysisBudget(TimeSpan.Zero));
        var measuredZero = Analyze(root, "README.md");

        var withSkipped = RiskAggregator.Aggregate(new[] { other, skipped });
        var withZero = RiskAggregator.Aggregate(new[] { other, measuredZero });

        Assert.True(withSkipped.RiskScore >= RiskAggregator.Aggregate(new[] { other }).RiskScore);
        Assert.True(withZero.RiskScore < withSkipped.RiskScore);
    }
}
