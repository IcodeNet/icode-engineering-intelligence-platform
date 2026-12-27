using System.Text.Json;
using ReviewHost.Tests.Golden;

namespace BootstrapGolden;

/// <summary>
/// Runs EIP on each golden case (the skills each case names; PrRisk when none) and either writes the
/// actual findings to expected_findings.json (default) or, with --check, reports cases whose actual
/// findings differ from the committed expectations without changing any file.
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>What <see cref="RunCase"/> gives for one case folder.</summary>
    private enum CaseResult
    {
        /// <summary>The case matches its expectations, or its files were written.</summary>
        Ok,

        /// <summary>A section snapshot or the findings, gate or suppressed count differ from the expectations.</summary>
        Mismatch,

        /// <summary>The folder has no <c>case.json</c>, or its <c>case.json</c> has the JSON content <c>null</c>.</summary>
        Skipped,
    }

    static int Main(string[] args)
    {
        var (casesDir, check) = ParseArguments(args);

        if (string.IsNullOrWhiteSpace(casesDir) || !Directory.Exists(casesDir))
        {
            Console.WriteLine("Usage: dotnet run -- --cases <path-to-Golden-Cases> [--check]");
            Console.WriteLine("  Example: dotnet run -- --cases ../../src/ReviewHost.Tests/Golden/Cases");
            return 1;
        }

        var tempPaths = new List<string>();
        try
        {
            return RunCases(casesDir, check, tempPaths);
        }
        finally
        {
            GoldenCaseEngine.Cleanup(tempPaths);
        }
    }

    /// <summary>Reads <c>--cases</c> (or <c>-c</c>) with its value and <c>--check</c>; any other argument is ignored.</summary>
    private static (string? CasesDir, bool Check) ParseArguments(string[] args)
    {
        string? casesDir = null;
        var check = false;
        for (int i = 0; i < args.Length; i++)
        {
            if ((args[i] == "--cases" || args[i] == "-c") && i + 1 < args.Length)
                casesDir = args[++i];
            else if (args[i] == "--check")
                check = true;
        }
        return (casesDir, check);
    }

    /// <summary>Runs every case folder under <paramref name="casesDir"/> in ordinal order (by character code, so capital letters sort first) and returns the exit code: 0, or 2 when a case differs under <c>--check</c>.</summary>
    private static int RunCases(string casesDir, bool check, List<string> tempPaths)
    {
        var caseDirs = Directory.EnumerateDirectories(casesDir)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();

        if (caseDirs.Count == 0)
        {
            Console.WriteLine("No case directories found under " + casesDir);
            return 0;
        }

        Console.WriteLine("{0} {1} case(s)...", check ? "Checking" : "Bootstrapping expected_findings.json for", caseDirs.Count);
        var mismatches = 0;
        foreach (var caseDir in caseDirs)
        {
            if (RunCase(caseDir, check, tempPaths) == CaseResult.Mismatch)
                mismatches++;
        }

        if (check)
        {
            Console.WriteLine(mismatches == 0 ? "All golden cases match." : $"{mismatches} golden case(s) differ from expected_findings.json.");
            return mismatches == 0 ? 0 : 2;
        }

        Console.WriteLine("Done. Run: dotnet test --filter GoldenSetTests");
        return 0;
    }

    /// <summary>
    /// Runs one case folder: checks or writes its section snapshots, then writes its findings when bootstrapping, or compares them with
    /// <c>expected_findings.json</c> when checking, and prints the line for the case.
    /// </summary>
    private static CaseResult RunCase(string caseDir, bool check, List<string> tempPaths)
    {
        var name = Path.GetFileName(caseDir);
        var casePath = Path.Combine(caseDir, "case.json");
        var expectedPath = Path.Combine(caseDir, "expected_findings.json");
        if (!File.Exists(casePath))
            return CaseResult.Skipped;

        var input = JsonSerializer.Deserialize<GoldenCaseInput>(File.ReadAllText(casePath), ReadOptions);
        if (input == null)
        {
            Console.WriteLine("  [{0}] Skip: invalid case.json", name);
            return CaseResult.Skipped;
        }

        var output = GoldenCaseEngine.Run(input, tempPaths);
        var actual = ToExpectedFindings(output);
        var actualJson = JsonSerializer.Serialize(actual, WriteOptions);
        var snapshotsOk = CheckSnapshots(caseDir, output, check, name);

        if (!check)
        {
            File.WriteAllText(expectedPath, actualJson);
            Console.WriteLine("  [{0}] Wrote {1} expected finding(s); gate passed={2}", name, actual.Count, output.GatePassed);
            return CaseResult.Ok;
        }

        return CompareCase(name, expectedPath, input, output, actual.Count, actualJson, snapshotsOk);
    }

    /// <summary>The findings of a run in the form of <c>expected_findings.json</c>.</summary>
    private static List<ExpectedFinding> ToExpectedFindings(GoldenRunOutput output) =>
        output.Findings
            .Select(f => new ExpectedFinding
            {
                Id = f.Id,
                File = string.IsNullOrEmpty(f.File) ? null : f.File,
                Line = f.Line,
                Fix = f.Fix == null ? null : new ExpectedFix { StartLine = f.Fix.StartLine, EndLine = f.Fix.EndLine, ReplacementText = f.Fix.ReplacementText }
            })
            .ToList();

    /// <summary>
    /// Checks or writes every section snapshot of the case (<see cref="CheckSnapshot"/>); every section is visited, also after one differs.
    /// True when none differs.
    /// </summary>
    private static bool CheckSnapshots(string caseDir, GoldenRunOutput output, bool check, string name)
    {
        // A case with an expected_<section>.md file also pins that section of report.md; a case without one does not.
        var snapshotsOk = true;
        foreach (var (file, actualText, label) in new[]
        {
            ("expected_walkthrough.md", output.Walkthrough, "WALKTHROUGH"),
            ("expected_call_view.md", output.CallView, "CALL VIEW"),
            ("expected_related_prs.md", output.RelatedPullRequests, "RELATED PULL REQUESTS"),
            ("expected_pre_merge_checks.md", output.PreMergeChecks, "PRE-MERGE CHECKS"),
            ("expected_review_details.md", output.ReviewDetails, "REVIEW DETAILS"),
            ("expected_agent_prompt.md", output.AgentPrompt, "AGENT PROMPT"),
            ("expected_security_surface.md", output.SecuritySurface, "SECURITY SURFACE"),
            ("expected_change_type.md", output.ChangeType, "CHANGE TYPE")
        })
        {
            snapshotsOk &= CheckSnapshot(Path.Combine(caseDir, file), actualText, check, name, label);
        }
        return snapshotsOk;
    }

    /// <summary>
    /// Compares the findings, gate and suppressed count of a checked case with its expectations and prints its line. A case whose snapshots
    /// differ is a mismatch without a further line, because <see cref="CheckSnapshot"/> has printed them.
    /// </summary>
    private static CaseResult CompareCase(string name, string expectedPath, GoldenCaseInput input, GoldenRunOutput output, int actualCount, string actualJson, bool snapshotsOk)
    {
        ExpectedFinding[] expected = File.Exists(expectedPath)
            ? JsonSerializer.Deserialize<ExpectedFinding[]>(File.ReadAllText(expectedPath), ReadOptions) ?? []
            : [];
        var result = Compare(name, expected, output, input.ExpectGatePass, input.ExpectSuppressed);
        if (!snapshotsOk)
            return CaseResult.Mismatch;

        if (result)
        {
            Console.WriteLine("  [{0}] OK ({1} finding(s); gate passed={2})", name, actualCount, output.GatePassed);
            return CaseResult.Ok;
        }

        Console.WriteLine("  [{0}] MISMATCH; gate passed={1} (expected {2}); suppressed={3} (expected {4}). Actual findings:", name, output.GatePassed, input.ExpectGatePass?.ToString() ?? "any", output.SuppressedCount, input.ExpectSuppressed?.ToString() ?? "any");
        Console.WriteLine(actualJson);
        return CaseResult.Mismatch;
    }

    /// <summary>
    /// For a case that has the snapshot file: writes the actual section when bootstrapping, or compares it when checking and prints the actual section on a
    /// mismatch. True when the file is absent, written or matches.
    /// </summary>
    private static bool CheckSnapshot(string path, string actual, bool check, string name, string label)
    {
        if (!File.Exists(path))
            return true;
        if (!check)
        {
            File.WriteAllText(path, NormaliseSnapshot(actual));
            return true;
        }
        if (NormaliseSnapshot(File.ReadAllText(path)) == NormaliseSnapshot(actual))
            return true;
        Console.WriteLine("  [{0}] {1} MISMATCH. Actual:", name, label);
        Console.WriteLine(actual);
        return false;
    }

    private static string NormaliseSnapshot(string text)
    {
        var flat = text.Replace("\r\n", "\n").TrimEnd();
        return flat.Length == 0 ? "" : flat + "\n";
    }

    private static bool Compare(string name, ExpectedFinding[] expected, GoldenRunOutput output, bool? expectGatePass, int? expectSuppressed)
    {
        var remaining = expected.ToList();
        var unmatched = 0;
        foreach (var a in output.Findings)
        {
            var idx = remaining.FindIndex(e => e.Matches(a));
            if (idx >= 0)
                remaining.RemoveAt(idx);
            else
                unmatched++;
        }
        var gateOk = expectGatePass == null || expectGatePass == output.GatePassed;
        var suppressedOk = expectSuppressed == null || expectSuppressed == output.SuppressedCount;
        return unmatched == 0 && remaining.Count == 0 && gateOk && suppressedOk && name.Length > 0;
    }
}
