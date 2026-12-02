using System.Diagnostics;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary><c>testExpectation.stacks</c>: the regexes of each stack, combining stacks, the loader and the skill.</summary>
public class TestExpectationStacksTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
    }

    private string WritePolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-stacks-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    private IReadOnlyList<Finding> Run(string stacks, params string[] changed) =>
        RunPolicy("testExpectation:\n  enabled: true\n  stacks: " + stacks + "\n", changed);

    private IReadOnlyList<Finding> RunPolicy(string yaml, params string[] changed) =>
        new TestExpectationSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = WritePolicy(yaml), ChangedFiles = changed });

    private static IReadOnlyList<TestExpectationStack> Stack(string name) => TestExpectationStacks.Resolve([name], out _);

    // --- The regexes of each stack ---

    [Theory]
    [InlineData("dotnet", "src/Acme.Orders.Tests/OrderServiceTests.cs")]
    [InlineData("dotnet", "src/Acme.Orders.Tests/Fixtures/Basket.cs")]
    [InlineData("dotnet", "tests/Orders/Basket.fs")]
    [InlineData("dotnet", "test/BasketTest.cs")]
    [InlineData("dotnet", "src/OrdersTests/Basket.cs")]
    [InlineData("dotnet", "src/Acme.Orders/OrderServiceTests.cs")]
    [InlineData("dotnet", "src/Acme.Orders/OrderServiceSpec.cs")]
    [InlineData("dotnet", "OrderTests.vb")]
    [InlineData("node", "src/orders/order.test.ts")]
    [InlineData("node", "src/orders/order.spec.tsx")]
    [InlineData("node", "e2e/checkout.cy.js")]
    [InlineData("node", "src/__tests__/helpers.js")]
    [InlineData("node", "tests/setup.ts")]
    [InlineData("node", "web/test/helpers.js")]
    [InlineData("node", "tests/orders.js")]
    [InlineData("python", "tests/test_orders.py")]
    [InlineData("python", "pkg/tests/unit/conftest.py")]
    [InlineData("python", "pkg/test_orders.py")]
    [InlineData("python", "pkg/orders_test.py")]
    [InlineData("python", "pkg/orders_tests.py")]
    [InlineData("java", "src/test/java/acme/OrderServiceTest.java")]
    [InlineData("java", "service/src/test/kotlin/Helpers.kt")]
    [InlineData("java", "src/main/java/acme/OrderServiceTest.java")]
    [InlineData("java", "src/main/java/acme/OrderServiceIT.java")]
    [InlineData("java", "src/main/java/acme/TestOrderService.java")]
    [InlineData("java", "src/main/scala/acme/OrderSpec.scala")]
    [InlineData("go", "pkg/orders/order_test.go")]
    public void TestRegex_RecognisesATestFile(string stack, string path)
    {
        Assert.True(TestExpectationStacks.IsTest(Stack(stack), path), path);
        Assert.False(TestExpectationStacks.IsSource(Stack(stack), path), path);
    }

    [Theory]
    [InlineData("dotnet", "src/Acme.Orders/OrderService.cs")]
    [InlineData("dotnet", "src/Acme.Orders/ITests.cs")]
    [InlineData("dotnet", "src/latest/Basket.cs")]
    [InlineData("dotnet", "src/Contest/Basket.cs")]
    [InlineData("node", "src/orders/order.ts")]
    [InlineData("node", "src/orders/latest.ts")]
    [InlineData("node", "src/orders/latest/order.ts")]
    [InlineData("node", "src/contest/order.ts")]
    [InlineData("node", "vite.config.ts")]
    [InlineData("node", "src/orders/OrderCard.stories.tsx")]
    [InlineData("dotnet", "src/Acme.Orders/Designer.cs")]
    [InlineData("dotnet", "src/Acme.Orders/Big.cs")]
    [InlineData("python", "pkg/orders.py")]
    [InlineData("python", "pkg/attest.py")]
    [InlineData("python", "pkg/contest/orders.py")]
    [InlineData("java", "src/main/java/acme/OrderService.java")]
    [InlineData("java", "src/main/java/acme/ITest.java")]
    [InlineData("java", "src/main/java/acme/Latest.java")]
    [InlineData("go", "pkg/orders/order.go")]
    public void TestRegex_DoesNotRecogniseASourceFile(string stack, string path)
    {
        Assert.False(TestExpectationStacks.IsTest(Stack(stack), path), path);
        Assert.True(TestExpectationStacks.IsSource(Stack(stack), path), path);
    }

    [Theory]
    [InlineData("dotnet", "src/Orders/readme.md")]
    [InlineData("dotnet", "src/Orders/Orders.csproj")]
    [InlineData("node", "src/__tests__/readme.md")]
    [InlineData("node", "src/orders/order.py")]
    [InlineData("python", "src/orders/order.go")]
    [InlineData("java", "src/orders/order.cs")]
    [InlineData("go", "src/orders/order.ts")]
    public void SourceRegex_IgnoresAFileOfAnotherLanguage(string stack, string path)
    {
        Assert.False(TestExpectationStacks.IsSource(Stack(stack), path), path);
        Assert.False(TestExpectationStacks.IsTest(Stack(stack), path), path);
    }

    [Theory]
    [InlineData("dotnet", "src/Acme.Orders/OrderForm.Designer.cs")]
    [InlineData("dotnet", "src/Acme.Orders/OrderForm.Designer.vb")]
    [InlineData("dotnet", "src/Acme.Orders/Orders.g.cs")]
    [InlineData("dotnet", "obj/Debug/Orders.g.i.cs")]
    [InlineData("node", "src/types/orders.d.ts")]
    [InlineData("node", "src/types/orders.d.mts")]
    [InlineData("node", "src/types/orders.d.cts")]
    public void SourceRegex_IgnoresAGeneratedOrDeclarationFile(string stack, string path)
    {
        Assert.False(TestExpectationStacks.IsSource(Stack(stack), path), path);
        Assert.False(TestExpectationStacks.IsTest(Stack(stack), path), path);
    }

    [Fact]
    public void Resolve_AcceptsAliasesAndCaseAndReportsUnknownNames()
    {
        var stacks = TestExpectationStacks.Resolve(["Python", " TS ", "dotnet", "node", "ruby"], out var unknown);

        Assert.Equal(new[] { "dotnet", "node", "python" }, stacks.Select(stack => stack.Name).ToArray());
        Assert.Equal(new[] { "ruby" }, unknown);
        Assert.Equal("dotnet, node, python, java, go", TestExpectationStacks.NameList);
    }

    [Fact]
    public void Regexes_AreAnchoredAndMatchALongPathQuickly()
    {
        var path = string.Concat(Enumerable.Repeat("a/", 2000)) + new string('T', 5000) + "ests/x";
        var stopwatch = Stopwatch.StartNew();
        foreach (var stack in TestExpectationStacks.All)
        {
            Assert.False(TestExpectationStacks.IsTest([stack], path));
            Assert.False(TestExpectationStacks.IsSource([stack], path));
        }

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"took {stopwatch.Elapsed}");
    }

    // --- Combining stacks ---

    [Fact]
    public void CombinedStacks_AUnitedSetOfSourceAndTestFiles()
    {
        var stacks = TestExpectationStacks.Resolve(["dotnet", "python"], out _);

        Assert.True(TestExpectationStacks.IsSource(stacks, "src/Orders/OrderService.cs"));
        Assert.True(TestExpectationStacks.IsSource(stacks, "tools/build_report.py"));
        Assert.True(TestExpectationStacks.IsTest(stacks, "tests/test_report.py"));
        Assert.True(TestExpectationStacks.IsTest(stacks, "src/Orders.Tests/OrderServiceTests.cs"));
        Assert.False(TestExpectationStacks.IsSource(stacks, "web/app.ts"));
    }

    [Fact]
    public void CombinedStacks_ATestOfEitherStackSatisfiesAChangeOfEither()
    {
        Assert.Empty(Run("[dotnet, python]", "src/Orders/OrderService.cs", "tests/test_report.py"));
        Assert.Empty(Run("[dotnet, python]", "tools/build_report.py", "src/Orders.Tests/OrderServiceTests.cs"));
    }

    // --- The skill ---

    [Fact]
    public void Skill_NeedsNoPathPrefixesWithAStack()
    {
        var findings = Run("[dotnet]", "src/Orders/OrderService.cs");

        var finding = Assert.Single(findings);
        Assert.Equal("TestExpectation-MissingTest", finding.Id);
        Assert.Equal(Severity.Minor, finding.Severity);
    }

    [Theory]
    [InlineData("dotnet", "src/Orders/OrderService.cs", "src/Orders.Tests/OrderServiceTests.cs")]
    [InlineData("node", "src/orders/order.ts", "src/orders/order.test.ts")]
    [InlineData("python", "pkg/orders.py", "tests/test_orders.py")]
    [InlineData("java", "src/main/java/acme/OrderService.java", "src/test/java/acme/OrderServiceTest.java")]
    [InlineData("go", "pkg/orders/order.go", "pkg/orders/order_test.go")]
    public void Skill_ASourceChangeWithATestChangeIsClean_AndWithoutOneIsAFinding(string stack, string source, string test)
    {
        Assert.Empty(Run($"[{stack}]", source, test));
        Assert.Single(Run($"[{stack}]", source));
        Assert.Single(Run($"[{stack}]", source, "docs/readme.md"));
    }

    [Fact]
    public void Skill_ATestOnlyChangeAndAChangeOfAnotherLanguageAreClean()
    {
        Assert.Empty(Run("[dotnet]", "src/Orders.Tests/OrderServiceTests.cs"));
        Assert.Empty(Run("[dotnet]", "web/app.ts", "docs/readme.md"));
        Assert.Empty(Run("[python]", "src/Orders/OrderService.cs"));
    }

    [Fact]
    public void Skill_APathPrefixNarrowsTheCheck()
    {
        const string policy = "testExpectation:\n  enabled: true\n  stacks: [dotnet, python]\n  watchPathPrefixes: [src]\n  testPathPrefixes: [src]\n";

        Assert.Empty(RunPolicy(policy, "tools/build_report.py"));
        Assert.Empty(RunPolicy(policy, "src/Orders/OrderService.cs", "src/Orders.Tests/OrderServiceTests.cs"));
        Assert.Single(RunPolicy(policy, "src/Orders/OrderService.cs", "other/Orders.Tests/OrderServiceTests.cs"));
    }

    [Fact]
    public void Skill_ATestFileNameRegexAddsToTheStackTestRegex()
    {
        const string policy = "testExpectation:\n  enabled: true\n  stacks: [dotnet]\n  testFileNameRegexes: [\"Checks\\\\.cs$\"]\n";

        Assert.Empty(RunPolicy(policy, "src/Orders/OrderService.cs", "src/Orders/OrderChecks.cs"));
        Assert.Empty(RunPolicy(policy, "src/Orders/OrderService.cs", "src/Orders.Tests/OrderServiceTests.cs"));
        Assert.Single(RunPolicy(policy, "src/Orders/OrderService.cs", "src/Orders/OrderHelper.cs"));
    }

    [Fact]
    public void Skill_DisabledOrWithoutAKnownStack_UsesThePrefixRules()
    {
        Assert.Empty(RunPolicy("testExpectation:\n  enabled: false\n  stacks: [dotnet]\n", "src/Orders/OrderService.cs"));
        Assert.Empty(RunPolicy("testExpectation:\n  enabled: true\n  stacks: [cobol]\n", "src/Orders/OrderService.cs"));
        Assert.Single(RunPolicy("testExpectation:\n  enabled: true\n  stacks: [cobol]\n  watchPathPrefixes: [src]\n  testPathPrefixes: [tests]\n", "src/Orders/OrderService.cs"));
    }

    // --- The loader ---

    [Fact]
    public void Loader_ReadsStacksAndListsTheUnknownNames()
    {
        var config = PolicyLoader.LoadTestExpectation(WritePolicy("testExpectation:\n  enabled: true\n  stacks: [dotnet, ruby, JS]\n"));

        Assert.Equal(new[] { "dotnet", "ruby", "JS" }, config.Stacks);
        Assert.Equal(new[] { "dotnet", "node" }, config.ResolvedStacks.Select(stack => stack.Name).ToArray());
        Assert.Equal(new[] { "ruby" }, config.UnknownStacks);
    }

    [Fact]
    public void Loader_ADefaultSectionHasNoStacks()
    {
        var config = PolicyLoader.LoadTestExpectation(WritePolicy("testExpectation:\n  enabled: true\n"));

        Assert.Empty(config.Stacks);
        Assert.Empty(config.ResolvedStacks);
        Assert.Empty(config.UnknownStacks);
    }

    [Fact]
    public void Skill_AGeneratedFileAloneIsNotAChange_AndAConfigFileIs()
    {
        Assert.Empty(Run("[dotnet]", "src/Acme.Orders/OrderForm.Designer.cs"));
        Assert.Single(Run("[dotnet]", "src/Acme.Orders/OrderService.cs", "src/Acme.Orders/OrderForm.Designer.cs"));
        Assert.Single(Run("[node]", "vite.config.ts"));
        Assert.Empty(Run("[node]", "src/types/orders.d.ts"));
    }

    [Fact]
    public void Validator_AcceptsStacksAsAKey()
    {
        Assert.Empty(PolicyValidator.Validate(WritePolicy("testExpectation:\n  enabled: true\n  stacks: [dotnet, python]\n")));
    }

    [Fact]
    public void Validator_AcceptsStackNamesInAnyCase()
    {
        Assert.Empty(PolicyValidator.Validate(WritePolicy("testExpectation:\n  enabled: true\n  stacks: [DotNet, Node, TS, Python]\n")));
    }
}
