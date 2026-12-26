using ReviewHost.Contracts;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// Checks which changes count as a delete for the sensitive-delete signal: the <c>PrRisk-DeletesUnderPath</c> finding of
/// <see cref="FilesTouchedAnalyzer"/> and the "Sensitive deletes under" note of <see cref="RiskUnknownsAnalyzer"/>. Only a file the
/// diff deletes, or renames out of the sensitive path, counts. A modified file with removed lines does not.
/// </summary>
public class PrRiskDeleteSignalTests : IDisposable
{
    private const string SensitivePath = "config/rules";

    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try { File.Delete(p); }
            catch { }
        }
    }

    private string WritePolicy()
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-delete-signal-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, $"""
            prRisk:
              enabled: true
              warnIfDeletesUnderPaths: [{SensitivePath}/]
              criticalPathPrefixes: [{SensitivePath}/]
            """);
        _tempPaths.Add(path);
        return path;
    }

    // A modified file: two lines changed, nothing deleted.
    private const string ModifiedDiff =
        "diff --git a/config/rules/rules.yml b/config/rules/rules.yml\n" +
        "index 1111111..2222222 100644\n" +
        "--- a/config/rules/rules.yml\n" +
        "+++ b/config/rules/rules.yml\n" +
        "@@ -10,2 +10,2 @@\n" +
        "-  pattern: 'abc'\n" +
        "-  name: sample\n" +
        "+  pattern: 'abc(\\.def)?'\n" +
        "+  name: sample\n";

    private const string DeletedDiff =
        "diff --git a/config/rules/old.yml b/config/rules/old.yml\n" +
        "deleted file mode 100644\n" +
        "index 1111111..0000000\n" +
        "--- a/config/rules/old.yml\n" +
        "+++ /dev/null\n" +
        "@@ -1,1 +0,0 @@\n" +
        "-enabled: true\n";

    // An empty file has no --- and +++ lines: only the mode line says it is deleted.
    private const string DeletedEmptyDiff =
        "diff --git a/config/rules/empty.yml b/config/rules/empty.yml\n" +
        "deleted file mode 100644\n" +
        "index e69de29..0000000\n";

    private const string RenamedOutDiff =
        "diff --git a/config/rules/old.yml b/archive/old.yml\n" +
        "similarity index 100%\n" +
        "rename from config/rules/old.yml\n" +
        "rename to archive/old.yml\n";

    private const string RenamedWithinDiff =
        "diff --git a/config/rules/old.yml b/config/rules/new.yml\n" +
        "similarity index 100%\n" +
        "rename from config/rules/old.yml\n" +
        "rename to config/rules/new.yml\n";

    // A rename within the path that also edits the file: its removed lines are not a delete either.
    private const string RenamedWithinEditedDiff =
        "diff --git a/config/rules/old.yml b/config/rules/new.yml\n" +
        "similarity index 80%\n" +
        "rename from config/rules/old.yml\n" +
        "rename to config/rules/new.yml\n" +
        "index 1111111..2222222 100644\n" +
        "--- a/config/rules/old.yml\n" +
        "+++ b/config/rules/new.yml\n" +
        "@@ -1,1 +1,1 @@\n" +
        "-enabled: true\n" +
        "+enabled: false\n";

    // A modified file under the path is followed by a deleted file outside it: the delete outside must not count.
    private const string ModifiedThenDeletedElsewhereDiff =
        ModifiedDiff +
        "diff --git a/docs/old.md b/docs/old.md\n" +
        "deleted file mode 100644\n" +
        "--- a/docs/old.md\n" +
        "+++ /dev/null\n" +
        "@@ -1,1 +0,0 @@\n" +
        "-old\n";

    public static TheoryData<string, string, bool> Cases => new()
    {
        { "modified with removed lines", ModifiedDiff, false },
        { "deleted file", DeletedDiff, true },
        { "deleted empty file", DeletedEmptyDiff, true },
        { "renamed out of the path", RenamedOutDiff, true },
        { "renamed within the path, no content change", RenamedWithinDiff, false },
        { "renamed within the path, edited", RenamedWithinEditedDiff, false },
        { "modified under the path, deleted elsewhere", ModifiedThenDeletedElsewhereDiff, false },
    };

    private ReviewContext Context(string diff) => new()
    {
        RepoRoot = "/tmp",
        PolicyPath = WritePolicy(),
        UnifiedDiff = diff,
        ChangedFiles = ChangedPathsOf(diff)
    };

    // The changed files git would list for the diff: the new path of each file, or the old path of a deleted one.
    private static string[] ChangedPathsOf(string diff) =>
        diff.Split('\n')
            .Where(l => l.StartsWith("diff --git ", StringComparison.Ordinal))
            .Select(l => l.Split(' ')[3][2..])
            .ToArray();

    [Theory]
    [MemberData(nameof(Cases))]
    public void FilesTouched_DeleteFinding_CountsOnlyRealDeletes(string name, string diff, bool expectSignal)
    {
        var result = new FilesTouchedAnalyzer().Analyze(Context(diff));

        Assert.True(expectSignal == result.Findings.Any(f => f.Id == "PrRisk-DeletesUnderPath"), name);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void RiskUnknowns_DeleteNote_CountsOnlyRealDeletes(string name, string diff, bool expectSignal)
    {
        var result = new RiskUnknownsAnalyzer().Analyze(Context(diff));

        var message = string.Join("\n", result.Findings.Select(f => f.Message));
        Assert.True(expectSignal == message.Contains("Sensitive deletes under", StringComparison.Ordinal), name);
    }

    [Fact]
    public void RiskUnknowns_ModifiedFileUnderCriticalPath_KeepsCriticalPathNote()
    {
        var result = new RiskUnknownsAnalyzer().Analyze(Context(ModifiedDiff));

        var message = Assert.Single(result.Findings).Message;
        Assert.Contains("Critical path(s) touched: `config/rules/rules.yml`", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Sensitive deletes under", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadHeaders_RecordsRenamesApartFromDeletes()
    {
        var headers = ChangeWalkthroughBuilder.ReadHeaders(RenamedOutDiff + DeletedDiff);

        Assert.Equal(new[] { ("config/rules/old.yml", "archive/old.yml") }, headers.Renamed);
        Assert.Equal(new[] { "config/rules/old.yml" }, headers.Deleted);
    }
}
