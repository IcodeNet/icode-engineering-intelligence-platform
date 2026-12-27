using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>The diff readers outside <c>UnifiedDiffLines</c> that read a path from a header decode git's C-quoting the same way.</summary>
public class QuotedDiffNamesTests
{
    private const string Name = "src/acme/Caf\u00e9.cs";

    // A new file of two added lines whose name git writes C-quoted (é as the octal UTF-8 bytes \303\251).
    private static readonly string Diff = string.Join('\n',
        "diff --git \"a/src/acme/Caf\\303\\251.cs\" \"b/src/acme/Caf\\303\\251.cs\"", "new file mode 100644", "--- /dev/null",
        "+++ \"b/src/acme/Caf\\303\\251.cs\"", "@@ -0,0 +1,2 @@", "+class Cafe {", "+}") + "\n";

    [Fact]
    public void DependencyReview_ReadsAQuotedNewLockfile()
    {
        var diff = Diff.Replace("Caf\\303\\251.cs", "caf\\303\\251/package-lock.json", StringComparison.Ordinal);
        Assert.Equal(new[] { "src/acme/caf\u00e9/package-lock.json" }, DependencyReviewSkill.NewFilesInDiff(diff));
    }

    [Fact]
    public void AiInventory_CreatedFiles_ReadsQuotedNewFilesAndRenameTargets()
    {
        var diff = string.Join('\n',
            "diff --git \"a/.cursor/caf\\303\\251/mcp.json\" \"b/.cursor/caf\\303\\251/mcp.json\"", "new file mode 100644",
            "diff --git a/tools/mcp.json \"b/.vscode/\\303\\251/mcp.json\"", "similarity index 90%", "rename from tools/mcp.json",
            "rename to \".vscode/\\303\\251/mcp.json\"") + "\n";
        Assert.Equal(new[] { ".cursor/caf\u00e9/mcp.json", ".vscode/\u00e9/mcp.json" }, AiInventorySkill.CreatedFiles(diff));
    }

    // A name that is not valid UTF-8 (the byte 0xFF) is keyed as git quotes it; the AI use inventory classifies it as it reads as text.
    [Fact]
    public void AiInventory_ClassifiesANameThatIsNotValidUtf8_AsItReadsAsText()
    {
        Assert.Equal(ReviewHost.Skills.AiInventory.SourceKind.Python, ReviewHost.Skills.AiInventory.AiInventoryPatterns.KindOf("\"src/bad\\377.py\""));
        Assert.True(ReviewHost.Skills.AiInventory.AiInventoryPatterns.IsMcpConfigFile("\"bad\\377/mcp.json\""));
        Assert.False(ReviewHost.Skills.AiInventory.AiInventoryPatterns.ReadsModelNames("\"bad\\377/package-lock.json\""));
        Assert.Equal("x\uFFFD/.cursor", AiInventorySkill.AssistantLocation("\"x\\377/.cursor/mcp.json\""));
    }
}
