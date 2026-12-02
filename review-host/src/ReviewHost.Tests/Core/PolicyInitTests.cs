using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Core;

/// <summary><c>ReviewHost --init-policy</c>: the arguments, the starter policies and the safety of the output path.</summary>
public class PolicyInitTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), $"eip-init-{Guid.NewGuid():N}");
    private readonly string _cwd;
    private readonly string _outside;

    public PolicyInitTests()
    {
        _cwd = Path.Combine(_parent, "checkout");
        _outside = Path.Combine(_parent, "elsewhere");
        Directory.CreateDirectory(_cwd);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try { Directory.Delete(_parent, true); } catch { }
    }

    private static string BasePolicy => Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");

    private (int Exit, string Out, string Err) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = PolicyCommands.Run(args, output, error, _cwd, _ => null);
        return (exit, output.ToString(), error.ToString());
    }

    // --- Arguments ---

    [Fact]
    public void Arguments_WithoutACommandFlag_AreNotAPolicyCommand()
    {
        Assert.False(PolicyCommandLine.IsPolicyCommand([]));
        Assert.False(PolicyCommandLine.IsPolicyCommand(["--version"]));
        Assert.False(PolicyCommandLine.IsPolicyCommand(["--profile", "enforce"]));
        var parsed = PolicyCommandLine.Parse(["--profile", "enforce"]);
        Assert.Equal(PolicyCommandKind.None, parsed.Kind);
        Assert.Null(parsed.Error);
    }

    [Fact]
    public void Arguments_InitPolicyAlone_UsesTheDefaults()
    {
        var parsed = PolicyCommandLine.Parse(["--init-policy"]);

        Assert.Null(parsed.Error);
        Assert.Equal(PolicyCommandKind.Init, parsed.Kind);
        Assert.Equal(PolicyProfile.Advisory, parsed.Profile);
        Assert.Null(parsed.Output);
        Assert.False(parsed.Force);
    }

    [Fact]
    public void Arguments_InitPolicy_ReadsProfileOutputAndForce()
    {
        var parsed = PolicyCommandLine.Parse(["--init-policy", "--profile", "Enforce", "--output", "config/eip.yml", "--force"]);

        Assert.Null(parsed.Error);
        Assert.Equal(PolicyProfile.Enforce, parsed.Profile);
        Assert.Equal("config/eip.yml", parsed.Output);
        Assert.True(parsed.Force);
    }

    [Fact]
    public void Arguments_AcceptTheNameEqualsValueForm()
    {
        var parsed = PolicyCommandLine.Parse(["--init-policy", "--profile=ENFORCE", "--output=out.yml"]);

        Assert.Null(parsed.Error);
        Assert.Equal(PolicyProfile.Enforce, parsed.Profile);
        Assert.Equal("out.yml", parsed.Output);
    }

    [Fact]
    public void Arguments_ExplainPolicy_ReadsThePolicyPaths()
    {
        var parsed = PolicyCommandLine.Parse(["--explain-policy", "--policy", "a/policy.yml", "--org-policy=/tmp/org.yml"]);

        Assert.Null(parsed.Error);
        Assert.Equal(PolicyCommandKind.Explain, parsed.Kind);
        Assert.Equal("a/policy.yml", parsed.PolicyPath);
        Assert.Equal("/tmp/org.yml", parsed.OrgPolicyPath);
    }

    [Theory]
    [InlineData("unknown profile", "--init-policy --profile strict")]
    [InlineData("--profile needs a value", "--init-policy --profile")]
    [InlineData("--output needs a value", "--init-policy --output --force")]
    [InlineData("--output needs a value", "--init-policy --output=")]
    [InlineData("cannot be combined", "--init-policy --explain-policy")]
    [InlineData("belong to --explain-policy", "--init-policy --policy p.yml")]
    [InlineData("belong to --init-policy", "--explain-policy --force")]
    [InlineData("belong to --init-policy", "--explain-policy --profile enforce")]
    [InlineData("given more than once", "--init-policy --force --force")]
    [InlineData("unknown argument", "--init-policy extra")]
    [InlineData("takes no value", "--init-policy --force=yes")]
    public void Arguments_ThatAreNotValid_AreReported(string expected, string arguments)
    {
        var parsed = PolicyCommandLine.Parse(arguments.Split(' '));

        Assert.NotNull(parsed.Error);
        Assert.Contains(expected, parsed.Error);
    }

    [Fact]
    public void Run_WithInvalidArguments_ExitsWithUsageAndPrintsTheUsage()
    {
        var (exit, output, error) = Run("--init-policy", "--profile", "strict");

        Assert.Equal(PolicyCommands.ExitUsage, exit);
        Assert.Equal("", output);
        Assert.Contains("unknown profile 'strict'", error);
        Assert.Contains("Usage:", error);
        Assert.Contains("Exit codes:", error);
        Assert.False(Directory.Exists(Path.Combine(_cwd, ".github")));
    }

    // --- The starter policies ---

    [Theory]
    [InlineData(PolicyProfile.Advisory)]
    [InlineData(PolicyProfile.Enforce)]
    public void Starter_LoadsWithNoWarningFromTheValidatorTheBooleanCheckOrTheAiCheck(PolicyProfile profile)
    {
        var result = PolicyStarter.Write(_cwd, profile, null, force: false);
        var path = Path.Combine(_cwd, ".github", "eip", "policy.yml");

        Assert.True(result.Written, result.Message);
        Assert.True(File.Exists(path));
        Assert.Empty(PolicyValidator.Validate(path));
        Assert.Empty(PolicyLoader.GetBooleanWarnings(path));
        Assert.Empty(PolicyLoader.GetAIConfigWarnings(path));

        // Merged over the EIP base policy, as a run reads it, the policy is still free of notes.
        var effective = PolicyLoader.GetEffectivePolicyPath(BasePolicy, path, true, _ => { });
        try
        {
            Assert.NotEqual(path, effective);
            Assert.Empty(PolicyValidator.Validate(effective));
            Assert.Empty(PolicyLoader.GetBooleanWarnings(effective));
            Assert.Empty(PolicyLoader.GetAIConfigWarnings(effective));
        }
        finally
        {
            File.Delete(effective);
        }
    }

    [Fact]
    public void AdvisoryStarter_IsAdvisoryWithAiOffAndKeepsTheDefaultPathsAsComments()
    {
        PolicyStarter.Write(_cwd, PolicyProfile.Advisory, null, force: false);
        var path = Path.Combine(_cwd, ".github", "eip", "policy.yml");
        var text = File.ReadAllText(path);

        var gate = PolicyLoader.LoadGate(path);
        Assert.True(gate.AdvisoryOnly);
        Assert.Equal(Severity.Blocker, gate.FailThreshold);
        Assert.False(PolicyLoader.LoadAIConfig(path).Enabled);
        Assert.True(PolicyLoader.LoadInlineSuppressionsEnabled(path));
        Assert.StartsWith("# yaml-language-server: $schema=https://raw.githubusercontent.com/IcodeNet/icode-engineering-intelligence-platform/master/review-host/policy/policy.schema.json", text, StringComparison.Ordinal);
        Assert.Contains("profile: advisory", text);
        Assert.Contains("# paths:", text);
        foreach (var glob in PathExclusion.DefaultExclude)
            Assert.Contains($"#     - \"{glob}\"", text);
        Assert.DoesNotContain("\r", text);
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void EnforceStarter_GatesAtMajorAndIgnoresInlineMarkers()
    {
        PolicyStarter.Write(_cwd, PolicyProfile.Enforce, null, force: false);
        var path = Path.Combine(_cwd, ".github", "eip", "policy.yml");
        var text = File.ReadAllText(path);

        var gate = PolicyLoader.LoadGate(path);
        Assert.False(gate.AdvisoryOnly);
        Assert.Equal(Severity.Major, gate.FailThreshold);
        Assert.False(PolicyLoader.LoadInlineSuppressionsEnabled(path));
        Assert.False(PolicyLoader.LoadAIConfig(path).Enabled);
        Assert.Contains("profile: enforce", text);
        Assert.Contains("policy-source: base", text);
    }

    [Fact]
    public void EveryStarterSection_LinksToItsDocumentation()
    {
        foreach (var profile in new[] { PolicyProfile.Advisory, PolicyProfile.Enforce })
        {
            var text = PolicyStarter.Render(profile);

            Assert.DoesNotContain("@DOCS@", text);
            Assert.DoesNotContain("@PROFILE@", text);
            Assert.Contains("docs/wiki/Policy-cookbook.md#exclude-paths", text);
            Assert.Contains("docs/wiki/Policy-cookbook.md#secret-scan", text);
            Assert.Contains("docs/wiki/Policy-cookbook.md#architecture-boundaries", text);
            Assert.Contains("docs/wiki/Policy-cookbook.md#test-expectations", text);
            Assert.Contains("docs/ai-providers.md", text);
            Assert.Contains("docs/wiki/Adoption-2-Enforce.md", text);
            Assert.Contains("ReviewHost --explain-policy", text);
        }
    }

    // --- The output path ---

    [Fact]
    public void Init_WritesTheDefaultFileAndCreatesTheDirectories()
    {
        var (exit, output, error) = Run("--init-policy");

        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Contains("Wrote the advisory starter policy to .github/eip/policy.yml", output);
        Assert.True(File.Exists(Path.Combine(_cwd, ".github", "eip", "policy.yml")));
    }

    [Fact]
    public void Init_WritesTheNamedOutputInsideTheCurrentDirectory()
    {
        var (exit, _, _) = Run("--init-policy", "--profile", "enforce", "--output", "config/eip.yml");

        Assert.Equal(0, exit);
        Assert.Contains("profile: enforce", File.ReadAllText(Path.Combine(_cwd, "config", "eip.yml")));
    }

    [Fact]
    public void Init_AcceptsAnAbsolutePathInsideTheCurrentDirectory()
    {
        var target = Path.Combine(_cwd, "inside.yml");

        var (exit, _, _) = Run("--init-policy", "--output", target);

        Assert.Equal(0, exit);
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void Init_RefusesToOverwriteAnExistingFile_UnlessForced()
    {
        var path = Path.Combine(_cwd, ".github", "eip", "policy.yml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "gate: { advisoryOnly: true }\n");

        var (exit, output, error) = Run("--init-policy");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Equal("", output);
        Assert.Contains("the file exists; pass --force to overwrite it", error);
        Assert.Equal("gate: { advisoryOnly: true }\n", File.ReadAllText(path));

        var (forcedExit, _, forcedError) = Run("--init-policy", "--profile", "enforce", "--force");

        Assert.Equal(0, forcedExit);
        Assert.Equal("", forcedError);
        Assert.Contains("profile: enforce", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("../escape.yml")]
    [InlineData("../../escape.yml")]
    [InlineData("sub/../../escape.yml")]
    [InlineData(".")]
    [InlineData("..")]
    public void Init_RefusesAPathOutsideTheCurrentDirectory(string output)
    {
        var (exit, standardOutput, error) = Run("--init-policy", "--output", output, "--force");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Equal("", standardOutput);
        Assert.Contains("must be a file inside the current directory", error);
        Assert.False(File.Exists(Path.Combine(_parent, "escape.yml")));
        Assert.False(File.Exists(Path.Combine(_parent, "..", "escape.yml")));
    }

    [Fact]
    public void Init_RefusesAnAbsolutePathElsewhere()
    {
        var target = Path.Combine(_outside, "policy.yml");

        var (exit, _, error) = Run("--init-policy", "--output", target);

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("must be a file inside the current directory", error);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void Init_RefusesADirectoryAsTheTarget()
    {
        Directory.CreateDirectory(Path.Combine(_cwd, "policy-dir"));

        var (exit, _, error) = Run("--init-policy", "--output", "policy-dir", "--force");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("directory or not a regular file", error);
    }

    [SymlinkFact]
    public void Init_RefusesASymbolicLinkAsTheTarget_AndWritesNothingThroughIt()
    {
        var real = Path.Combine(_outside, "real.yml");
        File.WriteAllText(real, "original\n");
        File.CreateSymbolicLink(Path.Combine(_cwd, "policy.yml"), real);

        var (exit, _, error) = Run("--init-policy", "--output", "policy.yml", "--force");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("symbolic link", error);
        Assert.Equal("original\n", File.ReadAllText(real));
    }

    [SymlinkFact]
    public void Init_RefusesADanglingSymbolicLinkAsTheTarget_AndCreatesNothingThroughIt()
    {
        var missing = Path.Combine(_outside, "not-there.yml");
        File.CreateSymbolicLink(Path.Combine(_cwd, "policy.yml"), missing);

        var (exit, _, error) = Run("--init-policy", "--output", "policy.yml", "--force");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("symbolic link", error);
        Assert.False(File.Exists(missing));
        Assert.Empty(Directory.GetFileSystemEntries(_outside));
    }

    [SymlinkFact]
    public void Init_RefusesAPathUnderASymbolicLink_AndWritesNothingThroughIt()
    {
        Directory.CreateSymbolicLink(Path.Combine(_cwd, ".github"), _outside);

        var (exit, _, error) = Run("--init-policy");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("symbolic link", error);
        Assert.Empty(Directory.GetFileSystemEntries(_outside));
    }

    // --- --stack ---

    [Fact]
    public void Arguments_Stack_IsRepeatableAndCommaSeparatedAndKeepsTheOrderOfTheStackList()
    {
        var parsed = PolicyCommandLine.Parse(["--init-policy", "--stack", "python,dotnet", "--stack=Go", "--stack", "ts"]);

        Assert.Null(parsed.Error);
        Assert.Equal(new[] { "dotnet", "node", "python", "go" }, parsed.Stacks);
        Assert.Empty(PolicyCommandLine.Parse(["--init-policy"]).Stacks);
    }

    [Theory]
    [InlineData("unknown stack 'ruby'", "--init-policy --stack dotnet,ruby")]
    [InlineData("--stack needs a value", "--init-policy --stack")]
    [InlineData("--stack needs a value", "--init-policy --stack --force")]
    [InlineData("--stack needs at least one of", "--init-policy --stack ,")]
    [InlineData("belong to --init-policy", "--explain-policy --stack dotnet")]
    public void Arguments_Stack_RefusesABadValueAndExplainPolicy(string expected, string line)
    {
        var parsed = PolicyCommandLine.Parse(line.Split(' '));

        Assert.NotNull(parsed.Error);
        Assert.Contains(expected, parsed.Error);
    }

    [Theory]
    [InlineData(PolicyProfile.Advisory)]
    [InlineData(PolicyProfile.Enforce)]
    public void StarterWithStacks_TurnsTheTestExpectationOnAndStaysFreeOfNotes(PolicyProfile profile)
    {
        var (exit, output, error) = Run("--init-policy", "--profile", profile == PolicyProfile.Advisory ? "advisory" : "enforce", "--stack", "dotnet,python");
        var path = Path.Combine(_cwd, ".github", "eip", "policy.yml");

        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Contains("Wrote", output);
        Assert.Empty(PolicyValidator.Validate(path));
        Assert.Empty(PolicyLoader.GetBooleanWarnings(path));
        var config = PolicyLoader.LoadTestExpectation(path);
        Assert.True(config.Enabled);
        Assert.Equal(new[] { "dotnet", "python" }, config.Stacks);
        Assert.Empty(config.UnknownStacks);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("@TESTEXPECTATION@", text);
        Assert.DoesNotContain("@DOCS@", text);
        Assert.Contains("docs/wiki/Policy-cookbook.md#test-expectations", text);
    }

    [Fact]
    public void StarterWithoutStacks_KeepsTheTestExpectationOffAsAComment()
    {
        PolicyStarter.Write(_cwd, PolicyProfile.Advisory, null, force: false);
        var path = Path.Combine(_cwd, ".github", "eip", "policy.yml");

        Assert.False(PolicyLoader.LoadTestExpectation(path).Enabled);
        var text = File.ReadAllText(path);
        Assert.Contains("# testExpectation:", text);
        Assert.Contains("#   stacks: [dotnet]", text);
        Assert.DoesNotContain("@TESTEXPECTATION@", text);
    }
}
