using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;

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
    [InlineData("      - uses: ${{ matrix.action }}")]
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

    [Fact]
    public void Lockfile_SkipsWorkflowFiles_ButNotCompositeActions_UnlessTurnedOff()
    {
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, ".github", "workflows"));
        File.WriteAllText(Path.Combine(repo, ".github", "workflows", "actions.lock"), "{}");
        var diff = NewFileDiff(".github/workflows/ci.yml", "      - uses: acme-tools/setup@v4")
            + NewFileDiff("action.yml", "    - uses: acme-tools/setup@v4");

        var withLock = new ActionPinningPlugin().Run(Context(Policy(Enabled), diff, repo));
        Assert.Equal("action.yml", Assert.Single(withLock).File);

        var lockIgnored = new ActionPinningPlugin().Run(Context(Policy(Enabled + "  honourLockfile: false\n"), diff, repo));
        Assert.Equal(2, lockIgnored.Count);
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
}
