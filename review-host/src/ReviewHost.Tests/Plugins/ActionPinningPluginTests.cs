using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Plugins;

public class ActionPinningPluginTests : IDisposable
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private readonly List<string> _paths = new();

    public void Dispose()
    {
        foreach (var p in _paths)
        {
            try
            {
                if (Directory.Exists(p)) Directory.Delete(p, recursive: true);
                else File.Delete(p);
            }
            catch { }
        }
    }

    private string Policy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-pin-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _paths.Add(path);
        return path;
    }

    private string Repo()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-pin-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _paths.Add(dir);
        return dir;
    }

    private static string NewFileDiff(string path, params string[] lines) =>
        $"diff --git a/{path} b/{path}\nnew file mode 100644\n--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{lines.Length} @@\n"
        + string.Concat(lines.Select(l => "+" + l + "\n"));

    private static ReviewContext Context(string policy, string diff, string? repoRoot = null) => new()
    {
        RepoRoot = repoRoot ?? ".",
        PolicyPath = policy,
        UnifiedDiff = diff,
        ChangedFiles = diff.Split('\n').Where(l => l.StartsWith("+++ b/")).Select(l => l[6..]).ToList(),
    };

    private const string Enabled = "actionPinning:\n  enabled: true\n";

    [Fact]
    public void Off_ByDefault_And_WithoutTheSection()
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", "    - uses: acme-tools/setup@v4");
        Assert.Empty(new ActionPinningPlugin().Run(Context(Policy("gate:\n  advisoryOnly: true\n"), diff)));
        Assert.Empty(new ActionPinningPlugin().Run(Context(Policy("actionPinning:\n  enabled: false\n"), diff)));
        Assert.False(PolicyLoader.LoadActionPinning(Policy("gate:\n  advisoryOnly: true\n")).Enabled);
    }

    [Fact]
    public void BooleansThatAreNotBooleans_AreReported_AndTakeTheirDefault()
    {
        var path = Policy("actionPinning:\n  enabled: tru\n  honourLockfile: perhaps\n");
        var warnings = PolicyLoader.GetBooleanWarnings(path);
        Assert.Contains("actionPinning.enabled: 'tru' is not a boolean; using false", warnings);
        Assert.Contains("actionPinning.honourLockfile: 'perhaps' is not a boolean; using true", warnings);
        var config = PolicyLoader.LoadActionPinning(path);
        Assert.False(config.Enabled);
        Assert.True(config.HonourLockfile);
    }

    [Fact]
    public void TagAndBranch_AreReported_WithTheirLine()
    {
        var diff = NewFileDiff(".github/workflows/ci.yml",
            "jobs:",
            "  build:",
            "    steps:",
            "      - uses: acme-tools/setup@v4",
            "      - uses: \"acme-tools/cache@main\" # moving branch",
            $"      - uses: acme-tools/checkout@{Sha} # v4.2.0");
        var findings = new ActionPinningPlugin().Run(Context(Policy(Enabled), diff));
        Assert.Equal(2, findings.Count);
        Assert.All(findings, f =>
        {
            Assert.Equal(ActionPinningSkill.UnpinnedId, f.Id);
            Assert.Equal("ActionPinning", f.Rule);
            Assert.Equal(Severity.Major, f.Severity);
            Assert.Equal("Security", f.Category);
            Assert.Equal(".github/workflows/ci.yml", f.File);
        });
        Assert.Equal(4, findings[0].Line);
        Assert.Contains("acme-tools/setup@v4", findings[0].Message);
        Assert.Equal(5, findings[1].Line);
    }

    [Theory]
    [InlineData("      - uses: ./.github/actions/local")]
    [InlineData("      - uses: ../shared/action")]
    [InlineData("      # - uses: acme-tools/setup@v4")]
    [InlineData("      run: echo uses: acme-tools/setup@v4")]
    [InlineData("      - uses: docker://ghcr.io/acme-co/tool@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("    uses: acme-co/acme-orders-web/.github/workflows/build.yml@0123456789abcdef0123456789abcdef01234567")]
    public void PinnedLocalOrUnreadReferences_AreNotReported(string line)
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", line);
        Assert.Empty(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff)));
    }

    [Theory]
    [InlineData("      - uses: docker://ghcr.io/acme-co/tool:1.2")]
    [InlineData("    uses: acme-co/acme-orders-web/.github/workflows/build.yml@main")]
    [InlineData("      - uses: acme-tools/setup@0123456")]
    [InlineData("      - uses: acme-tools/setup")]
    public void ShortShaDockerTagReusableWorkflowAndMissingRef_AreReported(string line)
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", line);
        Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff)));
    }

    private Finding SingleUnreadable(params string[] lines)
    {
        var finding = Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), NewFileDiff(".github/workflows/ci.yml", lines))));
        Assert.Equal(ActionPinningSkill.UnreadableId, finding.Id);
        Assert.Equal(Severity.Major, finding.Severity);
        Assert.Contains("on one line", finding.Suggestion);
        return finding;
    }

    [Fact]
    public void BlockScalarOnUses_IsReported_AndIsNotABlockOpener()
    {
        var finding = SingleUnreadable("    steps:", "      - uses: >-", "          acme-tools/setup@v4", $"      - uses: acme-tools/checkout@{Sha}");
        Assert.Equal(2, finding.Line);
        Assert.Empty(ActionPinningSkill.BlockScalarLines([(1, "      - uses: |"), (2, "          uses: acme-tools/setup@v4")]));
    }

    [Fact]
    public void UsesValueOnTheNextLine_IsReported()
    {
        Assert.Equal(2, SingleUnreadable("    steps:", "      - uses:", "          acme-tools/setup@v4").Line);
        SingleUnreadable("      - uses: # the value is below", "          acme-tools/setup@v4");
    }

    [Theory]
    [InlineData("      - \"uses\": acme-tools/setup@v4")]
    [InlineData("      - 'uses': acme-tools/setup@v4")]
    public void QuotedUsesKey_IsReadAndChecked(string line)
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", line, $"      - 'uses': acme-tools/checkout@{Sha}");
        var finding = Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff)));
        Assert.Equal(ActionPinningSkill.UnpinnedId, finding.Id);
        Assert.Contains("acme-tools/setup@v4", finding.Message);
    }

    [Fact]
    public void QuotedUsesKey_WithAnUnreadableValue_IsReported() => SingleUnreadable("      - \"uses\": |", "          acme-tools/setup@v4");

    [Theory]
    [InlineData("      - { uses: acme-tools/setup@v4 }")]
    [InlineData("      - {name: setup, \"uses\": 'acme-tools/setup@v4', with: {x: 1}}")]
    [InlineData("    steps: [{ uses: acme-tools/setup@v4 }]")]
    public void UsesInAFlowMapping_IsReadAndChecked(string line)
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", line, $"      - {{ uses: acme-tools/checkout@{Sha} }}");
        var finding = Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff)));
        Assert.Equal(ActionPinningSkill.UnpinnedId, finding.Id);
        Assert.Contains("acme-tools/setup@v4", finding.Message);
    }

    [Fact]
    public void UsesInAFlowMapping_WithAnUnreadableValue_IsReported() => SingleUnreadable("      - { name: setup, uses: *setup }");

    [Fact]
    public void AnchoredUsesValue_IsChecked()
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: &setup acme-tools/setup@v4", $"      - uses: &checkout acme-tools/checkout@{Sha}");
        var finding = Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff)));
        Assert.Equal(ActionPinningSkill.UnpinnedId, finding.Id);
        Assert.Contains("acme-tools/setup@v4", finding.Message);
    }

    [Fact]
    public void AliasAsUsesValue_IsReported() => SingleUnreadable("      - uses: *setup");

    [Theory]
    [InlineData("      - uses: ${{ matrix.action }}")]
    [InlineData("      - uses: !!str acme-tools/setup@v4")]
    [InlineData("      - uses: acme-tools/setup@v4 extra")]
    public void OtherUnreadableUsesValues_AreReported(string line) => SingleUnreadable(line);

    [Fact]
    public void OverlongReference_IsReportedAsUnreadable() =>
        SingleUnreadable("      - uses: acme-tools/" + new string('a', ActionPinningSkill.MaxReferenceLength) + "@v4");

    [Fact]
    public void UsesKeyInsideARunBlock_IsStillNotRead()
    {
        var diff = NewFileDiff(".github/workflows/ci.yml",
            "      - run: |", "          uses: >-", "          uses:", "          - { uses: *a }", "      - uses: acme-tools/after@v4");
        Assert.Equal(5, Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff))).Line);
    }

    [Fact]
    public void OnlyWorkflowAndCompositeActionFiles_AreChecked()
    {
        var diff = NewFileDiff("tools/action/action.yml", "    - uses: acme-tools/setup@v4")
            + NewFileDiff("docs/example.yml", "    - uses: acme-tools/setup@v4")
            + NewFileDiff(".github/workflows/nested/ci.yml", "    - uses: acme-tools/setup@v4");
        var findings = new ActionPinningPlugin().Run(Context(Policy(Enabled), diff));
        Assert.Equal("tools/action/action.yml", Assert.Single(findings).File);
    }

    [Fact]
    public void AllowedOwner_MayNameATag_AnyLetterCase()
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: Acme-Co/setup@v1", "      - uses: other-co/setup@v1");
        var findings = new ActionPinningPlugin().Run(Context(Policy(Enabled + "  allowedOwners: [acme-co]\n"), diff));
        Assert.Contains("other-co/setup@v1", Assert.Single(findings).Message);
    }

    [Fact]
    public void Severity_ComesFromThePolicy_AndAnUnknownValueGivesMajor()
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: acme-tools/setup@v4");
        Assert.Equal(Severity.Blocker, Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled + "  severity: blocker\n"), diff))).Severity);
        Assert.Equal(Severity.Major, Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled + "  severity: loud\n"), diff))).Severity);
    }

    // The shape of GitHub's lockfile (written by `gh actions-lock`): workflows maps each onboarded workflow file to the actions it uses.
    private const string LockfileNamingCi =
        "# This file is machine-generated by gh actions-lock. Do not edit by hand.\n"
        + "version: 'v0.0.3'\n"
        + "workflows:\n"
        + "  .github/workflows/ci.yml:\n"
        + "    - acme-tools/setup@v4\n"
        + "dependencies:\n"
        + "  acme-tools/setup@v4:\n"
        + "    ref: v4\n"
        + "    commit: 0123456789abcdef0123456789abcdef01234567\n"
        + "    owner_id: 1\n"
        + "    repo_id: 2\n";

    private string RepoWithLockfile(string lockfile)
    {
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, ".github", "workflows"));
        File.WriteAllText(Path.Combine(repo, ".github", "workflows", "actions.lock"), lockfile);
        return repo;
    }

    [Fact]
    public void Lockfile_SkipsTheActionsOfTheWorkflowsItNames_ButNotCompositeActions_UnlessTurnedOff()
    {
        var repo = RepoWithLockfile(LockfileNamingCi);
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: acme-tools/setup@v4")
            + NewFileDiff("action.yml", "    - uses: acme-tools/setup@v4");

        var ctx = Context(Policy(Enabled), diff, repo);
        Assert.Equal("action.yml", Assert.Single(new ActionPinningPlugin().Run(ctx)).File);
        Assert.Empty(ctx.Limits.Snapshot());

        var lockIgnored = new ActionPinningPlugin().Run(Context(Policy(Enabled + "  honourLockfile: false\n"), diff, repo));
        Assert.Equal(2, lockIgnored.Count);
    }

    [Fact]
    public void Lockfile_DoesNotCoverAWorkflowItDoesNotName()
    {
        var repo = RepoWithLockfile(LockfileNamingCi);
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: acme-tools/setup@v4")
            + NewFileDiff(".github/workflows/release.yml", "      - uses: acme-tools/checkout@v4");
        var finding = Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff, repo)));
        Assert.Equal(".github/workflows/release.yml", finding.File);
        Assert.Contains("acme-tools/checkout@v4", finding.Message);
    }

    [Fact]
    public void Lockfile_DoesNotPinAReusableWorkflowCall()
    {
        var repo = RepoWithLockfile(LockfileNamingCi);
        var diff = NewFileDiff(".github/workflows/ci.yml",
            "jobs:",
            "  build:",
            "    uses: other-org/repo/.github/workflows/build.yml@main",
            "  local:",
            "    uses: ./.github/workflows/local.yml",
            "  test:",
            "    steps:",
            "      - uses: acme-tools/setup@v4");
        var finding = Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff, repo)));
        Assert.Equal(3, finding.Line);
        Assert.Contains("other-org/repo/.github/workflows/build.yml@main", finding.Message);
    }

    [Fact]
    public void Lockfile_DoesNotPinADockerImage_OrAnUnreadableValue()
    {
        var repo = RepoWithLockfile(LockfileNamingCi);
        var diff = NewFileDiff(".github/workflows/ci.yml",
            "      - uses: docker://ghcr.io/acme-co/tool:1.2",
            "      - uses: docker://ghcr.io/acme-co/tool@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            "      - uses: acme-tools/setup@v4",
            "      - uses: *setup");
        var findings = new ActionPinningPlugin().Run(Context(Policy(Enabled), diff, repo));
        Assert.Equal(2, findings.Count);
        Assert.Equal(1, findings[0].Line);
        Assert.Contains("docker://ghcr.io/acme-co/tool:1.2", findings[0].Message);
        Assert.Equal(4, findings[1].Line);
        Assert.Equal(ActionPinningSkill.UnreadableId, findings[1].Id);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("workflows: [unclosed\n")]
    [InlineData("version: 'v0.0.3'\nworkflows: ci.yml\n")]
    [InlineData("")]
    public void UnreadableLockfile_SkipsNothing_AndSaysSo(string lockfile)
    {
        var repo = RepoWithLockfile(lockfile);
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: acme-tools/setup@v4");
        var ctx = Context(Policy(Enabled), diff, repo);
        Assert.Single(new ActionPinningPlugin().Run(ctx));
        var limit = Assert.Single(ctx.Limits.Snapshot());
        Assert.Equal(AnalysisLimitKinds.Skip, limit.Kind);
        Assert.Contains("could not be read", limit.Detail);
    }

    [Fact]
    public void LockfileWorkflowNames_AreReadAsPathsFromTheRepositoryRoot()
    {
        var names = ActionPinningSkill.ParseLockfileWorkflows(
            "workflows:\n  ./.github/workflows/ci.yml: []\n  release.yml: []\n  .github/workflows/deploy.yaml:\n    - acme-tools/setup@v4\n");
        Assert.NotNull(names);
        Assert.Equal(new[] { ".github/workflows/ci.yml", ".github/workflows/deploy.yaml", ".github/workflows/release.yml" }, names!.Order());
        Assert.Empty(ActionPinningSkill.ParseLockfileWorkflows("workflows: {}\n")!);
        Assert.Null(ActionPinningSkill.ParseLockfileWorkflows("dependencies: {}\n"));
    }

    [Fact]
    public void UpperCaseSha_IsReported()
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", $"      - uses: acme-tools/setup@{Sha.ToUpperInvariant()}");
        Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff)));
    }

    [Fact]
    public void TagWithAPlus_IsReported()
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: acme-tools/setup@release+build");
        Assert.Contains("acme-tools/setup@release+build", Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff))).Message);
    }

    [Fact]
    public void DockerImage_GetsADigestMessage_NotACommitShaMessage()
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: docker://ghcr.io/acme-co/tool:1.2");
        var finding = Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff)));
        Assert.Contains("sha256", finding.Message);
        Assert.Contains("@sha256:", finding.Suggestion);
        Assert.DoesNotContain("commit SHA", finding.Message);
    }

    private static readonly string[] RunBlock =
    [
        "jobs:",
        "  build:",
        "    steps:",
        "      - run: |",
        "          cat <<'YAML' > example.yml",
        "          uses: acme-tools/setup@v4",
        "",
        "            uses: acme-tools/other@v4",
        "          YAML",
        "      - name: folded",
        "        run: >-",
        "          uses: acme-tools/folded@v4",
        "      - uses: acme-tools/after@v4",
    ];

    [Fact]
    public void LinesOfARunBlock_AreNotRead_FromTheAddedLines()
    {
        var finding = Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), NewFileDiff(".github/workflows/ci.yml", RunBlock))));
        Assert.Equal(13, finding.Line);
    }

    [Fact]
    public void LinesOfARunBlock_AreNotRead_WhenOnlyTheScriptLineIsAdded()
    {
        // The diff adds only the script line; the opener `run: |` is in the file at head, which is read to find the block.
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, ".github", "workflows"));
        File.WriteAllText(Path.Combine(repo, ".github", "workflows", "ci.yml"), string.Join("\n", RunBlock) + "\n");
        var diff = "diff --git a/.github/workflows/ci.yml b/.github/workflows/ci.yml\n--- a/.github/workflows/ci.yml\n+++ b/.github/workflows/ci.yml\n"
            + "@@ -5,0 +6,1 @@\n+          uses: acme-tools/setup@v4\n";
        Assert.Empty(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff, repo)));
    }

    [Theory]
    [InlineData("      - 'run': |")]
    [InlineData("      - \"run\": >-")]
    [InlineData("        script: |+")]
    public void LinesOfABlockWithAQuotedOrOtherKey_AreNotRead(string opener)
    {
        var diff = NewFileDiff(".github/workflows/ci.yml", "jobs:", "  build:", "    steps:", opener, "          uses: acme-tools/setup@v4", "      - uses: acme-tools/after@v4");
        Assert.Equal(6, Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff))).Line);
    }

    private sealed class FakeBaseReader(BaseFileResult result) : IBaseCommitReader
    {
        public BaseFileResult Read(string path) => result;
    }

    // A lockfile the pull request adds names its own new workflow, release.yml, to hide that workflow's unpinned action.
    private const string LockfileNamingRelease = "version: 'v0.0.3'\nworkflows:\n  .github/workflows/release.yml:\n    - acme-tools/checkout@v4\n";

    [Fact]
    public void LockfileAddedInThePullRequest_IsNotTrusted_AndNothingIsSkipped()
    {
        var repo = RepoWithLockfile(LockfileNamingRelease);
        var diff = NewFileDiff(".github/workflows/actions.lock", LockfileNamingRelease.TrimEnd('\n').Split('\n'))
            + NewFileDiff(".github/workflows/release.yml", "      - uses: acme-tools/checkout@v4");
        var ctx = Context(Policy(Enabled), diff, repo);
        Assert.True(ActionPinningSkill.LockfileChangedInPullRequest(ctx));
        var finding = Assert.Single(new ActionPinningPlugin().Run(ctx));
        Assert.Equal(".github/workflows/release.yml", finding.File);
        var note = Assert.Single(ctx.Limits.Snapshot());
        Assert.Equal(ActionPinningSkill.LockfileArea, note.Area);
        Assert.Equal(AnalysisLimitKinds.Skip, note.Kind);
        Assert.Equal(ActionPinningSkill.LockfileChangedNote, note.Detail);
    }

    [Fact]
    public void LockfileChangedInThePullRequest_HiddenByPathsExclude_IsStillNotTrusted()
    {
        var repo = RepoWithLockfile(LockfileNamingRelease);
        var diff = NewFileDiff(".github/workflows/release.yml", "      - uses: acme-tools/checkout@v4");
        var ctx = Context(Policy(Enabled), diff, repo) with
        {
            ChangedFilesBeforeExclusion = [".github/workflows/actions.lock", ".github/workflows/release.yml"],
        };
        Assert.Single(new ActionPinningPlugin().Run(ctx));
        Assert.Equal(ActionPinningSkill.LockfileChangedNote, Assert.Single(ctx.Limits.Snapshot()).Detail);
    }

    // The lockfile at head names both workflows; only ci.yml is named on the base commit too.
    private const string LockfileNamingCiAndRelease =
        "version: 'v0.0.3'\nworkflows:\n  .github/workflows/ci.yml:\n    - acme-tools/setup@v4\n  .github/workflows/release.yml:\n    - acme-tools/checkout@v4\n";

    [Fact]
    public void LockfileChangedInThePullRequest_SkipsOnlyWorkflowsNamedOnTheBaseCommitAndAtHead()
    {
        var repo = RepoWithLockfile(LockfileNamingCiAndRelease);
        var diff = NewFileDiff(".github/workflows/actions.lock", "workflows: {}")
            + NewFileDiff(".github/workflows/ci.yml", "      - uses: acme-tools/setup@v4")
            + NewFileDiff(".github/workflows/release.yml", "      - uses: acme-tools/checkout@v4");
        var ctx = Context(Policy(Enabled), diff, repo);
        var skill = new ActionPinningSkill(_ => new FakeBaseReader(new BaseFileResult(BaseFileStatus.Read, LockfileNamingCi)));
        Assert.Equal(".github/workflows/release.yml", Assert.Single(skill.Evaluate(ctx)).File);
        Assert.Equal(ActionPinningSkill.LockfileFromBaseNote, Assert.Single(ctx.Limits.Snapshot()).Detail);
    }

    [Fact]
    public void LockfileDeletedInThePullRequest_SkipsNothing_EvenForAWorkflowTheBaseNames()
    {
        // The base commit's lockfile names ci.yml, but the pull request deletes the lockfile, so the runner no longer pins ci.yml's actions.
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, ".github", "workflows"));
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: acme-tools/setup@v4");
        var ctx = Context(Policy(Enabled), diff, repo) with
        {
            ChangedFilesBeforeExclusion = [".github/workflows/actions.lock", ".github/workflows/ci.yml"],
        };
        var skill = new ActionPinningSkill(_ => new FakeBaseReader(new BaseFileResult(BaseFileStatus.Read, LockfileNamingCi)));
        Assert.Equal(".github/workflows/ci.yml", Assert.Single(skill.Evaluate(ctx)).File);
        Assert.Equal(ActionPinningSkill.LockfileFromBaseNote, Assert.Single(ctx.Limits.Snapshot()).Detail);
    }

    [Fact]
    public void WorkflowTakenOutOfTheLockfileInThePullRequest_IsChecked()
    {
        // The base commit's lockfile names ci.yml; the pull request's lockfile names release.yml only, so neither is skipped.
        var repo = RepoWithLockfile(LockfileNamingRelease);
        var diff = NewFileDiff(".github/workflows/actions.lock", "workflows: {}")
            + NewFileDiff(".github/workflows/ci.yml", "      - uses: acme-tools/setup@v4")
            + NewFileDiff(".github/workflows/release.yml", "      - uses: acme-tools/checkout@v4");
        var ctx = Context(Policy(Enabled), diff, repo);
        var skill = new ActionPinningSkill(_ => new FakeBaseReader(new BaseFileResult(BaseFileStatus.Read, LockfileNamingCi)));
        Assert.Equal([".github/workflows/ci.yml", ".github/workflows/release.yml"], skill.Evaluate(ctx).Select(f => f.File));
    }

    [Fact]
    public void LockfileUnchangedInThePullRequest_IsUsedFromTheCheckout_WithNoNote()
    {
        var repo = RepoWithLockfile(LockfileNamingCi);
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: acme-tools/setup@v4");
        var ctx = Context(Policy(Enabled), diff, repo);
        Assert.False(ActionPinningSkill.LockfileChangedInPullRequest(ctx));
        var skill = new ActionPinningSkill(_ => throw new InvalidOperationException("the base must not be read for an unchanged lockfile"));
        Assert.Empty(skill.Evaluate(ctx));
        Assert.Empty(ctx.Limits.Snapshot());
    }

    [Fact]
    public void WithoutADiff_TheChangedFilesAreReadWhole()
    {
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, ".github", "workflows"));
        File.WriteAllText(Path.Combine(repo, ".github", "workflows", "ci.yml"), "jobs:\n  build:\n    steps:\n      - uses: acme-tools/setup@v4\r\n");
        var ctx = new ReviewContext { RepoRoot = repo, PolicyPath = Policy(Enabled), ChangedFiles = [".github/workflows/ci.yml"] };
        Assert.Equal(4, Assert.Single(new ActionPinningPlugin().Run(ctx)).Line);
    }

    [Fact]
    public void FindingsOverTheCap_AreCountedAsAnAnalysisLimit()
    {
        var lines = Enumerable.Range(0, ActionPinningSkill.MaxFindings + 3).Select(i => $"      - uses: acme-tools/setup{i}@v4").ToArray();
        var ctx = Context(Policy(Enabled), NewFileDiff(".github/workflows/ci.yml", lines));
        var findings = new ActionPinningPlugin().Run(ctx);
        Assert.Equal(ActionPinningSkill.MaxFindings, findings.Count);
        Assert.Contains("3 more", Assert.Single(ctx.Limits.Snapshot()).Detail);
    }

    // Runs the check on a new workflow file whose lines are both the diff and the file at head, so the file is read as YAML.
    private IReadOnlyList<Finding> RunWithHeadFile(params string[] lines)
    {
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, ".github", "workflows"));
        File.WriteAllText(Path.Combine(repo, ".github", "workflows", "ci.yml"), string.Join("\n", lines) + "\n");
        return new ActionPinningPlugin().Run(Context(Policy(Enabled), NewFileDiff(".github/workflows/ci.yml", lines), repo));
    }

    private static readonly string[] StepsHeader = ["on: push", "jobs:", "  build:", "    runs-on: ubuntu-latest", "    steps:"];

    [Fact]
    public void TwoReferencesInOneFlowSequence_TheSecondIsRead()
    {
        var line = $"    steps: [ {{uses: acme-tools/checkout@{Sha}}}, {{uses: acme-tools/setup@main}} ]";
        var head = Assert.Single(RunWithHeadFile("on: push", "jobs:", "  build:", "    runs-on: ubuntu-latest", line));
        Assert.Equal(ActionPinningSkill.UnpinnedId, head.Id);
        Assert.Contains("acme-tools/setup@main", head.Message);
        Assert.Equal(5, head.Line);
        var text = Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), NewFileDiff(".github/workflows/ci.yml", line))));
        Assert.Contains("acme-tools/setup@main", text.Message);
    }

    [Theory]
    [InlineData("      - !!str uses: acme-tools/setup@main")]
    [InlineData("      - \"u\\x73es\": acme-tools/setup@main")]
    [InlineData("      - \"\\u0075ses\": acme-tools/setup@main")]
    public void UsesKeyWithATagOrAnEscape_IsReadAsYaml(string line)
    {
        var finding = Assert.Single(RunWithHeadFile([.. StepsHeader, line]));
        Assert.Equal(ActionPinningSkill.UnpinnedId, finding.Id);
        Assert.Contains("acme-tools/setup@main", finding.Message);
        Assert.Equal(6, finding.Line);
    }

    [Fact]
    public void ExplicitUsesKey_IsReadAsYaml()
    {
        // `? uses` is YAML's explicit key; the value on the next line belongs to it.
        var finding = Assert.Single(RunWithHeadFile([.. StepsHeader, "      - ? uses", "        : acme-tools/setup@main"]));
        Assert.Equal(6, finding.Line);
    }

    [Fact]
    public void AliasAsTheKey_IsReadAsYaml()
    {
        var finding = Assert.Single(RunWithHeadFile([.. StepsHeader, "      - name: &k uses", "        run: echo", "      - *k : acme-tools/setup@main"]));
        Assert.Equal(ActionPinningSkill.UnpinnedId, finding.Id);
        Assert.Equal(8, finding.Line);
    }

    [Fact]
    public void PinnedKeysInOtherForms_PassAsYaml() =>
        Assert.Empty(RunWithHeadFile([.. StepsHeader, $"      - !!str uses: acme-tools/setup@{Sha}", $"      - \"u\\x73es\": acme-tools/setup@{Sha}"]));

    [Fact]
    public void AliasOfAStepWithUses_IsUnreadableWhereItIsUsed()
    {
        // The anchored step is on an unchanged line; only the alias line is added, so the reference it brings in is reported there.
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, ".github", "workflows"));
        File.WriteAllText(Path.Combine(repo, ".github", "workflows", "ci.yml"),
            string.Join("\n", [.. StepsHeader, "      - &setup { uses: acme-tools/setup@main }", "      - *setup"]) + "\n");
        var diff = "diff --git a/.github/workflows/ci.yml b/.github/workflows/ci.yml\n--- a/.github/workflows/ci.yml\n+++ b/.github/workflows/ci.yml\n"
            + "@@ -6,0 +7,1 @@\n+      - *setup\n";
        var finding = Assert.Single(new ActionPinningPlugin().Run(Context(Policy(Enabled), diff, repo)));
        Assert.Equal(ActionPinningSkill.UnreadableId, finding.Id);
        Assert.Equal(7, finding.Line);
    }

    [Theory]
    [InlineData("      - uses: >-", "          acme-tools/setup@v4")]
    [InlineData("      - uses:", "          acme-tools/setup@v4")]
    [InlineData("      - uses: *a", "      - name: x")]
    [InlineData("      - uses: ${{ matrix.action }}", "      - name: x")]
    [InlineData("      - uses: [acme-tools/setup@v4]", "      - name: x")]
    public void UnreadableValues_AreReportedAsYaml(string first, string second)
    {
        string[] lines = first.Contains("*a") ? [.. StepsHeader, "      - name: &a acme-tools/setup@v4", first, second] : [.. StepsHeader, first, second];
        var finding = Assert.Single(RunWithHeadFile(lines));
        Assert.Equal(ActionPinningSkill.UnreadableId, finding.Id);
    }

    [Fact]
    public void RunBlockText_IsNotReadAsYaml() => Assert.Equal(13, Assert.Single(RunWithHeadFile(RunBlock)).Line);

    [Theory]
    [InlineData("      - !!str uses: acme-tools/setup@main")]
    [InlineData("      - \"u\\x73es\": acme-tools/setup@main")]
    [InlineData("      - \"\\u0075ses\": acme-tools/setup@main")]
    [InlineData("      - ? uses")]
    [InlineData("      - *k : acme-tools/setup@main")]
    [InlineData("      - { !!str uses: acme-tools/setup@main }")]
    public void KeyTheTextReaderCannotResolve_IsUnreadable_WhenTheFileCannotBeParsed(string line)
    {
        // The unclosed bracket makes the file at head fail to parse, so its added lines are read as text.
        var lines = new[] { "on: [push", "jobs:", "  build:", "    steps:", line };
        var finding = Assert.Single(RunWithHeadFile(lines));
        Assert.Equal(ActionPinningSkill.UnreadableId, finding.Id);
        Assert.Equal(5, finding.Line);
    }

    [Fact]
    public void FileThatCannotBeParsed_IsStillCheckedAsText()
    {
        var finding = Assert.Single(RunWithHeadFile("on: [push", "jobs:", "  build:", "    steps:", "      - run: |", "          uses: acme-tools/script@v4", "      - uses: acme-tools/setup@v4"));
        Assert.Equal(ActionPinningSkill.UnpinnedId, finding.Id);
        Assert.Equal(7, finding.Line);
        Assert.Null(WorkflowUsesReader.Read("on: [push\n"));
    }

    [Fact]
    public void ReaderReturnsEveryUsesPair_WithItsLine()
    {
        var pairs = WorkflowUsesReader.Read($"jobs:\n  a:\n    uses: acme-co/acme-orders-web/.github/workflows/b.yml@main\n  b:\n    steps:\n      - uses: acme-tools/x@{Sha}\n")!;
        Assert.Equal([3, 6], pairs.Select(p => p.KeyLine));
        Assert.All(pairs, p => Assert.Equal(ActionPinningSkill.UsesKind.Readable, p.Uses.Kind));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("3")]
    [InlineData(" 1 ")]
    public void NumericSeverity_IsNotAName_AndGivesMajor(string severity) =>
        Assert.Equal(Severity.Major, PolicyLoader.LoadActionPinning(Policy(Enabled + $"  severity: '{severity}'\n")).Severity);

    [Fact]
    public void ChangeOnlyToTheSecondLineOfABlockScalar_IsReported()
    {
        // The key line `uses: >-` is unchanged; the pull request changes only the reference on the line below it.
        string[] lines = [.. StepsHeader, "      - uses: >-", "          acme-tools/setup@main", "      - name: after"];
        var (_, findings) = RunWithAddedLines(lines, 7);
        var finding = Assert.Single(findings);
        Assert.Equal(ActionPinningSkill.UnreadableId, finding.Id);
        Assert.Equal(6, finding.Line);
        Assert.Empty(RunWithAddedLines(lines, 8).Findings);
    }

    [Fact]
    public void ChangeOnlyInsideAListValue_IsReported()
    {
        string[] lines = [.. StepsHeader, "      - uses:", "          - acme-tools/setup@main", "      - name: after"];
        Assert.Equal(6, Assert.Single(RunWithAddedLines(lines, 7).Findings).Line);
        Assert.Empty(RunWithAddedLines(lines, 8).Findings);
    }

    [Fact]
    public void QuotedValueThatRunsOnToTheNextLine_IsUnreadable()
    {
        // An escaped line break joins the two lines into acme-tools/setup@main, but the value is not on one line, so it is not read.
        var finding = Assert.Single(RunWithHeadFile([.. StepsHeader, "      - uses: \"acme-tools/setup@\\", "          main\""]));
        Assert.Equal(ActionPinningSkill.UnreadableId, finding.Id);
        Assert.Equal(6, finding.Line);
        var oneLine = Assert.Single(RunWithHeadFile([.. StepsHeader, "      - uses: \"acme-tools/setup@main\"", $"      - uses: 'acme-tools/checkout@{Sha}'"]));
        Assert.Equal(ActionPinningSkill.UnpinnedId, oneLine.Id);
        Assert.Contains("acme-tools/setup@main", oneLine.Message);
    }

    [Fact]
    public void UsesKeyThatIsNotAReference_IsNotReported()
    {
        // An env variable or a with input may be called uses; GitHub does not read either as an action reference.
        Assert.Empty(RunWithHeadFile(
            "on: push", "env:", "  uses: acme-tools/top@main", "jobs:", "  build:", "    runs-on: ubuntu-latest",
            "    env:", "      uses: acme-tools/job-env@main", "    steps:", "      - run: echo",
            "        env:", "          uses: acme-tools/step-env@main", $"      - uses: acme-tools/setup@{Sha}",
            "        with:", "          uses: acme-tools/input@main", "          steps:", "            - uses: acme-tools/nested@main"));
    }

    [Fact]
    public void UsesKeysAreReadInJobsStepsAndCompositeActionSteps()
    {
        var workflow = WorkflowUsesReader.Read(
            "jobs:\n  call:\n    uses: acme-co/acme-orders-web/.github/workflows/b.yml@main\n    with:\n      uses: x\n"
            + "  build:\n    steps:\n      - uses: acme-tools/a@main\n      - <<: {uses: acme-tools/b@main}\n")!;
        Assert.Equal([3, 8, 9], workflow.Select(p => p.KeyLine));
        var action = WorkflowUsesReader.Read(
            "runs:\n  using: composite\n  steps:\n    - uses: acme-tools/a@main\n    - run: echo\n      env:\n        uses: x\n")!;
        Assert.Equal(4, Assert.Single(action).KeyLine);
    }

    [Fact]
    public void AliasOfAMapWithUses_IsUnreadableOnlyWhereItCouldBeAStep()
    {
        // The anchored map is not a step, so its uses key is not a reference there; aliased as a step it is, but not as an env map.
        var pairs = WorkflowUsesReader.Read(
            "x-step: &s {uses: acme-tools/a@main}\njobs:\n  build:\n    env: *s\n    steps:\n      - *s\n")!;
        var pair = Assert.Single(pairs);
        Assert.Equal(6, pair.KeyLine);
        Assert.Equal(ActionPinningSkill.UsesKind.Unreadable, pair.Uses.Kind);
    }

    [Fact]
    public void StepReachedThroughTwoAliases_IsUnreadable()
    {
        // strategy.matrix takes any maps and lists, so a wrapper anchor can be built there from another anchor.
        var pairs = WorkflowUsesReader.Read(
            "on: push\njobs:\n  j:\n    runs-on: ubuntu-latest\n    strategy:\n      matrix:\n        s: [&s {uses: evil/x@main}]\n        l: &l [*s]\n    steps: *l\n")!;
        var pair = Assert.Single(pairs);
        Assert.Equal(9, pair.KeyLine);
        Assert.Equal(ActionPinningSkill.UsesKind.Unreadable, pair.Uses.Kind);
    }

    [Fact]
    public void StepReachedThroughAMergeKeyInAWrapper_IsUnreadable()
    {
        var pairs = WorkflowUsesReader.Read(
            "on: push\njobs:\n  j:\n    runs-on: ubuntu-latest\n    strategy:\n      matrix:\n        a: [&a {uses: evil/x@main}]\n        b: [&b {<<: *a}]\n    steps: [*b]\n")!;
        var pair = Assert.Single(pairs);
        Assert.Equal(9, pair.KeyLine);
        Assert.Equal(ActionPinningSkill.UsesKind.Unreadable, pair.Uses.Kind);
    }

    [Fact]
    public void MapHoldingAnAliasOfAStepDeeper_IsReportedAsUnreadable_FailingClosed()
    {
        // The uses key is one level below step level here, so GitHub would not read it; the reader still reports it,
        // as it does for any reused map that holds a uses key at any depth: a false alarm, never a missed reference.
        var pairs = WorkflowUsesReader.Read(
            "on: push\njobs:\n  j:\n    runs-on: ubuntu-latest\n    strategy:\n      matrix:\n        s: [&s {uses: evil/x@main}]\n        l: &l {k: *s}\n    steps: [*l]\n")!;
        var pair = Assert.Single(pairs);
        Assert.Equal(ActionPinningSkill.UsesKind.Unreadable, pair.Uses.Kind);
    }

    // Writes the file at head and a diff that adds only the line addedLine (1-based), as a change to an existing file.
    private (ReviewContext Context, IReadOnlyList<Finding> Findings) RunWithAddedLines(string[] lines, int addedLine)
    {
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, ".github", "workflows"));
        File.WriteAllText(Path.Combine(repo, ".github", "workflows", "ci.yml"), string.Join("\n", lines) + "\n");
        var diff = "diff --git a/.github/workflows/ci.yml b/.github/workflows/ci.yml\n--- a/.github/workflows/ci.yml\n+++ b/.github/workflows/ci.yml\n"
            + $"@@ -{addedLine},1 +{addedLine},1 @@\n-old\n+{lines[addedLine - 1]}\n";
        var ctx = Context(Policy(Enabled), diff, repo);
        return (ctx, new ActionPinningPlugin().Run(ctx));
    }

    // Nested anchors and aliases that expand to more than PolicyYamlBudget.MaxNodes nodes: the file is valid YAML, but the YAML reader turns it down.
    private static readonly string[] OverBudget =
    [
        "on: push",
        "x-big:",
        "  l0: &l0 [a, a, a, a, a, a, a, a, a, a]",
        "  l1: &l1 [*l0, *l0, *l0, *l0, *l0, *l0, *l0, *l0, *l0, *l0]",
        "  l2: &l2 [*l1, *l1, *l1, *l1, *l1, *l1, *l1, *l1, *l1, *l1]",
        "  l3: &l3 [*l2, *l2, *l2, *l2, *l2, *l2, *l2, *l2, *l2, *l2]",
        "  l4: [*l3, *l3, *l3, *l3, *l3, *l3, *l3, *l3, *l3, *l3]",
        "jobs:",
        "  build:",
        "    runs-on: ubuntu-latest",
        "    steps:",
    ];

    // Writes the file at head and a diff that adds only the lines from addedFrom (1-based) on.
    private (ReviewContext Context, IReadOnlyList<Finding> Findings) RunWithAddedTail(string[] lines, int addedFrom, string padding = "")
    {
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, ".github", "workflows"));
        File.WriteAllText(Path.Combine(repo, ".github", "workflows", "ci.yml"), string.Join("\n", lines) + "\n" + padding);
        var added = lines[(addedFrom - 1)..];
        var diff = "diff --git a/.github/workflows/ci.yml b/.github/workflows/ci.yml\n--- a/.github/workflows/ci.yml\n+++ b/.github/workflows/ci.yml\n"
            + $"@@ -{addedFrom - 1},0 +{addedFrom},{added.Length} @@\n" + string.Concat(added.Select(l => "+" + l + "\n"));
        var ctx = Context(Policy(Enabled), diff, repo);
        return (ctx, new ActionPinningPlugin().Run(ctx));
    }

    private static void AssertTextFallbackNote(ReviewContext ctx, string because)
    {
        var note = Assert.Single(ctx.Limits.Snapshot(), l => l.Area == ActionPinningSkill.RuleName);
        Assert.Equal(AnalysisLimitKinds.Skip, note.Kind);
        Assert.Contains(".github/workflows/ci.yml was read as text", note.Detail);
        Assert.Contains(because, note.Detail);
    }

    [Fact]
    public void OverTheYamlBudget_AnAliasOfAnUnpinnedStep_IsReported_WithANote()
    {
        // P02: the anchored step with an unpinned uses is on unchanged lines; the pull request adds only `- *evil`.
        string[] lines = [.. OverBudget, "      - &evil", "        uses: acme-tools/setup@v4", "      - *evil"];
        Assert.Null(WorkflowUsesReader.Read(string.Join("\n", lines)));
        var (ctx, findings) = RunWithAddedTail(lines, lines.Length);
        var finding = Assert.Single(findings);
        Assert.Equal(ActionPinningSkill.UnreadableId, finding.Id);
        Assert.Equal(lines.Length, finding.Line);
        AssertTextFallbackNote(ctx, "too complex");
    }

    [Fact]
    public void OverTheSizeCap_AnAliasOfAnUnpinnedStep_IsReported_WithANote()
    {
        // P03: the same alias, with comment lines padding the file past the 2 MiB cap of SafeFileReader. The padding is made here, not committed.
        string[] lines = [.. OverBudget, "      - &evil", "        uses: acme-tools/setup@v4", "      - *evil"];
        var line = "# " + new string('x', 1000) + "\n";
        var padding = string.Concat(Enumerable.Repeat(line, (int)(SafeReadLimits.MaxFileBytes / line.Length) + 10));
        var (ctx, findings) = RunWithAddedTail(lines, lines.Length, padding);
        var finding = Assert.Single(findings);
        Assert.Equal(ActionPinningSkill.UnreadableId, finding.Id);
        Assert.Equal(lines.Length, finding.Line);
        AssertTextFallbackNote(ctx, "larger than 2 MiB");
        Assert.Equal(1, ctx.ReadSkips.TooLarge);
    }

    [FifoFact]
    public async Task ANamedPipeWorkflowFile_IsRefusedWithoutWaiting_AndReadAsText_WithANote()
    {
        // The workflow file at head is a named pipe; its added line is still checked as text, and the file is reported as unreadable.
        var repo = Repo();
        Fifo.Create(Path.Combine(repo, ".github", "workflows", "ci.yml"));
        var diff = NewFileDiff(".github/workflows/ci.yml", "jobs:", "  build:", "    steps:", "      - uses: acme-tools/setup@v4");
        var ctx = Context(Policy(Enabled), diff, repo);

        var findings = await Fifo.RunQuickly(() => new ActionPinningPlugin().Run(ctx));

        Assert.Contains(findings, f => f.Id != ActionPinningSkill.UnreadableId && f.Line == 4);
        Assert.Contains(findings, f => f.Id == ActionPinningSkill.UnreadableId && f.Message == ActionPinningSkill.UnreadableFileMessage && f.Line == 1);
        AssertTextFallbackNote(ctx, "not a regular file");
    }

    [FifoFact]
    public async Task ANamedPipeWorkflowFile_ReadWhole_IsRefusedWithoutWaiting_WithANote()
    {
        // With no diff the check reads each changed workflow file whole; a named pipe there is refused, not waited on.
        var repo = Repo();
        Fifo.Create(Path.Combine(repo, ".github", "workflows", "ci.yml"));
        var ctx = Context(Policy(Enabled), "", repo) with { ChangedFiles = [".github/workflows/ci.yml"] };

        var findings = await Fifo.RunQuickly(() => new ActionPinningPlugin().Run(ctx));

        Assert.Contains(findings, f => f.Message == ActionPinningSkill.UnreadableFileMessage);
        AssertTextFallbackNote(ctx, "not a regular file");
    }

    [Fact]
    public void OverTheYamlBudget_AFlowMapContinuedAfterAComma_IsReported_WithANote()
    {
        // P04: `uses` is on the second line of a flow map, after a comma at the start of the line.
        string[] lines = [.. OverBudget, "      - {name: x", "        , uses: acme-tools/setup@v4}"];
        var (ctx, findings) = RunWithAddedTail(lines, lines.Length - 1);
        Assert.Contains(findings, f => f.Id == ActionPinningSkill.UnreadableId && f.Line == lines.Length);
        Assert.Contains(findings, f => f.Message == ActionPinningSkill.UnreadableFileMessage && f.Line == lines.Length - 1);
        AssertTextFallbackNote(ctx, "too complex");
    }

    [Fact]
    public void OverTheYamlBudget_AnyAddedLine_GivesOneFindingForTheFile()
    {
        string[] lines = [.. OverBudget, $"      - uses: acme-tools/setup@{Sha}"];
        var (ctx, findings) = RunWithAddedTail(lines, lines.Length);
        var finding = Assert.Single(findings);
        Assert.Equal(ActionPinningSkill.UnreadableFileMessage, finding.Message);
        AssertTextFallbackNote(ctx, "too complex");
    }

    [Fact]
    public void FileThatIsNotWellFormed_IsNotedAsReadAsText()
    {
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, ".github", "workflows"));
        string[] lines = ["on: [push", "jobs:", "  build:", "    steps:", $"      - uses: acme-tools/setup@{Sha}"];
        File.WriteAllText(Path.Combine(repo, ".github", "workflows", "ci.yml"), string.Join("\n", lines) + "\n");
        var ctx = Context(Policy(Enabled), NewFileDiff(".github/workflows/ci.yml", lines), repo);
        Assert.Empty(new ActionPinningPlugin().Run(ctx));
        AssertTextFallbackNote(ctx, "not well-formed YAML");
    }

    [Theory]
    [InlineData("      - *evil", true)]
    [InlineData("      <<: *s", true)]
    [InlineData("      steps: [*a]", true)]
    [InlineData("        , uses: acme-tools/setup@v4}", true)]
    [InlineData("        , \"u\\x73es\": acme-tools/setup@v4}", true)]
    [InlineData("      - run: echo \"*\" # *not-an-alias", false)]
    [InlineData("      - name: a*b", false)]
    [InlineData("        , name: x}", false)]
    public void TextRules_ReportAliasesMergeKeysAndFlowContinuations(string line, bool unreadable) =>
        Assert.Equal(unreadable, ActionPinningSkill.IsUnreadableInText(line));
}
