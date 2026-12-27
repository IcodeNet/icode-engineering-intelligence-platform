using System.Text.Json;
using ReviewHost.Contracts;

namespace ReviewHost.Tests.Golden;

/// <summary>
/// Loads golden cases from disk and runs the skills each case names, computing precision and recall
/// against manually verified expected findings.
/// </summary>
public static class GoldenTestRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// Base directory for golden cases (set to output dir so Golden/Cases is copied there).
    /// </summary>
    public static string GetGoldenBasePath()
    {
        var baseDir = AppContext.BaseDirectory;
        return Path.Combine(baseDir, "Golden", "Cases");
    }

    /// <summary>
    /// Enumerates case names (subfolder names under Golden/Cases).
    /// </summary>
    public static IEnumerable<string> DiscoverCaseNames()
    {
        var casesDir = GetGoldenBasePath();
        if (!Directory.Exists(casesDir))
            return [];

        return Directory.EnumerateDirectories(casesDir)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n))
            .Cast<string>()
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Loads one case by name (reads case.json and expected_findings.json).
    /// </summary>
    public static (GoldenCaseInput Input, ExpectedFinding[] Expected)? LoadCase(string caseName)
    {
        var casesDir = GetGoldenBasePath();
        var caseDir = Path.Combine(casesDir, caseName);
        var casePath = Path.Combine(caseDir, "case.json");
        var expectedPath = Path.Combine(caseDir, "expected_findings.json");

        if (!File.Exists(casePath) || !File.Exists(expectedPath))
            return null;

        var inputJson = File.ReadAllText(casePath);
        var input = JsonSerializer.Deserialize<GoldenCaseInput>(inputJson, JsonOptions);
        if (input == null)
            return null;

        var expectedJson = File.ReadAllText(expectedPath);
        var expected = JsonSerializer.Deserialize<ExpectedFinding[]>(expectedJson, JsonOptions);
        if (expected == null)
            return null;

        return (input, expected);
    }

    /// <summary>
    /// Runs the skills named by the case (PrRisk when none are named) using a temp policy file from PolicyYaml.
    /// </summary>
    public static GoldenRunOutput RunCase(GoldenCaseInput input, List<string> tempFiles) =>
        GoldenCaseEngine.Run(input, tempFiles);

    /// <summary>
    /// Matches actual findings to expected (1:1 by Id; optional File/Line/Fix).
    /// TP = matched, FP = actual not matched, FN = expected not matched.
    /// </summary>
    public static GoldenCaseResult Compare(string caseName, ExpectedFinding[] expected, IReadOnlyList<Finding> actual,
        bool? expectedGatePass = null, bool gatePassed = true, int? expectedSuppressed = null, int suppressed = 0)
    {
        var expectedList = expected.ToList();
        var matched = 0;
        foreach (var a in actual)
        {
            var idx = expectedList.FindIndex(e => e.Matches(a));
            if (idx >= 0)
            {
                matched++;
                expectedList.RemoveAt(idx);
            }
        }
        var tp = matched;
        var fp = actual.Count - matched;
        var fn = expectedList.Count;
        return new GoldenCaseResult
        {
            CaseName = caseName,
            ExpectedCount = expected.Length,
            ActualCount = actual.Count,
            TruePositives = tp,
            FalsePositives = fp,
            FalseNegatives = fn,
            ExpectedGatePass = expectedGatePass,
            GatePassed = gatePassed,
            ExpectedSuppressed = expectedSuppressed,
            Suppressed = suppressed,
            ActualIds = actual.Select(a => a.Id).ToArray(),
        };
    }

    /// <summary>The expected walkthrough of a case (<c>expected_walkthrough.md</c>, line breaks normalised), or null when the case has none.</summary>
    public static string? LoadExpectedWalkthrough(string caseName)
    {
        var path = Path.Combine(GetGoldenBasePath(), caseName, "expected_walkthrough.md");
        return File.Exists(path) ? NormaliseSnapshot(File.ReadAllText(path)) : null;
    }

    /// <summary>The expected call view of a case (<c>expected_call_view.md</c>, line breaks normalised), or null when the case has none.</summary>
    public static string? LoadExpectedCallView(string caseName)
    {
        var path = Path.Combine(GetGoldenBasePath(), caseName, "expected_call_view.md");
        return File.Exists(path) ? NormaliseSnapshot(File.ReadAllText(path)) : null;
    }

    /// <summary>The expected related pull requests of a case (<c>expected_related_prs.md</c>, line breaks normalised), or null when the case has none.</summary>
    public static string? LoadExpectedRelatedPullRequests(string caseName)
    {
        var path = Path.Combine(GetGoldenBasePath(), caseName, "expected_related_prs.md");
        return File.Exists(path) ? NormaliseSnapshot(File.ReadAllText(path)) : null;
    }

    /// <summary>The expected change type line of a case (<c>expected_change_type.md</c>, line breaks normalised), or null when the case has none.</summary>
    public static string? LoadExpectedChangeType(string caseName)
    {
        var path = Path.Combine(GetGoldenBasePath(), caseName, "expected_change_type.md");
        return File.Exists(path) ? NormaliseSnapshot(File.ReadAllText(path)) : null;
    }

    /// <summary>The expected security surface of a case (<c>expected_security_surface.md</c>, line breaks normalised), or null when the case has none.</summary>
    public static string? LoadExpectedSecuritySurface(string caseName)
    {
        var path = Path.Combine(GetGoldenBasePath(), caseName, "expected_security_surface.md");
        return File.Exists(path) ? NormaliseSnapshot(File.ReadAllText(path)) : null;
    }

    /// <summary>The expected "Prompt for AI agents" block of a case (<c>expected_agent_prompt.md</c>, line breaks normalised), or null when the case has none.</summary>
    public static string? LoadExpectedAgentPrompt(string caseName)
    {
        var path = Path.Combine(GetGoldenBasePath(), caseName, "expected_agent_prompt.md");
        return File.Exists(path) ? NormaliseSnapshot(File.ReadAllText(path)) : null;
    }

    /// <summary>The expected review details of a case (<c>expected_review_details.md</c>, line breaks normalised), or null when the case has none.</summary>
    public static string? LoadExpectedReviewDetails(string caseName)
    {
        var path = Path.Combine(GetGoldenBasePath(), caseName, "expected_review_details.md");
        return File.Exists(path) ? NormaliseSnapshot(File.ReadAllText(path)) : null;
    }

    /// <summary>The expected pre-merge checks of a case (<c>expected_pre_merge_checks.md</c>, line breaks normalised), or null when the case has none.</summary>
    public static string? LoadExpectedPreMergeChecks(string caseName)
    {
        var path = Path.Combine(GetGoldenBasePath(), caseName, "expected_pre_merge_checks.md");
        return File.Exists(path) ? NormaliseSnapshot(File.ReadAllText(path)) : null;
    }

    /// <summary>Line breaks as <c>\n</c> and one final line break, so a file saved on any platform compares equal.</summary>
    public static string NormaliseSnapshot(string text)
    {
        var flat = text.Replace("\r\n", "\n").TrimEnd();
        return flat.Length == 0 ? "" : flat + "\n";
    }

    /// <summary>
    /// Runs one case and returns the comparison result.
    /// </summary>
    public static GoldenCaseResult? RunOne(string caseName, List<string> tempFiles)
    {
        var loaded = LoadCase(caseName);
        if (loaded == null)
            return null;
        var (input, expected) = loaded.Value;
        var output = RunCase(input, tempFiles);
        return Compare(caseName, expected, output.Findings, input.ExpectGatePass, output.GatePassed, input.ExpectSuppressed, output.SuppressedCount);
    }
}
