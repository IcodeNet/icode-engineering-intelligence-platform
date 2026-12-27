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

    static int Main(string[] args)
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

        if (string.IsNullOrWhiteSpace(casesDir) || !Directory.Exists(casesDir))
        {
            Console.WriteLine("Usage: dotnet run -- --cases <path-to-Golden-Cases> [--check]");
            Console.WriteLine("  Example: dotnet run -- --cases ../../src/ReviewHost.Tests/Golden/Cases");
            return 1;
        }

        var tempPaths = new List<string>();
        try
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
                var name = Path.GetFileName(caseDir);
                var casePath = Path.Combine(caseDir, "case.json");
                var expectedPath = Path.Combine(caseDir, "expected_findings.json");
                if (!File.Exists(casePath))
                    continue;

                var input = JsonSerializer.Deserialize<GoldenCaseInput>(File.ReadAllText(casePath), ReadOptions);
                if (input == null)
                {
                    Console.WriteLine("  [{0}] Skip: invalid case.json", name);
                    continue;
                }

                var output = GoldenCaseEngine.Run(input, tempPaths);
                var actual = output.Findings
                    .Select(f => new ExpectedFinding
                    {
                        Id = f.Id,
                        File = string.IsNullOrEmpty(f.File) ? null : f.File,
                        Line = f.Line,
                        Fix = f.Fix == null ? null : new ExpectedFix { StartLine = f.Fix.StartLine, EndLine = f.Fix.EndLine, ReplacementText = f.Fix.ReplacementText }
                    })
                    .ToList();
                var actualJson = JsonSerializer.Serialize(actual, WriteOptions);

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

                if (!check)
                {
                    File.WriteAllText(expectedPath, actualJson);
                    Console.WriteLine("  [{0}] Wrote {1} expected finding(s); gate passed={2}", name, actual.Count, output.GatePassed);
                    continue;
                }

                ExpectedFinding[] expected = File.Exists(expectedPath)
                    ? JsonSerializer.Deserialize<ExpectedFinding[]>(File.ReadAllText(expectedPath), ReadOptions) ?? []
                    : [];
                var result = Compare(name, expected, output, input.ExpectGatePass, input.ExpectSuppressed);
                if (!snapshotsOk)
                {
                    mismatches++;
                }
                else if (result)
                {
                    Console.WriteLine("  [{0}] OK ({1} finding(s); gate passed={2})", name, actual.Count, output.GatePassed);
                }
                else
                {
                    mismatches++;
                    Console.WriteLine("  [{0}] MISMATCH; gate passed={1} (expected {2}); suppressed={3} (expected {4}). Actual findings:", name, output.GatePassed, input.ExpectGatePass?.ToString() ?? "any", output.SuppressedCount, input.ExpectSuppressed?.ToString() ?? "any");
                    Console.WriteLine(actualJson);
                }
            }

            if (check)
            {
                Console.WriteLine(mismatches == 0 ? "All golden cases match." : $"{mismatches} golden case(s) differ from expected_findings.json.");
                return mismatches == 0 ? 0 : 2;
            }

            Console.WriteLine("Done. Run: dotnet test --filter GoldenSetTests");
            return 0;
        }
        finally
        {
            GoldenCaseEngine.Cleanup(tempPaths);
        }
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
