using System.Diagnostics;
using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class PolicyYamlBudgetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-yaml-budget-{Guid.NewGuid():N}");

    public PolicyYamlBudgetTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string Write(string name, string yaml)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, yaml);
        return path;
    }

    /// <summary>A policy whose anchors nest <paramref name="levels"/> deep, each level holding <paramref name="refs"/> aliases of the one before.</summary>
    private static string AliasHeavy(int levels, int refs)
    {
        var sb = new StringBuilder("gate:\n  advisoryOnly: false\n");
        sb.Append("x-level0: &level0 [lol, lol, lol, lol, lol, lol, lol, lol, lol, lol]\n");
        for (var i = 1; i < levels; i++)
            sb.Append($"x-level{i}: &level{i} [{string.Join(", ", Enumerable.Repeat($"*level{i - 1}", refs))}]\n");
        return sb.ToString();
    }

    private static string FlatList(int count) => "[" + string.Join(",", Enumerable.Repeat("a", count)) + "]";

    [Fact]
    public void AliasHeavyPolicy_IsTooComplex_AndStaysUnderTheSizeCap()
    {
        var yaml = AliasHeavy(levels: 12, refs: 10);

        Assert.True(yaml.Length < RepositoryPolicyGuard.MaxBytes);
        Assert.True(PolicyYamlBudget.IsTooComplex(yaml));
    }

    [Fact]
    public void AliasHeavyPolicy_ThrowsFromTheLoadersWithoutBeingWalked()
    {
        var path = Write("policy.yml", AliasHeavy(levels: 12, refs: 10));

        var stopwatch = Stopwatch.StartNew();
        Assert.Throws<PolicyYamlTooComplexException>(() => PolicyLoader.DeserializeRoot(path));
        Assert.Throws<PolicyYamlTooComplexException>(() => PolicyLoader.LoadGate(path));
        Assert.Throws<PolicyYamlTooComplexException>(() => PolicyLoader.LoadCustomRules(path));
        Assert.Throws<PolicyYamlTooComplexException>(() => PolicyLoader.LoadAIConfig(path));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"took {stopwatch.Elapsed}");
    }

    [Fact]
    public void AliasHeavyPolicy_Validate_ReportsOneWarningQuickly()
    {
        var path = Write("policy.yml", AliasHeavy(levels: 12, refs: 10));

        var stopwatch = Stopwatch.StartNew();
        var warnings = PolicyValidator.Validate(path);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"took {stopwatch.Elapsed}");
        var warning = Assert.Single(warnings);
        Assert.Contains("expand to more than 50000 nodes", warning);
    }

    [Fact]
    public void AliasHeavyRepositoryPolicy_FailsTheMerge()
    {
        var basePath = Write("base.yml", "gate:\n  advisoryOnly: true\n");
        var repoPath = Write("repo.yml", AliasHeavy(levels: 12, refs: 10));

        Assert.Throws<PolicyYamlTooComplexException>(() => PolicyLoader.GetEffectivePolicyPath(basePath, repoPath, overlayEnabled: true));
    }

    [Theory]
    [InlineData("head")]
    [InlineData("head-fallback")]
    [InlineData(null)]
    [InlineData("base")]
    public void AliasHeavyRepositoryPolicy_Advisory_IsRefusedWithANote(string? source)
    {
        var path = Write("policy.yml", AliasHeavy(levels: 12, refs: 10));

        var resolved = RepositoryPolicyGuard.Resolve(_root, path, source, out var note, advisoryOnly: true);

        Assert.Equal("", resolved);
        Assert.NotNull(note);
        Assert.Contains("expand to more than 50000 nodes", note);
        Assert.Contains("the run uses the EIP base policy", note);
        Assert.False(RepositoryPolicyGuard.FailsRun(note, advisoryOnly: true));
    }

    [Theory]
    [InlineData("head")]
    [InlineData("base")]
    public void AliasHeavyRepositoryPolicy_Gating_FailsTheRun(string source)
    {
        var path = Write("policy.yml", AliasHeavy(levels: 12, refs: 10));

        var resolved = RepositoryPolicyGuard.Resolve(_root, path, source, out var note, advisoryOnly: false);

        Assert.Equal("", resolved);
        Assert.Contains("does not fall back", note);
        Assert.True(RepositoryPolicyGuard.FailsRun(note, advisoryOnly: false));
    }

    [Fact]
    public void AliasHeavyRepositoryPolicy_OutsideTheCheckout_IsRefused()
    {
        var checkout = Path.Combine(_root, "checkout");
        Directory.CreateDirectory(checkout);
        var path = Write("outside-policy.yml", AliasHeavy(levels: 12, refs: 10));

        var resolved = RepositoryPolicyGuard.Resolve(checkout, path, "head", out var note);

        Assert.Equal("", resolved);
        Assert.NotNull(note);
    }

    [Fact]
    public void SmallAnchors_StillLoad()
    {
        var path = Write("policy.yml", """
            gate: &gate { failThreshold: Major, advisoryOnly: false }
            x-copy: *gate
            testExpectation:
              watchPathPrefixes: &paths [src, lib]
              testPathPrefixes: [tests]
            x-paths: *paths
            """);

        Assert.False(PolicyYamlBudget.IsTooComplex(File.ReadAllText(path)));
        var gate = PolicyLoader.LoadGate(path);
        Assert.Equal(Severity.Major, gate.FailThreshold);
        Assert.False(gate.AdvisoryOnly);
        Assert.Equal(path, RepositoryPolicyGuard.Resolve(_root, path, "head", out var note));
        Assert.Null(note);
    }

    [Fact]
    public void ShippedBasePolicy_IsWithinTheBudget()
    {
        var basePolicy = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");

        Assert.False(PolicyYamlBudget.IsTooComplex(File.ReadAllText(basePolicy)));
    }

    [Fact]
    public void NodeBudget_CountsEveryNode_AtTheLimit()
    {
        // The root sequence is one node and each scalar is one more.
        Assert.False(PolicyYamlBudget.IsTooComplex(FlatList(PolicyYamlBudget.MaxNodes - 1)));
        Assert.True(PolicyYamlBudget.IsTooComplex(FlatList(PolicyYamlBudget.MaxNodes)));
    }

    [Fact]
    public void NodeBudget_CountsAnAliasOncePerUse()
    {
        // The anchored list is 11 nodes and each alias adds 11 more, so 4544 aliases fit and 4545 do not.
        var fits = "[&l [a, a, a, a, a, a, a, a, a, a], " + string.Join(",", Enumerable.Repeat("*l", 4544)) + "]";
        var over = "[&l [a, a, a, a, a, a, a, a, a, a], " + string.Join(",", Enumerable.Repeat("*l", 4545)) + "]";

        Assert.False(PolicyYamlBudget.IsTooComplex(fits));
        Assert.True(PolicyYamlBudget.IsTooComplex(over));
    }

    [Fact]
    public void DepthCap_AppliesToLiteralNesting()
    {
        Assert.False(PolicyYamlBudget.IsTooComplex(new string('[', PolicyYamlBudget.MaxDepth - 1) + "a" + new string(']', PolicyYamlBudget.MaxDepth - 1)));
        Assert.True(PolicyYamlBudget.IsTooComplex(new string('[', PolicyYamlBudget.MaxDepth) + "a" + new string(']', PolicyYamlBudget.MaxDepth)));
    }

    [Fact]
    public void DepthCap_AppliesToNestingThroughAliases()
    {
        // Each level holds one alias of the level before: few nodes, but the expanded tree is 70 levels deep.
        var sb = new StringBuilder("x0: &l0 [a]\n");
        for (var i = 1; i < 70; i++)
            sb.Append($"x{i}: &l{i} [*l{i - 1}]\n");

        Assert.True(PolicyYamlBudget.IsTooComplex(sb.ToString()));
    }

    [Fact]
    public void AnAliasInsideItsOwnAnchor_IsTooComplex() =>
        Assert.True(PolicyYamlBudget.IsTooComplex("a: &a [*a]\n"));

    [Fact]
    public void MalformedYaml_IsLeftToTheDeserializer()
    {
        Assert.False(PolicyYamlBudget.IsTooComplex("gate: [unclosed\n"));
        Assert.False(PolicyYamlBudget.IsTooComplex("gate: *unknown\n"));
    }

    [Fact]
    public void EachDocumentOfAStream_StartsWithItsOwnBudget()
    {
        var one = "gate: &g [a, a, a]\nx: *g\n";

        Assert.False(PolicyYamlBudget.IsTooComplex(one + "---\n" + one));
    }
}
