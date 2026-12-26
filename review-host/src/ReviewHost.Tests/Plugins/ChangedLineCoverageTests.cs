using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Plugins;

public class ChangedLineCoverageTests : IDisposable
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
        var path = Path.Combine(Path.GetTempPath(), $"eip-cov-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _paths.Add(path);
        return path;
    }

    private string Repo()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-cov-repo-{Guid.NewGuid():N}");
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

    // A diff that adds lines 1..n of a new file.
    private static string NewFileDiff(string path, int lines) =>
        $"diff --git a/{path} b/{path}\nnew file mode 100644\n--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{lines} @@\n"
        + string.Concat(Enumerable.Range(1, lines).Select(i => $"+line {i}\n"));

    private static ReviewContext Context(string policy, string diff, string repoRoot) => new()
    {
        RepoRoot = repoRoot,
        PolicyPath = policy,
        UnifiedDiff = diff,
        ChangedFiles = diff.Split('\n').Where(l => l.StartsWith("+++ b/")).Select(l => l[6..]).ToList(),
    };

    private const string Enabled = "changedLineCoverage:\n  enabled: true\n";

    private static string Cobertura(string source, string filename, params (int Line, int Hits)[] lines) =>
        "<?xml version=\"1.0\"?>\n<coverage line-rate=\"0.5\">\n  <sources><source>" + source + "</source></sources>\n"
        + "  <packages><package name=\"Acme.Orders\"><classes><class name=\"Cart\" filename=\"" + filename + "\"><lines>\n"
        + string.Concat(lines.Select(l => $"    <line number=\"{l.Line}\" hits=\"{l.Hits}\" branch=\"false\"/>\n"))
        + "  </lines></class></classes></package></packages>\n</coverage>\n";

    private static string Lcov(string file, params (int Line, int Hits)[] lines) =>
        "TN:\nSF:" + file + "\n" + string.Concat(lines.Select(l => $"DA:{l.Line},{l.Hits}\n")) + "end_of_record\n";

    private static List<string> Notes(ReviewContext context) =>
        context.Limits.Snapshot().Where(l => l.Area == ChangedLineCoverageSkill.RuleName).Select(l => l.Detail).ToList();

    [Fact]
    public void Off_ByDefault_And_WithoutTheSection()
    {
        var repo = Repo();
        Write(repo, "coverage/lcov.info", Lcov("src/Orders/Cart.cs", (1, 0)));
        var diff = NewFileDiff("src/Orders/Cart.cs", 3);
        Assert.Empty(new ChangedLineCoveragePlugin().Run(Context(Policy("gate:\n  advisoryOnly: true\n"), diff, repo)));
        Assert.Empty(new ChangedLineCoveragePlugin().Run(Context(Policy("changedLineCoverage:\n  enabled: false\n"), diff, repo)));
        var config = PolicyLoader.LoadChangedLineCoverage(Policy("gate:\n  advisoryOnly: true\n"));
        Assert.False(config.Enabled);
        Assert.Equal(80, config.MinimumPercent);
        Assert.Equal(Severity.Major, config.Severity);
        Assert.Equal(ChangedLineCoverageConfig.DefaultReports, config.Reports);
    }

    [Fact]
    public void BadValues_AreReported_AndTakeTheirDefault()
    {
        var path = Policy("changedLineCoverage:\n  enabled: tru\n  minimumPercent: 120\n  severity: Loud\n  reports: coverage.xml\n");
        Assert.Contains("changedLineCoverage.enabled: 'tru' is not a boolean; using false", PolicyLoader.GetBooleanWarnings(path));
        var config = PolicyLoader.LoadChangedLineCoverage(path);
        Assert.False(config.Enabled);
        Assert.Equal(80, config.MinimumPercent);
        Assert.Equal(Severity.Major, config.Severity);
        Assert.Equal(ChangedLineCoverageConfig.DefaultReports, config.Reports);
        Assert.Equal(3, config.Warnings.Count);
        Assert.Contains(config.Warnings, w => w.Contains("minimumPercent: '120' is not a number from 0 to 100"));
        Assert.Empty(PolicyValidator.Validate(Policy("changedLineCoverage:\n  enabled: true\n  minimumPercent: 75.5\n  severity: Minor\n  reports: [\"out/lcov.info\"]\n  exclude: [\"**/Migrations/**\"]\n")));
    }

    [Fact]
    public void Cobertura_FromAnotherMachine_BelowTheMinimum_GivesAGateFinding_AndTheUncoveredLines()
    {
        var repo = Repo();
        // Line 2 is not in the report (a comment, say), so it is not executable and not counted.
        Write(repo, "src/Orders/Cart.cs", "class Cart {}");
        Write(repo, "coverage/unit/coverage.cobertura.xml",
            Cobertura("/home/runner/work/acme-orders/acme-orders/src", "Orders/Cart.cs", (1, 3), (3, 0), (4, 0), (5, 2), (9, 0)));
        var context = Context(Policy(Enabled + "  severity: Blocker\n"), NewFileDiff("src/Orders/Cart.cs", 5), repo);

        var findings = new ChangedLineCoveragePlugin().Run(context);

        Assert.Equal(2, findings.Count);
        var total = findings[0];
        Assert.Equal(ChangedLineCoverageSkill.BelowMinimumId, total.Id);
        Assert.Equal(Severity.Blocker, total.Severity);
        Assert.Equal("The tests run 50% of the changed executable lines (2 of 4); the minimum is 80%.", total.Message);
        var file = findings[1];
        Assert.Equal(ChangedLineCoverageSkill.UncoveredId, file.Id);
        Assert.Equal(Severity.Info, file.Severity);
        Assert.Equal("src/Orders/Cart.cs", file.File);
        Assert.Equal(3, file.Line);
        Assert.Contains("lines 3-4.", file.Message);
        Assert.Empty(Notes(context));
    }

    [Fact]
    public void Lcov_AtTheMinimum_GivesAnInfoTotal()
    {
        var repo = Repo();
        Write(repo, "coverage/lcov.info", Lcov("./web/src/cart.ts", (1, 1), (2, 1), (3, 1), (4, 0), (5, 1)));
        var findings = new ChangedLineCoveragePlugin().Run(Context(Policy(Enabled), NewFileDiff("web/src/cart.ts", 5), repo));
        Assert.Equal(ChangedLineCoverageSkill.TotalId, findings[0].Id);
        Assert.Equal(Severity.Info, findings[0].Severity);
        Assert.Contains("80% of the changed executable lines (4 of 5)", findings[0].Message);
        Assert.Equal("web/src/cart.ts", findings[1].File);
        Assert.Equal(4, findings[1].Line);
    }

    [Fact]
    public void FullCoverage_GivesOnlyTheTotal_AndTwoReportsAreMerged()
    {
        var repo = Repo();
        Write(repo, "src/lib/money.py", "x = 1");
        Write(repo, "coverage/a/lcov.info", Lcov("/build/acme/src/lib/money.py", (1, 1), (2, 0)));
        Write(repo, "coverage/b/lcov.info", Lcov("C:\\agent\\acme\\src\\lib\\money.py", (2, 4)));
        var findings = new ChangedLineCoveragePlugin().Run(Context(Policy(Enabled), NewFileDiff("src/lib/money.py", 2), repo));
        var only = Assert.Single(findings);
        Assert.Equal(ChangedLineCoverageSkill.TotalId, only.Id);
        Assert.Contains("100%", only.Message);
    }

    [Fact]
    public void NoReport_FailsNothing_AndSaysSoInAnalysisLimits()
    {
        var repo = Repo();
        var context = Context(Policy(Enabled), NewFileDiff("src/Orders/Cart.cs", 3), repo);
        Assert.Empty(new ChangedLineCoveragePlugin().Run(context));
        var note = Assert.Single(Notes(context));
        Assert.StartsWith("No coverage report matches changedLineCoverage.reports", note);
    }

    [Fact]
    public void UnreadableReport_FailsNothing_AndSaysSo()
    {
        var repo = Repo();
        Write(repo, "coverage/lcov.info", "this is not a tracefile\n");
        Write(repo, "coverage/broken.cobertura.xml", "<coverage><class filename=\"x\">");
        var context = Context(Policy(Enabled), NewFileDiff("src/Orders/Cart.cs", 3), repo);
        Assert.Empty(new ChangedLineCoveragePlugin().Run(context));
        var notes = Notes(context);
        Assert.Contains(notes, n => n.Contains("'coverage/lcov.info' could not be understood as Cobertura XML or LCOV"));
        Assert.Contains(notes, n => n.Contains("'coverage/broken.cobertura.xml' could not be understood"));
        Assert.Contains(notes, n => n.StartsWith("No coverage report could be used"));
    }

    [FifoFact]
    public async Task ANamedPipeReport_IsRefusedWithoutWaiting_AndSaysSo()
    {
        var repo = Repo();
        Fifo.Create(Path.Combine(repo, "coverage", "lcov.info"));
        var context = Context(Policy(Enabled), NewFileDiff("src/Orders/Cart.cs", 3), repo);

        var findings = await Fifo.RunQuickly(() => new ChangedLineCoveragePlugin().Run(context));

        Assert.Empty(findings);
        var notes = Notes(context);
        Assert.Contains("The coverage report 'coverage/lcov.info' was not read (it is not a regular file).", notes);
        Assert.Contains(notes, n => n.StartsWith("No coverage report could be used"));
    }

    [FifoFact]
    public async Task ANamedPipeReport_BesideARealReport_DoesNotStopTheRealOne()
    {
        var repo = Repo();
        Write(repo, "src/Orders/Cart.cs", "class Cart {}");
        Fifo.Create(Path.Combine(repo, "coverage", "a", "lcov.info"));
        Write(repo, "coverage/b/lcov.info", Lcov("src/Orders/Cart.cs", (1, 1), (2, 1), (3, 1)));
        var context = Context(Policy(Enabled), NewFileDiff("src/Orders/Cart.cs", 3), repo);

        var findings = await Fifo.RunQuickly(() => new ChangedLineCoveragePlugin().Run(context));

        Assert.NotEmpty(findings);
        Assert.Contains("The coverage report 'coverage/a/lcov.info' was not read (it is not a regular file).", Notes(context));
    }

    [Fact]
    public void AReportThePullRequestChanges_IsNotTrusted()
    {
        var repo = Repo();
        Write(repo, "coverage/lcov.info", Lcov("src/Orders/Cart.cs", (1, 1)));
        var diff = NewFileDiff("src/Orders/Cart.cs", 1) + NewFileDiff("coverage/lcov.info", 1);
        var context = Context(Policy(Enabled), diff, repo);
        Assert.Empty(new ChangedLineCoveragePlugin().Run(context));
        Assert.Contains(Notes(context), n => n.Contains("'coverage/lcov.info' is added or changed by this pull request, so it is not trusted"));
    }

    [Fact]
    public void ASymbolicLinkReport_IsNotRead()
    {
        var repo = Repo();
        var outside = Repo();
        Write(outside, "lcov.info", Lcov("src/Orders/Cart.cs", (1, 1)));
        Directory.CreateDirectory(Path.Combine(repo, "coverage"));
        try
        {
            File.CreateSymbolicLink(Path.Combine(repo, "coverage", "lcov.info"), Path.Combine(outside, "lcov.info"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // The platform cannot make links without rights.
        }
        var context = Context(Policy(Enabled), NewFileDiff("src/Orders/Cart.cs", 1), repo);
        Assert.Empty(new ChangedLineCoveragePlugin().Run(context));
        Assert.Contains(Notes(context), n => n.StartsWith("No coverage report matches"));
    }

    [Fact]
    public void ADocumentType_IsRefused()
    {
        var xml = "<?xml version=\"1.0\"?><!DOCTYPE coverage [<!ENTITY x \"y\">]><coverage><packages/></coverage>";
        Assert.Null(CoverageReportParser.ParseCobertura(xml));
        Assert.NotNull(CoverageReportParser.ParseCobertura("<coverage><packages/></coverage>"));
        Assert.Null(CoverageReportParser.ParseCobertura("<report/>"));
    }

    [Fact]
    public void Parsers_ReadLinesAndKeepTheHigherCount()
    {
        var cobertura = CoverageReportParser.Parse(
            "<coverage><packages><package><classes><class filename=\"a.cs\"><methods><method><lines><line number=\"4\" hits=\"0\"/></lines></method></methods>"
            + "<lines><line number=\"4\" hits=\"2\"/><line number=\"x\" hits=\"1\"/><line number=\"5\" hits=\"-1\"/></lines></class></classes></package></packages></coverage>")!;
        Assert.Equal(CoverageFormat.Cobertura, cobertura.Format);
        Assert.Equal(new Dictionary<int, long> { [4] = 2 }, cobertura.Files["a.cs"]);

        var lcov = CoverageReportParser.Parse("SF:b.js\nDA:1,0\nDA:2,5,abc123\nDA:bad\nend_of_record\nDA:9,1\n", p => p == "b.js")!;
        Assert.Equal(CoverageFormat.Lcov, lcov.Format);
        Assert.Equal(new Dictionary<int, long> { [1] = 0, [2] = 5 }, lcov.Files["b.js"]);
        Assert.Empty(CoverageReportParser.ParseLcov("SF:c.js\nDA:1,1\n", _ => false)!.Files);
    }

    private static CoverageReport ReportOf(params string[] files)
    {
        var report = new CoverageReport(CoverageFormat.Lcov);
        foreach (var file in files)
            report.Files[file] = new Dictionary<int, long> { [1] = 1 };
        return report;
    }

    [Fact]
    public void PathMap_StripsThePrefixOfAnAbsolutePath_ToTheLongestFileInTheCheckout()
    {
        var repo = Repo();
        Write(repo, "src/Orders/Cart.cs", "class Cart {}");
        Write(repo, "legacy/src/Orders/Cart.cs", "class Cart {}");
        var changed = new[] { "src/Orders/Cart.cs" };

        var map = CoveragePathMatcher.Map(repo, [ReportOf("/home/runner/work/acme-orders/acme-orders/legacy/src/Orders/Cart.cs")], changed, out _);
        Assert.Empty(map); // the legacy copy, not the changed file

        map = CoveragePathMatcher.Map(repo, [ReportOf("D:\\a\\acme-orders\\src\\Orders\\Cart.cs")], changed, out _);
        Assert.Equal(["src/Orders/Cart.cs"], map.Keys);
    }

    [Fact]
    public void PathMap_ARelativePath_IsUsedAsItIs_OrMatchesOneChangedFileBySuffix()
    {
        var repo = Repo();
        Write(repo, "Cart.cs", "root copy");
        var changed = new[] { "src/Orders/Cart.cs", "src/Billing/Invoice.cs", "web/Billing/Invoice.cs" };

        // "Orders/Cart.cs" is not a file at the root, so it matches the one changed file that ends with it; the root Cart.cs is not taken.
        Assert.Equal(["src/Orders/Cart.cs"], CoveragePathMatcher.Map(repo, [ReportOf("Orders/Cart.cs")], changed, out _).Keys);
        Assert.Equal(["src/Orders/Cart.cs"], CoveragePathMatcher.Map(repo, [ReportOf("./src/orders/cart.cs")], changed, out _).Keys);
        Assert.Empty(CoveragePathMatcher.Map(repo, [ReportOf("Orders/Cart.cs.bak")], changed, out _));

        var map = CoveragePathMatcher.Map(repo, [ReportOf("Billing/Invoice.cs")], changed, out var ambiguous);
        Assert.Empty(map);
        Assert.Equal(1, ambiguous);
    }

    [Fact]
    public void PathMap_JoinsACoberturaSourceFolder()
    {
        var repo = Repo();
        Write(repo, "src/Orders/Cart.cs", "class Cart {}");
        var report = new CoverageReport(CoverageFormat.Cobertura);
        report.Sources.Add("/build/agent/acme-orders/src");
        report.Files["Orders/Cart.cs"] = new Dictionary<int, long> { [7] = 0 };
        var map = CoveragePathMatcher.Map(repo, [report], ["src/Orders/Cart.cs"], out _);
        Assert.Equal(0, map["src/Orders/Cart.cs"][7]);
    }

    [Fact]
    public void Exclude_LeavesFilesOut_AndUnlistedFilesAreNoted()
    {
        var repo = Repo();
        Write(repo, "coverage/lcov.info", Lcov("src/Data/Migrations/001.cs", (1, 0)) + Lcov("src/Orders/Cart.cs", (1, 1)));
        var diff = NewFileDiff("src/Data/Migrations/001.cs", 1) + NewFileDiff("src/Orders/Cart.cs", 1) + NewFileDiff("docs/notes.md", 2);
        var context = Context(Policy(Enabled + "  exclude: [\"**/Migrations/**\"]\n"), diff, repo);
        var only = Assert.Single(new ChangedLineCoveragePlugin().Run(context));
        Assert.Contains("100% of the changed executable lines (1 of 1)", only.Message);
        Assert.Contains(Notes(context), n => n.StartsWith("1 changed file(s) are not in any coverage report"));
    }

    [Fact]
    public void NoExecutableChangedLine_GivesNothing()
    {
        var repo = Repo();
        Write(repo, "coverage/lcov.info", Lcov("src/Orders/Cart.cs", (40, 0)));
        Assert.Empty(new ChangedLineCoveragePlugin().Run(Context(Policy(Enabled), NewFileDiff("src/Orders/Cart.cs", 3), repo)));
    }

    [Fact]
    public void NoDiff_IsNoted()
    {
        var context = new ReviewContext { RepoRoot = Repo(), PolicyPath = Policy(Enabled), ChangedFiles = ["src/a.cs"] };
        Assert.Empty(new ChangedLineCoveragePlugin().Run(context));
        Assert.Contains(Notes(context), n => n.StartsWith("There is no diff"));
    }

    [Fact]
    public void FileFindings_AreCapped_WithOneLimitsEntry()
    {
        var files = Enumerable.Range(1, ChangedLineCoverageSkill.MaxFindings + 3)
            .Select(i => new ChangedLineCoverageSkill.FileCoverage($"src/f{i:000}.cs", 2, [1])).ToList();
        var limits = new AnalysisLimits();
        var findings = ChangedLineCoverageSkill.ToFindings(files, new ChangedLineCoverageConfig(), limits);
        Assert.Equal(ChangedLineCoverageSkill.MaxFindings + 1, findings.Count);
        var entry = Assert.Single(limits.Snapshot());
        Assert.Equal(3, entry.Count);
    }

    [Fact]
    public void Ranges_AndPercent_ReadPlainly()
    {
        Assert.Equal("3-5, 9, 11-12", ChangedLineCoverageSkill.Ranges([3, 4, 5, 9, 11, 12]));
        var many = Enumerable.Range(0, ChangedLineCoverageSkill.MaxRangesListed + 2).Select(i => i * 2 + 1).ToList();
        Assert.EndsWith("and 2 more range(s)", ChangedLineCoverageSkill.Ranges(many));
        Assert.Equal(79.9, ChangedLineCoverageSkill.Percent(7999, 10000));
        Assert.Equal(66.6, ChangedLineCoverageSkill.Percent(2, 3));
    }

    [Fact]
    public void Finder_StartsAtTheFixedFolders_AndSkipsDependencyFolders()
    {
        var repo = Repo();
        Write(repo, "coverage/unit/lcov.info", "SF:a\nend_of_record\n");
        Write(repo, "node_modules/pkg/coverage/lcov.info", "SF:a\nend_of_record\n");
        Write(repo, "web/coverage/lcov.info", "SF:a\nend_of_record\n");
        Assert.Equal("coverage", CoverageReportFinder.FixedStart("coverage/**/lcov.info"));
        Assert.Equal("", CoverageReportFinder.FixedStart("**/lcov.info"));
        Assert.Equal(["coverage/unit/lcov.info"], CoverageReportFinder.Find(repo, ["coverage/**/lcov.info"], out _));
        Assert.Equal(["coverage/unit/lcov.info", "web/coverage/lcov.info"], CoverageReportFinder.Find(repo, ["**/lcov.info"], out var truncated));
        Assert.False(truncated);
    }

    [Theory]
    [InlineData("<coverage><sources><source>/a/</source><source>/b/</source><source>/c/</source></sources><packages/></coverage>")]
    [InlineData("<coverage>\n  <sources>\n    <source>/a/</source>\n    <source>/b/</source>\n    <source>/c/</source>\n  </sources>\n  <packages/>\n</coverage>")]
    public void Cobertura_reads_every_source_folder_with_or_without_white_space(string xml)
    {
        var report = CoverageReportParser.ParseCobertura(xml);
        Assert.NotNull(report);
        Assert.Equal(["/a/", "/b/", "/c/"], report!.Sources);
    }

    [Fact]
    public void Cobertura_reads_two_sources_then_the_class_lines_after_them()
    {
        const string xml = "<coverage><sources><source>/a/</source><source>/b/</source></sources><packages><package><classes>"
            + "<class filename=\"src/x.cs\"><lines><line number=\"3\" hits=\"1\"/></lines></class></classes></package></packages></coverage>";
        var report = CoverageReportParser.ParseCobertura(xml);
        Assert.NotNull(report);
        Assert.Equal(["/a/", "/b/"], report!.Sources);
    }

    [Theory]
    [InlineData(null, "abc")]
    [InlineData("abc", null)]
    [InlineData("0123456789abcdef0123456789abcdef01234567", "0123456789ABCDEF0123456789ABCDEF01234567")]
    public void Checkout_matching_or_unknown_head_gives_no_note(string? expected, string? actual) =>
        Assert.Null(ChangedLineCoverageSkill.CheckoutMismatchNote(expected, actual));

    [Fact]
    public void Checkout_on_another_commit_gives_a_note_naming_the_head_commit()
    {
        var note = ChangedLineCoverageSkill.CheckoutMismatchNote(
            "0123456789abcdef0123456789abcdef01234567", "fedcba9876543210fedcba9876543210fedcba98");
        Assert.NotNull(note);
        Assert.Contains("head commit", note);
    }

    [Fact]
    public void Lcov_over_long_file_line_ends_the_previous_record()
    {
        var text = "SF:src/a.cs\nDA:1,1\nSF:" + new string('x', CoverageLimits.MaxLcovLineLength + 10) + "\nDA:2,0\nend_of_record\n";
        var report = CoverageReportParser.ParseLcov(text);
        Assert.NotNull(report);
        Assert.Equal([1], report!.Files["src/a.cs"].Keys.Order());
    }

    [Theory]
    [InlineData(161, 250, 64.4, false)]
    [InlineData(160, 250, 64.4, true)]
    [InlineData(40, 50, 80, false)]
    [InlineData(39, 50, 80, true)]
    public void BelowMinimum_UsesExactDecimalArithmetic(int covered, int executable, double minimum, bool below) =>
        Assert.Equal(below, ChangedLineCoverageSkill.IsBelowMinimum(covered, executable, minimum));

    [Fact]
    public void PathMap_PrefersTheRepositoryRelativeNameOverASourceJoinedOne()
    {
        var repo = Repo();
        Write(repo, "src/a.cs", "class A {}");
        Write(repo, "generated/src/a.cs", "class A {}");
        var report = new CoverageReport(CoverageFormat.Cobertura);
        report.Sources.Add("generated");
        report.Files["src/a.cs"] = new Dictionary<int, long> { [3] = 1 };
        var map = CoveragePathMatcher.Map(repo, [report], ["src/a.cs"], out _);
        Assert.Equal(1, map["src/a.cs"][3]);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("3")]
    [InlineData("Major, Minor")]
    public void Severity_IsMatchedByNameOnly(string value)
    {
        var config = PolicyLoader.LoadChangedLineCoverage(Policy($"changedLineCoverage:\n  enabled: true\n  severity: \"{value}\"\n"));
        Assert.Equal(Severity.Major, config.Severity);
        Assert.Contains(config.Warnings, w => w.Contains("changedLineCoverage.severity"));
    }

    [Theory]
    [InlineData("\"b/src/Orders/Caf\\303\\251.cs\"", "src/Orders/Café.cs")]
    [InlineData("\"b/src/Orders/Cart\\tOld.cs\"", "src/Orders/Cart\tOld.cs")]
    [InlineData("b/src/Orders/Cart .cs\t", "src/Orders/Cart .cs")]
    public void AFileGitWritesQuoted_HasItsChangedLinesCounted(string newHeader, string name)
    {
        var repo = Repo();
        Write(repo, "coverage/lcov.info", Lcov(name, (1, 1), (2, 0), (3, 0), (4, 1)));
        var diff = $"diff --git a/x b/x\nnew file mode 100644\n--- /dev/null\n+++ {newHeader}\n@@ -0,0 +1,4 @@\n+a\n+b\n+c\n+d\n";
        var context = new ReviewContext { RepoRoot = repo, PolicyPath = Policy(Enabled), UnifiedDiff = diff, ChangedFiles = [name] };

        var findings = new ChangedLineCoveragePlugin().Run(context);

        Assert.Equal(ChangedLineCoverageSkill.BelowMinimumId, findings[0].Id);
        Assert.Equal("The tests run 50% of the changed executable lines (2 of 4); the minimum is 80%.", findings[0].Message);
        Assert.Equal(ChangedLineCoverageSkill.UncoveredId, findings[1].Id);
        Assert.Equal(name, findings[1].File);
        Assert.Equal(2, findings[1].Line);
        Assert.Empty(Notes(context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANameEndingInASpace_MatchesItsReportEntry(bool cobertura)
    {
        var repo = Repo();
        const string name = "src/Orders/acme.cs ";
        Write(repo, name, "class Acme {}");
        Write(repo, cobertura ? "coverage/unit/coverage.cobertura.xml" : "coverage/lcov.info",
            cobertura ? Cobertura(".", name, (1, 1), (2, 0)) : Lcov(name, (1, 1), (2, 0)));
        var diff = $"diff --git a/{name} b/{name}\nnew file mode 100644\n--- /dev/null\n+++ b/{name}\t\n@@ -0,0 +1,2 @@\n+a\n+b\n";
        var context = new ReviewContext { RepoRoot = repo, PolicyPath = Policy(Enabled), UnifiedDiff = diff, ChangedFiles = [name] };

        var findings = new ChangedLineCoveragePlugin().Run(context);

        Assert.Equal("The tests run 50% of the changed executable lines (1 of 2); the minimum is 80%.", findings[0].Message);
        Assert.Equal(name, findings[1].File);
        Assert.Empty(Notes(context));
    }

    [Fact]
    public void AChangeToABackslashName_DoesNotMakeTheSlashReportUntrusted()
    {
        var context = new ReviewContext { RepoRoot = "/tmp", ChangedFiles = ["coverage\\lcov.info"] };

        var changed = ChangedLineCoverageSkill.ChangedByPullRequest(context);

        Assert.Contains("coverage\\lcov.info", changed);
        Assert.DoesNotContain("coverage/lcov.info", changed);
    }
}
