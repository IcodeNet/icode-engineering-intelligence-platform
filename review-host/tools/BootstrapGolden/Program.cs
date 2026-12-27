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

                // A case with expected_walkthrough.md also pins the walkthrough section of report.md; a case without one does not.
                var walkthroughPath = Path.Combine(caseDir, "expected_walkthrough.md");
                var walkthroughOk = true;
                if (File.Exists(walkthroughPath))
                {
                    if (!check)
                        File.WriteAllText(walkthroughPath, NormaliseSnapshot(output.Walkthrough));
                    else if (NormaliseSnapshot(File.ReadAllText(walkthroughPath)) != NormaliseSnapshot(output.Walkthrough))
                    {
                        walkthroughOk = false;
                        Console.WriteLine("  [{0}] WALKTHROUGH MISMATCH. Actual:", name);
                        Console.WriteLine(output.Walkthrough);
                    }
                }

                // A case with expected_call_view.md also pins the call view section of report.md; a case without one does not.
                var callViewPath = Path.Combine(caseDir, "expected_call_view.md");
                var callViewOk = true;
                if (File.Exists(callViewPath))
                {
                    if (!check)
                        File.WriteAllText(callViewPath, NormaliseSnapshot(output.CallView));
                    else if (NormaliseSnapshot(File.ReadAllText(callViewPath)) != NormaliseSnapshot(output.CallView))
                    {
                        callViewOk = false;
                        Console.WriteLine("  [{0}] CALL VIEW MISMATCH. Actual:", name);
                        Console.WriteLine(output.CallView);
                    }
                }

                // A case with expected_related_prs.md also pins the related pull requests section of report.md; a case without one does not.
                var relatedPath = Path.Combine(caseDir, "expected_related_prs.md");
                var relatedOk = true;
                if (File.Exists(relatedPath))
                {
                    if (!check)
                        File.WriteAllText(relatedPath, NormaliseSnapshot(output.RelatedPullRequests));
                    else if (NormaliseSnapshot(File.ReadAllText(relatedPath)) != NormaliseSnapshot(output.RelatedPullRequests))
                    {
                        relatedOk = false;
                        Console.WriteLine("  [{0}] RELATED PULL REQUESTS MISMATCH. Actual:", name);
                        Console.WriteLine(output.RelatedPullRequests);
                    }
                }

                // A case with expected_pre_merge_checks.md also pins the "Pre-merge checks" block of report.md; a case without one does not.
                var checksPath = Path.Combine(caseDir, "expected_pre_merge_checks.md");
                var checksOk = true;
                if (File.Exists(checksPath))
                {
                    if (!check)
                        File.WriteAllText(checksPath, NormaliseSnapshot(output.PreMergeChecks));
                    else if (NormaliseSnapshot(File.ReadAllText(checksPath)) != NormaliseSnapshot(output.PreMergeChecks))
                    {
                        checksOk = false;
                        Console.WriteLine("  [{0}] PRE-MERGE CHECKS MISMATCH. Actual:", name);
                        Console.WriteLine(output.PreMergeChecks);
                    }
                }

                // A case with expected_review_details.md also pins the "Review details" block of report.md; a case without one does not.
                var detailsPath = Path.Combine(caseDir, "expected_review_details.md");
                var detailsOk = true;
                if (File.Exists(detailsPath))
                {
                    if (!check)
                        File.WriteAllText(detailsPath, NormaliseSnapshot(output.ReviewDetails));
                    else if (NormaliseSnapshot(File.ReadAllText(detailsPath)) != NormaliseSnapshot(output.ReviewDetails))
                    {
                        detailsOk = false;
                        Console.WriteLine("  [{0}] REVIEW DETAILS MISMATCH. Actual:", name);
                        Console.WriteLine(output.ReviewDetails);
                    }
                }

                // A case with expected_agent_prompt.md also pins the "Prompt for AI agents" block of report.md; a case without one does not.
                var promptPath = Path.Combine(caseDir, "expected_agent_prompt.md");
                var promptOk = true;
                if (File.Exists(promptPath))
                {
                    if (!check)
                        File.WriteAllText(promptPath, NormaliseSnapshot(output.AgentPrompt));
                    else if (NormaliseSnapshot(File.ReadAllText(promptPath)) != NormaliseSnapshot(output.AgentPrompt))
                    {
                        promptOk = false;
                        Console.WriteLine("  [{0}] AGENT PROMPT MISMATCH. Actual:", name);
                        Console.WriteLine(output.AgentPrompt);
                    }
                }

                // A case with expected_security_surface.md also pins the security surface section of report.md; a case without one does not.
                var surfacePath = Path.Combine(caseDir, "expected_security_surface.md");
                var surfaceOk = true;
                if (File.Exists(surfacePath))
                {
                    if (!check)
                        File.WriteAllText(surfacePath, NormaliseSnapshot(output.SecuritySurface));
                    else if (NormaliseSnapshot(File.ReadAllText(surfacePath)) != NormaliseSnapshot(output.SecuritySurface))
                    {
                        surfaceOk = false;
                        Console.WriteLine("  [{0}] SECURITY SURFACE MISMATCH. Actual:", name);
                        Console.WriteLine(output.SecuritySurface);
                    }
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
                if (!walkthroughOk || !callViewOk || !relatedOk || !checksOk || !detailsOk || !promptOk || !surfaceOk)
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
