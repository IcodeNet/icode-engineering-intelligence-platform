using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class TestExpectationSkillTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-skill-testexp-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    [Fact]
    public void NoWatchChange_ReturnsEmpty()
    {
        var policy = WriteTempPolicy("""
            testExpectation:
              enabled: true
              watchPathPrefixes: [apps/web/src]
              testPathPrefixes: [apps/web/src]
              testFileNameRegexes: ["\\.test\\.(ts|tsx)$"]
            """);
        var skill = new TestExpectationSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            ChangedFiles = new[] { "docs/readme.md" }
        };
        Assert.True(skill.IsApplicable(ctx));
        Assert.Empty(skill.Evaluate(ctx));
    }

    [Fact]
    public void WatchChangeWithoutTestChange_ReturnsFinding()
    {
        var policy = WriteTempPolicy("""
            testExpectation:
              enabled: true
              watchPathPrefixes: [apps/web/src]
              testPathPrefixes: [apps/web/src]
              testFileNameRegexes: ["\\.test\\.(ts|tsx)$"]
            """);
        var skill = new TestExpectationSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            ChangedFiles = new[] { "apps/web/src/Button.tsx" }
        };
        var findings = skill.Evaluate(ctx);
        Assert.Single(findings);
        Assert.Equal("TestExpectation-MissingTest", findings[0].Id);
        Assert.Equal(Severity.Minor, findings[0].Severity);
    }

    [Fact]
    public void WatchPrefix_DoesNotMatchSiblingDirectoryWithSharedStem()
    {
        var policy = WriteTempPolicy("""
            testExpectation:
              enabled: true
              watchPathPrefixes: [apps/web/src]
              testPathPrefixes: [apps/web/tests]
            """);
        var skill = new TestExpectationSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            ChangedFiles = new[] { "apps/web/src-legacy/old.ts" }
        };
        Assert.Empty(skill.Evaluate(ctx));
    }

    // --- Built-in test file patterns (no testFileNameRegexes in the policy) ---

    private static readonly string[] DefaultPolicy =
    [
        "testExpectation:",
        "  enabled: true",
        "  watchPathPrefixes: [src]",
        "  testPathPrefixes: [src, tests]"
    ];

    private IReadOnlyList<Finding> Run(string[] changed, string? policyYaml = null)
    {
        var policy = WriteTempPolicy(policyYaml ?? string.Join("\n", DefaultPolicy) + "\n");
        return new TestExpectationSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, ChangedFiles = changed });
    }

    [Theory]
    [InlineData("src/Orders/OrderServiceTests.cs")]
    [InlineData("src/Orders/OrderServiceTest.cs")]
    [InlineData("src/Orders/OrderServiceSpec.cs")]
    [InlineData("src/orders/OrderTests.fs")]
    [InlineData("src/orders/OrderTest.java")]
    [InlineData("src/orders/OrderServiceIT.java")]
    [InlineData("src/orders/OrderTest.kt")]
    [InlineData("src/orders/OrderSpec.scala")]
    [InlineData("tests/test_orders.py")]
    [InlineData("tests/orders_test.py")]
    [InlineData("src/orders/orders_test.go")]
    [InlineData("src/orders/orders.test.ts")]
    [InlineData("src/orders/orders.spec.tsx")]
    [InlineData("src/orders/orders.test.js")]
    [InlineData("src/orders/orders.test.mjs")]
    [InlineData("src/orders/orders_spec.rb")]
    [InlineData("tests/orders_test.rb")]
    [InlineData("tests/test_orders.rb")]
    [InlineData("src/orders/TestOrder.java")]
    [InlineData("src/orders/TestOrderService.kt")]
    [InlineData("src/orders/OrderServiceTestCase.java")]
    [InlineData("src/orders/Test.java")]
    [InlineData("src/orders/orders.cy.ts")]
    [InlineData("src/orders/checkout.cy.js")]
    [InlineData("src/__tests__/orders.ts")]
    [InlineData("src/__tests__/nested/helpers.js")]
    [InlineData("src/orders/__tests__/orders.tsx")]
    [InlineData("src/orders/Test.cs")]
    [InlineData("src/orders/IBANTests.cs")]
    public void DefaultPatterns_RecogniseTheTestFilesOfCommonLanguages(string testFile)
    {
        Assert.Empty(Run(new[] { "src/orders/source.file", testFile }));
    }

    [Theory]
    [InlineData("src/orders/OrderService.cs")]
    [InlineData("src/orders/Contest.cs")]
    [InlineData("src/orders/Latest.java")]
    [InlineData("src/orders/WAIT.java")]
    [InlineData("tests/conftest.py")]
    [InlineData("tests/fixtures/orders.json")]
    [InlineData("tests/README.md")]
    [InlineData("src/orders/orders.go")]
    [InlineData("src/orders/orders.ts")]
    [InlineData("src/orders/orders.rb")]
    [InlineData("src/orders/ITest.cs")]
    [InlineData("src/orders/ITests.cs")]
    [InlineData("src/orders/ISpec.cs")]
    [InlineData("src/orders/ITest.java")]
    [InlineData("src/orders/Testing.java")]
    [InlineData("src/orders/Testimonial.kt")]
    [InlineData("src/__tests__/fixtures/orders.json")]
    [InlineData("src/__tests__/README.md")]
    [InlineData("src/orders/__tests__x/orders.ts")]
    [InlineData("src/orders/orders.cy.json")]
    public void DefaultPatterns_DoNotTreatOtherFilesUnderATestPathAsTests(string file)
    {
        var findings = Run(new[] { "src/orders/source.file", file });

        Assert.Single(findings);
        Assert.Equal("TestExpectation-MissingTest", findings[0].Id);
    }

    [Fact]
    public void ATestsFolderAtTheRepositoryRoot_CountsWhenItIsATestPathPrefix()
    {
        var yaml = "testExpectation:\n  enabled: true\n  watchPathPrefixes: [src]\n  testPathPrefixes: [__tests__]\n";

        Assert.Empty(Run(new[] { "src/orders/source.file", "__tests__/foo.ts" }, yaml));
    }

    [Fact]
    public void ConfiguredRegexes_ReplaceTheDefaultPathPatternsToo()
    {
        var yaml = string.Join("\n", DefaultPolicy) + "\n  testFileNameRegexes: [\"^check_.*\\\\.py$\"]\n";

        Assert.Single(Run(new[] { "src/a.py", "src/__tests__/a.ts" }, yaml));
    }

    [Fact]
    public void ConfiguredRegexes_ReplaceTheDefaultPatterns()
    {
        var yaml = string.Join("\n", DefaultPolicy) + "\n  testFileNameRegexes: [\"^check_.*\\\\.py$\"]\n";

        Assert.Single(Run(new[] { "src/a.py", "tests/test_a.py" }, yaml));
        Assert.Empty(Run(new[] { "src/a.py", "tests/check_a.py" }, yaml));
    }

    [Fact]
    public void TheDefaultPatterns_AreValidRegexes_AndTheConfigStaysDisabledByDefault()
    {
        foreach (var pattern in TestExpectationConfig.DefaultTestFileNameRegexes.Concat(TestExpectationConfig.DefaultTestFilePathRegexes))
            _ = new System.Text.RegularExpressions.Regex(pattern);

        Assert.False(new TestExpectationConfig().Enabled);
        Assert.Equal(TestExpectationConfig.DefaultTestFileNameRegexes, new TestExpectationConfig().EffectiveTestFileNameRegexes);
        Assert.Equal(new[] { "x" }, new TestExpectationConfig { TestFileNameRegexes = new[] { "x" } }.EffectiveTestFileNameRegexes.ToArray());
    }

    // A changed name that is not valid UTF-8 is keyed as git quotes it, so it starts and ends with a quote. The plugin matches watch and test paths
    // against the form it reads as text, so such a test file counts as a test change and such a source file is watched.
    [Theory]
    [InlineData(new[] { "src/app.py", "\"tests/test_\\377.py\"" }, false)]
    [InlineData(new[] { "\"src/bad\\377.py\"" }, true)]
    public void ANameThatIsNotValidUtf8_IsMatchedAsItReadsAsText(string[] changed, bool missingTest)
    {
        var policy = Path.Combine(Path.GetTempPath(), $"eip-testexp-{Guid.NewGuid():N}.yml");
        File.WriteAllText(policy, "testExpectation:\n  enabled: true\n  watchPathPrefixes: [src]\n  testPathPrefixes: [tests]\n  testFileNameRegexes: [\"^test_.*\\\\.py$\"]\n");
        try
        {
            var context = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, ChangedFiles = changed };

            var findings = new ReviewHost.Plugins.TestExpectationPlugin().Run(context);

            Assert.Equal(missingTest, findings.Any(f => f.Id == "TestExpectation-MissingTest"));
        }
        finally
        {
            File.Delete(policy);
        }
    }

    // A watch or test path prefix written in quotes with spaces at its ends is trimmed when the policy is loaded, so the check reads src/security.
    [Fact]
    public void APaddedPathPrefix_IsTrimmedAtLoad()
    {
        var policy = Path.Combine(Path.GetTempPath(), $"eip-testexp-pad-{Guid.NewGuid():N}.yml");
        File.WriteAllText(policy, "testExpectation:\n  enabled: true\n  watchPathPrefixes: [\"  src/security  \"]\n  testPathPrefixes: [\"  tests  \"]\n  testFileNameRegexes: [\"\\\\.test\\\\.cs$\"]\nprRisk:\n  criticalPathPrefixes: [\"  src/security  \"]\n  warnIfDeletesUnderPaths: [\"  src/security  \", \"   \"]\n");
        try
        {
            var missing = new TestExpectationSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, ChangedFiles = ["src/security/x.cs"] });
            var covered = new TestExpectationSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, ChangedFiles = ["src/security/x.cs", "tests/x.test.cs"] });

            Assert.Contains(missing, f => f.Id == "TestExpectation-MissingTest");
            Assert.Empty(covered);
            var config = PolicyLoader.LoadTestExpectation(policy);
            Assert.Equal(new[] { "src/security" }, config.WatchPathPrefixes);
            Assert.Equal(new[] { "tests" }, config.TestPathPrefixes);
            var risk = PolicyLoader.LoadPrRisk(policy);
            Assert.Equal(new[] { "src/security" }, risk.CriticalPathPrefixes);
            Assert.Equal(new[] { "src/security" }, risk.WarnIfDeletesUnderPaths);
        }
        finally
        {
            File.Delete(policy);
        }
    }

    // A file whose valid name reads like git's quoted form of a lossy name is keyed with a / in front (/"src/\377.py", real name "src/\377.py" in
    // a folder named "src). The plugin matches watch paths against the real name, so a watch prefix "src watches it, and the / alone does not decide.
    [Fact]
    public void AMarkedKey_IsMatchedByItsRealName()
    {
        var policy = Path.Combine(Path.GetTempPath(), $"eip-testexp-mark-{Guid.NewGuid():N}.yml");
        File.WriteAllText(policy, "testExpectation:\n  enabled: true\n  watchPathPrefixes: ['\"src']\n  testPathPrefixes: [tests]\n");
        try
        {
            var context = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, ChangedFiles = ["/\"src/\\377.py\""] };

            var findings = new ReviewHost.Plugins.TestExpectationPlugin().Run(context);

            Assert.Contains(findings, f => f.Id == "TestExpectation-MissingTest");
        }
        finally
        {
            File.Delete(policy);
        }
    }
}
