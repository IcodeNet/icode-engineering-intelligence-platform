using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;
using ReviewHost.Skills.Portability;

namespace ReviewHost.Tests.Plugins;

public class PortabilityTests : IDisposable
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

    private const string On = "portability:\n  platforms: [linux, windows]\n";
    private const string CsTest = "tests/Acme.Orders.Tests/ExportTests.cs";

    private string Policy(string yaml = On)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-port-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _paths.Add(path);
        return path;
    }

    private string Repo()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-port-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _paths.Add(dir);
        return dir;
    }

    /// <summary>A diff that adds <paramref name="lines"/> to a new file at <paramref name="path"/>.</summary>
    private static string NewFile(string path, params string[] lines) =>
        $"diff --git a/{path} b/{path}\nnew file mode 100644\n--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{lines.Length} @@\n"
        + string.Concat(lines.Select(l => "+" + l + "\n"));

    private ReviewContext Context(string diff, string? policy = null, string? repo = null, AnalysisLimits? limits = null) => new()
    {
        RepoRoot = repo ?? Repo(),
        PolicyPath = policy ?? Policy(),
        ChangedFiles = UnifiedDiffLines.ParseAddedLines(diff).Files.ToList(),
        UnifiedDiff = diff,
        Limits = limits ?? new AnalysisLimits(),
    };

    private IReadOnlyList<Finding> Run(string diff, string? policy = null) => new PortabilitySkill().Evaluate(Context(diff, policy));

    private Finding Single(string path, params string[] lines) => Assert.Single(Run(NewFile(path, lines)));

    private void None(string path, params string[] lines) => Assert.Empty(Run(NewFile(path, lines)));

    // A C# test with one body line, between a [Fact] and the method's braces.
    private static string[] CsFact(string body) => ["public class ExportTests", "{", "    [Fact]", "    public void Export()", "    {", "        " + body, "    }", "}"];

    // Policy

    [Fact]
    public void NoSection_GivesNothing() =>
        Assert.Empty(Run(NewFile(CsTest, CsFact("var root = Path.GetPathRoot(dir);")), Policy("gate:\n  failThreshold: Major\n")));

    [Fact]
    public void EmptyPlatforms_IsOff() =>
        Assert.Empty(Run(NewFile(CsTest, CsFact("var root = Path.GetPathRoot(dir);")), Policy("portability:\n  platforms: []\n")));

    [Fact]
    public void OnePlatform_IsOff_WithAWarning()
    {
        var policy = Policy("portability:\n  platforms: [linux]\n");
        Assert.Empty(Run(NewFile(CsTest, CsFact("var root = Path.GetPathRoot(dir);")), policy));
        var config = PolicyLoader.LoadPortability(policy);
        Assert.False(config.Enabled);
        Assert.Contains(config.Warnings, w => w.Contains("names one platform (linux)", StringComparison.Ordinal));
    }

    [Fact]
    public void UnknownPlatform_IsIgnored_WithAWarning_AndNamesAreReadInAnyCase()
    {
        var config = PolicyLoader.LoadPortability(Policy("portability:\n  platforms: [Linux, WINDOWS, solaris, linux]\n"));
        Assert.Equal(new[] { "linux", "windows" }, config.Platforms);
        Assert.True(config.Enabled);
        Assert.Contains(config.Warnings, w => w.Contains("'solaris' is not linux, windows or macos", StringComparison.Ordinal));
    }

    [Fact]
    public void PlatformsThatAreNotAList_GiveAWarning_AndTheCheckIsOff()
    {
        var config = PolicyLoader.LoadPortability(Policy("portability:\n  platforms: linux\n"));
        Assert.False(config.Enabled);
        Assert.Contains("portability.platforms: expected a list; using an empty list", config.Warnings);
    }

    [Fact]
    public void Exclude_LeavesAFileOut() =>
        Assert.Empty(Run(NewFile(CsTest, CsFact("var root = Path.GetPathRoot(dir);")), Policy(On + "  exclude: [\"tests/**\"]\n")));

    [Fact]
    public void TheSection_IsInTheSchema_AndTheBasePolicyLeavesItOff()
    {
        Assert.Contains("portability", PolicySchema.SectionNames);
        Assert.False(PolicyLoader.LoadPortability(Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml")).Enabled);
    }

    // Which files

    [Fact]
    public void ASourceFile_IsNotRead() => None("src/Acme.Orders/Export.cs", CsFact("var root = Path.GetPathRoot(dir);"));

    [Fact]
    public void ATestFileOfAnotherLanguage_IsNotRead() => None("tests/export_test.go", "root := \"C:\\\\data\"");

    [Fact]
    public void RemovedLines_AreNotRead()
    {
        var diff = $"diff --git a/{CsTest} b/{CsTest}\n--- a/{CsTest}\n+++ b/{CsTest}\n@@ -1,2 +1,2 @@\n-        var root = Path.GetPathRoot(dir);\n+        var root = dir;\n         Assert.True(true);\n";
        Assert.Empty(Run(diff));
    }

    // C#

    [Fact]
    public void CSharp_GetPathRoot_IsReported_OnItsLine_AsMinor()
    {
        var finding = Single(CsTest, CsFact("var root = Path.GetPathRoot(Path.GetTempPath());"));
        Assert.Equal(PortabilitySkill.FindingId, finding.Id);
        Assert.Equal(PortabilitySkill.RuleName, finding.Rule);
        Assert.Equal(Severity.Minor, finding.Severity);
        Assert.Equal(CsTest, finding.File);
        Assert.Equal(6, finding.Line);
        Assert.Contains("Path.GetPathRoot", finding.Message);
        Assert.Contains("(linux, windows)", finding.Message);
        Assert.Contains("OperatingSystem", finding.Suggestion ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("GetTempPath", finding.Message);
        Assert.Equal(new FindingClass(FindingCategories.FunctionalCorrectness, FixEfforts.QuickWin), FindingTaxonomy.Classify(finding));
    }

    [Fact]
    public void CSharp_DirectorySeparatorChar_IsReported() =>
        Assert.Contains("Path.DirectorySeparatorChar", Single(CsTest, CsFact("var expected = \"a\" + Path.DirectorySeparatorChar + \"b\";")).Message);

    [Theory]
    [InlineData("// Path.GetPathRoot gives / on Linux")]
    [InlineData("/* Path.GetPathRoot(dir) */")]
    [InlineData(" * returns Path.GetPathRoot(dir) on Linux")]
    [InlineData("var x = 1; // see Path.GetPathRoot(dir)")]
    [InlineData("var name = \"Path.GetPathRoot(dir)\";")]
    [InlineData("var name = @\"Path.DirectorySeparatorChar\";")]
    [InlineData("var root = Path.GetTempPath();")]
    [InlineData("var root = MyPath.GetPathRootName(dir);")]
    public void CSharp_ApiNamesInCommentsOrStrings_OrOtherCalls_AreNotReported(string body) => None(CsTest, CsFact(body));

    [Theory]
    [InlineData("var path = \"C:\\\\data\\\\orders.csv\";")]
    [InlineData("var path = @\"C:\\data\\orders.csv\";")]
    [InlineData("var path = $\"D:/{name}\";")]
    public void CSharp_DriveLetterInAString_IsReported(string body) =>
        Assert.Contains("a drive letter in a string", Single(CsTest, CsFact(body)).Message);

    [Theory]
    [InlineData("var path = \"/tmp/orders.csv\";")]
    [InlineData("var path = \"/tmp\";")]
    public void CSharp_TmpInAString_IsReported(string body) =>
        Assert.Contains("a /tmp path in a string", Single(CsTest, CsFact(body)).Message);

    [Theory]
    [InlineData("// copy it to C:\\data first")]
    [InlineData(" * copy it to \"C:\\data\" first")]
    [InlineData("var x = 1; // or /tmp/orders.csv")]
    [InlineData("var label = \"Stage C: done\";")]
    [InlineData("var path = \"/tmpfiles/orders.csv\";")]
    [InlineData("var path = \"data/tmp/orders.csv\";")]
    [InlineData("var time = \"10:30\";")]
    public void CSharp_TextThatIsNotADriveOrTmpPath_IsNotReported(string body) => None(CsTest, CsFact(body));

    // Python, Java, TypeScript

    [Theory]
    [InlineData("    expected = 'a' + os.sep + 'b'", "uses os.sep.")]
    [InlineData("    expected = 'a' + os.path.sep + 'b'", "uses os.path.sep.")]
    [InlineData("    drive, rest = os.path.splitdrive(path)", "os.path.splitdrive")]
    [InlineData("    path = 'C:\\\\data'", "a drive letter in a string")]
    [InlineData("    path = r'C:\\data'", "a drive letter in a string")]
    [InlineData("    path = '/tmp/orders.csv'", "a /tmp path in a string")]
    public void Python_Patterns_AreReported(string body, string what) =>
        Assert.Contains(what, Single("tests/test_export.py", "def test_export():", body).Message);

    [Theory]
    [InlineData("    # os.sep differs")]
    [InlineData("    name = 'os.path.splitdrive'")]
    [InlineData("    x = 1  # see /tmp/orders.csv")]
    [InlineData("    path = pathlib.Path(tmp_path) / 'orders.csv'")]
    public void Python_CommentsStringsAndPortableCode_AreNotReported(string body) => None("tests/test_export.py", "def test_export():", body);

    [Theory]
    [InlineData("        String expected = \"a\" + File.separator + \"b\";", "uses File.separator.")]
    [InlineData("        char c = File.separatorChar;", "uses File.separatorChar.")]
    [InlineData("        File[] roots = File.listRoots();", "File.listRoots")]
    [InlineData("        Path p = Path.of(\"/tmp/orders.csv\");", "a /tmp path in a string")]
    public void Java_Patterns_AreReported(string body, string what) =>
        Assert.Contains(what, Single("src/test/java/acme/ExportTest.java", "    @Test", "    void export() {", body, "    }").Message);

    [Theory]
    [InlineData("  const expected = 'a' + path.sep + 'b';", "path.sep")]
    [InlineData("  const root = path.parse(file).root;", "path.parse(...).root")]
    [InlineData("  const file = `C:\\\\data\\\\orders.csv`;", "a drive letter in a string")]
    [InlineData("  const dir = \"/tmp/orders\";", "a /tmp path in a string")]
    public void Script_Patterns_AreReported(string body, string what) =>
        Assert.Contains(what, Single("src/export.test.ts", "it('exports', () => {", body, "});").Message);

    [Theory]
    [InlineData("  const joined = path.join('a', 'b');")]
    [InlineData("  const s = mypath.sep;")]
    [InlineData("  // path.sep is / on Linux")]
    [InlineData("  const url = 'https://acme.example/tmp/x';")]
    public void Script_PortableCodeAndComments_AreNotReported(string body) => None("src/export.test.ts", "it('exports', () => {", body, "});");

    // Letter case

    [Fact]
    public void FileNamesThatDifferOnlyInLetterCase_AreReported_OnTheSecond()
    {
        var finding = Single(CsTest, "public class ExportTests", "{", "    [Fact]", "    public void Export()", "    {",
            "        File.WriteAllText(Path.Combine(dir, \"Orders.json\"), \"{}\");",
            "        Assert.True(File.Exists(Path.Combine(dir, \"orders.json\")));", "    }", "}");
        Assert.Equal(7, finding.Line);
        Assert.Contains("differs only in letter case from one on line 6", finding.Message);
        Assert.DoesNotContain("orders.json", finding.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheSameFileNameTwice_OrOtherText_IsNotReported() =>
        None(CsTest, "public class ExportTests", "{", "    [Fact]", "    public void Export()", "    {",
            "        File.WriteAllText(Path.Combine(dir, \"Orders.json\"), \"OK\");",
            "        Assert.True(File.Exists(Path.Combine(dir, \"Orders.json\")));",
            "        Assert.Equal(\"ok\", \"OK\".ToLowerInvariant());", "    }", "}");

    [Fact]
    public void LinuxAndMacos_CheckLetterCase_ButNotPathShapes()
    {
        var policy = Policy("portability:\n  platforms: [linux, macos]\n");
        Assert.Empty(Run(NewFile(CsTest, CsFact("var root = Path.GetPathRoot(dir);")), policy));
        var diff = NewFile(CsTest, "    [Fact]", "    public void Export()", "    {", "        Write(\"Orders.json\");", "        Read(\"orders.json\");", "    }");
        Assert.Single(Run(diff, policy));
    }

    [Fact]
    public void WindowsAndMacos_CheckPathShapes_ButNotLetterCase()
    {
        var policy = Policy("portability:\n  platforms: [windows, macos]\n");
        Assert.Single(Run(NewFile(CsTest, CsFact("var root = Path.GetPathRoot(dir);")), policy));
        var diff = NewFile(CsTest, "    [Fact]", "    public void Export()", "    {", "        Write(\"Orders.json\");", "        Read(\"orders.json\");", "    }");
        Assert.Empty(Run(diff, policy));
    }

    // Guards

    [Theory]
    [InlineData("        if (!OperatingSystem.IsWindows()) return;")]
    [InlineData("        Assert.SkipUnless(OperatingSystem.IsLinux(), \"Linux only\");")]
    [InlineData("        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;")]
    public void CSharp_AGuardInTheSameTest_MeansNoFinding(string guard) =>
        None(CsTest, "public class ExportTests", "{", "    [Fact]", "    public void Export()", "    {", guard,
            "        Assert.Equal(\"/\", Path.GetPathRoot(Path.GetTempPath()));", "    }", "}");

    [Theory]
    [InlineData("    [Fact(Skip = \"Windows only\")]")]
    [InlineData("    [SkippableFact]")]
    public void CSharp_ASkipAttribute_MeansNoFinding(string attribute) =>
        None(CsTest, "public class ExportTests", "{", attribute, "    public void Export()", "    {",
            "        Assert.Equal(\"/\", Path.GetPathRoot(Path.GetTempPath()));", "    }", "}");

    [Fact]
    public void CSharp_APlatformAttributeAboveTheTest_MeansNoFinding() =>
        None(CsTest, "public class ExportTests", "{", "    [Platform(\"Win\")]", "    [Test]", "    public void Export()", "    {",
            "        Assert.Equal(\"C:\\\\\", Path.GetPathRoot(dir));", "    }", "}");

    [Fact]
    public void CSharp_AGuardInAnotherTest_DoesNotCount()
    {
        var finding = Single(CsTest, "public class ExportTests", "{",
            "    [Fact]", "    public void Guarded()", "    {", "        if (!OperatingSystem.IsWindows()) return;", "    }",
            "    [Fact]", "    public void Export()", "    {", "        Assert.Equal(\"/\", Path.GetPathRoot(Path.GetTempPath()));", "    }", "}");
        Assert.Equal(11, finding.Line);
    }

    [Fact]
    public void CSharp_AGuardOnlyInAComment_DoesNotCount() =>
        Single(CsTest, "public class ExportTests", "{", "    [Fact]", "    public void Export()", "    {",
            "        // TODO: if (!OperatingSystem.IsWindows()) return;", "        Assert.Equal(\"/\", Path.GetPathRoot(dir));", "    }", "}");

    [Theory]
    [InlineData("@pytest.mark.skipif(sys.platform == 'win32', reason='POSIX paths')")]
    [InlineData("@unittest.skipIf(os.name == 'nt', 'POSIX paths')")]
    public void Python_ASkipDecorator_MeansNoFinding(string decorator) =>
        None("tests/test_export.py", decorator, "def test_export():", "    assert os.sep == '/'");

    [Fact]
    public void Python_APlatformCheckInTheTest_MeansNoFinding() =>
        None("tests/test_export.py", "def test_export():", "    if sys.platform == 'win32':", "        return", "    assert os.sep == '/'");

    [Fact]
    public void Java_EnabledOnOs_MeansNoFinding() =>
        None("src/test/java/acme/ExportTest.java", "    @Test", "    @EnabledOnOs(OS.LINUX)", "    void export() {", "        assertEquals(\"/\", File.separator);", "    }");

    [Theory]
    [InlineData("it.skipIf(process.platform === 'win32')('exports', () => {")]
    [InlineData("it('exports', () => { if (process.platform === 'win32') return;")]
    public void Script_AGuard_MeansNoFinding(string start) =>
        None("src/export.test.ts", start, "  expect(path.sep).toBe('/');", "});");

    [Fact]
    public void AGuardOnAnUnchangedLineOfTheFileAtHead_Counts()
    {
        var repo = Repo();
        var lines = new[] { "public class ExportTests", "{", "    [Fact]", "    public void Export()", "    {", "        if (!OperatingSystem.IsWindows()) return;", "        Assert.Equal(\"C:\\\\\", Path.GetPathRoot(dir));", "    }", "}" };
        Directory.CreateDirectory(Path.Combine(repo, "tests", "Acme.Orders.Tests"));
        File.WriteAllText(Path.Combine(repo, CsTest), string.Join("\n", lines) + "\n");
        var diff = $"diff --git a/{CsTest} b/{CsTest}\n--- a/{CsTest}\n+++ b/{CsTest}\n@@ -6,2 +6,3 @@\n         if (!OperatingSystem.IsWindows()) return;\n+        Assert.Equal(\"C:\\\\\", Path.GetPathRoot(dir));\n" + "     }\n";
        Assert.Empty(new PortabilitySkill().Evaluate(Context(diff, repo: repo)));
        // A file at head that does not agree with the diff is not trusted: only the added lines are read, and they hold no guard.
        File.WriteAllText(Path.Combine(repo, CsTest), "// another file\n");
        Assert.Single(new PortabilitySkill().Evaluate(Context(diff, repo: repo)));
    }

    // Limits

    [Fact]
    public void MoreThanTheCap_AreCounted_InAnAnalysisLimitsEntry()
    {
        var body = Enumerable.Range(0, PortabilitySkill.MaxFindings + 3).Select(i => $"        var p{i} = \"/tmp/{i}\";").ToArray();
        var limits = new AnalysisLimits();
        var lines = new[] { "    [Fact]", "    public void Export()", "    {" }.Concat(body).Append("    }").ToArray();
        var findings = new PortabilitySkill().Evaluate(Context(NewFile(CsTest, lines), limits: limits));
        Assert.Equal(PortabilitySkill.MaxFindings, findings.Count);
        var entry = Assert.Single(limits.Snapshot());
        Assert.Equal(PortabilitySkill.RuleName, entry.Area);
        Assert.Equal(3, entry.Count);
    }

    // The line reader

    [Fact]
    public void TheLineReader_BlanksStrings_KeepsTheirText_AndCutsTheComment()
    {
        var read = PortabilityLine.Read("var a = \"x\\\"y\" + @\"C:\\d\"\"e\"; // Path.GetPathRoot", PortabilityLanguage.CSharp);
        Assert.Equal(new[] { "x\\\"y", "C:\\d\"e" }, read.Literals);
        Assert.DoesNotContain("GetPathRoot", read.Code);
        Assert.DoesNotContain("x", read.Code.Replace("var", ""));
        Assert.EndsWith("\"; ", read.Text);
        Assert.Equal(read.Text.Length, read.Code.Length);
    }

    [Fact]
    public void TheLineReader_ReadsAHashInAPythonString_AsText() =>
        Assert.Equal(new[] { "#1" }, PortabilityLine.Read("x = '#1'  # note", PortabilityLanguage.Python).Literals);

    [Theory]
    [InlineData("var x = 1; /* C:\\data */")]
    [InlineData("var x = 1; /* see /tmp/orders.csv */ var y = 2;")]
    [InlineData("var x = Load(/* Path.GetPathRoot(dir) */ dir);")]
    public void CSharp_TextInATrailingBlockComment_IsNotRead(string body) => None(CsTest, CsFact(body));

    [Fact]
    public void CSharp_ABlockCommentOverSeveralLines_IsNotRead() =>
        None(CsTest, "public class ExportTests", "{", "    [Fact]", "    public void Export()", "    {",
            "        var x = 1; /* the root is", "        Path.GetPathRoot(dir) or \"C:\\\\data\" on Windows", "        */ var y = 2;", "    }", "}");

    [Fact]
    public void CSharp_CodeAfterABlockCommentCloses_IsRead() =>
        Assert.Equal(8, Single(CsTest, "public class ExportTests", "{", "    [Fact]", "    public void Export()", "    {",
            "        /* the root", "        is fixed */", "        var root = Path.GetPathRoot(dir);", "    }", "}").Line);

    // Guards on the class, the module or the describe block

    [Theory]
    [InlineData("[SupportedOSPlatform(\"windows\")]")]
    [InlineData("[Platform(\"Win\")]")]
    public void CSharp_AGuardOnTheClass_CoversItsTests(string attribute) =>
        None(CsTest, attribute, "public class ExportTests", "{", "    [Fact]", "    public void Export()", "    {",
            "        Assert.Equal(\"C:\\\\\", Path.GetPathRoot(dir));", "    }", "}");

    [Fact]
    public void CSharp_AGuardOnOneClass_DoesNotCoverTheNextClass()
    {
        var finding = Single(CsTest, "[SupportedOSPlatform(\"windows\")]", "public class WindowsTests", "{", "    [Fact]", "    public void A()", "    {",
            "        Assert.Equal(\"C:\\\\\", Path.GetPathRoot(dir));", "    }", "}", "public class ExportTests", "{", "    [Fact]", "    public void B()", "    {",
            "        Assert.Equal(\"/\", Path.GetPathRoot(dir));", "    }", "}");
        Assert.Equal(15, finding.Line);
    }

    [Fact]
    public void CSharp_AGuardOnANestedClass_CoversOnlyThatClass()
    {
        var finding = Single(CsTest, "public class ExportTests", "{", "    [SupportedOSPlatform(\"windows\")]", "    public class OnWindows", "    {", "        [Fact]",
            "        public void A() => Assert.Equal(\"C:\\\\\", Path.GetPathRoot(dir));", "    }", "    [Fact]",
            "    public void B() => Assert.Equal(\"/\", Path.GetPathRoot(dir));", "}");
        Assert.Equal(10, finding.Line);
    }

    [Theory]
    [InlineData("pytestmark = pytest.mark.skipif(sys.platform != 'win32', reason='Windows paths')")]
    [InlineData("pytestmark = [pytest.mark.skipif(sys.platform == 'win32', reason='POSIX paths')]")]
    public void Python_AModulePytestmark_CoversEveryTest(string mark) =>
        None("tests/test_export.py", "import os, sys, pytest", mark, "", "def test_a():", "    assert os.sep == '/'", "", "def test_b():", "    assert os.sep == '/'");

    [Fact]
    public void Python_APytestmarkOverSeveralLines_CoversEveryTest() =>
        None("tests/test_export.py", "pytestmark = [", "    pytest.mark.slow,", "    pytest.mark.skipif(sys.platform == 'win32', reason='POSIX'),", "]", "",
            "def test_a():", "    assert os.sep == '/'");

    [Fact]
    public void Python_APytestmarkWithoutAPlatformGuard_DoesNotCount() =>
        Single("tests/test_export.py", "pytestmark = [", "    pytest.mark.slow,", "]", "", "def test_a():", "    assert os.sep == '/'");

    [Fact]
    public void Python_AGuardOnTheClass_CoversOnlyThatClass()
    {
        var findings = Run(NewFile("tests/test_export.py",
            "@pytest.mark.skipif(sys.platform == 'win32', reason='POSIX')", "class TestPosix:", "    def test_a(self):", "        assert os.sep == '/'",
            "class TestMarked:", "    pytestmark = pytest.mark.skipif(sys.platform == 'win32', reason='POSIX')", "    def test_b(self):", "        assert os.sep == '/'",
            "class TestOther:", "    def test_c(self):", "        assert os.sep == '/'"));
        Assert.Equal(11, Assert.Single(findings).Line);
    }

    [Theory]
    [InlineData("    log('do not skip this on Windows')")]
    [InlineData("    print(\"sys.platform is not checked here\")")]
    public void Python_AGuardWordInAString_DoesNotCount(string line) =>
        Single("tests/test_export.py", "def test_export():", line, "    assert os.sep == '/'");

    [Fact]
    public void Java_AGuardOnTheClass_CoversItsTests() =>
        None("src/test/java/acme/ExportTest.java", "@EnabledOnOs(OS.LINUX)", "class ExportTest {", "    @Test", "    void export() {",
            "        assertEquals(\"/\", File.separator);", "    }", "}");

    [Fact]
    public void Script_AGuardedDescribe_CoversItsTests_AndNotTheTestsAfterIt()
    {
        var findings = Run(NewFile("src/export.test.ts",
            "describe.skipIf(process.platform !== 'win32')('on Windows', () => {", "  it('a', () => {", "    expect(path.sep).toBe('\\\\');", "  });", "});",
            "describe('everywhere', () => {", "  it('b', () => {", "    expect(path.sep).toBe('/');", "  });", "});"));
        Assert.Equal(8, Assert.Single(findings).Line);
    }

    // A guard on a class or describe block that comes after a test does not hide that test's finding.

    [Fact]
    public void CSharp_AGuardedSiblingClassAfterTheTest_DoesNotHideItsFinding()
    {
        var finding = Single(CsTest, "public class A", "{", "    [Fact]", "    public void Export()", "    {",
            "        Assert.Equal(\"/\", Path.GetPathRoot(dir));", "    }", "}", "[SupportedOSPlatform(\"windows\")]", "public class B", "{", "    [Fact]",
            "    public void OnWindows() => Assert.True(true);", "}");
        Assert.Equal(6, finding.Line);
    }

    [Fact]
    public void CSharp_AGuardedNestedClassAfterTheTest_DoesNotHideItsFinding()
    {
        var finding = Single(CsTest, "public class ExportTests", "{", "    [Fact]", "    public void B() => Assert.Equal(\"/\", Path.GetPathRoot(dir));",
            "    [SupportedOSPlatform(\"windows\")]", "    public class OnWindows", "    {", "        [Fact]",
            "        public void A() => Assert.Equal(\"C:\\\\\", Path.GetPathRoot(dir));", "    }", "}");
        Assert.Equal(4, finding.Line);
    }

    [Fact]
    public void Python_ASkippedSiblingClassAfterTheTest_DoesNotHideItsFinding()
    {
        var finding = Single("tests/test_export.py", "class TestA:", "    def test_a(self):", "        assert os.sep == '/'",
            "@pytest.mark.skipif(sys.platform == 'win32', reason='POSIX')", "class TestB:", "    def test_b(self):", "        assert True");
        Assert.Equal(3, finding.Line);
    }

    [Fact]
    public void Script_ASkippedSiblingDescribeAfterTheTest_DoesNotHideItsFinding()
    {
        var finding = Single("src/export.test.ts", "describe('a', () => {", "  it('a', () => {", "    expect(path.sep).toBe('/');", "  });", "});",
            "describe.skipIf(process.platform !== 'win32')('b', () => {", "  it('b', () => {", "    expect(true).toBe(true);", "  });", "});");
        Assert.Equal(3, finding.Line);
    }

    [Fact]
    public void Script_ASkippedNestedDescribeAfterTheTest_DoesNotHideItsFinding()
    {
        var finding = Single("src/export.test.ts", "describe('outer', () => {", "  it('a', () => {", "    expect(path.sep).toBe('/');", "  });",
            "  describe.skipIf(process.platform !== 'win32')('on Windows', () => {", "    it('b', () => {", "      expect(true).toBe(true);", "    });", "  });", "});");
        Assert.Equal(3, finding.Line);
    }

    // Timeouts

    [Fact]
    public void APatternPastItsTimeLimit_IsCounted_AndRecorded()
    {
        var scan = new PortabilityScan();
        var slow = new System.Text.RegularExpressions.Regex("^(a+)+$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(1));
        Assert.False(scan.IsMatch(slow, new string('a', 5000) + "!"));
        Assert.Equal(1, scan.Timeouts);
        var limits = new AnalysisLimits();
        PortabilitySkill.RecordTimeouts(scan.Timeouts, limits);
        var entry = Assert.Single(limits.Snapshot());
        Assert.Equal((PortabilitySkill.RuleName, AnalysisLimitKinds.Timeout, 1), (entry.Area, entry.Kind, entry.Count));
        PortabilitySkill.RecordTimeouts(0, limits);
        Assert.Single(limits.Snapshot());
    }

    [Fact]
    public void EveryPattern_HasAName_ARisk_AndAFix() =>
        Assert.All(PortabilityPatterns.All, p => Assert.True(p.Name.Length > 0 && p.Risk.EndsWith('.') && p.Fix.EndsWith('.'), p.Name));
}
