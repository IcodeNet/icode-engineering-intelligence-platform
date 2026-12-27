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

    private static List<InterfaceChangeRiskAnalyzer.InterfaceChange> Changes(string diff) => InterfaceChangeRiskAnalyzer.FindInterfaceChanges(diff);

    [Fact]
    public void AQuotedNonAsciiName_IsUnquoted()
    {
        var diff = "diff --git \"a/src/caf\\303\\251.ts\" \"b/src/caf\\303\\251.ts\"\n--- \"a/src/caf\\303\\251.ts\"\n+++ \"b/src/caf\\303\\251.ts\"\n@@ -1,0 +1,1 @@\n+export interface A { }\n";

        var change = Assert.Single(Changes(diff));

        Assert.Equal("src/caf\u00e9.ts", change.File);
        Assert.Equal(1, change.Line);
    }

    [Fact]
    public void AQuotedNameWithEscapedQuoteAndBackslash_IsUnquoted()
    {
        var diff = "diff --git \"a/x\\\"y\\\\z.ts\" \"b/x\\\"y\\\\z.ts\"\n--- \"a/x\\\"y\\\\z.ts\"\n+++ \"b/x\\\"y\\\\z.ts\"\n@@ -1,0 +1,1 @@\n+export interface A { }\n";

        var change = Assert.Single(Changes(diff));

        // Paths are normalised like every other changed path: a backslash becomes a forward slash.
        Assert.Equal("x\"y/z.ts", change.File);
    }

    [Fact]
    public void AnAddedLineThatLooksLikeAFileHeader_DoesNotSwitchTheFile()
    {
        var diff = "diff --git a/src/real.ts b/src/real.ts\n--- a/src/real.ts\n+++ b/src/real.ts\n@@ -1,0 +1,3 @@\n" +
                   "+export interface A { }\n++ b/evil.ts\n+export interface B { }\n";

        var changes = Changes(diff);

        Assert.Equal(2, changes.Count);
        Assert.All(changes, c => Assert.Equal("src/real.ts", c.File));
        Assert.Equal(new int?[] { 1, 3 }, changes.Select(c => c.Line));
    }

    [Fact]
    public void AnAddedLineStartingWithPlusPlus_IsNotCounted()
    {
        var diff = "diff --git a/a.ts b/a.ts\n--- a/a.ts\n+++ b/a.ts\n@@ -1,0 +1,2 @@\n+++export interface Hidden { }\n+export interface Shown { }\n";

        var change = Assert.Single(Changes(diff));

        Assert.Equal(2, change.Line);
    }

    [Fact]
    public void SeveralHunks_NumberLinesAcrossHunks()
    {
        var diff = "diff --git a/a.ts b/a.ts\n--- a/a.ts\n+++ b/a.ts\n" +
                   "@@ -1,2 +1,3 @@\n ctx\n-old\n+export interface A { }\n+other\n" +
                   "@@ -50,1 +60,2 @@\n ctx\n+export interface B { }\n";

        var changes = Changes(diff);

        Assert.Equal(new int?[] { 2, 61 }, changes.Select(c => c.Line));
        Assert.All(changes, c => Assert.Equal("a.ts", c.File));
    }

    [Fact]
    public void ARename_UsesTheNewPath()
    {
        var diff = "diff --git a/src/old.ts b/src/new.ts\nsimilarity index 80%\nrename from src/old.ts\nrename to src/new.ts\n--- a/src/old.ts\n+++ b/src/new.ts\n@@ -1,1 +1,2 @@\n ctx\n+export interface A { }\n";

        var change = Assert.Single(Changes(diff));

        Assert.Equal("src/new.ts", change.File);
        Assert.Equal(2, change.Line);
    }

    [Fact]
    public void CrLfDiffs_GiveTheSameChanges()
    {
        var diff = FileDiff("src/a.ts", 4, Exports(2)).Replace("\n", "\r\n");

        var changes = Changes(diff);

        Assert.Equal(2, changes.Count);
        Assert.All(changes, c => Assert.Equal("src/a.ts", c.File));
        Assert.Equal(new int?[] { 4, 5 }, changes.Select(c => c.Line));
    }

    [Fact]
    public void BPrefixIsStrippedOnlyWhenTheDiffUsesPrefixes()
    {
        var diff = "diff --git b/dir/x.ts b/dir/x.ts\n--- b/dir/x.ts\n+++ b/dir/x.ts\n@@ -1,0 +1,1 @@\n+export interface A { }\n";

        Assert.Equal("b/dir/x.ts", Assert.Single(Changes(diff)).File);
    }
    // A new test file is no public interface: nothing outside the tests calls it.
    [Theory]
    [InlineData(".github/scripts/tests/test_delete_sticky_comment.py")]
    [InlineData("reporting/test_report.py")]
    [InlineData("reporting/report_test.py")]
    [InlineData("src/Acme.Orders.Tests/OrderApi.cs")]
    [InlineData("web/src/orders.spec.ts")]
    public void ATestFile_IsNotCounted(string path)
    {
        var lines = path.EndsWith(".py") ? Enumerable.Range(0, 7).Select(i => $"def check_{i}():").ToArray()
            : path.EndsWith(".cs") ? Enumerable.Range(0, 7).Select(i => $"public class Thing{i} {{ }}").ToArray()
            : Exports(7);

        var (result, _) = Run(FileDiff(path, 1, lines));

        Assert.Empty(result.Findings);
        Assert.Equal("0 public interface/API change(s) detected.", result.Summary);
    }

    // A documentation file is no interface either, however much code its examples hold.
    [Theory]
    [InlineData("CHANGELOG.md")]
    [InlineData("docs/wiki/Policy-cookbook.md")]
    [InlineData("review-host/VERIFICATION.md")]
    [InlineData("guide/setup.rst")]
    [InlineData("docs/examples/orders.ts")]
    public void ADocumentationFile_IsNotCounted(string path)
    {
        var (result, _) = Run(FileDiff(path, 1, Exports(7)));

        Assert.Empty(result.Findings);
        Assert.Equal("0 public interface/API change(s) detected.", result.Summary);
    }

    // Python: private helpers (a leading _) and dunders are not counted, at module level or as methods; public module-level def, async def and class
    // count with their name (for __all__), and public methods and nested classes (indented def, async def or class) count with no name, as __all__
    // lists module-level names only.
    [Fact]
    public void Python_CountsPublicModuleLevelNamesAndPublicMethods()
    {
        var diff = FileDiff("src/acme_orders/api.py", 1,
            "def _helper():", "def __private():", "class _Hidden:", "    def _method(self):", "    def __init__(self):", "    def __eq__(self, other):",
            "    class Inner:", "    def submit(self):", "    async def refresh(self):",
            "def create_order(order):", "async def fetch_order(order_id):", "class OrderClient:", "    class _Cache:", "        class Page:");

        var changes = Changes(diff);

        Assert.Equal(new string?[] { null, null, null, "create_order", "fetch_order", "OrderClient", null }, changes.Select(c => c.Name));
        Assert.Equal(new int?[] { 7, 8, 9, 10, 11, 12, 14 }, changes.Select(c => c.Line));
    }

    // Public methods are not filtered by __all__: a class's methods are its interface whether or not the module lists the class.
    [Fact]
    public void Python_Methods_AreNotFilteredByAll()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-pyall-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        try
        {
            File.WriteAllText(Path.Combine(root, "src", "api.py"), "__all__ = ['OrderClient']\nclass OrderClient:\n    pass\n");
            var methods = Enumerable.Range(0, 6).Select(i => $"    def submit_{i}(self):").ToArray();
            var context = new ReviewContext { RepoRoot = root, UnifiedDiff = FileDiff("src/api.py", 3, methods), Limits = new AnalysisLimits() };

            var result = new InterfaceChangeRiskAnalyzer().Analyze(context);

            Assert.Equal("6 public interface/API change(s) detected.", result.Summary);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // A Spec suffix alone is a test name only in a test folder or test project: outside one, OrderSpec.cs is often a production specification type.
    [Theory]
    [InlineData("src/Orders/OrderSpec.cs", false)]
    [InlineData("src/Orders/Specifications/ActiveOrdersSpec.cs", false)]
    [InlineData("tests/Orders/OrderSpec.cs", true)]
    [InlineData("src/Acme.Orders.Tests/OrderSpec.cs", true)]
    [InlineData("src/test/java/acme/OrderSpec.java", true)]
    [InlineData("src/Orders/OrderServiceTests.cs", true)]
    [InlineData("web/src/orders.spec.ts", true)]
    public void SpecSuffix_IsATestOnlyInATestFolder(string path, bool test)
    {
        Assert.Equal(test, InterfaceChangeRiskAnalyzer.IsTestFile(path));
    }

    // Seven private helpers in a Python file: no finding, however many.
    [Fact]
    public void Python_PrivateHelpers_RaiseNoFinding()
    {
        var (result, _) = Run(FileDiff("src/acme_orders/util.py", 1, Enumerable.Range(0, 7).Select(i => $"def _helper_{i}():").ToArray()));

        Assert.Empty(result.Findings);
    }

    // Seven public functions in a Python file are counted, and the threshold of 5 raises a finding.
    [Fact]
    public void Python_PublicFunctions_AreCounted()
    {
        var (result, _) = Run(FileDiff("src/acme_orders/api.py", 1, Enumerable.Range(0, 7).Select(i => $"def create_{i}():").ToArray()));

        var finding = Assert.Single(result.Findings);
        Assert.Contains("Changes 7 public interface/API surface(s) here", finding.Message);
    }

    // When the file at head lists __all__, only the names it lists count.
    [Fact]
    public void Python_RespectsAll()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-pyall-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        try
        {
            var names = Enumerable.Range(0, 7).Select(i => $"create_{i}").ToArray();
            File.WriteAllText(Path.Combine(root, "src", "api.py"),
                "__all__ = [\n    \"create_0\",  # the one export\n]\n" + string.Concat(names.Select(n => $"def {n}():\n    pass\n")));
            var limits = new AnalysisLimits();
            var context = new ReviewContext { RepoRoot = root, UnifiedDiff = FileDiff("src/api.py", 4, names.Select(n => $"def {n}():").ToArray()), Limits = limits };

            var result = new InterfaceChangeRiskAnalyzer().Analyze(context);

            Assert.Empty(result.Findings);
            Assert.Equal("1 public interface/API change(s) detected.", result.Summary);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("__all__ = ['a', \"b\"]\n", "a,b")]
    [InlineData("__all__: list[str] = (\n  'a',\n  'b',  # note\n)\n", "a,b")]
    [InlineData("__all__ = []\n", "")]
    // A bracket in a comment inside the list is not the list's end: comments are ignored, so the names are read in full.
    [InlineData("__all__ = [  # see [docs]\n    'a',\n    'b',\n]\n", "a,b")]
    // __all__ text in a docstring or other triple-quoted string is ignored.
    [InlineData("\"\"\"Orders.\n\n__all__ = ['hidden']\n\"\"\"\n__all__ = ['a']\n", "a")]
    [InlineData("'''\n__all__ += _extra\n'''\n__all__ = ['a']\n", "a")]
    // __all__ in a comment is ignored, so it does not make the list unknown.
    [InlineData("# __all__ += hidden\n__all__ = ['a']\n", "a")]
    // A trailing comma and comments between the items are allowed.
    [InlineData("__all__ = ['a', 'b',]\n", "a,b")]
    [InlineData("__all__ = [\n    'a',  # first\n    # the next one\n    'b',\n]\n", "a,b")]
    // Python joins string literals with no comma between them into one name, so the list is not read.
    [InlineData("__all__ = ['create_' 'order']\n", null)]
    [InlineData("__all__ = [\n    'a'\n    'b',\n]\n", null)]
    [InlineData("__all__ = [\n    'a'  # no comma\n    'b',\n]\n", null)]
    // ('a') is the string 'a', not a tuple: a tuple needs a comma outside the strings. An empty () is a tuple.
    [InlineData("__all__ = ('a')\n", null)]
    [InlineData("__all__ = (\n    'a'\n)\n", null)]
    [InlineData("__all__ = ('a,b')\n", null)]
    [InlineData("__all__ = ('a',)\n", "a")]
    [InlineData("__all__ = ()\n", "")]
    // A comma inside a string is part of the name, not a separator: PythonAll_CommaInsideStringStaysInOneName checks the exact names.
    // A leading comma and two commas in a row are not valid Python, so the list is not read.
    [InlineData("__all__ = [,]\n", null)]
    [InlineData("__all__ = [,'a']\n", null)]
    [InlineData("__all__ = ['a',,'b']\n", null)]
    // Windows line endings.
    [InlineData("__all__ = [\r\n    'a',\r\n    'b',\r\n]\r\n", "a,b")]
    [InlineData("\"\"\"Only a docstring: __all__ = ['a']\"\"\"\n", null)]
    // Any statement on __all__ that is not read in full leaves the list unknown.
    [InlineData("__all__ = ['a']\n__all__ += _extra\n", null)]
    [InlineData("__all__ = ['a']\n__all__.append('b')\n", null)]
    // Only a plain assignment is read: any other use of __all__, anywhere on a line, leaves the list unknown.
    [InlineData("__all__ = ['a']\n__all__ += ['b']\n", null)]
    [InlineData("__all__ = []\n__all__.extend(['d'])\n", null)]
    [InlineData("__all__ = ['a']\nx = 1; __all__ += hidden\n", null)]
    [InlineData("__all__ = ['a']\ndel __all__\n", null)]
    [InlineData("__all__ = ['a']\nglobals()[\"__all__\"].append('b')\n", null)]
    [InlineData("__all__ = ['a']\nif not names: globals()['__all__'] = names\n", null)]
    // A triple-quoted string inside the list may hold a name, so the list is not read.
    [InlineData("__all__ = [\"a\", \"\"\"b\"\"\"]\n", null)]
    [InlineData("__all__ = [\n    'a',\n    \'\'\'b\'\'\',\n]\n", null)]
    [InlineData("__all__ = ['a', r\"\"\"b\"\"\"]\n", null)]
    [InlineData("__all__ = ['a'] + other.__all__\n", null)]
    [InlineData("__all__ = ['a']; __all__ += ['b']\n", null)]
    [InlineData("__all__ = ['a']\nif TYPE_CHECKING:\n    __all__ += ['b']\n", null)]
    [InlineData("__all__ = ['a\\x62']\n", null)]
    // A closing bracket that does not balance the opening one.
    [InlineData("__all__ = ['a', 'b')\n", null)]
    [InlineData("__all__ = ('a', 'b']\n", null)]
    [InlineData("__all__ = ['a', ['b']]\n", null)]
    [InlineData("__all__ = ['a'\n", null)]
    [InlineData("__all__ = [name for name in dir()]\n", null)]
    [InlineData("__all__ = BASE + ['a']\n", null)]
    [InlineData("def f():\n    __all__ = ['a']\n", null)]
    [InlineData("if TYPE_CHECKING:\n    __all__ = ['a']\n", null)]
    [InlineData("x = 1\n", null)]
    // A # inside a string is not a comment, and a string in a comment is not a name.
    [InlineData("__all__ = ['a#b']  # 'c'\n", "a#b")]
    public void PythonAll_ReadsOnlyLiteralLists(string source, string? expected)
    {
        var names = PythonAllNames.Parse(source);

        Assert.Equal(expected, names == null ? null : string.Join(',', names.Order(StringComparer.Ordinal)));
    }

    // A comma inside a string is part of the name, not a separator. The names are compared one by one, because joining
    // them with commas would make the one name a,b look the same as the two names a and b.
    [Fact]
    public void PythonAll_CommaInsideStringStaysInOneName()
    {
        var single = PythonAllNames.Parse("__all__ = ['a,b']\n");
        Assert.NotNull(single);
        Assert.Equal("a,b", Assert.Single(single));

        var two = PythonAllNames.Parse("__all__ = ['a, b', 'c']\n");
        Assert.NotNull(two);
        Assert.Equal(["a, b", "c"], two.Order(StringComparer.Ordinal));
    }
}
