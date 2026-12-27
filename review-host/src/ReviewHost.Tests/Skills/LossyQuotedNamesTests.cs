using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// File names that git writes in quotes with bytes that are not valid UTF-8, such as <c>"src/caf\351.js"</c> (the byte 0xE9 alone, which UTF-8
/// cannot read). Decoding such a name would give U+FFFD, the replacement character, and so the name of a different file whose name really holds
/// that character. The name is kept as git wrote it instead: its added lines stay its own, and no check opens the other file in its place.
/// </summary>
public class LossyQuotedNamesTests : IDisposable
{
    // The name with an invalid byte, and a different file whose name holds U+FFFD (the bytes \357\277\275), as git writes each in a diff.
    private const string LossyQuoted = "src/caf\\351.js";
    private const string TwinQuoted = "src/caf\\357\\277\\275.js";
    private const string TwinName = "src/caf\uFFFD.js";

    private const string AwsPolicy = "secretScan:\n  enabled: true\n  severity: Blocker\n  patterns:\n    - id: AwsKey\n      regex: \"AKIA[0-9A-Z]{16}\"\n";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-lossy-names-{Guid.NewGuid():N}");

    public LossyQuotedNamesTests() => Directory.CreateDirectory(Path.Combine(_dir, "src"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // The fake key is built at run time, so no key-shaped text is in the source.
    private static readonly string FakeKey = "AKIA" + new string('7', 16);

    // A new file whose name git writes quoted, with the given added lines and a hunk header that counts them.
    private static string NewFile(string quoted, params string[] added) => string.Join("\n",
        new[] { $"diff --git \"a/{quoted}\" \"b/{quoted}\"", "new file mode 100644", "--- /dev/null", $"+++ \"b/{quoted}\"", $"@@ -0,0 +1,{added.Length} @@" }
            .Concat(added.Select(line => "+" + line))) + "\n";

    // A changed file whose hunk header promises more lines than it holds, so the parser cannot follow it and SecretScan reads the file whole.
    private static string Truncated(string quoted, params string[] added) => string.Join("\n",
        new[] { $"diff --git \"a/{quoted}\" \"b/{quoted}\"", $"--- \"a/{quoted}\"", $"+++ \"b/{quoted}\"", "@@ -1,1 +1,9 @@", " c" }
            .Concat(added.Select(line => "+" + line))) + "\n";

    private ReviewContext Context(string diff) => new()
    {
        RepoRoot = _dir,
        PolicyPath = WritePolicy(),
        UnifiedDiff = diff,
        ChangedFiles = [],
    };

    private string WritePolicy()
    {
        var path = Path.Combine(_dir, "policy.yml");
        File.WriteAllText(path, AwsPolicy);
        return path;
    }

    private static IReadOnlyList<AnalysisLimit> LimitsOf(ReviewContext context)
    {
        var limits = new AnalysisLimits();
        context.ReadSkips.AddTo(limits);
        return limits.Snapshot();
    }

    [Fact]
    public void ALossyName_AndTheFileWhoseNameHoldsTheReplacementCharacter_KeepSeparateAddedLines()
    {
        var added = UnifiedDiffLines.ParseAddedLines(NewFile(LossyQuoted, "lossy line") + NewFile(TwinQuoted, "twin line"));

        Assert.Equal(2, added.Order.Count);
        Assert.Equal(new[] { "twin line" }, added.ByFile[TwinName].Select(l => l.Text).ToArray());
        var lossy = Assert.Single(added.Order, name => name != TwinName);
        Assert.Equal(new[] { "lossy line" }, added.ByFile[lossy].Select(l => l.Text).ToArray());
        Assert.Equal(2, added.Files.Count);
    }

    [Fact]
    public void SecretScanRecovery_ForALossyName_DoesNotReadTheOtherFile_ScansItsAddedLines_AndRecordsTheLimit()
    {
        // Only the file whose name really holds U+FFFD is on disk; its key is on line 5, a line the diff of the lossy name does not have.
        File.WriteAllText(Path.Combine(_dir, "src", "caf\uFFFD.js"), "c\nsafe\na\nb\nkey " + FakeKey + "\n");
        var context = Context(Truncated(LossyQuoted, "safe", "key " + FakeKey));

        var findings = new SecretScanSkill().Evaluate(context);

        // The added line of the lossy name is still scanned from the diff (line 3: one context line, then two added lines).
        var finding = Assert.Single(findings);
        Assert.Equal(3, finding.Line);
        Assert.NotEqual(TwinName, finding.File);
        var limit = Assert.Single(LimitsOf(context));
        Assert.Equal("SafeFileReader", limit.Area);
        Assert.Contains("not valid UTF-8", limit.Detail, StringComparison.Ordinal);
        Assert.Contains("not read whole", limit.Detail, StringComparison.Ordinal);
    }

    // The control: a name that decodes cleanly (é as the UTF-8 bytes \303\251) is keyed by its real name and read whole, as before.
    [Fact]
    public void ACleanNonAsciiName_IsKeyedByItsRealName_AndReadWhole()
    {
        File.WriteAllText(Path.Combine(_dir, "src", "café.js"), "c\nsafe\na\nb\nkey " + FakeKey + "\n");
        var diff = Truncated("src/caf\\303\\251.js", "safe", "key " + FakeKey);
        var context = Context(diff);

        var added = UnifiedDiffLines.ParseAddedLines(diff);
        var findings = new SecretScanSkill().Evaluate(context);

        Assert.Equal(new[] { "src/café.js" }, added.Order);
        Assert.Contains("src/café.js", added.UnparsedFiles);
        Assert.Equal(new (string, int?)[] { ("src/café.js", 3), ("src/café.js", 5) }, findings.Select(f => (f.File, f.Line)).OrderBy(f => f.Line).ToArray());
        Assert.Empty(LimitsOf(context));
    }
}
