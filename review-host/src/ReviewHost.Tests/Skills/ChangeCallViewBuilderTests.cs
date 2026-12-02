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
        Assert.Contains("10 participant(s)", limit.Detail);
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
        Assert.Contains("21 call(s)", limit.Detail);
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
            ("src/a/index.ts", "export function start() {\n  finish();\n}\n"),
            ("src/b/index.ts", "export function finish() {\n  return 1;\n}\n"));
        var diagram = _builder.Build(root, new[] { "src/a/index.ts", "src/b/index.ts" }, Diff("src/a/index.ts", 2));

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
}
