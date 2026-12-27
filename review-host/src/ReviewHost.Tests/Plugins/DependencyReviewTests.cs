using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;
using ReviewHost.Skills.DependencyReview;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Plugins;

public class DependencyReviewTests : IDisposable
{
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
        var path = Path.Combine(Path.GetTempPath(), $"eip-dep-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _paths.Add(path);
        return path;
    }

    private string Repo()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-dep-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _paths.Add(dir);
        return dir;
    }

    private static void Write(string repo, string relative, string text)
    {
        var full = Path.Combine(repo, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static ReviewContext Context(string policy, string repo, params string[] changed) => new()
    {
        RepoRoot = repo,
        PolicyPath = policy,
        ChangedFiles = changed,
        BaseSha = new string('a', 40),
    };

    /// <summary>A base reader that returns the given files, and NotFound (or <paramref name="missing"/>) for any other path.</summary>
    private sealed class FakeBaseReader(Dictionary<string, string> files, BaseFileStatus missing = BaseFileStatus.NotFound) : IBaseCommitReader
    {
        public BaseFileResult Read(string path) =>
            files.TryGetValue(path, out var text) ? new BaseFileResult(BaseFileStatus.Read, text) : new BaseFileResult(missing);
    }

    private static DependencyReviewSkill Skill(Dictionary<string, string>? baseFiles = null, BaseFileStatus missing = BaseFileStatus.NotFound) =>
        new(_ => new FakeBaseReader(baseFiles ?? new(), missing));

    private static string NpmLock(params (string Name, string Version, string? Licence)[] packages)
    {
        var entries = packages.Select(p =>
            $"    \"node_modules/{p.Name}\": {{\n      \"version\": \"{p.Version}\"" + (p.Licence == null ? "" : $",\n      \"license\": \"{p.Licence}\"") + "\n    }");
        return "{\n  \"name\": \"acme-orders-web\",\n  \"lockfileVersion\": 3,\n  \"packages\": {\n    \"\": {\n      \"name\": \"acme-orders-web\"\n    },\n"
            + string.Join(",\n", entries) + "\n  }\n}\n";
    }

    private const string On = "dependencyReview:\n  enabled: true\n";

    [Fact]
    public void Disabled_ByDefault_GivesNothing()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-left-pad", "1.0.0", "MIT")));
        var findings = Skill().Evaluate(Context(Policy("gate:\n  failThreshold: Major\n"), repo, "package-lock.json"));
        Assert.Empty(findings);
    }

    [Fact]
    public void Npm_ListsAddedRemovedAndUpgradedPackages_InOneInfoFinding()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-http", "2.1.0", "MIT"), ("acme-new", "1.0.0", "MIT"), ("acme-old-but-kept", "3.0.0", "MIT")));
        var baseFiles = new Dictionary<string, string> { ["package-lock.json"] = NpmLock(("acme-http", "2.0.0", "MIT"), ("acme-gone", "0.1.0", "ISC"), ("acme-old-but-kept", "3.0.0", "MIT")) };
        var context = Context(Policy(On), repo, "package-lock.json");

        var findings = Skill(baseFiles).Evaluate(context);

        var summary = Assert.Single(findings);
        Assert.Equal(DependencyReviewSkill.ChangesId, summary.Id);
        Assert.Equal(Severity.Info, summary.Severity);
        Assert.Equal("package-lock.json", summary.File);
        Assert.Contains("1 added, 1 removed, 1 upgraded", summary.Message);
        Assert.Contains("Added: acme-new 1.0.0.", summary.Message);
        Assert.Contains("Removed: acme-gone 0.1.0.", summary.Message);
        Assert.Contains("Upgraded: acme-http 2.0.0 to 2.1.0.", summary.Message);
        Assert.DoesNotContain("acme-old-but-kept", summary.Message);
        Assert.True(context.Limits.IsEmpty);
    }

    [Fact]
    public void Npm_DeniedLicence_IsReportedOnTheLineOfThePackage_AtThePolicySeverity()
    {
        var repo = Repo();
        var head = NpmLock(("acme-ok", "1.0.0", "MIT"), ("acme-copyleft", "2.0.0", "GPL-3.0-only"));
        Write(repo, "web/package-lock.json", head);
        var policy = Policy(On + "  severity: Blocker\n  deniedLicences: [gpl-3.0-only]\n");

        var findings = Skill().Evaluate(Context(policy, repo, "web/package-lock.json"));

        var denied = Assert.Single(findings, f => f.Id == DependencyReviewSkill.DeniedLicenceId);
        Assert.Equal(Severity.Blocker, denied.Severity);
        Assert.Equal("web/package-lock.json", denied.File);
        var expectedLine = head.Split('\n').ToList().FindIndex(l => l.Contains("\"node_modules/acme-copyleft\"")) + 1;
        Assert.Equal(expectedLine, denied.Line);
        Assert.Contains("GPL-3.0-only", denied.Message);
        Assert.Contains(findings, f => f.Id == DependencyReviewSkill.ChangesId && f.Message.Contains("2 added"));
    }

    [Fact]
    public void LicenceNotOnTheAllowedList_IsReported_AndUnknownLicencesAreListedOnce_AtTheirOwnSeverity()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-ok", "1.0.0", "MIT"), ("acme-mpl", "1.0.0", "MPL-2.0"), ("acme-no-licence", "1.0.0", null), ("acme-see-file", "1.0.0", "SEE LICENSE IN LICENSE.md")));
        var policy = Policy(On + "  allowedLicences: [MIT, Apache-2.0]\n  unknownLicenceSeverity: Minor\n");

        var findings = Skill().Evaluate(Context(policy, repo, "package-lock.json"));

        var notAllowed = Assert.Single(findings, f => f.Id == DependencyReviewSkill.LicenceNotAllowedId);
        Assert.Contains("acme-mpl", notAllowed.Message);
        Assert.Equal(Severity.Major, notAllowed.Severity);
        var unknown = Assert.Single(findings, f => f.Id == DependencyReviewSkill.UnknownLicenceId);
        Assert.Equal(Severity.Minor, unknown.Severity);
        Assert.Contains("2 added or changed package(s)", unknown.Message);
        Assert.Contains("acme-no-licence", unknown.Message);
        Assert.Contains("acme-see-file", unknown.Message);
    }

    [Fact]
    public void UnknownLicences_AreNotReported_WithoutAnAllowedList()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-no-licence", "1.0.0", null)));
        var findings = Skill().Evaluate(Context(Policy(On + "  deniedLicences: [AGPL-3.0-only]\n"), repo, "package-lock.json"));
        Assert.DoesNotContain(findings, f => f.Id == DependencyReviewSkill.UnknownLicenceId);
    }

    [Fact]
    public void NuGet_DeniedPackage_IsReported_AndProjectReferencesAreNotPackages()
    {
        var repo = Repo();
        const string head = """
            {
              "version": 1,
              "dependencies": {
                "net10.0": {
                  "Acme.Json": { "type": "Direct", "requested": "[13.0.3, )", "resolved": "13.0.3" },
                  "Acme.Logging": { "type": "Transitive", "resolved": "2.0.0" },
                  "acme.orders.core": { "type": "Project" }
                }
              }
            }
            """;
        const string baseline = """
            {
              "version": 1,
              "dependencies": {
                "net10.0": {
                  "Acme.Logging": { "type": "Transitive", "resolved": "1.0.0" }
                }
              }
            }
            """;
        Write(repo, "src/Orders/packages.lock.json", head);
        var policy = Policy(On + "  deniedPackages: ['nuget:acme.json', 'npm:acme.logging']\n");

        var findings = Skill(new() { ["src/Orders/packages.lock.json"] = baseline }).Evaluate(Context(policy, repo, "src/Orders/packages.lock.json"));

        var summary = Assert.Single(findings, f => f.Id == DependencyReviewSkill.ChangesId);
        Assert.Contains("1 added, 1 upgraded", summary.Message);
        Assert.DoesNotContain("acme.orders.core", summary.Message, StringComparison.OrdinalIgnoreCase);
        var denied = Assert.Single(findings, f => f.Id == DependencyReviewSkill.DeniedPackageId);
        Assert.Contains("Acme.Json", denied.Message);
        Assert.Equal("Security", denied.Category);
        Assert.NotNull(denied.Line);
    }

    [Fact]
    public void Requirements_ReadsPins_NormalisesNames_AndSkipsOptionsAndComments()
    {
        var read = DependencyLockfiles.Read(LockfileKind.PipRequirements,
            "# tools\n-r base.txt\n--index-url https://example.invalid/simple\nAcme_Http[socks]==2.31.0 ; python_version >= \"3.9\" \\\n    --hash=sha256:abc\nacme-cli>=1.0\nacme-plain\n./local-package\nacme-direct @ https://example.invalid/acme.whl\n");
        Assert.True(read.Ok);
        Assert.Equal(["Acme_Http", "acme-cli", "acme-plain"], read.Packages.Select(p => p.Name));
        Assert.Equal(["2.31.0", ">=1.0", "unpinned"], read.Packages.Select(p => p.Version));
        Assert.Equal(4, read.Packages[0].Line);
        Assert.Equal("acme-http", DependencyLockfiles.NameKey(PackageEcosystem.Pip, "Acme_Http"));
    }

    [Fact]
    public void Requirements_CommentEndingInABackslash_DoesNotHideTheNextRequirement()
    {
        var repo = Repo();
        Write(repo, "requirements.txt", "# pinned for now \\\nacme-denied==1.0\nacme-ok==2.0 \\\n# note \\\nacme-after==3.0\n");
        var findings = Skill().Evaluate(Context(Policy(On + "  deniedPackages: [pip:acme-denied, pip:acme-after]\n"), repo, "requirements.txt"));
        Assert.Contains(findings, f => f.Id == DependencyReviewSkill.DeniedPackageId && f.Line == 2 && f.Message.Contains("acme-denied"));
        Assert.Contains(findings, f => f.Id == DependencyReviewSkill.DeniedPackageId && f.Line == 5 && f.Message.Contains("acme-after"));
        Assert.Equal(["acme-denied", "acme-ok", "acme-after"],
            DependencyLockfiles.Read(LockfileKind.PipRequirements, "# pinned for now \\\nacme-denied==1.0\nacme-ok==2.0 \\\n# note \\\nacme-after==3.0\n").Packages.Select(p => p.Name));
    }

    [Fact]
    public void Requirements_ContinuationIsJoinedWithoutASpace_AndHashLinesAreLeftOut()
    {
        Assert.Equal(["acme-denied"], DependencyLockfiles.Read(LockfileKind.PipRequirements, "acme-\\\ndenied==1.0\n").Packages.Select(p => p.Name));
        var hashes = string.Concat(Enumerable.Range(0, 60).Select(n => $" \\\n    --hash=sha256:{new string((char)('a' + n % 6), 64)}"));
        var read = DependencyLockfiles.Read(LockfileKind.PipRequirements, "acme-http==2.31.0" + hashes + "\nacme-json==1.0\n");
        Assert.Equal(["acme-http", "acme-json"], read.Packages.Select(p => p.Name));
        Assert.Equal(["2.31.0", "1.0"], read.Packages.Select(p => p.Version));
        Assert.Equal(0, read.LongLinesSkipped);
    }

    [Fact]
    public void Requirements_AWrappedHashValue_DoesNotChangeTheVersion()
    {
        var read = DependencyLockfiles.Read(LockfileKind.PipRequirements, "acme-http==1.0 \\\n    --hash=sha256:" + new string('a', 63) + "\\\n1\n");
        var package = Assert.Single(read.Packages);
        Assert.Equal("acme-http", package.Name);
        Assert.Equal("1.0", package.Version);
    }

    [Theory]
    [InlineData("[ package.dependencies ]")]
    [InlineData("[\"package\".\"dependencies\"]")]
    [InlineData("[package.dependencies] # pinned")]
    public void Toml_SpacedOrQuotedSubTable_EndsThePackage(string header)
    {
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, $"[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\n\n{header}\nname = \">=2\"\n");
        Assert.True(read.Ok);
        var package = Assert.Single(read.Packages);
        Assert.Equal("acme-denied", package.Name);
        Assert.Equal("1.0.0", package.Version);
    }

    [Fact]
    public void Toml_BracketsInsideMultiLineStringsAndArrays_AreNotHeaders()
    {
        const string poetry = "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\ndescription = \"\"\"\n[not a header\n\"\"\"\nfiles = [\n    [\"nested\"],\n    {file = \"acme-1.0.0.tar.gz\", hash = \"sha256:abc\"},\n]\n\n[[ \"package\" ]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n\n[metadata.files]\nacme-json = [\n    {file = \"x\"},\n]\n";
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, poetry);
        Assert.True(read.Ok);
        Assert.Equal(["acme-denied", "acme-json"], read.Packages.Select(p => p.Name));
    }

    [Fact]
    public void ReaderNits_CommentAfterAContinuation_AndACommentInASource_AndASecondName()
    {
        Assert.Equal("2.31.0", Assert.Single(DependencyLockfiles.Read(LockfileKind.PipRequirements, "acme-x==2.31.0\\\n# a comment\n").Packages).Version);
        var uv = DependencyLockfiles.Read(LockfileKind.UvLock, "[[package]]\nname = \"acme-http\"\nversion = \"1.0.0\"\nsource = { registry = \"https://example.invalid/simple\" } # ,editable = x\nname = \"acme-other\"\n");
        Assert.Equal("acme-http", Assert.Single(uv.Packages).Name);
    }

    [Fact]
    public void Toml_AnEscapedQuoteInAMultiLineString_DoesNotCloseIt()
    {
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\ndescription = \"\"\"\nEscaped delimiter: \\\"\"\"\n[not a header\n\"\"\"\n\n[[package]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        Assert.True(read.Ok);
        Assert.Equal(["acme-denied", "acme-json"], read.Packages.Select(p => p.Name));
    }

    [Theory]
    [InlineData("# keep = [\n")]
    [InlineData("# note = \"\"\"\n")]
    public void Toml_ACommentLine_OpensNoArrayOrString(string comment)
    {
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, "version = 1\n" + comment + "\n[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\n# ]\n" + comment + "\n[[package]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        Assert.True(read.Ok);
        Assert.Equal(["acme-denied", "acme-json"], read.Packages.Select(p => p.Name));
    }

    [Theory]
    [InlineData("[[package]]\n\"name\" = \"acme-denied\"\nversion = \"1.0.0\"\n", true)]
    [InlineData("[[\"p\\u0061ckage\"]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\n", false)]
    [InlineData("[[package]]\nname = \"acme\\u002ddenied\"\nversion = \"1.0.0\"\n", false)]
    [InlineData("[[package]]\nversion = \"1.0.0\"\n", false)]
    public void Toml_QuotedKeysAreRead_AndEscapesOrAMissingNameFailTheRead(string text, bool readable)
    {
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, text);
        Assert.Equal(readable, read.Ok);
        if (readable)
            Assert.Equal("acme-denied", Assert.Single(read.Packages).Name);
    }

    [Fact]
    public void Requirements_ManyShortContinuationLines_AreJoinedInLinearTime()
    {
        var text = "acme-http==1.0 \\\n" + string.Concat(Enumerable.Repeat("a\\\n", 300_000)) + "a\nacme-json==2.0\n";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var read = DependencyLockfiles.Read(LockfileKind.PipRequirements, text);
        clock.Stop();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
        Assert.Equal(["acme-json"], read.Packages.Select(p => p.Name));
        Assert.Equal(1, read.LongLinesSkipped);
    }

    [Fact]
    public void LongLine_IsSkipped_AndSaidUnderAnalysisLimits()
    {
        var repo = Repo();
        Write(repo, "requirements.txt", "acme-ok==1.0\nacme-long==1.0 ; " + new string('x', DependencyLockfiles.MaxLineLength) + "\n");
        var context = Context(Policy(On), repo, "requirements.txt");
        Skill().Evaluate(context);
        Assert.Contains(context.Limits.Snapshot(), n => n.Detail.Contains("longer than", StringComparison.Ordinal));
        Assert.Equal(1, DependencyLockfiles.Read(LockfileKind.PipRequirements, "acme-long==1.0 ; " + new string('x', DependencyLockfiles.MaxLineLength) + "\n").LongLinesSkipped);
    }

    [Fact]
    public void Uv_RegistryUrlHoldingTheWordVirtual_IsStillAPackage_AndAMalformedHeaderFailsTheRead()
    {
        const string uv = "version = 1\n\n[[package]]\nname = \"acme-root\"\nversion = \"0.1.0\"\nsource = { virtual = \".\" }\n\n[[package]]\nname = \"acme-http\"\nversion = \"2.0.0\"\nsource = { registry = \"https://repo.example.invalid/pypi-virtual/editable/simple\" }\n\n[[package]] # trailing comment\nname = \"acme-json\"\nversion = \"1.0.0\"\ndependencies = [\n    [\"not-a-header\"],\n]\n";
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, uv);
        Assert.True(read.Ok);
        Assert.Equal(["acme-http", "acme-json"], read.Packages.Select(p => p.Name));
        var broken = DependencyLockfiles.Read(LockfileKind.UvLock, "version = 1\n\n[[package]\nname = \"acme-denied\"\nversion = \"1.0.0\"\n");
        Assert.False(broken.Ok);
        Assert.Contains("line 3", broken.Problem);
    }

    [Fact]
    public void NestedNpmCopy_WithoutALicence_IsListedAsUnknown_WhenAnotherCopyGivesOne()
    {
        var repo = Repo();
        var head = "{\n  \"lockfileVersion\": 3,\n  \"packages\": {\n    \"\": { \"name\": \"acme-root\" },\n"
            + "    \"node_modules/acme-x\": { \"version\": \"1.0.0\", \"license\": \"MIT\" },\n"
            + "    \"node_modules/acme-y/node_modules/acme-x\": { \"version\": \"2.0.0\" }\n  }\n}\n";
        Write(repo, "package-lock.json", head);
        var baseFiles = new Dictionary<string, string> { ["package-lock.json"] = NpmLock(("acme-x", "1.0.0", "MIT")) };
        var findings = Skill(baseFiles).Evaluate(Context(Policy(On + "  allowedLicences: [MIT]\n"), repo, "package-lock.json"));
        Assert.Contains("acme-x", Assert.Single(findings, f => f.Id == DependencyReviewSkill.UnknownLicenceId).Message);
    }

    [Fact]
    public void Requirements_DeniedPackage_MatchesThePep503Name()
    {
        var repo = Repo();
        Write(repo, "requirements-dev.txt", "acme_Http==2.0.0\n");
        var findings = Skill(new() { ["requirements-dev.txt"] = "acme-http==1.0.0\n" })
            .Evaluate(Context(Policy(On + "  deniedPackages: [pip:Acme.HTTP]\n"), repo, "requirements-dev.txt"));
        Assert.Contains(findings, f => f.Id == DependencyReviewSkill.DeniedPackageId && f.Line == 1);
        Assert.Contains(findings, f => f.Id == DependencyReviewSkill.ChangesId && f.Message.Contains("Upgraded: acme_Http 1.0.0 to 2.0.0."));
    }

    [Fact]
    public void PoetryAndUv_ReadPackageTables_AndSkipTheEditableProject()
    {
        const string uv = "version = 1\n\n[[package]]\nname = \"acme-orders\"\nversion = \"0.1.0\"\nsource = { editable = \".\" }\n\n[[package]]\nname = \"acme-http\"\nversion = \"2.31.0\"\nsource = { registry = \"https://example.invalid/simple\" }\n\n[package.optional-dependencies]\nname = \"not-a-package\"\n\n[[package]]\nname = \"acme-json\"\nversion = \"1.2.0\"\n";
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, uv);
        Assert.True(read.Ok);
        Assert.Equal(["acme-http", "acme-json"], read.Packages.Select(p => p.Name));
        Assert.Equal(["2.31.0", "1.2.0"], read.Packages.Select(p => p.Version));
        Assert.Equal(LockfileKind.PoetryLock, DependencyLockfiles.KindOf("api/poetry.lock"));
        Assert.Equal(LockfileKind.UvLock, DependencyLockfiles.KindOf("uv.lock"));
        Assert.Equal(LockfileKind.PipRequirements, DependencyLockfiles.KindOf("requirements/requirements-prod.txt"));
        Assert.Null(DependencyLockfiles.KindOf("docs/requirements.md"));
        Assert.Null(DependencyLockfiles.KindOf("package.json"));
    }

    [Fact]
    public void DeletedLockfile_ListsEveryPackageAsRemoved()
    {
        var repo = Repo();
        var findings = Skill(new() { ["package-lock.json"] = NpmLock(("acme-a", "1.0.0", "MIT"), ("acme-b", "1.0.0", "MIT")) })
            .Evaluate(Context(Policy(On), repo, "package-lock.json"));
        var summary = Assert.Single(findings);
        Assert.Contains("2 removed", summary.Message);
    }

    [Fact]
    public void BaseUnavailable_ForAChangedLockfile_ChecksEveryPackage_AndSaysSo()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-ok", "1.0.0", "MIT"), ("acme-denied", "1.0.0", "MIT")));
        var context = Context(Policy(On + "  deniedPackages: [acme-denied]\n"), repo, "package-lock.json");

        var findings = Skill(missing: BaseFileStatus.BaseUnavailable).Evaluate(context);

        Assert.DoesNotContain(findings, f => f.Id == DependencyReviewSkill.ChangesId);
        Assert.Single(findings, f => f.Id == DependencyReviewSkill.DeniedPackageId);
        var note = Assert.Single(context.Limits.Snapshot());
        Assert.Equal(DependencyReviewSkill.RuleName, note.Area);
        Assert.Contains("base-unavailable", note.Detail);
        Assert.Contains("fetch-depth: 0", note.Detail);
    }

    [Fact]
    public void BaseUnavailable_ForANewLockfile_ListsEveryPackageAsAdded()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-a", "1.0.0", "MIT")));
        var context = Context(Policy(On), repo, "package-lock.json") with
        {
            UnifiedDiff = "diff --git a/package-lock.json b/package-lock.json\nnew file mode 100644\n--- /dev/null\n+++ b/package-lock.json\n@@ -0,0 +1 @@\n+{}\n",
        };
        var findings = Skill(missing: BaseFileStatus.BaseUnavailable).Evaluate(context);
        Assert.Contains("1 added", Assert.Single(findings).Message);
        Assert.True(context.Limits.IsEmpty);
    }

    [Fact]
    public void MalformedLockfile_GivesAnAnalysisLimitsNote_NotACrash()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", "{ \"packages\": { \"node_modules/acme-a\": ");
        Write(repo, "packages.lock.json", "{\"version\": 1}");
        var context = Context(Policy(On), repo, "package-lock.json", "packages.lock.json");

        var findings = Skill().Evaluate(context);

        Assert.Empty(findings);
        var notes = context.Limits.Snapshot();
        Assert.Equal(2, notes.Count);
        Assert.Contains(notes, n => n.Detail.Contains("not well-formed JSON"));
        Assert.Contains(notes, n => n.Detail.Contains("no dependencies map"));
    }

    [Fact]
    public void NpmLockfileVersion1_IsNotRead_AndSaysWhy()
    {
        var read = DependencyLockfiles.Read(LockfileKind.NpmPackageLock, "{\"lockfileVersion\": 1, \"dependencies\": {}}");
        Assert.False(read.Ok);
        Assert.Contains("lockfileVersion 1", read.Problem);
    }

    [Fact]
    public void SymbolicLinkLockfile_IsNotRead()
    {
        var repo = Repo();
        var outside = Path.Combine(Repo(), "package-lock.json");
        File.WriteAllText(outside, NpmLock(("acme-a", "1.0.0", "MIT")));
        try
        {
            File.CreateSymbolicLink(Path.Combine(repo, "package-lock.json"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // the platform cannot make a link; nothing to test
        }
        var context = Context(Policy(On), repo, "package-lock.json");
        Assert.Empty(Skill().Evaluate(context));
        Assert.Contains(context.Limits.Snapshot(), n => n.Detail.Contains("symbolic link"));
    }

    [FifoFact]
    public async Task NamedPipeInPlaceOfALockfile_IsRefusedWithoutWaiting()
    {
        var repo = Repo();
        Fifo.Create(Path.Combine(repo, "package-lock.json"));
        var context = Context(Policy(On), repo, "package-lock.json");

        var findings = await Fifo.RunQuickly(() => Skill().Evaluate(context));

        Assert.Empty(findings);
        Assert.Contains(context.Limits.Snapshot(), n => n.Detail.Contains("was not read (not a regular file", StringComparison.Ordinal));
    }

    [FifoFact]
    public async Task NamedPipePutInPlaceOfALockfileAfterTheCheck_IsRefusedByTheOpen_WithoutWaiting()
    {
        // The race: the check saw a regular lockfile, then the path became a named pipe before the read. The read must not wait on it.
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-a", "1.0.0", "MIT")));
        Assert.Equal(SafeReadStatus.Ok, SafeFileReader.Check(repo, "package-lock.json", out var full, DependencyReviewSkill.MaxLockfileBytes));
        File.Delete(full);
        Fifo.Create(full);

        var (status, text) = await Fifo.RunQuickly(() => (DependencyReviewSkill.ReadOpened(full, out var t), t));

        Assert.Equal(SafeReadStatus.NotRegularFile, status);
        Assert.Null(text);
    }

    [FifoFact]
    public async Task LockfileSwappedForANamedPipeAfterTheCheck_IsReportedUnderAnalysisLimits_AndNoPackageIsReviewed()
    {
        // The skill's own check passes, then the seam swaps the lockfile for a named pipe just before the open, as an earlier step of the job could.
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-denied", "1.0.0", "MIT")));
        var context = Context(Policy(On + "  deniedPackages:\n    - acme-denied\n"), repo, "package-lock.json");
        SafeFileReader.BeforeOpenForTests.Value = Fifo.SwapBeforeOpen("package-lock.json");
        try
        {
            var findings = await Fifo.RunQuickly(() => Skill().Evaluate(context));

            Assert.Empty(findings);
            var note = Assert.Single(context.Limits.Snapshot());
            Assert.Equal(AnalysisLimitKinds.Skip, note.Kind);
            Assert.Contains("'package-lock.json' was not read (not a regular file", note.Detail, StringComparison.Ordinal);
        }
        finally
        {
            SafeFileReader.BeforeOpenForTests.Value = null;
        }
    }

    [Fact]
    public void WithoutTheSwap_TheSameDeniedPackageIsReported()
    {
        // The control for the test above: the same lockfile and policy give a finding, so an empty result there means the file was not read.
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-denied", "1.0.0", "MIT")));
        var context = Context(Policy(On + "  deniedPackages:\n    - acme-denied\n"), repo, "package-lock.json");

        Assert.Contains(Skill().Evaluate(context), f => f.Id.Contains("DeniedPackage", StringComparison.Ordinal));
    }

    [Fact]
    public void ARegularLockfile_IsReadThroughTheSafeOpen_WithItsByteOrderMarkDropped()
    {
        var repo = Repo();
        var full = Path.Combine(repo, "package-lock.json");
        File.WriteAllText(full, "{}", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        Assert.Equal(SafeReadStatus.Ok, DependencyReviewSkill.ReadOpened(full, out var text));
        Assert.Equal("{}", text);
    }

    [Fact]
    public void LockfilesHiddenByPathsExclude_AreStillReviewed_ButDependencyReviewExcludeSkipsThem()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-a", "1.0.0", "MIT")));
        Write(repo, "test/fixtures/package-lock.json", NpmLock(("acme-fixture", "1.0.0", "MIT")));
        var context = Context(Policy(On + "  exclude: ['test/fixtures/**']\n"), repo) with
        {
            ChangedFiles = [],
            ChangedFilesBeforeExclusion = ["package-lock.json", "test/fixtures/package-lock.json"],
        };
        var findings = Skill().Evaluate(context);
        var summary = Assert.Single(findings);
        Assert.Equal("package-lock.json", summary.File);
    }

    [Fact]
    public void LongLists_AreCut_AndTheRestCounted()
    {
        var repo = Repo();
        var many = Enumerable.Range(1, DependencyReviewSkill.MaxListedPerGroup + 5).Select(i => ($"acme-pkg-{i:D3}", "1.0.0", (string?)"MIT")).ToArray();
        Write(repo, "package-lock.json", NpmLock(many));
        var summary = Assert.Single(Skill().Evaluate(Context(Policy(On), repo, "package-lock.json")));
        Assert.Contains("and 5 more.", summary.Message);
        Assert.DoesNotContain("acme-pkg-021", summary.Message);
    }

    [Fact]
    public void PackageFindings_AreCapped_AndTheRestCountedUnderAnalysisLimits()
    {
        var repo = Repo();
        var count = DependencyReviewSkill.MaxPackageFindings + 3;
        Write(repo, "package-lock.json", NpmLock(Enumerable.Range(1, count).Select(i => ($"acme-gpl-{i:D3}", "1.0.0", (string?)"GPL-3.0-only")).ToArray()));
        var context = Context(Policy(On + "  deniedLicences: [GPL-3.0-only]\n"), repo, "package-lock.json");
        var findings = Skill().Evaluate(context);
        Assert.Equal(DependencyReviewSkill.MaxPackageFindings, findings.Count(f => f.Id == DependencyReviewSkill.DeniedLicenceId));
        var cap = Assert.Single(context.Limits.Snapshot(), n => n.Kind == AnalysisLimitKinds.Cap);
        Assert.Equal(3, cap.Count);
    }

    [Fact]
    public void NestedNpmCopies_CountUnderTheirOwnName_AndLinksAndWorkspacesAreSkipped()
    {
        const string text = """
            {
              "lockfileVersion": 3,
              "packages": {
                "": { "name": "acme-root" },
                "packages/acme-ui": { "name": "acme-ui", "version": "0.0.1" },
                "node_modules/acme-ui": { "resolved": "packages/acme-ui", "link": true },
                "node_modules/@acme/http": { "version": "1.0.0", "license": { "type": "Apache-2.0" } },
                "node_modules/acme-a/node_modules/@acme/http": { "version": "0.9.0" }
              }
            }
            """;
        var read = DependencyLockfiles.Read(LockfileKind.NpmPackageLock, text);
        Assert.True(read.Ok);
        Assert.Equal(["@acme/http", "@acme/http"], read.Packages.Select(p => p.Name));
        Assert.Equal("Apache-2.0", read.Packages[0].Licence);
    }

    [Theory]
    [InlineData("MIT", false)]
    [InlineData("GPL-3.0-only", true)]
    public void NestedNpmCopy_UnderADeniedLicence_IsReported_EvenWhenAnotherCopyIsAllowed(string nestedLicence, bool expectDenied)
    {
        var repo = Repo();
        var copyleft = nestedLicence;
        var head = "{\n  \"lockfileVersion\": 3,\n  \"packages\": {\n    \"\": { \"name\": \"acme-root\" },\n"
            + "    \"node_modules/acme-x\": { \"version\": \"1.0.0\", \"license\": \"MIT\" },\n"
            + $"    \"node_modules/acme-y/node_modules/acme-x\": {{ \"version\": \"2.0.0\", \"license\": \"{copyleft}\" }}\n  }}\n}}\n";
        Write(repo, "package-lock.json", head);
        var baseFiles = new Dictionary<string, string> { ["package-lock.json"] = NpmLock(("acme-x", "1.0.0", "MIT")) };

        var findings = Skill(baseFiles).Evaluate(Context(Policy(On + "  deniedLicences: [GPL-3.0-only]\n"), repo, "package-lock.json"));

        if (expectDenied)
            Assert.Contains("GPL-3.0-only", Assert.Single(findings, f => f.Id == DependencyReviewSkill.DeniedLicenceId).Message);
        else
            Assert.DoesNotContain(findings, f => f.Id == DependencyReviewSkill.DeniedLicenceId);
    }

    [Theory]
    [InlineData("GPL-3.0", LicenceVerdict.Denied)]
    [InlineData("gpl-3.0", LicenceVerdict.Denied)]
    [InlineData("AGPL-3.0", LicenceVerdict.Denied)]
    [InlineData("GPL-3.0+", LicenceVerdict.Denied)]
    [InlineData("LGPL-2.1+", LicenceVerdict.Denied)]
    [InlineData("GPL-2.0", LicenceVerdict.Allowed)]
    [InlineData("GPL-3.0-only", LicenceVerdict.Denied)]
    [InlineData("MIT OR GPL-3.0", LicenceVerdict.Allowed)]
    public void DeprecatedGnuNames_AreReadAsTheirCurrentForm(string licence, LicenceVerdict expected)
    {
        var policy = new LicencePolicy([], ["GPL-3.0-only", "AGPL-3.0-only", "GPL-3.0-or-later", "LGPL-2.1-or-later"]);
        Assert.Equal(expected, policy.Check(licence));
    }

    [Fact]
    public void DeprecatedGnuNames_InThePolicyLists_AreReadAsTheirCurrentForm()
    {
        var policy = new LicencePolicy(["GPL-2.0+"], ["AGPL-3.0"]);
        Assert.Equal(LicenceVerdict.Denied, policy.Check("AGPL-3.0-only"));
        Assert.Equal(LicenceVerdict.Allowed, policy.Check("GPL-2.0-or-later"));
        Assert.Equal(LicenceVerdict.NotAllowed, policy.Check("GPL-2.0-only"));
        Assert.Equal("GPL-3.0-only", LicencePolicy.Canonical("GPL-3.0"));
        Assert.Equal("MIT", LicencePolicy.Canonical("MIT"));
    }

    [Theory]
    [InlineData("MIT", LicenceVerdict.Allowed)]
    [InlineData("mit", LicenceVerdict.Allowed)]
    [InlineData("(MIT OR GPL-3.0-only)", LicenceVerdict.Allowed)]
    [InlineData("MIT AND GPL-3.0-only", LicenceVerdict.Denied)]
    [InlineData("GPL-3.0-only OR MPL-2.0", LicenceVerdict.NotAllowed)]
    [InlineData("Apache-2.0 WITH LLVM-exception", LicenceVerdict.Allowed)]
    [InlineData("MPL-2.0", LicenceVerdict.NotAllowed)]
    [InlineData("SEE LICENSE IN LICENSE.md", LicenceVerdict.Unreadable)]
    [InlineData("(MIT", LicenceVerdict.Unreadable)]
    [InlineData("MIT OR", LicenceVerdict.Unreadable)]
    [InlineData("MIT WITH OR", LicenceVerdict.Unreadable)]
    [InlineData("MIT WITH AND", LicenceVerdict.Unreadable)]
    [InlineData("MIT WITH WITH", LicenceVerdict.Unreadable)]
    [InlineData("", LicenceVerdict.Unknown)]
    [InlineData(null, LicenceVerdict.Unknown)]
    public void LicenceExpressions_AreCheckedAgainstTheLists(string? licence, LicenceVerdict expected)
    {
        var policy = new LicencePolicy(["MIT", "Apache-2.0"], ["GPL-3.0-only"]);
        Assert.Equal(expected, policy.Check(licence));
    }

    [Fact]
    public void DeeplyNestedOrOverlongLicence_IsUnreadable()
    {
        var policy = new LicencePolicy([], []);
        Assert.Equal(LicenceVerdict.Unreadable, policy.Check(new string('(', LicencePolicy.MaxNesting + 1) + "MIT" + new string(')', LicencePolicy.MaxNesting + 1)));
        Assert.Equal(LicenceVerdict.Unreadable, policy.Check(new string('A', LicencePolicy.MaxExpressionLength + 1)));
    }

    [Theory]
    [InlineData("1.2.3", "1.3.0", "Upgraded")]
    [InlineData("v2.0.0", "1.9.9", "Downgraded")]
    [InlineData("1.0.0-beta.1", "1.0.0", "Changed")]
    [InlineData(">=1.0", ">=2.0", "Changed")]
    public void VersionDirection_ComparesReleaseNumbers(string before, string after, string expected)
    {
        var a = new DependencyReviewSkill.PackageState("acme", new SortedSet<string>([before]), null, null);
        var b = new DependencyReviewSkill.PackageState("acme", new SortedSet<string>([after]), null, null);
        Assert.Equal(expected, DependencyReviewSkill.Direction(a, b).ToString());
    }

    [Fact]
    public void Policy_WrongValues_GiveWarningsAndDefaults()
    {
        var policy = Policy("dependencyReview:\n  enabled: maybe\n  severity: 3\n  unknownLicenceSeverity: Loud\n  allowedLicences: MIT\n");
        var config = PolicyLoader.LoadDependencyReview(policy);
        Assert.False(config.Enabled);
        Assert.Equal(Severity.Major, config.Severity);
        Assert.Equal(Severity.Info, config.UnknownLicenceSeverity);
        Assert.Empty(config.AllowedLicences);
        Assert.Contains(config.Warnings, w => w.StartsWith("dependencyReview.severity: '3'"));
        Assert.Contains(config.Warnings, w => w.StartsWith("dependencyReview.unknownLicenceSeverity: 'Loud'"));
        Assert.Contains(config.Warnings, w => w.StartsWith("dependencyReview.allowedLicences: expected a list"));
        Assert.Contains(PolicyLoader.GetBooleanWarnings(policy), w => w.StartsWith("dependencyReview.enabled: 'maybe' is not a boolean"));
        Assert.DoesNotContain(PolicyValidator.Validate(policy), w => w.Contains("unknown key"));
    }

    [Fact]
    public void Policy_MissingSection_IsOff()
    {
        var config = PolicyLoader.LoadDependencyReview(Policy("gate:\n  failThreshold: Major\n"));
        Assert.False(config.Enabled);
        Assert.Equal(Severity.Major, config.Severity);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void Plugin_DelegatesToTheSkill()
    {
        var plugin = new DependencyReviewPlugin();
        Assert.Equal(DependencyReviewSkill.RuleName, plugin.Name);
        Assert.Empty(plugin.Run(new ReviewContext { RepoRoot = Repo() }));
    }

    [Fact]
    public void LicenceChange_WithTheSameVersion_IsListed_AndCheckedLikeAVersionChange()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-swap", "1.0.0", "GPL-3.0-only"), ("acme-same", "2.0.0", "MIT")));
        var baseFiles = new Dictionary<string, string> { ["package-lock.json"] = NpmLock(("acme-swap", "1.0.0", "MIT"), ("acme-same", "2.0.0", "MIT")) };

        var findings = Skill(baseFiles).Evaluate(Context(Policy(On + "  deniedLicences: [GPL-3.0-only]\n"), repo, "package-lock.json"));

        var summary = Assert.Single(findings, f => f.Id == DependencyReviewSkill.ChangesId);
        Assert.Contains("1 licence changed", summary.Message);
        Assert.Contains("Licence changed: acme-swap 1.0.0 from MIT to GPL-3.0-only.", summary.Message);
        Assert.DoesNotContain("acme-same", summary.Message);
        var denied = Assert.Single(findings, f => f.Id == DependencyReviewSkill.DeniedLicenceId);
        Assert.Contains("acme-swap", denied.Message);
        Assert.NotNull(denied.Line);
    }

    [Theory]
    [InlineData(null, "MIT", true)]     // a licence given where none was
    [InlineData("MIT", null, true)]     // the licence dropped
    [InlineData("MIT", "mit", true)]    // the text differs, so it is listed; the check reads both as MIT
    [InlineData("MIT", "MIT", false)]   // near miss: nothing changed
    public void LicenceChange_IsFoundByTheLicenceText(string? before, string? after, bool listed)
    {
        var a = new DependencyReviewSkill.PackageState("acme", new SortedSet<string>(["1.0.0"]), before, null);
        var b = new DependencyReviewSkill.PackageState("acme", new SortedSet<string>(["1.0.0"]), after, null);
        var changes = DependencyReviewSkill.Compare(new Dictionary<string, DependencyReviewSkill.PackageState> { ["acme"] = a }, new Dictionary<string, DependencyReviewSkill.PackageState> { ["acme"] = b });
        Assert.Equal(listed, changes.Count == 1);
        if (listed)
            Assert.Equal("LicenceChanged", changes[0].Kind.ToString());
    }

    [Fact]
    public void VersionAndLicenceBothChanged_IsAVersionChange()
    {
        var a = new DependencyReviewSkill.PackageState("acme", new SortedSet<string>(["1.0.0"]), "MIT", null);
        var b = new DependencyReviewSkill.PackageState("acme", new SortedSet<string>(["1.1.0"]), "GPL-3.0-only", null);
        var change = Assert.Single(DependencyReviewSkill.Compare(new Dictionary<string, DependencyReviewSkill.PackageState> { ["acme"] = a }, new Dictionary<string, DependencyReviewSkill.PackageState> { ["acme"] = b }));
        Assert.Equal("Upgraded", change.Kind.ToString());
    }

    /// <summary>A base reader that refuses every path, as <see cref="TemplatePaths.Check"/> refuses an unsafe one.</summary>
    private sealed class RefusingBaseReader : IBaseCommitReader
    {
        public BaseFileResult Read(string path) => new(BaseFileStatus.Refused, RefusalReason: "it is under .github/workflows/");
    }

    [Fact]
    public void RefusedBasePath_SaysThePathWasRefused_NotThatTheBaseCommitIsMissing()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-denied", "1.0.0", "MIT")));
        var context = Context(Policy(On + "  deniedPackages: [acme-denied]\n"), repo, "package-lock.json");

        var findings = new DependencyReviewSkill(_ => new RefusingBaseReader()).Evaluate(context);

        Assert.Single(findings, f => f.Id == DependencyReviewSkill.DeniedPackageId);
        var note = Assert.Single(context.Limits.Snapshot());
        Assert.Contains("does not read a file at this path from git (it is under .github/workflows/)", note.Detail);
        Assert.DoesNotContain("base commit is not in the checkout", note.Detail);
        Assert.DoesNotContain("fetch-depth", note.Detail);
    }

    [Fact]
    public void GitBaseCommitReader_RefusesAnUnsafePath_BeforeGitRuns()
    {
        var reader = new GitBaseCommitReader(Repo(), new string('a', 40), DependencyReviewSkill.MaxLockfileBytes);
        var refused = reader.Read(".github/workflows/package-lock.json");
        Assert.Equal(BaseFileStatus.Refused, refused.Status);
        Assert.False(string.IsNullOrEmpty(refused.RefusalReason));
        Assert.NotEqual(BaseFileStatus.Refused, reader.Read("web/package-lock.json").Status); // near miss: a safe path goes to git
    }

    [Theory]
    [InlineData("acme_http-2.0.0-py3-none-any.whl")]
    [InlineData("acme_http-2.0.0-py3-none-any.whl ; python_version >= \"3.9\"")]
    [InlineData("acme-json-1.0.tar.gz")]
    [InlineData("ACME_HTTP-2.0.0-PY3-NONE-ANY.WHL")]
    [InlineData("C:\\wheels\\acme_http-2.0.0-py3-none-any.whl")]
    [InlineData("C:/wheels/acme_http.whl")]
    [InlineData("D:acme_http.whl")]
    [InlineData("wheels/acme_http-2.0.0-py3-none-any.whl")]
    [InlineData("vendor\\acme-json")]
    [InlineData("acme_http-1.0-py3-none-any.whl[extra]")]                 // pip removes a trailing [extras] before it looks at the ending
    [InlineData("acme-json-1.0.tar.gz[socks,tls] ; python_version >= \"3.9\"")]
    [InlineData("acme_http-1.0-py3-none-any.whl[socks, http2]")]             // a space inside the brackets does not end the first word
    [InlineData("acme_http-1.0-py3-none-any.whl[socks, http2] ; python_version >= \"3.9\"")]
    [InlineData("acme_http-1.0-py3-none-any.whl ; python_version == \"3.9\"")]  // a "=" in the marker is not a version specifier
    [InlineData("wheels/acme_http.whl ==1.0")]                               // a path stays a file, whatever follows it
    public void Requirements_AFileOrWindowsPath_IsNotAPackage(string line)
    {
        var read = DependencyLockfiles.Read(LockfileKind.PipRequirements, line + "\nacme-kept==1.0\n");
        Assert.Equal(["acme-kept"], read.Packages.Select(p => p.Name));
    }

    [Theory]
    [InlineData("acme.whl-tools==1.0", "acme.whl-tools")]               // the ending is inside the name, not at its end
    [InlineData("acme-zip==1.0", "acme-zip")]                           // a word, not an archive ending
    [InlineData("acme-wheel>=2.0 ; sys_platform == \"win32\"", "acme-wheel")]
    [InlineData("acme-http==1.0 ; platform_release == \"5/x\"", "acme-http")] // a slash in a marker, after the first word
    [InlineData("c-acme==1.0", "c-acme")]                              // a one-letter start without a colon
    [InlineData("acme-http[whl]==1.0", "acme-http")]                     // the extras are not at the end of the first word
    [InlineData("acme.whl-tools[extra]==1.0", "acme.whl-tools")]         // without its extras, the name still does not end in .whl
    public void Requirements_NearMissesOfAFile_AreStillPackages(string line, string name)
    {
        Assert.Equal([name], DependencyLockfiles.Read(LockfileKind.PipRequirements, line + "\n").Packages.Select(p => p.Name));
    }

    // pip reads these as the registry package acme.zip or acme.tar, so they are packages, not files.
    [Theory]
    [InlineData("acme.zip ==1.0", "acme.zip", "1.0")]
    [InlineData("acme.zip==1.0", "acme.zip", "1.0")]
    [InlineData("acme.tar >=2", "acme.tar", ">=2")]
    [InlineData("acme.zip\t~=1.0", "acme.zip", "~=1.0")]
    [InlineData("acme.zip [extra]==1.0", "acme.zip", "1.0")]
    [InlineData("acme.whl != 1.0 ; python_version >= \"3.9\"", "acme.whl", "!=1.0")]
    public void Requirements_AnArchiveEndingFollowedByAVersionSpecifier_IsAPackage(string line, string name, string version)
    {
        var package = Assert.Single(DependencyLockfiles.Read(LockfileKind.PipRequirements, line + "\n").Packages);
        Assert.Equal(name, package.Name);
        Assert.Equal(version, package.Version);
    }

    [Theory]
    [InlineData("{ registry = \"https://repo.example.invalid/editable/simple\" }", true)]
    [InlineData("{ registry = \"https://repo.example.invalid/simple?virtual=1\" }", true)]
    [InlineData("{ git = \"https://example.invalid/acme.git?rev=editable = x\" }", true)]
    [InlineData("{ url = 'https://example.invalid/virtual = 1/acme.whl' }", true)]
    [InlineData("{ git = \"https://example.invalid/acme.git\", subdirectory = { editable = \".\" } }", true)]
    [InlineData("{ editable-path = \".\" }", true)]
    [InlineData("{ editable = \".\" }", false)]
    [InlineData("{ virtual = \".\" }", false)]
    [InlineData("{ \"editable\" = \".\" }", false)]
    [InlineData("{ registry = \"https://example.invalid/simple\", virtual = \".\" }", false)]
    public void Uv_EditableAndVirtual_AreMatchedOnTheKeyOfTheSourceTable(string source, bool isPackage)
    {
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, $"version = 1\n\n[[package]]\nname = \"acme-http\"\nversion = \"1.0.0\"\nsource = {source}\n");
        Assert.True(read.Ok);
        Assert.Equal(isPackage, read.Packages.Count == 1);
    }

    [Fact]
    public void Uv_InlineTableKeys_StepOverValues()
    {
        Assert.Equal(["registry"], DependencyLockfiles.InlineTableKeys("{ registry = \"https://x.invalid/a,editable=b\" }"));
        Assert.Equal(["git", "sub"], DependencyLockfiles.InlineTableKeys("{ git = \"x\", sub = { editable = \".\", virtual = [1, 2] } }"));
        Assert.Empty(DependencyLockfiles.InlineTableKeys("\"editable = 1\""));
        Assert.Equal(["registry"], DependencyLockfiles.InlineTableKeys("{ registry = \"x\" } # , editable = 1"));
        Assert.Equal(["a", "c"], DependencyLockfiles.InlineTableKeys("{ a = [1, { b = 2 }], c = 'x, y' }"));
        Assert.Equal(["acme.editable"], DependencyLockfiles.InlineTableKeys("{ acme . 'editable' = 1 }"));
        Assert.Equal(["a"], DependencyLockfiles.InlineTableKeys("{ a = \"x\\\", editable = 1\" }"));  // an escaped quote does not end the value
        Assert.Empty(DependencyLockfiles.InlineTableKeys("{ \"editable = 1 }"));                   // a quoted key that is not closed
        Assert.Empty(DependencyLockfiles.InlineTableKeys("{ editable }"));                          // a key with no "="
    }

    [Theory]
    [InlineData("\"license\": \"UNLICENSED\"", "UNLICENSED")]
    [InlineData("\"licenses\": [{ \"type\": \"MIT\" }]", "MIT")]
    [InlineData("\"licenses\": [{ \"type\": \"MIT\" }, { \"type\": \"GPL-3.0-only\" }]", "(MIT) AND (GPL-3.0-only)")]
    [InlineData("\"licenses\": [\"MIT\", \"MIT\"]", "MIT")]
    [InlineData("\"licenses\": { \"type\": \"ISC\" }", "ISC")]
    [InlineData("\"license\": [\"Apache-2.0\", { \"type\": \"MIT OR ISC\" }]", "(Apache-2.0) AND (MIT OR ISC)")]
    [InlineData("\"license\": \"MIT\", \"licenses\": [{ \"type\": \"GPL-3.0-only\" }]", "MIT")]
    [InlineData("\"licenses\": [{ \"url\": \"https://example.invalid\" }, 3]", null)]
    [InlineData("\"licenses\": []", null)]
    [InlineData("\"license\": \"  \", \"licenses\": [\"GPL-3.0-only\"]", "GPL-3.0-only")]               // a blank license falls back to licenses
    [InlineData("\"license\": { \"type\": \" \" }, \"licenses\": [\"GPL-3.0-only\"]", "GPL-3.0-only")]
    [InlineData("\"license\": \" MIT \"", "MIT")]                                                       // trimmed
    [InlineData("\"license\": \"\\t\"", null)]
    public void Npm_LicenceIsReadFromLicenseOrTheOldLicensesArray(string property, string? expected)
    {
        var read = DependencyLockfiles.Read(LockfileKind.NpmPackageLock, NpmEntry(property));
        Assert.True(read.Ok);
        Assert.Equal(expected, Assert.Single(read.Packages).Licence);
    }

    private static string NpmEntry(string property, string name = "acme-x") =>
        "{\n  \"lockfileVersion\": 3,\n  \"packages\": {\n    \"node_modules/" + name + "\": { \"version\": \"1.0.0\", " + property + " }\n  }\n}\n";

    [Theory]
    [InlineData("\"licenses\": [\"GPL-3.0-only\", \"SEE LICENSE IN LICENSE.md\"]", new[] { "GPL-3.0-only", "SEE LICENSE IN LICENSE.md" })]
    [InlineData("\"licenses\": [{ \"type\": \"MIT\" }, \" \", { \"type\": \" ISC \" }]", new[] { "MIT", "ISC" })]
    [InlineData("\"license\": \"MIT AND UNLICENSED\"", new[] { "MIT AND UNLICENSED" })]                 // one expression stays one item
    [InlineData("\"license\": \" \"", new string[0])]
    public void Npm_EachItemOfALicenceList_IsKeptApart(string property, string[] expected)
    {
        Assert.Equal(expected, Assert.Single(DependencyLockfiles.Read(LockfileKind.NpmPackageLock, NpmEntry(property)).Packages).Licences);
    }

    // A denied licence in npm's old list is reported whatever stands beside it: an item that cannot be read, UNLICENSED, or an allowed licence,
    // under a deny-only, an allow-only and a combined policy.
    [Theory]
    [InlineData("SEE LICENSE IN LICENSE.md", "  deniedLicences: [GPL-3.0-only]\n", "DependencyReview-DeniedLicence")]
    [InlineData("UNLICENSED", "  deniedLicences: [GPL-3.0-only]\n", "DependencyReview-DeniedLicence")]
    [InlineData("MIT", "  deniedLicences: [GPL-3.0-only]\n", "DependencyReview-DeniedLicence")]
    [InlineData("SEE LICENSE IN LICENSE.md", "  allowedLicences: [MIT]\n", "DependencyReview-LicenceNotAllowed")]
    [InlineData("UNLICENSED", "  allowedLicences: [MIT]\n", "DependencyReview-LicenceNotAllowed")]
    [InlineData("MIT", "  allowedLicences: [MIT]\n", "DependencyReview-LicenceNotAllowed")]
    [InlineData("SEE LICENSE IN LICENSE.md", "  allowedLicences: [MIT]\n  deniedLicences: [GPL-3.0-only]\n", "DependencyReview-DeniedLicence")]
    [InlineData("UNLICENSED", "  allowedLicences: [MIT, UNLICENSED]\n  deniedLicences: [GPL-3.0-only]\n", "DependencyReview-DeniedLicence")]
    [InlineData("MIT", "  allowedLicences: [MIT]\n  deniedLicences: [GPL-3.0-only]\n", "DependencyReview-DeniedLicence")]
    public void Npm_DeniedItemOfALicenceList_IsNotHiddenByItsNeighbour(string neighbour, string lists, string expectedId)
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmEntry($"\"licenses\": [\"{neighbour}\", \"GPL-3.0-only\"]", "acme-old"));
        var findings = Skill().Evaluate(Context(Policy(On + lists), repo, "package-lock.json"));
        var finding = Assert.Single(findings, f => f.Id == expectedId);
        Assert.Contains("acme-old", finding.Message);
        Assert.Contains("'GPL-3.0-only'", finding.Message);
    }

    [Theory]
    [InlineData("  deniedLicences: [GPL-3.0-only]\n", null)]                                     // near miss: no denied item, nothing to report
    [InlineData("  allowedLicences: [MIT]\n", "DependencyReview-UnknownLicence")]
    public void Npm_LicenceListOfAnUnreadableItemAndAnAllowedOne_IsNotDenied(string lists, string? expectedId)
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmEntry("\"licenses\": [\"MIT\", \"SEE LICENSE IN LICENSE.md\"]", "acme-old"));
        var findings = Skill().Evaluate(Context(Policy(On + lists), repo, "package-lock.json"));
        Assert.DoesNotContain(findings, f => f.Id is DependencyReviewSkill.DeniedLicenceId or DependencyReviewSkill.LicenceNotAllowedId);
        if (expectedId == null)
            Assert.DoesNotContain(findings, f => f.Id == DependencyReviewSkill.UnknownLicenceId);
        else
            Assert.Single(findings, f => f.Id == expectedId);
    }

    [Fact]
    public void Npm_UnlicensedInsideOneLicenseExpression_StaysUnreadable()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmEntry("\"license\": \"GPL-3.0-only AND UNLICENSED\"", "acme-old"));
        var findings = Skill().Evaluate(Context(Policy(On + "  allowedLicences: [MIT]\n  deniedLicences: [GPL-3.0-only]\n"), repo, "package-lock.json"));
        Assert.DoesNotContain(findings, f => f.Id == DependencyReviewSkill.DeniedLicenceId);
        Assert.Contains("acme-old", Assert.Single(findings, f => f.Id == DependencyReviewSkill.UnknownLicenceId).Message);
    }

    [Fact]
    public void Npm_OldLicensesArray_WithADeniedLicence_IsReported()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", "{\n  \"lockfileVersion\": 3,\n  \"packages\": {\n    \"node_modules/acme-old\": { \"version\": \"1.0.0\", \"licenses\": [{ \"type\": \"MIT\" }, { \"type\": \"GPL-3.0-only\" }] }\n  }\n}\n");
        var findings = Skill().Evaluate(Context(Policy(On + "  deniedLicences: [GPL-3.0-only]\n"), repo, "package-lock.json"));
        Assert.Contains("acme-old", Assert.Single(findings, f => f.Id == DependencyReviewSkill.DeniedLicenceId).Message);
    }

    [Theory]
    [InlineData(new string[0], new string[0], LicenceVerdict.Allowed)]                    // no lists: nothing is checked
    [InlineData(new string[0], new[] { "GPL-3.0-only" }, LicenceVerdict.NotAllowed)]       // any list: it grants no licence
    [InlineData(new[] { "MIT" }, new string[0], LicenceVerdict.NotAllowed)]
    [InlineData(new[] { "MIT", "unlicensed" }, new string[0], LicenceVerdict.Allowed)]     // allowed by name, letter case ignored
    [InlineData(new[] { "UNLICENSED" }, new[] { "UNLICENSED" }, LicenceVerdict.Denied)]
    public void Unlicensed_IsNotAllowed_UnlessTheAllowedListNamesIt(string[] allowed, string[] denied, LicenceVerdict expected)
    {
        Assert.Equal(expected, new LicencePolicy(allowed, denied).Check("UNLICENSED"));
    }

    [Theory]
    [InlineData("Unlicense", LicenceVerdict.Allowed)]          // near miss: the SPDX public-domain licence
    [InlineData("UNLICENCED", LicenceVerdict.Allowed)]         // near miss: not npm's word, read as an identifier
    [InlineData("MIT OR UNLICENSED", LicenceVerdict.Unreadable)]
    [InlineData(" unlicensed ", LicenceVerdict.NotAllowed)]
    public void Unlicensed_NearMisses(string licence, LicenceVerdict expected)
    {
        Assert.Equal(expected, new LicencePolicy([], ["GPL-3.0-only"]).Check(licence));
    }

    [Fact]
    public void Unlicensed_Finding_SaysWhatItMeans()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-private", "1.0.0", "UNLICENSED"), ("acme-ok", "1.0.0", "MIT")));
        var findings = Skill().Evaluate(Context(Policy(On + "  allowedLicences: [MIT]\n"), repo, "package-lock.json"));
        var finding = Assert.Single(findings, f => f.Id == DependencyReviewSkill.LicenceNotAllowedId);
        Assert.Contains("acme-private", finding.Message);
        Assert.Contains("grants no licence to use it", finding.Message);
        Assert.Contains("add UNLICENSED to dependencyReview.allowedLicences together with every other licence you approve", finding.Suggestion);
        Assert.Contains("such as MIT, not allowed", finding.Suggestion);
        Assert.Contains("policy suppression with rule DependencyReview", finding.Suggestion);
        Assert.Contains("every dependency review finding in the lockfile", finding.Suggestion);
    }

    // The wording of each message feeds the finding fingerprints, so these tests pin it in full.
    [Fact]
    public void FindingMessages_ArePinnedWordForWord()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-bsd", "1.0.0", "BSD-3-Clause"), ("acme-denied", "1.0.0", "MIT"), ("acme-gpl", "2.0.0", "GPL-3.0-only"),
            ("acme-none", "1.0.0", null), ("acme-private", "1.0.0", "UNLICENSED")));
        var baseFiles = new Dictionary<string, string> { ["package-lock.json"] = NpmLock(("acme-gpl", "1.0.0", "GPL-3.0-only"), ("acme-gone", "1.0.0", "MIT")) };
        var context = Context(Policy(On + "  deniedPackages: [acme-denied]\n  deniedLicences: [GPL-3.0-only]\n  allowedLicences: [MIT]\n"), repo, "package-lock.json");

        var findings = Skill(baseFiles).Evaluate(context);

        Assert.Equal(
        [
            (DependencyReviewSkill.ChangesId, "Dependency changes in the npm lockfile 'package-lock.json': 4 added, 1 removed, 1 upgraded. Added: acme-bsd 1.0.0, acme-denied 1.0.0, acme-none 1.0.0, acme-private 1.0.0. Removed: acme-gone 1.0.0. Upgraded: acme-gpl 1.0.0 to 2.0.0."),
            (DependencyReviewSkill.UnknownLicenceId, "The npm lockfile 'package-lock.json' does not give a licence that can be read for 1 added or changed package(s), so they could not be checked against the allowed licence list: acme-none."),
            (DependencyReviewSkill.LicenceNotAllowedId, "The package 'acme-bsd' (1.0.0) has the licence 'BSD-3-Clause', which is not on the allowed licence list of the policy (dependencyReview.allowedLicences)."),
            (DependencyReviewSkill.DeniedPackageId, "The package 'acme-denied' (1.0.0) is on the denied package list of the policy (dependencyReview.deniedPackages)."),
            (DependencyReviewSkill.LicenceNotAllowedId, "The package 'acme-private' (1.0.0) gives 'UNLICENSED', npm's word for a package whose owner grants no licence to use it, so it is not allowed unless the allowed licence list of the policy (dependencyReview.allowedLicences) names UNLICENSED."),
            (DependencyReviewSkill.DeniedLicenceId, "The package 'acme-gpl' (2.0.0) has the licence 'GPL-3.0-only', which the policy denies (dependencyReview.deniedLicences)."),
        ], findings.Select(f => (f.Id, f.Message)));
        Assert.All(findings, f => Assert.Equal("package-lock.json", f.File));
        Assert.True(context.Limits.IsEmpty);
    }

    [Fact]
    public void BaseTooLarge_AndBaseNotWellFormed_GiveTheirNotes_AndEveryPackageIsChecked()
    {
        var repo = Repo();
        Write(repo, "package-lock.json", NpmLock(("acme-denied", "1.0.0", "MIT")));
        var policy = Policy(On + "  deniedPackages: [acme-denied]\n");

        var tooLarge = Context(policy, repo, "package-lock.json");
        Assert.Single(Skill(missing: BaseFileStatus.TooLarge).Evaluate(tooLarge), f => f.Id == DependencyReviewSkill.DeniedPackageId);
        Assert.Equal(["The base version of 'package-lock.json' is over the 20 MiB size cap, so the changes could not be listed; every package in the pull request's version was checked against the lists."],
            tooLarge.Limits.Snapshot().Select(n => n.Detail));

        var broken = Context(policy, repo, "package-lock.json");
        var findings = Skill(new Dictionary<string, string> { ["package-lock.json"] = "{" }).Evaluate(broken);
        Assert.Equal([DependencyReviewSkill.DeniedPackageId], findings.Select(f => f.Id));
        Assert.Equal(
        [
            "The base version of the npm lockfile 'package-lock.json' could not be read (it is not well-formed JSON).",
            "The changes in 'package-lock.json' could not be listed; every package in the pull request's version was checked against the lists.",
        ], broken.Limits.Snapshot().Select(n => n.Detail));
    }

    [Fact]
    public void DeletedLockfile_WithoutAReadableBase_GivesOnlyTheNote()
    {
        var repo = Repo();
        var context = Context(Policy(On), repo, "package-lock.json");
        Assert.Empty(Skill(missing: BaseFileStatus.BaseUnavailable).Evaluate(context));
        Assert.Contains("base commit is not in the checkout", Assert.Single(context.Limits.Snapshot()).Detail);
    }

    [Theory]
    [InlineData("[[package]]\nversion = \"1.0.0\"\n", "the package table on line 1 has no name that can be read")]
    [InlineData("[[package]]\nname = \"acme-a\"\n\n[[package]]\nversion = \"1.0.0\"\n[package.dependencies]\n", "the package table on line 4 has no name that can be read")]
    [InlineData("[[package]]\nna\\me = \"acme-a\"\n", "line 2 has an escaped key, which is not read")]
    [InlineData("[[package]]\nname = \"acme\\-a\"\n", "line 2 has an escaped name, which is not read")]
    [InlineData("[[package]]\nname = \"acme-a\"\nversion = \"1.0\\0\"\n", "line 3 has an escaped version, which is not read")]
    public void Toml_TablesThatCannotBeRead_FailTheRead(string text, string problem)
    {
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, text);
        Assert.False(read.Ok);
        Assert.Equal(problem, read.Problem);
    }

    [Fact]
    public void TomlAndRequirements_StopAtThePackageCap_AndSaySo()
    {
        var count = DependencyLockfiles.MaxPackagesPerLockfile + 1;
        var toml = new System.Text.StringBuilder();
        var requirements = new System.Text.StringBuilder();
        for (var i = 0; i < count; i++)
        {
            toml.Append("[[package]]\nname = \"acme-p").Append(i).Append("\"\nversion = \"1.0.0\"\n");
            requirements.Append("acme-p").Append(i).Append("==1.0.0\n");
        }
        foreach (var read in new[] { DependencyLockfiles.Read(LockfileKind.UvLock, toml.ToString()), DependencyLockfiles.Read(LockfileKind.PipRequirements, requirements.ToString()) })
        {
            Assert.True(read.Ok);
            Assert.True(read.Truncated);
            Assert.Equal(DependencyLockfiles.MaxPackagesPerLockfile, read.Packages.Count);
        }
    }

    [Fact]
    public void Requirements_PackageFields_ArePinned()
    {
        var read = DependencyLockfiles.Read(LockfileKind.PipRequirements,
            "# header\nAcme_HTTP[socks] == 1.2.3 ; python_version > \"3.8\" --hash=sha256:abc\nacme-json>=2.0 # comment\nacme-plain\nacme-url @ https://example.invalid/a.whl\n-r other.txt\n");
        Assert.Equal([("Acme_HTTP", "1.2.3", 2), ("acme-json", ">=2.0", 3), ("acme-plain", "unpinned", 4)], read.Packages.Select(p => (p.Name, p.Version, p.Line ?? 0)));
    }

    [Fact]
    public void NpmAndNuGet_PackageFields_ArePinned()
    {
        var npm = DependencyLockfiles.Read(LockfileKind.NpmPackageLock,
            "{\n  \"lockfileVersion\": 3,\n  \"packages\": {\n    \"\": { \"name\": \"acme-orders-web\" },\n    \"node_modules/acme-a\": {\n      \"license\": \"MIT\"\n    },\n    \"node_modules/acme-b\": {\n      \"version\": \"2.0.0\"\n    }\n  }\n}\n");
        Assert.Equal([("acme-a", "unknown", "MIT", 5), ("acme-b", "2.0.0", null, 8)], npm.Packages.Select(p => (p.Name, p.Version, p.Licence, p.Line ?? 0)));
        var nuget = DependencyLockfiles.Read(LockfileKind.NuGetPackagesLock,
            "{\n  \"version\": 1,\n  \"dependencies\": {\n    \"net8.0\": {\n      \"Acme.Http\": {\n        \"resolved\": \"1.0.0\"\n      },\n      \"Acme.Json\": {\n        \"type\": \"Transitive\"\n      }\n    },\n    \"net9.0\": []\n  }\n}\n");
        Assert.Equal([("Acme.Http", "1.0.0", 5), ("Acme.Json", "unknown", 8)], nuget.Packages.Select(p => (p.Name, p.Version, p.Line ?? 0)));
    }

    // A line longer than MaxLineLength is skipped and counted, but it still opens or closes a multi-line string or array, so the lines after it
    // are read as what they are.
    private static readonly string OverlongText = new('x', DependencyLockfiles.MaxLineLength + 1);

    [Fact]
    public void Toml_AnOverlongLineThatClosesAMultiLineString_EndsTheString()
    {
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\ndescription = \"\"\"\n" + OverlongText + "\"\"\"\n\n[[package]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        Assert.True(read.Ok);
        Assert.Equal(["acme-denied", "acme-json"], read.Packages.Select(p => p.Name));
        Assert.Equal(1, read.LongLinesSkipped);
    }

    [Fact]
    public void Toml_AnOverlongLineThatOpensAMultiLineString_KeepsTheTextInsideItOut()
    {
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\ndescription = \"\"\"" + OverlongText + "\n[[package]]\nname = \"acme-ghost\"\nversion = \"9.9.9\"\n\"\"\"\n\n[[package]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        Assert.True(read.Ok);
        Assert.Equal(["acme-denied", "acme-json"], read.Packages.Select(p => p.Name));
        Assert.Equal(1, read.LongLinesSkipped);
    }

    [Fact]
    public void Toml_AnOverlongLineThatClosesAMultiLineArray_EndsTheArray()
    {
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\nfiles = [\n    {file = \"" + OverlongText + "\"}, ]\n\n[[package]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        Assert.True(read.Ok);
        Assert.Equal(["acme-denied", "acme-json"], read.Packages.Select(p => p.Name));
        Assert.Equal(1, read.LongLinesSkipped);
    }

    [Fact]
    public void Toml_AnOverlongLineThatOpensAMultiLineArray_KeepsItsItemsFromBeingReadAsHeaders()
    {
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\nfiles = [ \"" + OverlongText + "\",\n    [\"nested\"],\n]\n\n[[package]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        Assert.True(read.Ok);
        Assert.Equal(["acme-denied", "acme-json"], read.Packages.Select(p => p.Name));
        Assert.Equal(1, read.LongLinesSkipped);
    }

    [Fact]
    public void Toml_AnOverlongLineOfUnclosedQuotes_IsScannedInLinearTime()
    {
        var quotes = string.Concat(Enumerable.Repeat("\"\\", 500_000));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\nfiles = [\n" + quotes + " ]\n\n[[package]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        clock.Stop();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
        Assert.True(read.Ok);
        Assert.Equal(["acme-denied", "acme-json"], read.Packages.Select(p => p.Name));
        Assert.Equal(1, read.LongLinesSkipped);
    }

    // Outside a multi-line value, a line that starts with "[" is a table header. Skipping a long one would add the keys of the next table to the
    // table before it, so the read fails, as it does for a short header that is not well-formed.
    [Theory]
    [InlineData("[[package]] # ")]
    [InlineData("[package.dependencies] # ")]
    [InlineData("[not a header ")]
    public void Toml_AnOverlongLineThatStartsATableHeader_FailsTheRead(string start)
    {
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\n" + start + OverlongText + "\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        Assert.False(read.Ok);
        Assert.Equal("line 4 is a table header longer than 4,096 characters, so it cannot be read", read.Problem);
    }

    [Theory]
    [InlineData("description = \"\"\"\n")]
    [InlineData("files = [\n")]
    public void Toml_AnOverlongLineThatStartsWithABracketInsideAMultiLineValue_IsSkippedAndCounted(string opening)
    {
        var closing = opening.StartsWith("files", StringComparison.Ordinal) ? "]\n" : "\"\"\"\n";
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\n" + opening + "[\"" + OverlongText + "\"],\n" + closing + "\n[[package]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        Assert.True(read.Ok);
        Assert.Equal(["acme-denied", "acme-json"], read.Packages.Select(p => p.Name));
        Assert.Equal(1, read.LongLinesSkipped);
    }

    // A """ or ''' string inside a multi-line array is followed, so no line inside it is read as a header or a key, and the array goes on after
    // the line that closes the string.
    [Theory]
    [InlineData("files = [\n    \"\"\"\n[[package]]\nname = \"acme-ghost\"\n] still inside\n\"\"\",\n    [\"nested\"],\n]\n")]
    [InlineData("files = [ '''first\n[[package]]\nname = \"acme-ghost\"\n''' ]\n")]
    [InlineData("files = [\n    \"\"\"escaped \\\"\"\" still inside\n[[package]]\nname = \"acme-ghost\"\nan escaped backslash closes it: \\\\\"\"\",\n    [\"nested\"],\n]\n")]
    [InlineData("files = [ '''it's ] here''',\n    [\"nested\"],\n]\n")]
    [InlineData("files = [ \"\"\"a \"\"\"\" , \"b]\",\n    [\"nested\"],\n]\n")]
    [InlineData("files = [\n    \"\"\"one\"\"\", '''two\n[[package]]\n''', \"\"\"three ] # \"\"\",\n    [\"nested\"],\n]\n")]
    public void Toml_AMultiLineStringInsideAMultiLineArray_IsFollowed(string files)
    {
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\n" + files + "\n[[package]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        Assert.True(read.Ok, read.Problem);
        Assert.Equal(["acme-denied", "acme-json"], read.Packages.Select(p => p.Name));
        Assert.Equal(0, read.LongLinesSkipped);
    }

    // One line that closes one value and opens another is read the same whether it is short or over MaxLineLength (only the count differs):
    // inside an array, the next string is followed; inside an inline table, the rest of the line is read on, so the next key's string is followed.
    [Theory]
    [InlineData("files = [\n    \"\"\"first\n", "\"\"\", \"\"\"second\n[[package]]\nname = \"acme-ghost\"\n\"\"\",\n]\n")]
    [InlineData("notes = { a = \"\"\"first\n", "\"\"\", b = \"\"\"second\n[[package]]\nname = \"acme-ghost\"\n\"\"\" }\n")]
    public void Toml_ALineThatClosesOneValueAndOpensAnother_IsReadTheSameWhenItIsOverlong(string before, string after)
    {
        const string Head = "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\n";
        const string Tail = "\n[[package]]\nname = \"acme-json\"\nversion = \"2.0.0\"\n";
        var shortRead = DependencyLockfiles.Read(LockfileKind.PoetryLock, Head + before + "short" + after + Tail);
        var longRead = DependencyLockfiles.Read(LockfileKind.PoetryLock, Head + before + OverlongText + after + Tail);
        Assert.True(shortRead.Ok, shortRead.Problem);
        Assert.True(longRead.Ok, longRead.Problem);
        Assert.Equal(["acme-denied", "acme-json"], shortRead.Packages.Select(p => p.Name));
        Assert.Equal(shortRead.Packages.Select(p => (p.Name, p.Version, p.Line)), longRead.Packages.Select(p => (p.Name, p.Version, p.Line)));
        Assert.Equal(0, shortRead.LongLinesSkipped);
        Assert.Equal(1, longRead.LongLinesSkipped);
    }

    // A valid one-line value can hold a """ or ''' string with a bracket or a quote in it, also inside an inline table, or a quoted key with
    // an "=" or a bracket in it. Paired one quote at a time, such text looks as if it opens an array, and every package after it would be
    // missed while the read still succeeds. Each is stepped over whole, so the packages after it are read. The last case is an inline table
    // written over several lines, as TOML 1.1 allows: it is one value, so the name inside it is not a key of the package.
    [Theory]
    [InlineData("x = ''''[ '''''\n")]
    [InlineData("x = \"\"\"\"[ \"\"\"\"\"\n")]
    [InlineData("x = '''['''\n")]
    [InlineData("x = { a = '''[''', b = \"\"\"[\"\"\" }\n")]
    [InlineData("2={0='''[\"\"\"\n]'''}\n")]
    [InlineData("x = { a = \"\"\"[\n\"\"\", b = 1 }\n")]
    [InlineData("\"k=[\" = 1\n'k=[' = 2\n")]
    [InlineData("x = [ '''[''', { a = \"]\" } ]\n")]
    [InlineData("x = {\n    name = \"acme-ghost\",\n    a = [\n        1,\n    ],\n}\n")]
    public void Toml_ACraftedOneLineValue_DoesNotHideTheTablesAfterIt(string value)
    {
        foreach (var at in new[] { "", "[[package]]\nname = \"acme-first\"\n" })
        {
            var read = DependencyLockfiles.Read(LockfileKind.UvLock, "version = 1\n" + at + value + "\n[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\n");
            Assert.True(read.Ok, read.Problem);
            Assert.Equal(at.Length == 0 ? ["acme-denied"] : ["acme-first", "acme-denied"], read.Packages.Select(p => p.Name));
        }
    }

    // A quoted key with an "=" inside it is one key, so "name=x" is not the package's name; nor is a name inside an inline table written over
    // several lines, as TOML 1.1 allows. The name after it is read.
    [Theory]
    [InlineData("\"name=x\" = \"acme-ghost\"\n")]
    [InlineData("extra = {\n    name = \"acme-ghost\",\n}\n")]
    public void Toml_ANameInsideAnotherKey_IsNotTheName(string before)
    {
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, "[[package]]\n" + before + "name = \"acme-denied\"\nversion = \"1.0.0\"\n");
        Assert.True(read.Ok, read.Problem);
        Assert.Equal([("acme-denied", "1.0.0")], read.Packages.Select(p => (p.Name, p.Version)));
    }

    // A multi-line string or array still open at the end of the file is not valid TOML, and the tables inside it were never read, so the read
    // fails with the line that opened it, also when that line is overlong. The last case is not valid TOML either: after a string closes at the
    // top of a table, the rest of the line is read on, so the string it opens runs to the end of the file.
    [Theory]
    [InlineData("s=[\"\"\"\n[[package]]\nname = \"acme-denied\"\n", 1)]
    [InlineData("[[package]]\nname = \"acme-a\"\ns = \"\"\"\n[[package]]\nname = \"acme-denied\"\n", 3)]
    [InlineData("[[package]]\nname = \"acme-a\"\ns = [\n[[package]]\n", 3)]
    [InlineData("[[package]]\nname = \"acme-a\"\ns = '''x\n'''' [ '''\n", 3)]
    [InlineData("[[package]]\nname = \"acme-a\"\ndescription = \"\"\"first\n\"\"\" more = \"\"\"\n[[package]]\nname = \"acme-denied\"\n", 3)]
    public void Toml_AValueStillOpenAtTheEndOfTheFile_FailsTheRead(string text, int line)
    {
        var read = DependencyLockfiles.Read(LockfileKind.PoetryLock, text);
        Assert.False(read.Ok);
        Assert.Equal($"line {line} starts a multi-line string or array that is not closed by the end of the file, so the file cannot be read", read.Problem);
        var overlong = DependencyLockfiles.Read(LockfileKind.PoetryLock, "[[package]]\nname = \"acme-a\"\ns = [\"" + OverlongText + "\",\n");
        Assert.Equal("line 3 starts a multi-line string or array that is not closed by the end of the file, so the file cannot be read", overlong.Problem);
    }

    // Packages are read only from [[package]] tables. A package key before the first table header, which TOML reads as the same list, or an
    // escaped key there, which could spell the same word, fails the read instead of being missed. A package key inside another table is not
    // the package list, so it is read on.
    [Theory]
    [InlineData("package = [ { name = \"acme-denied\", version = \"1.0.0\" } ]\n", "line 2 gives packages outside a [[package]] table, which are not read")]
    [InlineData("\"package\" = [\n  { name = \"acme-denied\" },\n]\n", "line 2 gives packages outside a [[package]] table, which are not read")]
    [InlineData("package.name = \"acme-denied\"\n", "line 2 gives packages outside a [[package]] table, which are not read")]
    [InlineData("\"pack\\u0061ge\" = [ { name = \"acme-denied\" } ]\n", "line 2 has an escaped key, which is not read")]
    [InlineData("\"package\".name = \"acme-denied\"\n", "line 2 gives packages outside a [[package]] table, which are not read")]
    public void Toml_PackagesBeforeTheFirstTableHeader_FailTheRead(string text, string problem)
    {
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, "version = 1\n" + text);
        Assert.False(read.Ok);
        Assert.Equal(problem, read.Problem);
    }

    // A package list before the first table header fails the read also on a line over MaxLineLength, which is otherwise skipped and counted,
    // so a long comment after it cannot hide the packages in it.
    [Fact]
    public void Toml_PackagesOnAnOverlongLineBeforeTheFirstTableHeader_FailTheRead()
    {
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, "version = 1\npackage = [{ name = \"acme-denied\", version = \"1\" }] # " + OverlongText + "\n");
        Assert.False(read.Ok);
        Assert.Equal("line 2 gives packages outside a [[package]] table, which are not read", read.Problem);
        var other = DependencyLockfiles.Read(LockfileKind.UvLock, "version = 1\nnote = 1 # " + OverlongText + "\n[[package]]\nname = \"acme-a\"\n");
        Assert.True(other.Ok, other.Problem);
        Assert.Equal(1, other.LongLinesSkipped);
    }

    // A key before the first table header whose first part is not package is read on: a key inside another table, a quoted key whose dot is
    // part of the key, and a longer word.
    [Theory]
    [InlineData("[options]\npackage = 1\n")]
    [InlineData("\"package.note\" = \"metadata\"\n")]
    [InlineData("'package.note'.x = 1\n")]
    [InlineData("packages = 1\n")]
    public void Toml_OtherKeysBeforeTheFirstTableHeader_AreReadOn(string text)
    {
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, "version = 1\n" + text + "[[package]]\nname = \"acme-a\"\n");
        Assert.True(read.Ok, read.Problem);
        Assert.Equal(["acme-a"], read.Packages.Select(p => p.Name));
    }

    // A source inline table written over several lines (TOML 1.1) is read whole once it closes: an editable or virtual key of the table on a
    // later line marks the project itself, but the same word in a nested table, in a string or in a comment does not.
    [Theory]
    [InlineData("source = {\n    editable = \".\",\n}\n", false)]
    [InlineData("source = {\n    # a comment\n    virtual = \".\"\n}\n", false)]
    [InlineData("source = { registry = \"\"\"a\"}\"\"\",\n    editable = \".\" }\n", false)]
    [InlineData("source = {\n    registry = \"https://example.invalid/simple\",\n    extra = { editable = true },\n}\n", true)]
    [InlineData("source = {\n    registry = \"editable\",\n}\n", true)]
    [InlineData("source = {\n    # editable = true\n    registry = \"r\",\n}\n", true)]
    [InlineData("source = {\n    extra = { # }\n        editable = true },\n}\n", true)]
    [InlineData("source = {\n    extra = '''\n} editable = true\n''',\n}\n", true)]
    public void Toml_ASourceTableOverSeveralLines_IsReadWhole(string source, bool isPackage)
    {
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, "version = 1\n[[package]]\nname = \"acme-orders\"\nversion = \"0.1.0\"\n" + source + "\n[[package]]\nname = \"acme-http\"\nversion = \"2.0.0\"\n");
        Assert.True(read.Ok, read.Problem);
        Assert.Equal(isPackage ? ["acme-orders", "acme-http"] : ["acme-http"], read.Packages.Select(p => p.Name));
    }

    // A source table over several lines longer than MaxJoinedLength is not read whole: a line that would pass the cap is left out, so a key
    // on a later line may belong to a nested table whose opening line was left out. The package is then checked like any other, which is the
    // safe side, even when the editable key really is a key of the table.
    [Theory]
    [InlineData("    nested = { pad = \"{pad}\",\n    editable = true },\n}\n")]
    [InlineData("    note = \"{pad}\",\n    editable = true,\n}\n")]
    public void Toml_ASourceTableOverTheJoinCap_IsCheckedAsAPackage(string tail)
    {
        var lines = new System.Text.StringBuilder("source = { registry = \"https://example.invalid/simple\",\n");
        var filler = new string('x', 3000);
        while (lines.Length < DependencyLockfiles.MaxJoinedLength - 4000)
            lines.Append("    p").Append(lines.Length).Append(" = \"").Append(filler).Append("\",\n");
        lines.Append(tail.Replace("{pad}", new string('y', 8000), StringComparison.Ordinal));
        var read = DependencyLockfiles.Read(LockfileKind.UvLock, "version = 1\n[[package]]\nname = \"acme-orders\"\nversion = \"0.1.0\"\n" + lines + "\n[[package]]\nname = \"acme-http\"\nversion = \"2.0.0\"\n");
        Assert.True(read.Ok, read.Problem);
        Assert.Equal(["acme-orders", "acme-http"], read.Packages.Select(p => p.Name));
    }

    // The overlong header reaches the review as a skip note under Analysis limits, with its line and the length limit.
    [Fact]
    public void Toml_AnOverlongTableHeader_IsSaidUnderAnalysisLimits()
    {
        var repo = Repo();
        Write(repo, "poetry.lock", "[[package]]\nname = \"acme-denied\"\nversion = \"1.0.0\"\n[[package]] # " + OverlongText + "\nname = \"acme-json\"\nversion = \"2.0.0\"\n");
        var context = Context(Policy(On), repo, "poetry.lock");
        Skill().Evaluate(context);
        var note = Assert.Single(context.Limits.Snapshot());
        Assert.Equal(AnalysisLimitKinds.Skip, note.Kind);
        Assert.Equal("The pull request's version of the Poetry lockfile 'poetry.lock' could not be read (line 4 is a table header longer than 4,096 characters, so it cannot be read).", note.Detail);
    }

    [Fact]
    public void Requirements_ARequirementTooLongToJoin_IsSkippedAndCounted_WithItsContinuedLines()
    {
        var text = "acme-ok==1.0\nacme-big==1.0 \\\n" + new string('x', DependencyLockfiles.MaxJoinedLength) + " \\\nacme-inside==1.0\nacme-after==2.0\n";
        var read = DependencyLockfiles.Read(LockfileKind.PipRequirements, text);
        Assert.Equal(["acme-ok", "acme-after"], read.Packages.Select(p => p.Name));
        Assert.Equal(1, read.LongLinesSkipped);
    }

    [Theory]
    [InlineData("acme-ok==1.0\nacme-last==2.0 \\")]
    [InlineData("acme-ok==1.0\nacme-last==2.0 \\\n")]
    public void Requirements_ABackslashOnTheLastLine_JoinsNothing(string text)
    {
        var read = DependencyLockfiles.Read(LockfileKind.PipRequirements, text);
        Assert.Equal([("acme-ok", "1.0"), ("acme-last", "2.0")], read.Packages.Select(p => (p.Name, p.Version)));
        Assert.Equal(0, read.LongLinesSkipped);
    }

    [Theory]
    [InlineData(")", LicenceVerdict.Unreadable)]
    [InlineData("()", LicenceVerdict.Unreadable)]
    [InlineData("(MIT))", LicenceVerdict.Unreadable)]
    [InlineData("((MIT))", LicenceVerdict.Allowed)]
    [InlineData("OR MIT", LicenceVerdict.Unreadable)]
    [InlineData("and MIT", LicenceVerdict.Unreadable)]
    [InlineData("WITH LLVM-exception", LicenceVerdict.Unreadable)]
    [InlineData("MIT WITH", LicenceVerdict.Unreadable)]
    [InlineData("MIT WITH (", LicenceVerdict.Unreadable)]
    [InlineData("MIT WITH )", LicenceVerdict.Unreadable)]
    [InlineData("MIT MIT", LicenceVerdict.Unreadable)]
    [InlineData("GPL-3.0-only with Classpath-exception-2.0", LicenceVerdict.Denied)]
    [InlineData("Apache-2.0 WITH LLVM-exception or GPL-3.0-only", LicenceVerdict.Allowed)]
    [InlineData("(MIT OR GPL-3.0-only) AND MPL-2.0", LicenceVerdict.NotAllowed)]
    [InlineData("MIT AND (Apache-2.0 WITH LLVM-exception)", LicenceVerdict.Allowed)]
    public void LicenceTerms_BracketsOperatorsAndExceptions_ArePinned(string licence, LicenceVerdict expected)
    {
        var policy = new LicencePolicy(["MIT", "Apache-2.0"], ["GPL-3.0-only"]);
        Assert.Equal(expected, policy.Check(licence));
    }

    [Fact]
    public void LicenceNesting_UpToTheCap_IsRead()
    {
        var policy = new LicencePolicy([], ["GPL-3.0-only"]);
        Assert.Equal(LicenceVerdict.Denied, policy.Check(new string('(', LicencePolicy.MaxNesting) + "GPL-3.0-only" + new string(')', LicencePolicy.MaxNesting)));
    }

    // A backslash is part of a name from git: src\lib/package-lock.json is read at that path, never as src/lib/package-lock.json.
    [Fact]
    public void ChangedLockfiles_KeepABackslashInThePath()
    {
        var context = new ReviewContext { RepoRoot = "/tmp", ChangedFiles = ["src\\lib/package-lock.json"] };

        var lockfiles = DependencyReviewSkill.ChangedLockfiles(context, new DependencyReviewConfig());

        Assert.Equal(new[] { "src\\lib/package-lock.json" }, lockfiles.Select(l => l.Path));
    }

    // The base reader refuses a path with a backslash (a path-safety check), so the changes of src\lib/package-lock.json cannot be listed. That
    // fails safe: every package in the pull request's version is still checked against the lists, and the note says why.
    [Fact]
    public void ABackslashLockfile_WhoseBaseIsRefused_StillHasEveryPackageChecked()
    {
        if (OperatingSystem.IsWindows())
            return; // On Windows a backslash separates folders; CI runs on Linux.
        var repo = Repo();
        const string path = "src\\lib/package-lock.json";
        Directory.CreateDirectory(Path.Combine(repo, "src\\lib"));
        File.WriteAllText(Path.Combine(repo, path), NpmLock(("acme-denied", "1.0.0", "MIT"), ("acme-ok", "2.0.0", "MIT")));
        var context = Context(Policy(On + "  deniedPackages: [acme-denied]\n"), repo, path);
        var reader = new GitBaseCommitReader(repo, new string('a', 40), DependencyReviewSkill.MaxLockfileBytes);

        Assert.Equal(BaseFileStatus.Refused, reader.Read(path).Status);
        var findings = new DependencyReviewSkill(_ => reader).Evaluate(context);

        var denied = Assert.Single(findings, f => f.Id == DependencyReviewSkill.DeniedPackageId);
        Assert.Equal(path, denied.File);
        Assert.Contains("acme-denied", denied.Message);
        Assert.DoesNotContain(findings, f => f.Id == DependencyReviewSkill.ChangesId);
        var note = Assert.Single(context.Limits.Snapshot());
        Assert.Contains("every package in the pull request's version was checked against the lists", note.Detail);
    }

    // A lockfile in a folder whose name is not valid UTF-8 (the byte 0xFF), as the host keys it. It is still a lockfile, but it is never opened by this
    // text: a different file whose folder name really holds U+FFFD, the replacement character, could be opened in its place.
    [Fact]
    public void ALockfileWhoseNameIsNotValidUtf8_IsNotOpened_AndTheAnalysisLimitSaysWhy()
    {
        var repo = Repo();
        Write(repo, "bad\uFFFD/package-lock.json", NpmLock(("acme-a", "1.0.0", "MIT")));
        var context = Context(Policy(On), repo, "\"bad\\377/package-lock.json\"");

        Assert.Empty(Skill().Evaluate(context));

        var note = Assert.Single(context.Limits.Snapshot());
        Assert.Contains("was not read (its name is not valid UTF-8", note.Detail, StringComparison.Ordinal);
    }
}
