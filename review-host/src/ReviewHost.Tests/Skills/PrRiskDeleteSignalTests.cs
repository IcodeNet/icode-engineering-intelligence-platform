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

    // A rename out of the path that also edits the file (similarity below 100%): the file is still gone from the path.
    private const string RenamedOutEditedDiff =
        "diff --git a/config/rules/old.yml b/archive/old.yml\n" +
        "similarity index 75%\n" +
        "rename from config/rules/old.yml\n" +
        "rename to archive/old.yml\n" +
        "index 1111111..2222222 100644\n" +
        "--- a/config/rules/old.yml\n" +
        "+++ b/archive/old.yml\n" +
        "@@ -1,2 +1,2 @@\n" +
        "-enabled: true\n" +
        "+enabled: false\n" +
        " name: sample\n";

    // A deleted binary file has no --- and +++ lines, only a "Binary files ... differ" line after the mode line.
    private const string DeletedBinaryDiff =
        "diff --git a/config/rules/logo.png b/config/rules/logo.png\n" +
        "deleted file mode 100644\n" +
        "index 1111111..0000000\n" +
        "Binary files a/config/rules/logo.png and /dev/null differ\n";

    // A changed binary file under the path: not a delete.
    private const string ModifiedBinaryDiff =
        "diff --git a/config/rules/logo.png b/config/rules/logo.png\n" +
        "index 1111111..2222222 100644\n" +
        "Binary files a/config/rules/logo.png and b/config/rules/logo.png differ\n";

    // A case-only move: git and most build machines tell config/rules/ and Config/Rules/ apart, so the file leaves config/rules/.
    private const string CaseOnlyMoveDiff =
        "diff --git a/config/rules/old.yml b/Config/Rules/old.yml\n" +
        "similarity index 100%\n" +
        "rename from config/rules/old.yml\n" +
        "rename to Config/Rules/old.yml\n";

    // A rename within the path that changes only the case of the file name: the folder keeps its spelling, so the file stays under the path.
    private const string CaseOnlyFileNameDiff =
        "diff --git a/config/rules/old.yml b/config/rules/Old.yml\n" +
        "similarity index 100%\n" +
        "rename from config/rules/old.yml\n" +
        "rename to config/rules/Old.yml\n";

    // A file under a differently spelt folder moves to the path as the policy writes it: it arrives under the watched path, so it does not count.
    private const string CaseOnlyMoveIntoPolicySpellingDiff =
        "diff --git a/Config/Rules/old.yml b/config/rules/old.yml\n" +
        "similarity index 100%\n" +
        "rename from Config/Rules/old.yml\n" +
        "rename to config/rules/old.yml\n";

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
        { "renamed out of the path, edited", RenamedOutEditedDiff, true },
        { "deleted binary file", DeletedBinaryDiff, true },
        { "modified binary file", ModifiedBinaryDiff, false },
        { "case-only move of the folder", CaseOnlyMoveDiff, true },
        { "case-only rename of the file name within the path", CaseOnlyFileNameDiff, false },
        { "case-only move into the path as the policy writes it", CaseOnlyMoveIntoPolicySpellingDiff, false },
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
    public void FilesTouched_DeleteFinding_SaysDeletesOrMoves()
    {
        var result = new FilesTouchedAnalyzer().Analyze(Context(RenamedOutDiff));

        var finding = Assert.Single(result.Findings, f => f.Id == "PrRisk-DeletesUnderPath");
        Assert.Equal("PR deletes or moves files out of 'config/rules/'. Verify this is intentional.", finding.Message);
    }

    // The changed-file list holds only the new path of a rename, so a rename out of a critical path gives no "Critical path(s) touched" note.
    [Fact]
    public void RiskUnknowns_RenameOutOfCriticalPath_HasDeleteNoteButNoCriticalPathNote()
    {
        var result = new RiskUnknownsAnalyzer().Analyze(Context(RenamedOutDiff));

        var message = Assert.Single(result.Findings).Message;
        Assert.Contains("Sensitive deletes under: `config/rules`", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Critical path(s) touched", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("config/rules/a.yml", "Config/Rules/a.yml", "config/rules", true)]
    [InlineData("config/rules/a.yml", "config/rules/A.yml", "config/rules", false)]
    [InlineData("Config/Rules/a.yml", "config/rules/a.yml", "config/rules", false)]
    [InlineData("Config/Rules/a.yml", "Config/Rules/b.yml", "config/rules", false)]
    [InlineData("config/rules/a.yml", "config/rules-old/a.yml", "config/rules", true)]
    [InlineData("config/rules/a.yml", "config/rules", "config/rules", false)]
    [InlineData("docs/a.md", "config/rules/a.md", "config/rules", false)]
    public void MovesOutOf_KeepsLetterCaseOfTheNewPath(string from, string to, string prefix, bool expected)
    {
        Assert.Equal(expected, DiffAnalysisHelpers.MovesOutOf(from, to, prefix));
    }

    [Fact]
    public void HasDeletesUnderPath_ReadsHeadersOnceForEveryPrefix()
    {
        var headers = ChangeWalkthroughBuilder.ReadHeaders(RenamedOutDiff + DeletedBinaryDiff);

        Assert.True(DiffAnalysisHelpers.HasDeletesUnderPath(headers, "config/rules/"));
        Assert.True(DiffAnalysisHelpers.HasDeletesUnderPath(headers, "config"));
        Assert.False(DiffAnalysisHelpers.HasDeletesUnderPath(headers, "archive"));
        Assert.False(DiffAnalysisHelpers.HasDeletesUnderPath(headers, "config/rule"));
        Assert.False(DiffAnalysisHelpers.HasDeletesUnderPath(headers, "  "));
    }

    [Fact]
    public void ReadHeaders_RecordsRenamesApartFromDeletes()
    {
        var headers = ChangeWalkthroughBuilder.ReadHeaders(RenamedOutDiff + DeletedDiff);

        Assert.Equal(new[] { ("config/rules/old.yml", "archive/old.yml") }, headers.Renamed);
        Assert.Equal(new[] { "config/rules/old.yml" }, headers.Deleted);
    }
}
