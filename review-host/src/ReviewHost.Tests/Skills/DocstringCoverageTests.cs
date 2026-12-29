using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;
using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The docstring check (<c>prHygiene.docstrings</c>): which functions count as changed, how a doc comment is read in each language, the coverage and its
/// exact comparison with the minimum, the finding, the policy keys, the Pre-merge checks row and the <c>run-summary.json</c> entry.
/// </summary>
public class DocstringCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-docstrings-{Guid.NewGuid():N}");
    private readonly List<string> _policies = new();
    private static readonly GateConfig MinorGate = new() { FailThreshold = Severity.Minor, AdvisoryOnly = false };

    public DocstringCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
        foreach (var p in _policies)
        {
            try { File.Delete(p); } catch (IOException) { }
        }
    }

    private string Policy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-docstrings-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _policies.Add(path);
        return path;
    }

    /// <summary>Writes <paramref name="content"/> to <paramref name="path"/> and returns a diff that adds every line of it as a new file.</summary>
    private string NewFile(string path, string content)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        var lines = content.TrimEnd('\n').Split('\n');
        return $"diff --git a/{path} b/{path}\nnew file mode 100644\n--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{lines.Length} @@\n" + string.Concat(lines.Select(l => "+" + l + "\n"));
    }

    private DocstringCoverage Measure(string diff, params string[] files) =>
        DocstringCoverageCheck.Measure(new PrDocstringsRule { Enabled = true }, _root, files, diff, null, new AnalysisLimits());

    private const string CSharp = """
        namespace Acme.Orders;

        public class OrderService
        {
            /// <summary>Totals the order.</summary>
            public int Total(int a) => a;

            /** Rounds the total. */
            [Obsolete]
            public int Round(int a) => a;

            // A plain comment is not a doc comment.
            public int Tax(int a) => a;

            /// <summary>Not adjacent.</summary>

            public int Ship(int a)
            {
                int Local(int b) => b;
                return Local(a);
            }
        }
        """;

    [Fact]
    public void CSharp_DocCommentsAboveAttributes_Count_AndPlainOrDetachedCommentsDoNot()
    {
        var coverage = Measure(NewFile("src/OrderService.cs", CSharp), "src/OrderService.cs");

        Assert.Equal(DocstringCoverageState.Measured, coverage.State);
        Assert.Equal(4, coverage.Total);
        Assert.Equal(2, coverage.Documented);
        Assert.Equal(50, coverage.Percent);
        Assert.Equal(["Tax", "Ship"], coverage.Undocumented.Select(f => f.Name).ToArray());
        Assert.Equal(13, coverage.Undocumented[0].Line);
    }

    [Fact]
    public void TypeScript_ExportedFunctionsAndDecoratedMethods_ReadTheCommentAboveTheWrapper_AndArrowFunctionsDoNotCount()
    {
        var diff = NewFile("src/orders/export.ts", """
            /** Exports the orders as CSV. */
            export function exportOrders(ids: string[]): string {
              return ids.join(',');
            }

            export const toLine = (id: string) => id;

            class Exporter {
              /** Writes one line. */
              @trace
              write(line: string): void {}

              flush(): void {}
            }
            """);

        var coverage = Measure(diff, "src/orders/export.ts");

        Assert.Equal(3, coverage.Total);
        Assert.Equal(2, coverage.Documented);
        Assert.Equal("flush", Assert.Single(coverage.Undocumented).Name);
    }

    [Fact]
    public void Python_ADocstringIsTheFirstStatementOfTheBody_DecoratorsIncluded()
    {
        var diff = NewFile("src/orders/totals.py", """"
            import functools

            @functools.cache
            def total(order):
                """Totals the order."""
                return sum(order)

            def tax(order):
                # Tax at the standard rate.
                return total(order) * 0.2
            """");

        var coverage = Measure(diff, "src/orders/totals.py");

        Assert.Equal(2, coverage.Total);
        Assert.Equal(1, coverage.Documented);
        Assert.Equal("tax", Assert.Single(coverage.Undocumented).Name);
    }

    [Fact]
    public void Java_AJavadocAboveAnAnnotatedMethod_Counts()
    {
        var diff = NewFile("src/main/java/acme/Orders.java", """
            package acme;

            public class Orders {
                /** Totals the order. */
                @Override
                public int total() { return 0; }

                public int tax() { return 0; }
            }
            """);

        var coverage = Measure(diff, "src/main/java/acme/Orders.java");

        Assert.Equal(2, coverage.Total);
        Assert.Equal(1, coverage.Documented);
    }

    [Fact]
    public void OnlyFunctionsWithAnAddedLine_Count()
    {
        var path = "src/OrderService.cs";
        NewFile(path, CSharp);
        // Line 13 is "public int Tax(int a) => a;": only that function has an added line.
        var diff = $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -13,1 +13,1 @@\n-    public int Tax(int a) => 0;\n+    public int Tax(int a) => a;\n";

        var coverage = Measure(diff, path);

        Assert.Equal(1, coverage.Total);
        Assert.Equal(0, coverage.Documented);
        Assert.Equal(0, coverage.Percent);
    }

    [Fact]
    public void PathsThatDifferOnlyInCase_KeepTheirOwnAddedLines()
    {
        // src/A.py keeps its documented total(); its only added line is the comment at the end. src/a.py is a new file with an undocumented tax().
        var upper = Path.Combine(_root, "src", "A.py");
        Directory.CreateDirectory(Path.GetDirectoryName(upper)!);
        File.WriteAllText(upper, "def total(order):\n    \"\"\"Totals the order.\"\"\"\n    return sum(order)\n\n# end\n");
        var lower = NewFile("src/a.py", "def tax(order):\n    return 0\n");
        if (File.ReadAllText(upper).Contains("tax", StringComparison.Ordinal))
            return; // A file system that ignores letter case cannot hold both files.
        var diff = "diff --git a/src/A.py b/src/A.py\n--- a/src/A.py\n+++ b/src/A.py\n@@ -4,1 +4,2 @@\n \n+# end\n" + lower;

        var coverage = Measure(diff, "src/A.py", "src/a.py");

        Assert.Equal((1, 0), (coverage.Total, coverage.Documented));
        Assert.Equal(("src/a.py", "tax"), (coverage.Undocumented[0].File, coverage.Undocumented[0].Name));
    }

    [Fact]
    public void ANamedFunctionInsideAnAnonymousWrapper_IsCounted_AndTheComplexityTraversalIsItsOwn()
    {
        const string source = "(() => { function run() {} })();\n";
        var coverage = Measure(NewFile("src/boot.js", source), "src/boot.js");

        Assert.Equal(DocstringCoverageState.Measured, coverage.State);
        Assert.Equal((1, 0), (coverage.Total, coverage.Documented));
        Assert.Equal("run", Assert.Single(coverage.Undocumented).Name);

        // The complexity traversal is its own: it gives the arrow function and run metrics each.
        using var service = new AstMetricsService();
        Assert.Equal(new[] { "<anonymous>@L1:C2", "run" }, service.ParseFile("src/boot.js", source, "javascript").Select(f => f.FunctionName));
    }

    [Fact]
    public void AFunctionInsideANamedFunction_IsNotCounted()
    {
        var diff = NewFile("src/orders/totals.py", """"
            def total(order):
                """Totals the order."""
                def line_total(line):
                    return line.price * line.quantity
                return sum(line_total(line) for line in order)
            """");

        var coverage = Measure(diff, "src/orders/totals.py");

        Assert.Equal(DocstringCoverageState.Measured, coverage.State);
        Assert.Equal((1, 1), (coverage.Total, coverage.Documented));
        Assert.Empty(coverage.Undocumented);
    }

    [Fact]
    public void TheArtefactSchemasPage_NamesTheDocstringCheckRun_AndTheCheckRunsScriptHasIt()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "docs", "artefact-schemas.md")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("The repository root was not found above the test folder.");
        var page = File.ReadAllLines(Path.Combine(root, "docs", "artefact-schemas.md"));
        var script = File.ReadAllText(Path.Combine(root, ".github", "scripts", "eip-check-runs.py"));

        var row = Assert.Single(page, l => l.StartsWith("| `CheckRunsEnabled` |", StringComparison.Ordinal));
        Assert.Contains("**EIP pre-merge: Docstring coverage**", row);
        Assert.Contains("\"docstrings\": (\"Docstring coverage\",", script);
    }

    [Fact]
    public void TestFiles_AreLeftOutByDefault_AndAnEmptyExcludeListCountsThem()
    {
        var diff = NewFile("tests/OrderServiceTests.cs", "public class OrderServiceTests\n{\n    public void Totals() { }\n}\n");

        Assert.Equal(DocstringCoverageState.NoFunctions, Measure(diff, "tests/OrderServiceTests.cs").State);
        var all = DocstringCoverageCheck.Measure(new PrDocstringsRule { Enabled = true, ExcludePaths = [] }, _root, ["tests/OrderServiceTests.cs"], diff, null, null);
        Assert.Equal(1, all.Total);
    }

    [Fact]
    public void NoDiff_IsNotMeasured_AndNoSupportedFileIsNoFunctions()
    {
        Assert.Equal(DocstringCoverageState.NotMeasured, Measure("", "src/OrderService.cs").State);
        var diff = NewFile("README.md", "# Orders\n");
        Assert.Equal(DocstringCoverageState.NoFunctions, Measure(diff, "README.md").State);
    }

    [Fact]
    public void AFileThatCannotBeRead_IsCountedUnderAnalysisLimits_AndAloneMakesTheCoverageNotMeasured()
    {
        var diff = "diff --git a/src/Gone.cs b/src/Gone.cs\n--- a/src/Gone.cs\n+++ b/src/Gone.cs\n@@ -1,1 +1,1 @@\n-x\n+public class Gone { public void Run() { } }\n";
        var limits = new AnalysisLimits();

        var coverage = DocstringCoverageCheck.Measure(new PrDocstringsRule { Enabled = true }, _root, ["src/Gone.cs"], diff, null, limits);

        Assert.Equal(DocstringCoverageState.NotMeasured, coverage.State);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(DocstringCoverageCheck.LimitArea, limit.Area);
        Assert.Equal(1, limit.Count);
    }

    [Theory]
    [InlineData(4, 5, 80, true)]
    [InlineData(79, 100, 80, false)]
    [InlineData(0, 3, 0, true)]
    [InlineData(2, 3, 67, false)] // 66.7 per cent is below 67, although it rounds to 67
    public void TheMinimumIsComparedExactly(int documented, int total, int min, bool meets)
    {
        var coverage = new DocstringCoverage(DocstringCoverageState.Measured, total, documented, []);
        Assert.Equal(meets, coverage.Meets(min));
        Assert.Equal(meets ? 0 : 1, DocstringCoverageCheck.Evaluate(new PrDocstringsRule { Enabled = true, MinCoverage = min }, coverage).Count);
    }

    [Fact]
    public void TheShownPercentage_IsRoundedDown()
    {
        var coverage = new DocstringCoverage(DocstringCoverageState.Measured, 3, 2, []);

        Assert.Equal(66, coverage.Percent);
        Assert.Equal("Doc comments on 2 of 3 changed functions (66%)", DocstringCoverageCheck.CoverageSentence(coverage));
        Assert.Equal("Doc comments on 2 of 3 changed functions (66%), which meets the policy minimum of 66%.", DocstringCoverageCheck.PassWhy(coverage, 66));
    }

    [Fact]
    public void AtMost200Files_AreParsed_AndTheRestAreCountedUnderAnalysisLimits()
    {
        var files = new List<string>();
        var diff = new System.Text.StringBuilder();
        for (var i = 0; i < PrHygieneLimits.MaxDocstringFiles + 3; i++)
        {
            var path = $"src/f{i:D3}.ts";
            files.Add(path);
            diff.Append(NewFile(path, $"/** Doc {i}. */\nexport function f{i}(): number {{\n  return {i};\n}}\n"));
        }
        var limits = new AnalysisLimits();

        var coverage = DocstringCoverageCheck.Measure(new PrDocstringsRule { Enabled = true }, _root, files, diff.ToString(), null, limits);

        Assert.Equal(PrHygieneLimits.MaxDocstringFiles, coverage.Total);
        Assert.Equal(PrHygieneLimits.MaxDocstringFiles, coverage.Documented);
        Assert.True(coverage.Capped);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal((DocstringCoverageCheck.LimitArea, "cap", 3), (limit.Area, limit.Kind, limit.Count));
    }

    [Fact]
    public void ACappedCoverage_ThatWouldPass_IsNotRun_AndMergeRiskGetsItsModerateFloor()
    {
        var capped = new DocstringCoverage(DocstringCoverageState.Measured, 200, 200, [], Capped: true);
        Assert.Equal((PreMergeCheckResult.NotRun, DocstringCoverageCheck.CappedWhy), Pair(Row(capped)));
        Assert.Equal((PreMergeCheckResult.NotRun, DocstringCoverageCheck.CappedWhy), Pair(Row(new DocstringCoverage(DocstringCoverageState.NoFunctions, 0, 0, [], Capped: true))));
        Assert.Equal("More than 200 changed C#, TypeScript, JavaScript, Python or Java files have an added line and only the first 200 were read, so the check did not decide.",
            DocstringCoverageCheck.CappedWhy);

        // A failure from the files that were read stands: unread files cannot hide it.
        var low = new DocstringCoverage(DocstringCoverageState.Measured, 4, 1, [new UndocumentedFunction("src/a.cs", "A", 1)], Capped: true);
        Assert.Equal(PreMergeCheckResult.Fail, Row(low, DocstringCoverageCheck.Evaluate(new PrDocstringsRule { Enabled = true }, low)).Result);

        var summary = PreMergeChecksBuilder.BuildSummary(On(), [], "feat: totals", "success", MinorGate, false, docstrings: capped);
        Assert.Equal(PreMergeCheckCodes.ResultNotRun, summary.Checks[^1].Result);
        var risk = MergeRiskBuilder.Build([], MinorGate, null, null, false, summary, null);
        Assert.Equal("Moderate", risk.Level);
        Assert.Contains(risk.Reasons, r => r.Code == MergeRiskCodes.CheckNotRun);
    }

    [Fact]
    public void AParserThatCannotLoad_GivesNotMeasured_AndALimit_AndNeverThrows()
    {
        var diff = NewFile("src/Totals.cs", "public class Totals\n{\n    public int Sum() => 0;\n}\n");
        var limits = new AnalysisLimits();

        var coverage = DocstringCoverageCheck.Measure(new PrDocstringsRule { Enabled = true }, _root, ["src/Totals.cs"], diff, null, limits,
            () => throw new DllNotFoundException("tree-sitter"));

        Assert.Equal(DocstringCoverageState.NotMeasured, coverage.State);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal((DocstringCoverageCheck.LimitArea, "skip"), (limit.Area, limit.Kind));
        Assert.Equal(DocstringCoverageCheck.FailedDetail, limit.Detail);
        var row = Row(coverage);
        Assert.Equal((PreMergeCheckResult.NotRun, DocstringCoverageCheck.NotMeasuredWhy), (row.Result, row.Why));
        Assert.Empty(DocstringCoverageCheck.Evaluate(new PrDocstringsRule { Enabled = true }, coverage));
    }

    [Fact]
    public void AGrammarThatCannotLoad_IsNotAnEmptyFile()
    {
        using var service = new AstMetricsService();
        Assert.Null(service.TryParseFile("src/a.xyz", "x", "no-such-grammar"));
        Assert.Empty(service.ParseFile("src/a.xyz", "x", "no-such-grammar"));
    }

    [Fact]
    public void TheFinding_GivesTheCounts_NamesTenFunctions_AndFollowsTheMode()
    {
        var undocumented = Enumerable.Range(1, 12).Select(i => new UndocumentedFunction("src/a.ts", $"f{i}<script>", i)).ToList();
        var coverage = new DocstringCoverage(DocstringCoverageState.Measured, 15, 3, undocumented);

        var finding = Assert.Single(DocstringCoverageCheck.Evaluate(new PrDocstringsRule { Enabled = true, Mode = PrCheckMode.Error }, coverage));

        Assert.Equal(DocstringCoverageCheck.CoverageId, finding.Id);
        Assert.Equal(PrHygieneSkill.DocstringsRule, finding.Rule);
        Assert.True(finding.BlocksAtAnySeverity);
        Assert.Equal("", finding.File);
        Assert.StartsWith("Doc comments on 3 of 15 changed functions (20%); the policy asks for at least 80% (prHygiene.docstrings.minCoverage).", finding.Message);
        Assert.Contains("f10script (src/a.ts:10) and 2 more.", finding.Message);
        Assert.DoesNotContain("<", finding.Message);
        Assert.True(Assert.Single(DocstringCoverageCheck.Evaluate(new PrDocstringsRule { Enabled = true, Mode = PrCheckMode.Warning }, coverage)).Advisory);
    }

    [Fact]
    public void ThePolicyKeys_AreRead_AndBadValuesAreNotes()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  docstrings:\n    mode: warning\n    minCoverage: 60\n    excludePaths: ['gen/**']\n    severity: Info\n"));
        Assert.True(config.Docstrings.Enabled);
        Assert.Equal(PrCheckMode.Warning, config.Docstrings.Mode);
        Assert.Equal(60, config.Docstrings.MinCoverage);
        Assert.Equal(["gen/**"], config.Docstrings.ExcludePaths);
        Assert.Equal(Severity.Info, config.Docstrings.Severity);
        Assert.True(config.AnyEnabled);

        var bad = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  docstrings:\n    enabled: true\n    minCoverage: 101\n"));
        Assert.Equal(PrHygieneLimits.DefaultDocstringMinCoverage, bad.Docstrings.MinCoverage);
        Assert.Contains(bad.Warnings, w => w.StartsWith("prHygiene.docstrings.minCoverage:", StringComparison.Ordinal));
        Assert.Equal(PrHygieneLimits.DefaultDocstringExcludePaths, bad.Docstrings.ExcludePaths);

        Assert.False(PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  title:\n    enabled: true\n")).Docstrings.Enabled);
        Assert.Equal(["prHygiene.docstrings"], PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  docstrings:\n    mode: error\n")).ErrorModeRuleKeys);
    }

    [Fact]
    public void AScalarExcludePaths_KeepsTheDefaultExclusions_AndAnEmptyListRemovesThem()
    {
        var scalar = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  docstrings:\n    mode: error\n    excludePaths: '**/generated/**'\n"));
        Assert.Equal(PrHygieneLimits.DefaultDocstringExcludePaths, scalar.Docstrings.ExcludePaths);
        Assert.Contains("prHygiene.docstrings.excludePaths: expected a list of globs; using the default", scalar.Warnings);

        var blank = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  docstrings:\n    mode: error\n    excludePaths:\n"));
        Assert.Equal(PrHygieneLimits.DefaultDocstringExcludePaths, blank.Docstrings.ExcludePaths);

        var empty = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  docstrings:\n    mode: error\n    excludePaths: []\n"));
        Assert.Empty(empty.Docstrings.ExcludePaths);
        Assert.Empty(empty.Warnings);
    }

    private static PrHygieneConfig On(int min = 80) => new() { Docstrings = new PrDocstringsRule { Enabled = true, MinCoverage = min } };

    private static PreMergeCheck Row(DocstringCoverage? coverage, IReadOnlyList<Finding>? findings = null, string? title = "feat: totals") =>
        Assert.Single(PreMergeChecksBuilder.Build(On(), findings ?? [], title, "success", MinorGate, docstrings: coverage)!.Checks);

    [Fact]
    public void TheRow_PassesWarnsAndFails_WithTheCountsAndTheMinimum()
    {
        var good = new DocstringCoverage(DocstringCoverageState.Measured, 5, 4, []);
        var pass = Row(good);
        Assert.Equal(PreMergeChecksBuilder.DocstringsCheck, pass.Name);
        Assert.Equal(PreMergeCheckResult.Pass, pass.Result);
        Assert.Equal("Doc comments on 4 of 5 changed functions (80%), which meets the policy minimum of 80%.", pass.Why);

        var low = new DocstringCoverage(DocstringCoverageState.Measured, 4, 1, [new UndocumentedFunction("src/a.cs", "A", 1)]);
        var warning = Row(low, DocstringCoverageCheck.Evaluate(new PrDocstringsRule { Enabled = true, Mode = PrCheckMode.Warning }, low));
        Assert.Equal(PreMergeCheckResult.Warning, warning.Result);
        Assert.Equal("Doc comments on 1 of 4 changed functions (25%), below the policy minimum of 80%, but it does not block the merge.", warning.Why);

        var fail = Row(low, DocstringCoverageCheck.Evaluate(new PrDocstringsRule { Enabled = true }, low));
        Assert.Equal(PreMergeCheckResult.Fail, fail.Result);
        Assert.EndsWith("below the policy minimum of 80%, so it blocks the merge.", fail.Why);
    }

    [Fact]
    public void TheRow_PassesWithNoChangedFunction_AndIsNotRunWhenNotMeasured()
    {
        Assert.Equal((PreMergeCheckResult.Pass, DocstringCoverageCheck.NoFunctionsWhy), Pair(Row(new DocstringCoverage(DocstringCoverageState.NoFunctions, 0, 0, []))));
        Assert.Equal((PreMergeCheckResult.NotRun, DocstringCoverageCheck.NotMeasuredWhy), Pair(Row(DocstringCoverage.NotMeasured)));
        Assert.Equal((PreMergeCheckResult.NotRun, DocstringCoverageCheck.NotMeasuredWhy), Pair(Row(null)));
        Assert.Equal(PreMergeCheckResult.NotRun, Row(new DocstringCoverage(DocstringCoverageState.Measured, 1, 1, []), title: null).Result);
    }

    private static (PreMergeCheckResult, string) Pair(PreMergeCheck row) => (row.Result, row.Why);

    [Fact]
    public void TheSummary_ListsDocstringsLast_OffByDefault_AndWithTheModeWhenOn()
    {
        var off = PreMergeChecksBuilder.BuildSummary(new PrHygieneConfig(), [], "feat: totals", "success", MinorGate, false);
        var entry = off.Checks[^1];
        Assert.Equal((PreMergeCheckCodes.DocstringsId, "Docstring coverage", "off", "off"), (entry.Id, entry.Title, entry.Mode, entry.Result));

        var coverage = new DocstringCoverage(DocstringCoverageState.Measured, 2, 2, []);
        var on = PreMergeChecksBuilder.BuildSummary(On(), [], "feat: totals", "success", MinorGate, false, docstrings: coverage).Checks[^1];
        Assert.Equal(("severity", "pass"), (on.Mode, on.Result));
        Assert.Equal("Doc comments on 2 of 2 changed functions (100%), which meets the policy minimum of 80%.", on.Reason);
    }

    [Fact]
    public void TheSkill_MeasuresTheCoverageItself_WhenTheHostGaveNone()
    {
        var diff = NewFile("src/Totals.cs", "public class Totals\n{\n    public int Sum() => 0;\n}\n");
        var context = new ReviewContext
        {
            RepoRoot = _root,
            PolicyPath = Policy("prHygiene:\n  docstrings:\n    enabled: true\n"),
            PrTitle = "feat: totals",
            ChangedFiles = ["src/Totals.cs"],
            UnifiedDiff = diff,
        };

        var finding = Assert.Single(new PrHygieneSkill().Evaluate(context));

        Assert.Equal(DocstringCoverageCheck.CoverageId, finding.Id);
        Assert.Contains("Doc comments on 0 of 1 changed function (0%)", finding.Message);
        Assert.Equal("prHygiene.docstrings", PrHygieneSkill.PolicyKeyOfRule(finding.Rule));
        Assert.Equal(PreMergeCheckCodes.DocstringsId, PrHygieneSkill.CheckIdOfFinding(finding));
    }

    [Fact]
    public void DocCommentReader_KnowsTheNamedDeclarations()
    {
        Assert.Contains("method_declaration", DocCommentReader.NamedDeclarationTypes);
        Assert.DoesNotContain("arrow_function", DocCommentReader.NamedDeclarationTypes);
        Assert.DoesNotContain("local_function_statement", DocCommentReader.NamedDeclarationTypes);
    }
}
