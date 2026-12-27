using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.CallGraph;

namespace ReviewHost.Tests.Skills;

public class ChangeCallViewBuilderTests : IDisposable
{
    private readonly ChangeCallViewBuilder _builder = new();
    private readonly List<string> _roots = new();

    public void Dispose()
    {
        _builder.Dispose();
        foreach (var root in _roots)
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private string Repo(params (string Path, string Content)[] files)
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-callview-{Guid.NewGuid():N}");
        _roots.Add(root);
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        return root;
    }

    /// <summary>A diff that changes the given new-file lines of one file (each as an added line).</summary>
    private static string Diff(string file, params int[] lines)
    {
        var parts = new List<string> { $"diff --git a/{file} b/{file}", $"--- a/{file}", $"+++ b/{file}" };
        foreach (var line in lines)
        {
            parts.Add($"@@ -{line},0 +{line},1 @@");
            parts.Add("+changed");
        }
        return string.Join("\n", parts);
    }

    private static string Text(CallViewDiagram diagram) =>
        string.Join("\n", diagram.Messages.Select(m => $"{diagram.Participants[m.From].Label} -> {diagram.Participants[m.To].Label}: {m.Callee}"));

    private const string CSharpService = """
        namespace Acme.Orders;

        public class CheckoutService
        {
            private readonly StockClient _stock = new();

            public void PlaceOrder(string sku)
            {
                Validate(sku);
                _stock.Reserve(sku);
                this.Audit(sku);
            }

            private void Validate(string sku) { }

            private void Audit(string sku) { }
        }

        public class StockClient
        {
            public void Reserve(string sku) { }
        }
        """;

    [Fact]
    public void CSharp_ChangedMethod_DrawsItsCallsInSourceOrder()
    {
        var root = Repo(("src/CheckoutService.cs", CSharpService));
        var diagram = _builder.Build(root, new[] { "src/CheckoutService.cs" }, Diff("src/CheckoutService.cs", 9));

        Assert.NotNull(diagram);
        Assert.Equal(new[] { "CheckoutService", "StockClient" }, diagram.Participants.Select(p => p.Label));
        Assert.Equal("""
            CheckoutService -> CheckoutService: Validate
            CheckoutService -> StockClient: Reserve
            CheckoutService -> CheckoutService: Audit
            """.Replace("\r", ""), Text(diagram));
    }

    [Fact]
    public void CSharp_ChangedCallee_DrawsItsDirectCaller()
    {
        var root = Repo(("src/CheckoutService.cs", CSharpService));
        // Line 21 is the body of StockClient.Reserve: only the call to it is drawn, not the other calls of PlaceOrder.
        var diagram = _builder.Build(root, new[] { "src/CheckoutService.cs" }, Diff("src/CheckoutService.cs", 21));

        Assert.NotNull(diagram);
        Assert.Equal("CheckoutService -> StockClient: Reserve", Text(diagram));
    }

    [Fact]
    public void TypeScript_ModulesAndClasses_ResolveAcrossTheParsedFiles()
    {
        var root = Repo(
            ("src/orders/checkout.ts", """
                import { priceBasket } from './pricing';

                export function checkout(basket: Basket) {
                  const total = priceBasket(basket);
                  basket.items.forEach(item => logLine(item));
                  return total;
                }

                const logLine = (item: Item) => {
                  console.log(item);
                };
                """),
            ("src/orders/pricing.ts", """
                export class PriceList {
                  lookup(sku: string) { return 1; }
                }

                export function priceBasket(basket: Basket) {
                  const list = new PriceList();
                  return basket.items.map(i => list.lookup(i.sku));
                }
                """));
        var diagram = _builder.Build(root, new[] { "src/orders/checkout.ts", "src/orders/pricing.ts" }, Diff("src/orders/checkout.ts", 4));

        Assert.NotNull(diagram);
        // forEach, console.log and map are not declared in a parsed file, so they are not drawn. The call inside the arrow callback belongs to checkout.
        Assert.Equal("""
            checkout.ts -> pricing.ts: priceBasket
            checkout.ts -> checkout.ts: logLine
            """.Replace("\r", ""), Text(diagram));
    }

    [Fact]
    public void Python_SelfCallsAndModuleFunctions_Resolve()
    {
        var root = Repo(("app/billing.py", """
            def charge(invoice):
                gateway = Gateway()
                gateway.send(invoice)
                record(invoice)


            def record(invoice):
                pass


            class Gateway:
                def send(self, invoice):
                    self.sign(invoice)

                def sign(self, invoice):
                    pass
            """));
        var diagram = _builder.Build(root, new[] { "app/billing.py" }, Diff("app/billing.py", 13));

        Assert.NotNull(diagram);
        // send changed: its caller (charge) and its callee (sign).
        Assert.Equal("""
            billing.py -> Gateway: send
            Gateway -> Gateway: sign
            """.Replace("\r", ""), Text(diagram));
    }

    [Fact]
    public void Java_MethodInvocations_Resolve()
    {
        var root = Repo(("src/main/java/acme/Orders.java", """
            package acme;

            public class Orders {
                public void submit() {
                    validate();
                    new Ledger().post();
                }

                private void validate() { }
            }

            class Ledger {
                void post() { }
            }
            """));
        var diagram = _builder.Build(root, new[] { "src/main/java/acme/Orders.java" }, Diff("src/main/java/acme/Orders.java", 5));

        Assert.NotNull(diagram);
        Assert.Equal("""
            Orders -> Orders: validate
            Orders -> Ledger: post
            """.Replace("\r", ""), Text(diagram));
    }

    [Fact]
    public void ANameThatTwoClassesDeclare_IsNotDrawn()
    {
        var root = Repo(("src/Ambiguous.cs", """
            public class Caller
            {
                public void Run(object x)
                {
                    x.Save();
                    Helper();
                }

                private void Helper() { }
            }

            public class FileStore { public void Save() { } }

            public class DbStore { public void Save() { } }
            """));
        var diagram = _builder.Build(root, new[] { "src/Ambiguous.cs" }, Diff("src/Ambiguous.cs", 5));

        Assert.NotNull(diagram);
        Assert.Equal("Caller -> Caller: Helper", Text(diagram));
    }

    [Fact]
    public void NoCallResolves_NoDiagram_AndOneLimit()
    {
        var root = Repo(("src/leaf.ts", """
            export function format(value: number) {
              return value.toFixed(2);
            }
            """));
        var limits = new AnalysisLimits();
        var diagram = _builder.Build(root, new[] { "src/leaf.ts" }, Diff("src/leaf.ts", 2), limits);

        Assert.Null(diagram);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(CallViewMermaid.LimitArea, limit.Area);
        Assert.Equal(AnalysisLimitKinds.Skip, limit.Kind);
        Assert.Contains("no call", limit.Detail);
    }

    [Fact]
    public void NoParsedSourceChanged_NoDiagram_AndNoLimit()
    {
        var root = Repo(("README.md", "# Orders"), ("config/app.json", "{}"), ("src/app.rb", "def run; end"));
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(root, new[] { "README.md", "config/app.json", "src/app.rb" }, null, limits));
        Assert.True(limits.IsEmpty);
    }

    [Fact]
    public void AChangeOutsideEveryFunction_NoDiagram_AndNoLimit()
    {
        var root = Repo(("src/CheckoutService.cs", CSharpService));
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(root, new[] { "src/CheckoutService.cs" }, Diff("src/CheckoutService.cs", 1), limits));
        Assert.True(limits.IsEmpty);
    }

    [Fact]
    public void MoreThanTheParticipantCap_NoDiagram_AndACapLimit()
    {
        // One changed function that calls nine other classes: ten participants.
        var classes = string.Join("\n", Enumerable.Range(1, 9).Select(i => $"public class Step{i} {{ public void Run{i}() {{ }} }}"));
        var calls = string.Join("\n", Enumerable.Range(1, 9).Select(i => $"        new Step{i}().Run{i}();"));
        var code = $"public class Pipeline\n{{\n    public void Go()\n    {{\n{calls}\n    }}\n}}\n{classes}\n";
        var root = Repo(("src/Pipeline.cs", code));
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(root, new[] { "src/Pipeline.cs" }, Diff("src/Pipeline.cs", 5), limits));
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(CallViewMermaid.LimitArea, limit.Area);
        Assert.Equal(AnalysisLimitKinds.Cap, limit.Kind);
        Assert.Contains("more than the 8 participants", limit.Detail);
    }

    [Fact]
    public void MoreThanTheMessageCap_NoDiagram_AndACapLimit()
    {
        var calls = string.Join("\n", Enumerable.Range(1, 21).Select(_ => "        Step();"));
        var code = $"public class Loop\n{{\n    public void Go()\n    {{\n{calls}\n    }}\n\n    private void Step() {{ }}\n}}\n";
        var root = Repo(("src/Loop.cs", code));
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(root, new[] { "src/Loop.cs" }, Diff("src/Loop.cs", 5), limits));
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(AnalysisLimitKinds.Cap, limit.Kind);
        Assert.Contains("20 calls", limit.Detail);
    }

    [Fact]
    public void ExactlyAtTheCaps_IsDrawn()
    {
        var classes = string.Join("\n", Enumerable.Range(1, 7).Select(i => $"public class Step{i} {{ public void Run{i}() {{ }} }}"));
        var calls = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"        new Step{(i % 7) + 1}().Run{(i % 7) + 1}();"));
        var code = $"public class Pipeline\n{{\n    public void Go()\n    {{\n{calls}\n    }}\n}}\n{classes}\n";
        var root = Repo(("src/Pipeline.cs", code));

        var diagram = _builder.Build(root, new[] { "src/Pipeline.cs" }, Diff("src/Pipeline.cs", 5));

        Assert.NotNull(diagram);
        Assert.Equal(CallViewMermaid.MaxParticipants, diagram.Participants.Count);
        Assert.Equal(CallViewMermaid.MaxMessages, diagram.Messages.Count);
    }

    [Fact]
    public void MoreChangedSourceFilesThanTheFileCap_NoDiagram_AndACapLimit()
    {
        var files = Enumerable.Range(1, ChangeCallViewBuilder.MaxFiles + 1).Select(i => $"src/m{i}.ts").ToArray();
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(Repo(), files, null, limits));
        Assert.Equal(AnalysisLimitKinds.Cap, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void TwoModulesWithTheSameFileName_AreToldApartByPath()
    {
        var root = Repo(
            ("src/a/index.ts", "import { finish } from '../b';\n\nexport function start() {\n  finish();\n}\n"),
            ("src/b/index.ts", "export function finish() {\n  return 1;\n}\n"));
        var diagram = _builder.Build(root, new[] { "src/a/index.ts", "src/b/index.ts" }, Diff("src/a/index.ts", 4));

        Assert.NotNull(diagram);
        Assert.Equal(new[] { "index.ts (src/a/index.ts)", "index.ts (src/b/index.ts)" }, diagram.Participants.Select(p => p.Label));
    }

    [Fact]
    public void ChangedLines_CountAddedAndRemovedLinesButNotContext()
    {
        var diff = string.Join("\n",
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,4 +1,4 @@",
            " one",
            "-two",
            "+two!",
            " three",
            " four");
        var lines = ChangeCallViewBuilder.ChangedLines(diff);
        Assert.Equal(new[] { 2 }, lines["src/a.ts"].OrderBy(x => x));
    }

    [Fact]
    public void CSharp_ACallOnAListField_IsNotDrawnToAChangedClassWithTheSameMethodName()
    {
        var root = Repo(
            ("src/Cart.cs", """
                using System.Collections.Generic;

                public class Cart
                {
                    private readonly List<int> _items = new();

                    public void AddItem(int id)
                    {
                        _items.Add(id);
                    }
                }
                """),
            ("src/Ledger.cs", """
                public class Ledger
                {
                    public void Add(int amount)
                    {
                    }
                }
                """));
        var limits = new AnalysisLimits();
        var diagram = _builder.Build(root, new[] { "src/Cart.cs", "src/Ledger.cs" },
            Diff("src/Cart.cs", 9) + "\n" + Diff("src/Ledger.cs", 4), limits);

        Assert.Null(diagram);
        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void CSharp_ACallOnATypedField_IsDrawnToThatClass()
    {
        var root = Repo(
            ("src/Cart.cs", """
                public class Cart
                {
                    private readonly Ledger _ledger;

                    public Cart(Ledger ledger) { _ledger = ledger; }

                    public void Checkout(int amount)
                    {
                        _ledger.Add(amount);
                    }
                }
                """),
            ("src/Ledger.cs", """
                public class Ledger
                {
                    public void Add(int amount) { }
                }

                public class Journal
                {
                    public void Add(int amount) { }
                }
                """));
        var diagram = _builder.Build(root, new[] { "src/Cart.cs", "src/Ledger.cs" }, Diff("src/Cart.cs", 9));

        Assert.NotNull(diagram);
        Assert.Equal("Cart -> Ledger: Add", Text(diagram));
    }

    [Fact]
    public void Python_ABuiltinCall_IsNotDrawnToAChangedModuleThatDeclaresTheName()
    {
        var root = Repo(
            ("app/report.py", "def summary(total):\n    print(total)\n"),
            ("app/console.py", "def print(text):\n    return text\n"));
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(root, new[] { "app/console.py", "app/report.py" },
            Diff("app/report.py", 2) + "\n" + Diff("app/console.py", 2), limits));
        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void Python_AnImportedFunction_IsDrawnToItsModule()
    {
        var root = Repo(
            ("app/report.py", "from app.console import emit\n\n\ndef summary(total):\n    emit(total)\n"),
            ("app/console.py", "def emit(text):\n    return text\n"));

        var diagram = _builder.Build(root, new[] { "app/console.py", "app/report.py" }, Diff("app/report.py", 5));

        Assert.NotNull(diagram);
        Assert.Equal("report.py -> console.py: emit", Text(diagram));
    }

    [Fact]
    public void JavaScript_AGlobalFetch_IsNotDrawnToAChangedModuleThatDeclaresFetch()
    {
        var root = Repo(
            ("web/orders.js", "export function loadOrders() {\n  return fetch('/orders');\n}\n"),
            ("web/http.js", "export function fetch(url) {\n  return url;\n}\n"));
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(root, new[] { "web/http.js", "web/orders.js" },
            Diff("web/orders.js", 2) + "\n" + Diff("web/http.js", 2), limits));
        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void JavaScript_AnUnknownReceiver_IsNotDrawn()
    {
        var root = Repo(
            ("web/orders.js", "export function save(store, order) {\n  store.put(order);\n}\n"),
            ("web/cache.js", "export class Cache {\n  put(value) {\n    return value;\n  }\n}\n"));
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(root, new[] { "web/cache.js", "web/orders.js" }, Diff("web/orders.js", 2), limits));
    }

    [Fact]
    public void MarkChanged_MarksTheInnermostFunctionOnly()
    {
        ParsedFunction F(string name, int start, int end) => new("a.ts", name, "a.ts", "a.ts", start, end, 0, Array.Empty<CallSite>());
        var outer = F("outer", 1, 10);
        var inner = F("inner", 3, 5);
        var later = F("later", 12, 14);
        var oneA = F("oneA", 20, 20);
        var oneB = F("oneB", 20, 20);
        var changed = new HashSet<ParsedFunction>(ReferenceEqualityComparer.Instance);

        ChangeCallViewBuilder.MarkChanged(new[] { later, inner, outer, oneB, oneA }, new HashSet<int> { 4, 20 }, changed);
        Assert.Equal(new[] { "inner", "oneA", "oneB" }, changed.Select(f => f.Name).OrderBy(n => n, StringComparer.Ordinal));

        changed.Clear();
        ChangeCallViewBuilder.MarkChanged(new[] { later, inner, outer }, new HashSet<int> { 7, 13 }, changed);
        Assert.Equal(new[] { "later", "outer" }, changed.Select(f => f.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    /// <summary>A diff that adds every line of each file: a new file per path.</summary>
    private static string NewFilesDiff(IEnumerable<(string Path, string Content)> files) =>
        string.Join("\n", files.Select(f =>
        {
            var lines = f.Content.Split('\n');
            return $"diff --git a/{f.Path} b/{f.Path}\n--- /dev/null\n+++ b/{f.Path}\n@@ -0,0 +1,{lines.Length} @@\n" + string.Join("\n", lines.Select(l => "+" + l));
        }));

    [Fact]
    public void HostileManyFunctions_StopAtTheFunctionCap_Quickly()
    {
        // Forty files of about 480 KB, each with about 15,700 one-line functions, every line changed.
        var files = Enumerable.Range(1, ChangeCallViewBuilder.MaxFiles).Select(i =>
        {
            var body = string.Join("\n", Enumerable.Range(1, 15_700).Select(j => $"function f{j}() {{ f{j + 1}(); }}"));
            return ($"src/gen{i:D2}.js", body[..Math.Min(body.Length, 480_000)]);
        }).ToArray();
        var root = Repo(files);
        var limits = new AnalysisLimits();
        var timer = System.Diagnostics.Stopwatch.StartNew();

        var diagram = _builder.Build(root, files.Select(f => f.Item1).ToArray(), NewFilesDiff(files), limits);

        timer.Stop();
        Assert.Null(diagram);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(AnalysisLimitKinds.Cap, limit.Kind);
        Assert.Contains("5000 functions", limit.Detail);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"The call view took {timer.Elapsed.TotalSeconds:F1} s.");
    }

    [Fact]
    public void ManyChangedFunctionsUnderTheFunctionCap_StopAtTheDiagramCap_Quickly()
    {
        // 4,900 one-line functions, every line changed, each calling the next: the view stops at the twenty-first call.
        var body = string.Join("\n", Enumerable.Range(1, 4_900).Select(j => $"function f{j}() {{ f{j + 1}(); }}"));
        var files = new[] { ("src/chain.js", body) };
        var root = Repo(files);
        var limits = new AnalysisLimits();
        var timer = System.Diagnostics.Stopwatch.StartNew();

        Assert.Null(_builder.Build(root, new[] { "src/chain.js" }, NewFilesDiff(files), limits));

        timer.Stop();
        Assert.Equal(AnalysisLimitKinds.Cap, Assert.Single(limits.Snapshot()).Kind);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"The call view took {timer.Elapsed.TotalSeconds:F1} s.");
    }

    [Fact]
    public void LargeSourceFiles_StopAtTheCharacterCap_Quickly()
    {
        // Forty files of about 480 KB, each one function with tens of thousands of calls.
        var files = Enumerable.Range(1, ChangeCallViewBuilder.MaxFiles).Select(i =>
        {
            var body = "function big() {\n" + string.Join("\n", Enumerable.Range(0, 40_000).Select(j => $"  store{j % 7}.put{j}(x);")) + "\n}\n";
            return ($"src/big{i:D2}.js", body[..Math.Min(body.Length, 480_000)]);
        }).ToArray();
        var root = Repo(files);
        var limits = new AnalysisLimits();
        var timer = System.Diagnostics.Stopwatch.StartNew();

        Assert.Null(_builder.Build(root, files.Select(f => f.Item1).ToArray(), null, limits));

        timer.Stop();
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(AnalysisLimitKinds.Cap, limit.Kind);
        Assert.Contains("2000000 characters", limit.Detail);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"The call view took {timer.Elapsed.TotalSeconds:F1} s.");
    }

    [Fact]
    public void Python_AStandardLibraryImport_IsNotDrawnToAChangedModuleWithTheSameName()
    {
        var root = Repo(
            ("app/util/report.py", "import json\n\n\ndef render(data):\n    return json.dumps(data)\n"),
            ("app/util/json.py", "def dumps(data):\n    return str(data)\n"));
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(root, new[] { "app/util/json.py", "app/util/report.py" },
            Diff("app/util/report.py", 5) + "\n" + Diff("app/util/json.py", 2), limits));
        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void Python_AFromImportOfAStandardModule_IsNotDrawnToANestedModuleWithTheSamePath()
    {
        var root = Repo(
            ("app/files.py", "from os.path import join\n\n\ndef locate(name):\n    return join('/data', name)\n"),
            ("app/os/path.py", "def join(a, b):\n    return a + b\n"));
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(root, new[] { "app/files.py", "app/os/path.py" },
            Diff("app/files.py", 5) + "\n" + Diff("app/os/path.py", 2), limits));
        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void Python_AnAbsoluteImportOfTheImportersOwnPackage_IsAnchoredUnderIt()
    {
        var root = Repo(
            ("services/orders/api.py", "from orders.billing import charge\n\n\ndef submit(order):\n    charge(order)\n"),
            ("services/orders/billing.py", "def charge(order):\n    return order\n"));

        var diagram = _builder.Build(root, new[] { "services/orders/api.py", "services/orders/billing.py" }, Diff("services/orders/api.py", 5));

        Assert.NotNull(diagram);
        Assert.Equal("api.py -> billing.py: charge", Text(diagram));
    }

    [Fact]
    public void CSharp_AClassNameReceiverInAnotherNamespace_IsNotDrawn()
    {
        var root = Repo(
            ("src/Web/Uploads.cs", """
                using System.IO;

                namespace Acme.Web;

                public class Uploads
                {
                    public string Target(string name)
                    {
                        return Path.Combine("/data", name);
                    }
                }
                """),
            ("src/Geometry/Path.cs", """
                namespace Acme.Geometry;

                public class Path
                {
                    public static Path Combine(string a, string b) => new Path();
                }
                """));
        var limits = new AnalysisLimits();

        Assert.Null(_builder.Build(root, new[] { "src/Geometry/Path.cs", "src/Web/Uploads.cs" }, Diff("src/Web/Uploads.cs", 9), limits));
        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void CSharp_AClassNameReceiverInAUsedNamespace_IsDrawn()
    {
        var root = Repo(
            ("src/Web/Uploads.cs", """
                using Acme.Geometry;

                namespace Acme.Web;

                public class Uploads
                {
                    public void Target(string name)
                    {
                        Path.Combine("/data", name);
                    }
                }
                """),
            ("src/Geometry/Path.cs", """
                namespace Acme.Geometry;

                public class Path
                {
                    public static void Combine(string a, string b) { }
                }
                """));

        var diagram = _builder.Build(root, new[] { "src/Geometry/Path.cs", "src/Web/Uploads.cs" }, Diff("src/Web/Uploads.cs", 9));

        Assert.NotNull(diagram);
        Assert.Equal("Uploads -> Path: Combine", Text(diagram));
    }

    // A changed file whose name holds a backslash, src\CheckoutService.cs, is a file of its own on Linux: the readers key it by that name, so the
    // call view reads that file and finds its changed lines, and the AST metrics find its changed ranges, rather than looking for src/CheckoutService.cs.
    [Fact]
    public void ABackslashName_IsLookedUpByItsOwnName()
    {
        if (OperatingSystem.IsWindows())
            return; // A backslash separates folders on Windows; CI runs on Linux.
        const string name = "src\\CheckoutService.cs";
        var root = Repo((name, CSharpService));
        var diff = Diff(name, 9);

        Assert.NotNull(_builder.Build(root, new[] { name }, diff));

        using var metrics = new ReviewHost.Skills.AstMetrics.AstMetricsService();
        var functions = metrics.AnalyzeChangedFunctions(root, new[] { name }, diff);
        Assert.NotEmpty(functions);
        Assert.All(functions, f => Assert.True(f.StartLine <= 9 && f.EndLine >= 9, $"{f.FunctionName} does not hold the changed line"));
    }
}
