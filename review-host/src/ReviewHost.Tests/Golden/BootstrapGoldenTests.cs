using System.Diagnostics;

namespace ReviewHost.Tests.Golden;

/// <summary>
/// Characterisation tests of the BootstrapGolden tool (<c>review-host/tools/BootstrapGolden</c>): its exact output, its exit codes and the
/// files it writes, for its arguments and for folders of copied golden cases that match, differ or cannot be read. The tool runs as a process,
/// as CI runs it, so a change to how its code is organised cannot change what it prints or returns.
/// </summary>
public class BootstrapGoldenTests : IDisposable
{
    private const string Usage =
        "Usage: dotnet run -- --cases <path-to-Golden-Cases> [--check]\n" +
        "  Example: dotnet run -- --cases ../../src/ReviewHost.Tests/Golden/Cases\n";

    // A case with no findings whose gate passes, a case with one finding and a security surface section, and a case with two empty sections.
    private const string NoFindingsCase = "case-02-boundary-respected";
    private const string SecuritySurfaceCase = "case-61-security-surface-signals";
    private const string TwoSectionsCase = "case-52-review-details-off-by-policy";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-bootstrap-golden-{Guid.NewGuid():N}");

    public BootstrapGoldenTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // The arguments are separated by '|'.
    [Theory]
    [InlineData("")]
    [InlineData("--check")]
    [InlineData("--cases")]
    [InlineData("--cases| ")]
    [InlineData("--cases|no-such-folder|--check")]
    [InlineData("--folder|cases")]
    public void WithoutAnExistingCasesFolder_PrintsTheUsage_AndExits1(string arguments)
    {
        var args = arguments.Length == 0 ? [] : arguments.Split('|');
        Directory.CreateDirectory(Path.Combine(_root, "cases"));

        var (exitCode, output) = Run(args);

        Assert.Equal(Usage, output);
        Assert.Equal(1, exitCode);
    }

    [Theory]
    [InlineData("--cases", false)]
    [InlineData("-c", false)]
    [InlineData("--cases", true)]
    [InlineData("-c", true)]
    public void AnEmptyCasesFolder_SaysSo_AndExits0(string option, bool check)
    {
        var cases = NewCasesFolder();

        var (exitCode, output) = check ? Run("--check", option, cases) : Run(option, cases);

        Assert.Equal($"No case directories found under {cases}\n", output);
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Check_WhenEveryCaseMatches_SaysSo_AndExits0()
    {
        var cases = NewCasesFolder();
        CopyCase(cases, NoFindingsCase, "a-no-findings");
        CopyCase(cases, SecuritySurfaceCase, "b-security-surface");
        // A section that differs only in line endings and trailing blank lines still matches.
        var crlf = CopyCase(cases, SecuritySurfaceCase, "c-crlf-section");
        var section = Path.Combine(crlf, "expected_security_surface.md");
        File.WriteAllText(section, File.ReadAllText(section).Replace("\n", "\r\n") + "\r\n\r\n");
        // A case without expected_findings.json expects no findings, and the file is not created.
        var noExpected = CopyCase(cases, NoFindingsCase, "d-no-expected-file");
        File.Delete(Path.Combine(noExpected, "expected_findings.json"));

        var (exitCode, output) = Run("--cases", cases, "--check");

        Assert.Equal(
            "Checking 4 case(s)...\n" +
            "  [a-no-findings] OK (0 finding(s); gate passed=True)\n" +
            "  [b-security-surface] OK (1 finding(s); gate passed=True)\n" +
            "  [c-crlf-section] OK (1 finding(s); gate passed=True)\n" +
            "  [d-no-expected-file] OK (0 finding(s); gate passed=True)\n" +
            "All golden cases match.\n",
            output);
        Assert.Equal(0, exitCode);
        Assert.False(File.Exists(Path.Combine(noExpected, "expected_findings.json")));
    }

    [Fact]
    public void Check_WithCasesThatDiffer_PrintsEachInOrdinalOrder_CountsEachCaseOnce_ChangesNoFile_AndExits2()
    {
        var cases = NewCasesFolder();
        // Ordinal order (by character code, so capital letters sort first): Z-ok comes before the lower-case folders. A folder without case.json is counted in the total but prints nothing.
        CopyCase(cases, NoFindingsCase, "Z-ok");
        Directory.CreateDirectory(Path.Combine(cases, "B-no-case-file"));
        var invalid = Directory.CreateDirectory(Path.Combine(cases, "c-invalid")).FullName;
        File.WriteAllText(Path.Combine(invalid, "case.json"), "null");
        var section = CopyCase(cases, SecuritySurfaceCase, "d-section-differs");
        File.WriteAllText(Path.Combine(section, "expected_security_surface.md"), "stale\n");
        var findings = CopyCase(cases, NoFindingsCase, "e-findings-differ");
        File.WriteAllText(Path.Combine(findings, "expected_findings.json"), "[{\"id\":\"Bogus-Rule\"}]");
        var gate = CopyCase(cases, NoFindingsCase, "f-gate-differs");
        SetCaseValue(gate, "\"expectGatePass\": true", "\"expectGatePass\": false");
        var suppressed = CopyCase(cases, NoFindingsCase, "g-suppressed-differs");
        SetCaseValue(suppressed, "\"expectGatePass\": true", "\"expectGatePass\": true,\n  \"expectSuppressed\": 3");
        // A section and the findings both differ: only the section is printed, and the case is counted once.
        var both = CopyCase(cases, SecuritySurfaceCase, "h-section-and-findings-differ");
        File.WriteAllText(Path.Combine(both, "expected_security_surface.md"), "stale\n");
        File.WriteAllText(Path.Combine(both, "expected_findings.json"), "[]");
        // Two sections differ: both are printed, in the order of the section list, and the case is counted once.
        var two = CopyCase(cases, TwoSectionsCase, "i-two-sections-differ");
        File.WriteAllText(Path.Combine(two, "expected_pre_merge_checks.md"), "stale\n");
        File.WriteAllText(Path.Combine(two, "expected_review_details.md"), "stale\n");
        var before = Snapshot(cases);

        var (exitCode, output) = Run("--check", "--cases", cases);

        var surface = ReadCaseFile(SecuritySurfaceCase, "expected_security_surface.md");
        Assert.Equal(
            "Checking 9 case(s)...\n" +
            "  [Z-ok] OK (0 finding(s); gate passed=True)\n" +
            "  [c-invalid] Skip: invalid case.json\n" +
            "  [d-section-differs] SECURITY SURFACE MISMATCH. Actual:\n" + surface + "\n" +
            "  [e-findings-differ] MISMATCH; gate passed=True (expected True); suppressed=0 (expected any). Actual findings:\n" +
            "[]\n" +
            "  [f-gate-differs] MISMATCH; gate passed=True (expected False); suppressed=0 (expected any). Actual findings:\n" +
            "[]\n" +
            "  [g-suppressed-differs] MISMATCH; gate passed=True (expected True); suppressed=0 (expected 3). Actual findings:\n" +
            "[]\n" +
            "  [h-section-and-findings-differ] SECURITY SURFACE MISMATCH. Actual:\n" + surface + "\n" +
            "  [i-two-sections-differ] PRE-MERGE CHECKS MISMATCH. Actual:\n" +
            "\n" +
            "  [i-two-sections-differ] REVIEW DETAILS MISMATCH. Actual:\n" +
            "\n" +
            "6 golden case(s) differ from expected_findings.json.\n",
            output);
        Assert.Equal(2, exitCode);
        Assert.Equal(before, Snapshot(cases));
    }

    [Fact]
    public void Bootstrap_WritesTheFindingsAndTheSectionsThatHaveAFile_AndExits0()
    {
        var cases = NewCasesFolder();
        var surface = CopyCase(cases, SecuritySurfaceCase, "a-security-surface");
        File.Delete(Path.Combine(surface, "expected_findings.json"));
        File.WriteAllText(Path.Combine(surface, "expected_security_surface.md"), "stale\r\n");
        var two = CopyCase(cases, TwoSectionsCase, "b-two-sections");
        File.WriteAllText(Path.Combine(two, "expected_findings.json"), "[{\"id\":\"Bogus-Rule\"}]");
        File.WriteAllText(Path.Combine(two, "expected_pre_merge_checks.md"), "stale");
        File.WriteAllText(Path.Combine(two, "expected_review_details.md"), "stale");
        Directory.CreateDirectory(Path.Combine(cases, "c-no-case-file"));
        var invalid = Directory.CreateDirectory(Path.Combine(cases, "d-invalid")).FullName;
        File.WriteAllText(Path.Combine(invalid, "case.json"), "null");

        var (exitCode, output) = Run("--cases", cases);

        Assert.Equal(
            "Bootstrapping expected_findings.json for 4 case(s)...\n" +
            "  [a-security-surface] Wrote 1 expected finding(s); gate passed=True\n" +
            "  [b-two-sections] Wrote 0 expected finding(s); gate passed=True\n" +
            "  [d-invalid] Skip: invalid case.json\n" +
            "Done. Run: dotnet test --filter GoldenSetTests\n",
            output);
        Assert.Equal(0, exitCode);
        Assert.Equal(ReadCaseFile(SecuritySurfaceCase, "expected_findings.json"), File.ReadAllText(Path.Combine(surface, "expected_findings.json")));
        Assert.Equal(ReadCaseFile(SecuritySurfaceCase, "expected_security_surface.md"), File.ReadAllText(Path.Combine(surface, "expected_security_surface.md")));
        Assert.Equal("[]", File.ReadAllText(Path.Combine(two, "expected_findings.json")));
        Assert.Equal("", File.ReadAllText(Path.Combine(two, "expected_pre_merge_checks.md")));
        Assert.Equal("", File.ReadAllText(Path.Combine(two, "expected_review_details.md")));
        // A section without a file is not written, and a folder that is skipped gets no file.
        Assert.Equal(["case.json", "expected_findings.json", "expected_security_surface.md"], FileNames(surface));
        Assert.Empty(Directory.GetFiles(Path.Combine(cases, "c-no-case-file")));
        Assert.Equal(["case.json"], FileNames(invalid));
    }

    private string NewCasesFolder() => Directory.CreateDirectory(Path.Combine(_root, "cases-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    private static string CopyCase(string cases, string source, string name)
    {
        var from = Path.Combine(GoldenTestRunner.GetGoldenBasePath(), source);
        var to = Directory.CreateDirectory(Path.Combine(cases, name)).FullName;
        foreach (var file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        return to;
    }

    private static void SetCaseValue(string caseDir, string oldText, string newText)
    {
        var path = Path.Combine(caseDir, "case.json");
        var text = File.ReadAllText(path);
        Assert.Contains(oldText, text);
        File.WriteAllText(path, text.Replace(oldText, newText));
    }

    private static string ReadCaseFile(string source, string file) => File.ReadAllText(Path.Combine(GoldenTestRunner.GetGoldenBasePath(), source, file));

    private static string[] FileNames(string dir) => Directory.GetFiles(dir).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray();

    // Every file under the folder with its text, so a test can show that a run changed nothing.
    private static string Snapshot(string dir) => string.Join("\n", Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(f => Path.GetRelativePath(dir, f) + "=" + File.ReadAllText(f)));

    // Runs the built tool from the temporary folder and returns its exit code and its standard output and error, with \n line endings.
    private (int ExitCode, string Output) Run(params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(ToolPath());
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("dotnet could not be started.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("BootstrapGolden did not finish within two minutes.");
        }
        return (process.ExitCode, (output + error.Result).Replace("\r\n", "\n"));
    }

    // The tool is built beside this test project (ReviewHost.Tests.csproj builds it first), in the same configuration and target framework.
    private static string ToolPath()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var framework = output.Name;
        var configuration = output.Parent?.Name ?? "";
        for (var dir = output; dir != null; dir = dir.Parent)
        {
            var tool = Path.Combine(dir.FullName, "tools", "BootstrapGolden");
            if (File.Exists(Path.Combine(tool, "BootstrapGolden.csproj")))
            {
                var dll = Path.Combine(tool, "bin", configuration, framework, "BootstrapGolden.dll");
                Assert.True(File.Exists(dll), $"BootstrapGolden is not built at {dll}; build review-host/ReviewHost.slnx first.");
                return dll;
            }
        }
        throw new DirectoryNotFoundException("tools/BootstrapGolden was not found above the test output folder.");
    }
}
