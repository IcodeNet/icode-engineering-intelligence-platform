using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class PathExclusionTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles)
            try { File.Delete(f); } catch { }
    }

    private string WriteTemp(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-paths-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    private static string Diff(params string[] lines) => string.Join("\n", lines) + "\n";

    // --- The default list ---

    [Theory]
    [InlineData("node_modules/left-pad/index.js")]
    [InlineData("web/node_modules/left-pad/index.js")]
    [InlineData("dist/app.js")]
    [InlineData("packages/ui/dist/index.d.ts")]
    [InlineData("vendor/acme/lib.go")]
    [InlineData("src/generated/ordersClient.ts")]
    [InlineData("Gemfile.lock")]
    [InlineData("services/api/poetry.lock")]
    [InlineData("package-lock.json")]
    [InlineData("web/package-lock.json")]
    [InlineData("pnpm-lock.yaml")]
    [InlineData("src/__snapshots__/orders.test.ts.snap")]
    [InlineData("public/app.min.js")]
    [InlineData("DIST/App.js")]
    public void DefaultList_ExcludesGeneratedVendoredAndLockFiles(string path)
    {
        Assert.True(PathExclusion.IsExcluded(PathExclusion.DefaultExclude, path), path);
    }

    [Theory]
    [InlineData("src/orders/orderService.ts")]
    [InlineData("src/distribution/router.ts")]
    [InlineData("docs/vendoring.md")]
    [InlineData("src/app.js")]
    [InlineData("package.json")]
    [InlineData("README.md")]
    public void DefaultList_KeepsSourceFiles(string path)
    {
        Assert.False(PathExclusion.IsExcluded(PathExclusion.DefaultExclude, path), path);
    }

    [Fact]
    public void BasePolicyFile_ListsTheDefaultGlobs()
    {
        var basePolicy = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");

        var config = PolicyLoader.LoadPaths(basePolicy);

        Assert.Equal(PathExclusion.DefaultExclude, config.Exclude);
        Assert.Empty(config.Warnings);
    }

    // --- Reading the section ---

    [Fact]
    public void LoadPaths_MissingFile_UsesTheDefaultList()
    {
        Assert.Equal(PathExclusion.DefaultExclude, PolicyLoader.LoadPaths("/nonexistent/policy.yml").Exclude);
    }

    [Fact]
    public void LoadPaths_NoSectionOrNoKey_UsesTheDefaultList()
    {
        Assert.Equal(PathExclusion.DefaultExclude, PolicyLoader.LoadPaths(WriteTemp("gate:\n  advisoryOnly: true\n")).Exclude);
        Assert.Equal(PathExclusion.DefaultExclude, PolicyLoader.LoadPaths(WriteTemp("paths: {}\n")).Exclude);
    }

    [Fact]
    public void LoadPaths_ListReplacesTheDefaultList()
    {
        var config = PolicyLoader.LoadPaths(WriteTemp("""
            paths:
              exclude:
                - "src/legacy/**"
                - "**/*.pb.cs"
            """));

        Assert.Equal(new[] { "src/legacy/**", "**/*.pb.cs" }, config.Exclude.ToArray());
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void LoadPaths_EmptyListExcludesNothing()
    {
        var config = PolicyLoader.LoadPaths(WriteTemp("paths:\n  exclude: []\n"));

        Assert.Empty(config.Exclude);
    }

    [Fact]
    public void LoadPaths_ANonListValue_UsesTheDefaultListAndWarns()
    {
        var config = PolicyLoader.LoadPaths(WriteTemp("paths:\n  exclude: \"dist/**\"\n"));

        Assert.Equal(PathExclusion.DefaultExclude, config.Exclude);
        Assert.Single(config.Warnings);
        Assert.Contains("paths.exclude", config.Warnings[0]);
    }

    [Fact]
    public void LoadPaths_DropsBlankGlobs_AndIgnoresGlobsPastTheLimits()
    {
        var tooLong = new string('a', CustomRuleLimits.MaxGlobLength + 1);
        var many = string.Join("\n", Enumerable.Range(0, PathExclusion.MaxGlobs + 5).Select(i => $"    - \"g{i}/**\""));
        var config = PolicyLoader.LoadPaths(WriteTemp($"paths:\n  exclude:\n    - \"\"\n    - \"  \"\n    - \"{tooLong}\"\n{many}\n"));

        Assert.Equal(PathExclusion.MaxGlobs, config.Exclude.Count);
        Assert.Equal("g0/**", config.Exclude[0]);
        Assert.Equal(2, config.Warnings.Count);
        Assert.Contains(config.Warnings, w => w.Contains("longer than"));
        Assert.Contains(config.Warnings, w => w.Contains("more than"));
    }

    [Fact]
    public void CleanGlobs_KeepsAGlobOfExactly200Characters_AndDropsOneOf201_WithThisWarning()
    {
        var atLimit = new string('a', CustomRuleLimits.MaxGlobLength);
        var overLimit = new string('b', CustomRuleLimits.MaxGlobLength + 1);
        var warnings = new List<string>();

        var globs = PathExclusion.CleanGlobs([atLimit, overLimit, "docs/**"], "paths.exclude", warnings);

        Assert.Equal(200, atLimit.Length);
        Assert.Equal([atLimit, "docs/**"], globs);
        Assert.Equal(["paths.exclude: a glob longer than 200 characters is ignored"], warnings);
    }

    [Fact]
    public void LoadSecretScan_ReadsExcludePaths_WhichAreEmptyByDefault()
    {
        Assert.Empty(PolicyLoader.LoadSecretScan(WriteTemp("secretScan:\n  enabled: true\n")).ExcludePaths);

        var config = PolicyLoader.LoadSecretScan(WriteTemp("secretScan:\n  excludePaths:\n    - \"docs/samples/**\"\n"));

        Assert.Equal(new[] { "docs/samples/**" }, config.ExcludePaths.ToArray());
    }

    // --- Applying the list to a review context ---

    [Fact]
    public void Apply_RemovesExcludedFilesFromTheFileListAndTheDiff_AndKeepsTheWholeChange()
    {
        var diff = Diff(
            "diff --git a/src/orders/a.ts b/src/orders/a.ts",
            "--- a/src/orders/a.ts",
            "+++ b/src/orders/a.ts",
            "@@ -1,1 +1,2 @@",
            " one",
            "+two",
            "diff --git a/dist/app.js b/dist/app.js",
            "--- a/dist/app.js",
            "+++ b/dist/app.js",
            "@@ -1,1 +1,2 @@",
            " one",
            "+bundled");
        var context = new ReviewContext
        {
            RepoRoot = "/tmp",
            ChangedFiles = new[] { "src/orders/a.ts", "dist/app.js", "yarn.lock" },
            UnifiedDiff = diff
        };

        var applied = PathExclusion.Apply(context, PathExclusion.DefaultExclude);

        Assert.Equal(new[] { "src/orders/a.ts" }, applied.ChangedFiles.ToArray());
        Assert.DoesNotContain("dist/app.js", applied.UnifiedDiff);
        Assert.Contains("src/orders/a.ts", applied.UnifiedDiff);
        Assert.Equal(new[] { "src/orders/a.ts", "dist/app.js", "yarn.lock" }, applied.AllChangedFiles.ToArray());
        Assert.Equal(diff, applied.FullUnifiedDiff);
    }

    [Fact]
    public void Apply_WhenNothingMatches_ReturnsTheSameContext()
    {
        var context = new ReviewContext { RepoRoot = "/tmp", ChangedFiles = new[] { "src/a.ts" }, UnifiedDiff = Diff("--- a/src/a.ts", "+++ b/src/a.ts", "@@ -1,1 +1,2 @@", " x", "+y") };

        Assert.Same(context, PathExclusion.Apply(context, PathExclusion.DefaultExclude));
        Assert.Equal(context.ChangedFiles, context.AllChangedFiles);
        Assert.Equal(context.UnifiedDiff, context.FullUnifiedDiff);
    }

    [Fact]
    public void Apply_WithAnEmptyList_ReturnsTheSameContext()
    {
        var context = new ReviewContext { RepoRoot = "/tmp", ChangedFiles = new[] { "dist/app.js" } };

        Assert.Same(context, PathExclusion.Apply(context, Array.Empty<string>()));
    }

    [Fact]
    public void Apply_WhenEveryFileIsExcluded_LeavesNoFilesAndNoDiff()
    {
        var diff = Diff("--- a/dist/app.js", "+++ b/dist/app.js", "@@ -1,1 +1,2 @@", " x", "+y");
        var context = new ReviewContext { RepoRoot = "/tmp", ChangedFiles = new[] { "dist/app.js" }, UnifiedDiff = diff };

        var applied = PathExclusion.Apply(context, PathExclusion.DefaultExclude);

        Assert.Empty(applied.ChangedFiles);
        Assert.Null(applied.UnifiedDiff);
        Assert.Equal(new[] { "dist/app.js" }, applied.AllChangedFiles.ToArray());
        Assert.Equal(diff, applied.FullUnifiedDiff);
    }

    [Fact]
    public void Apply_ASecondTime_KeepsTheOriginalWholeChange()
    {
        var context = new ReviewContext { RepoRoot = "/tmp", ChangedFiles = new[] { "src/a.ts", "dist/app.js", "src/legacy/b.ts" } };

        var once = PathExclusion.Apply(context, PathExclusion.DefaultExclude);
        var twice = PathExclusion.Apply(once, new[] { "src/legacy/**" });

        Assert.Equal(new[] { "src/a.ts" }, twice.ChangedFiles.ToArray());
        Assert.Equal(new[] { "src/a.ts", "dist/app.js", "src/legacy/b.ts" }, twice.AllChangedFiles.ToArray());
    }

    [Fact]
    public void Apply_ExcludesADeletedFileByItsOldPath()
    {
        var diff = Diff(
            "diff --git a/vendor/old/lib.go b/vendor/old/lib.go",
            "deleted file mode 100644",
            "--- a/vendor/old/lib.go",
            "+++ /dev/null",
            "@@ -1,2 +0,0 @@",
            "-package lib",
            "-var x = 1");
        var context = new ReviewContext { RepoRoot = "/tmp", ChangedFiles = new[] { "vendor/old/lib.go" }, UnifiedDiff = diff };

        Assert.Null(PathExclusion.Apply(context, PathExclusion.DefaultExclude).UnifiedDiff);
    }

    [Fact]
    public void RemoveExcluded_DropsSkippedFilesThatPathsExcludeRemoves_SoTheWalkthroughDoesNotNameThem()
    {
        var skipped = new[]
        {
            new ReviewSkippedFile("dist/bundle.wasm", ReviewSkipReason.Binary),
            new ReviewSkippedFile("vendor/big/data.json", ReviewSkipReason.OverSizeLimit),
            new ReviewSkippedFile("docs/diagram.png", ReviewSkipReason.Binary)
        };

        var kept = PathExclusion.RemoveExcluded(skipped, PathExclusion.DefaultExclude);

        Assert.Equal(new[] { "docs/diagram.png" }, kept.Select(f => f.Path).ToArray());
        Assert.Same(skipped, PathExclusion.RemoveExcluded(skipped, Array.Empty<string>()));
        Assert.Same(skipped, PathExclusion.RemoveExcluded(skipped, new[] { "src/**" }));

        var diff = Diff("--- a/src/a.ts", "+++ b/src/a.ts", "@@ -1,1 +1,2 @@", " x", "+y");
        var lines = new List<string>();
        WalkthroughMarkdown.AppendSection(lines, ReviewHost.Skills.Dimensions.ChangeWalkthroughBuilder.Build(new[] { "src/a.ts" }, diff, kept));
        var section = string.Join("\n", lines);
        Assert.Contains("`docs/diagram.png` (binary)", section);
        Assert.DoesNotContain("bundle.wasm", section);
        Assert.DoesNotContain("data.json", section);
    }

    // --- Locking through the organisation policy ---

    [Fact]
    public void OrganisationPolicy_CanLockPathsExclude()
    {
        var checkout = Path.Combine(Path.GetTempPath(), $"eip-paths-checkout-{Guid.NewGuid():N}");
        var outside = Path.Combine(Path.GetTempPath(), $"eip-paths-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(checkout);
        Directory.CreateDirectory(outside);
        try
        {
            var orgPath = Path.Combine(outside, "org.yml");
            File.WriteAllText(orgPath, "lockViolation: warn\nlocked:\n  - paths.exclude\npaths:\n  exclude:\n    - \"**/dist/**\"\n");
            var repoPath = Path.Combine(outside, "repo.yml");
            File.WriteAllText(repoPath, "paths:\n  exclude:\n    - \"**\"\n");
            Assert.Null(OrgPolicyLayer.Load(checkout, orgPath, out var org));

            var effective = OrgPolicyLayer.Compose(null, org!, repoPath, out var violations);
            _tempFiles.Add(effective);

            Assert.Equal(new[] { "**/dist/**" }, PolicyLoader.LoadPaths(effective).Exclude.ToArray());
            Assert.Equal(new[] { "paths.exclude" }, violations.ToArray());
        }
        finally
        {
            try { Directory.Delete(checkout, true); } catch { }
            try { Directory.Delete(outside, true); } catch { }
        }
    }
}
