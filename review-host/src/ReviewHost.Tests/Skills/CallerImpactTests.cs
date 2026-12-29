using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The callers and operators line under the security surface rating (<see cref="CallerImpactBuilder"/>, <see cref="CallerImpactMarkdown"/>): each kind of
/// change, the changes that need nothing from callers (a private method, a new optional input, a new action, a value change), test and documentation files,
/// the YAML section from the file at head or from the hunk header, policy keys in less common YAML shapes (a dot in a key, quoted values over several
/// lines, flow mappings, an anchor or a tag, a later hunk), the read cap, the AI reading and the line in the report.
/// </summary>
public class CallerImpactTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-caller-impact-{Guid.NewGuid():N}");

    public CallerImpactTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    // A diff of one file with one hunk; a line that starts with neither "+" nor "-" is context (its leading space is added).
    private static string Diff(string path, int start, params string[] lines) => DiffWithContext(path, start, null, lines);

    // The same, with the context text that git writes after the hunk header (for YAML, the last top-level key above the hunk).
    private static string DiffWithContext(string path, int start, string? headerContext, params string[] lines)
    {
        var body = lines.Select(l => l.StartsWith('+') || l.StartsWith('-') ? l : " " + l).ToList();
        var added = body.Count(l => !l.StartsWith('-'));
        var removed = body.Count(l => !l.StartsWith('+'));
        var context = headerContext == null ? "" : " " + headerContext;
        return $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -{start},{removed} +{start},{added} @@{context}\n{string.Join("\n", body)}\n";
    }

    private static string NewFileDiff(string path, params string[] lines) =>
        $"diff --git a/{path} b/{path}\nnew file mode 100644\n--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{lines.Length} @@\n{string.Join("\n", lines.Select(l => "+" + l))}\n";

    private static CallerImpactSummary Build(string diff, bool aiOn = false, string? repoRoot = null, string? policy = null, string? headSha = null, params string[] files)
    {
        var changed = files.Length > 0 ? files : Files(diff);
        return CallerImpactBuilder.Build(new CallerImpactInput(changed, diff, aiOn, repoRoot, policy, HeadSha: headSha));
    }

    // Commits everything under the test folder, as the head commit of the pull request, and gives its commit id.
    private string CommitHead()
    {
        if (!Directory.Exists(Path.Combine(_dir, ".git")))
            Git("init", "-q");
        Git("add", "-A");
        Git("commit", "-q", "--allow-empty", "-m", "head");
        return Git("rev-parse", "HEAD");
    }

    private string Git(params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = _dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-c", "user.name=EIP Test", "-c", "user.email=test@example.test", "-c", "commit.gpgsign=false" }.Concat(args))
            psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        // Both streams are read at the same time, so a long error message cannot fill its pipe while the output is read.
        var errorRead = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        var error = errorRead.GetAwaiter().GetResult();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
        return output.Trim();
    }

    private static string[] Files(string diff) =>
        diff.Split('\n').Where(l => l.StartsWith("diff --git a/", StringComparison.Ordinal)).Select(l => l.Split(' ')[2][2..]).Distinct().ToArray();

    private static int Count(CallerImpactSummary impact, string code) => impact.Changes.FirstOrDefault(c => c.Code == code)?.Count ?? 0;

    private void WriteHead(string path, string text)
    {
        var full = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Fact]
    public void PrivateOnlyChange_NeedsNoChange()
    {
        var impact = Build(Diff("src/acme-orders-web/Pricing.cs", 10,
            "    private int Round(int total) => total;",
            "+    private int RoundUp(int total) => total + 1;"));
        Assert.Empty(impact.Changes);
        Assert.Equal("**Callers and operators:** no change needed. AI reading: not checked (AI review is off).", CallerImpactMarkdown.Line(impact));
    }

    [Fact]
    public void PublicSignature_IsTheInterfaceCountOfPrRisk()
    {
        var impact = Build(Diff("src/acme-orders-web/pricing.ts", 1, "-export function total(a: number) {", "+export function total(a: number, b: number) {"));
        Assert.Equal(1, Count(impact, CallerImpactCodes.PublicSignature));
        Assert.Equal("1 changed public interface or signature", impact.Changes.Single().Text);
    }

    [Fact]
    public void NewRequiredActionInput_CountsOnce_WithItsSection()
    {
        var diff = Diff("action.yml", 2, "inputs:", "  region:", "    description: Region.",
            "+  tenant:", "+    description: Tenant.", "+    required: true", "outputs:");
        var impact = Build(diff);
        Assert.Equal(1, Count(impact, CallerImpactCodes.RequiredInput));
        Assert.Single(impact.Changes);
        Assert.Equal("**Callers and operators:** 1 change (1 new required input of an action or reusable workflow). AI reading: not checked (AI review is off).",
            CallerImpactMarkdown.Line(impact));
    }

    [Fact]
    public void NewOptionalInputAndNewOutput_NeedNoChange()
    {
        var diff = Diff("tools/acme-deploy/action.yml", 2, "inputs:", "+  tenant:", "+    required: false", "outputs:", "+  url:", "+    description: Url.");
        Assert.Empty(Build(diff).Changes);
    }

    [Fact]
    public void InputThatBecomesRequired_AndRemovedOutput_Count()
    {
        var diff = Diff("action.yml", 2, "inputs:", "  region:", "-    required: false", "+    required: true", "outputs:", "-  url:", "-    description: Url.");
        var impact = Build(diff);
        Assert.Equal(1, Count(impact, CallerImpactCodes.InputBecomesRequired));
        Assert.Equal(1, Count(impact, CallerImpactCodes.RemovedInputOrOutput));
    }

    [Fact]
    public void RenamedInput_CountsAsRemoved_AndAReindentedInputDoesNot()
    {
        var renamed = Diff("action.yml", 2, "inputs:", "-  region:", "+  location:", "    description: Where.");
        Assert.Equal(1, Count(Build(renamed), CallerImpactCodes.RemovedInputOrOutput));

        var moved = Diff("action.yml", 2, "inputs:", "-  region:   # where", "+  region:");
        Assert.Empty(Build(moved).Changes);
    }

    [Fact]
    public void NewActionFile_HasNoCallersYet()
    {
        var diff = NewFileDiff("action.yml", "name: acme", "inputs:", "  tenant:", "    required: true");
        Assert.Empty(Build(diff).Changes);
    }

    [Fact]
    public void ReusableWorkflow_RequiredInputAndSecret_FromTheFileAtHead()
    {
        // The hunk starts deep inside on.workflow_call.inputs, so only the file at head places it.
        var head = "name: deploy\non:\n  workflow_call:\n    inputs:\n      region:\n        type: string\n      tenant:\n        type: string\n        required: true\n" +
                   "    secrets:\n      deploy-key:\n        required: true\njobs:\n  run:\n    runs-on: ubuntu-latest\n";
        WriteHead(".github/workflows/deploy.yml", head);
        var diff = Diff(".github/workflows/deploy.yml", 6, "        type: string", "+      tenant:", "+        type: string", "+        required: true", "    secrets:",
            "+      deploy-key:", "+        required: true");
        var impact = Build(diff, repoRoot: _dir);
        Assert.Equal(2, Count(impact, CallerImpactCodes.RequiredInput));

        // Without the checkout the hunk header names only "on:", so the inputs are not placed and nothing counts.
        Assert.Empty(Build(DiffWithContext(".github/workflows/deploy.yml", 6, "on:", "        type: string", "+      tenant:", "+        required: true")).Changes);
    }

    [Fact]
    public void JobOutputsOfAWorkflow_AreNoInterface()
    {
        var diff = Diff(".github/workflows/ci.yml", 1, "jobs:", "  build:", "    outputs:", "-      version:", "+      release:");
        Assert.Empty(Build(diff).Changes);
    }

    [Fact]
    public void HunkHeaderContext_PlacesAnActionHunk_WithoutACheckout()
    {
        var diff = DiffWithContext("action.yml", 8, "inputs:", "    description: Region.", "-  tenant:", "-    description: Tenant.");
        Assert.Equal(1, Count(Build(diff), CallerImpactCodes.RemovedInputOrOutput));
    }

    [Fact]
    public void RenamedPolicyKey_Counts_ButAValueChangeDoesNot()
    {
        var renamed = Diff(".github/eip/policy.yml", 1, "report:", "  securitySurface:", "-    enabled: true", "+    on: true");
        var impact = Build(renamed);
        Assert.Equal(1, Count(impact, CallerImpactCodes.PolicyKey));
        Assert.Equal("1 removed or renamed key of a policy file or schema", impact.Changes.Single().Text);

        var value = Diff(".github/eip/policy.yml", 1, "report:", "  securitySurface:", "-    enabled: true", "+    enabled: false");
        Assert.Empty(Build(value).Changes);
    }

    [Fact]
    public void RemovedPolicySection_CountsOnce()
    {
        var diff = Diff("config/acme-policy.yml", 1, "gate:", "-  legacy:", "-    enabled: true", "-    level: high");
        Assert.Equal(1, Count(Build(diff), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void RemovedListEntry_IsNoChange_WhenTheOtherEntriesKeepItsKeys()
    {
        // At head the list still has an entry with an id and a mode, so no key path is gone.
        WriteHead(".github/eip/policy.yml", "customRules:\n  - id: a\n    mode: error\n");
        var diff = Diff(".github/eip/policy.yml", 1, "customRules:", "  - id: a", "    mode: error", "-  - id: b", "-    mode: warning");
        Assert.Empty(Build(diff, repoRoot: _dir).Changes);
    }

    [Fact]
    public void RemovedListEntry_WithoutTheFileAtHead_StillCounts()
    {
        var diff = Diff(".github/eip/policy.yml", 1, "customRules:", "  - id: a", "    mode: error", "-  - id: b", "-    mode: warning");
        Assert.Equal(2, Count(Build(diff), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void RemovedMappingKey_StillCounts_WithTheFileAtHead()
    {
        WriteHead("config/acme-policy.yml", "gate:\n  level: high\nreport:\n  enabled: true\n");
        var diff = Diff("config/acme-policy.yml", 1, "gate:", "  level: high", "-  legacy: true", "report:");
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void RenamedKeyOfAListEntry_Counts_OnlyWhenNoEntryAtHeadKeepsTheOldKey()
    {
        WriteHead(".github/eip/policy.yml", "customRules:\n  - id: a\n    level: error\n");
        var only = Diff(".github/eip/policy.yml", 1, "customRules:", "  - id: a", "-    mode: error", "+    level: error");
        Assert.Equal(1, Count(Build(only, repoRoot: _dir), CallerImpactCodes.PolicyKey));

        WriteHead(".github/eip/policy.yml", "customRules:\n  - id: a\n    level: error\n  - id: b\n    mode: warning\n");
        var kept = Diff(".github/eip/policy.yml", 1, "customRules:", "  - id: a", "-    mode: error", "+    level: error", "  - id: b", "    mode: warning");
        Assert.Empty(Build(kept, repoRoot: _dir).Changes);
    }

    [Fact]
    public void AddedMapping_IsNotTheParentOfRemovedLines()
    {
        // The removed level sat under legacy, not under the added modern section, so it is removed even though modern.level is added.
        var diff = Diff("config/acme-policy.yml", 1, "gate:", "  legacy:", "+  modern:", "-    level: high", "+    level: high");
        Assert.Equal(1, Count(Build(diff), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void RemovedMapping_IsNotTheParentOfAddedLines()
    {
        // The new side puts region under inputs, next to token: a new required input. The removed outputs mapping above it is not its parent, so the
        // removed output counts once and region is not taken for an output.
        var diff = Diff("action.yml", 1, "inputs:", "  token:", "    description: The token", "-outputs:", "-  result:", "+  region:", "+    required: true");
        var impact = Build(diff);
        Assert.Equal(1, Count(impact, CallerImpactCodes.RequiredInput));
        Assert.Equal(1, Count(impact, CallerImpactCodes.RemovedInputOrOutput));
    }

    [Fact]
    public void KeyWithADot_IsNotTheSamePathAsTheNestedKey()
    {
        // At head gate holds legacy; the literal key "gate.legacy" that the change removes is another key.
        WriteHead("config/acme-policy.yml", "gate:\n  legacy: true\n");
        var diff = Diff("config/acme-policy.yml", 1, "gate:", "  legacy: true", "-gate.legacy: true");
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));

        // Without the file at head, removing gate.legacy and adding the literal key is a rename.
        var renamed = Diff("config/acme-policy.yml", 1, "gate:", "-  legacy: true", "+gate.legacy: true");
        Assert.Equal(1, Count(Build(renamed), CallerImpactCodes.PolicyKey));
    }

    [Theory]
    [InlineData("\"first line", "    legacy: example\"")]
    [InlineData("'it''s the first line", "    legacy: example'")]
    [InlineData("&note \"first line", "    legacy: example\"")]
    [InlineData("!!str 'first line", "    legacy: example'")]
    public void LineInsideAQuotedStringAtHead_IsNoKey(string opening, string closing)
    {
        // The quoted value of note runs over two lines; its second line looks like gate.legacy but is text.
        WriteHead("config/acme-policy.yml", $"gate:\n  level: high\n  note: {opening}\n{closing}\n");
        var diff = Diff("config/acme-policy.yml", 1, "gate:", "  level: high", "-  legacy: true", $"  note: {opening}", closing);
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void QuotedStringThatNeverCloses_FallsBackToTheCountWithoutTheFileAtHead()
    {
        WriteHead(".github/eip/policy.yml", "customRules:\n  - id: a\n    mode: error\nnote: \"open\n");
        var diff = Diff(".github/eip/policy.yml", 1, "customRules:", "  - id: a", "    mode: error", "-  - id: b", "-    mode: warning");
        Assert.Equal(2, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void QuoteInsideABlockScalar_OpensNoQuotedValue()
    {
        // The block scalar of msg is text, so its unclosed quote does not hide the keys below it.
        WriteHead("config/acme-policy.yml", "msg: |\n  Example: \"unterminated\ngate:\n  level: 1\n");
        var diff = Diff("config/acme-policy.yml", 3, "gate:", "  level: 1", "-  legacy: true");
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void QuoteInsideAnAnchoredOrTaggedBlockScalar_OpensNoQuotedValue()
    {
        // An anchor (&m) or a tag (!!str) before | or > still opens a block scalar, so the quotes in its text open and close nothing.
        WriteHead("config/acme-policy.yml", "msg: &m |\n  Example: \"unterminated\ngate:\n  level: 1\nmsg2: |\n  closes\"\nz: 1\n");
        var anchored = Diff("config/acme-policy.yml", 3, "gate:", "  level: 1", "-  legacy: true");
        Assert.Equal(1, Count(Build(anchored, repoRoot: _dir), CallerImpactCodes.PolicyKey));

        WriteHead("config/acme-policy.yml", "a: !!str >\n  Example: \"unterminated\ngate:\n  level: 1\nmsg2: |\n  closes\"\nz: 1\n");
        var tagged = Diff("config/acme-policy.yml", 3, "gate:", "  level: 1", "-  legacy: true");
        Assert.Equal(1, Count(Build(tagged, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Theory]
    [InlineData("msg: |")]
    [InlineData("msg: &m |")]
    [InlineData("msg: !!str >-")]
    public void ValueOnlyEditInsideABlockScalar_RemovesNoKey(string opening)
    {
        // The lines of the block scalar are text that only looks like keys, so changing one of them removes no key.
        var diff = Diff("config/acme-policy.yml", 1, opening, "-  legacy: old", "+  replacement: new", "legacy: true");
        Assert.Equal(0, Count(Build(diff), CallerImpactCodes.PolicyKey));

        WriteHead("config/acme-policy.yml", $"{opening}\n  replacement: new\nlegacy: true\n");
        Assert.Equal(0, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Theory]
    [InlineData("  - |")]
    [InlineData("  - &a >-")]
    [InlineData("  - !!str |2+ # note")]
    public void ValueOnlyEditInsideAListEntryBlockScalar_RemovesNoKey(string opening)
    {
        // A list entry can be a block scalar too; its lines are text that only looks like keys, so changing one of them removes no key.
        var diff = Diff("config/acme-policy.yml", 1, "notes:", opening, "-    legacy: old", "+    replacement: new", "other: true");
        Assert.Equal(0, Count(Build(diff), CallerImpactCodes.PolicyKey));

        WriteHead("config/acme-policy.yml", $"notes:\n{opening}\n    replacement: new\nother: true\n");
        Assert.Equal(0, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Theory]
    [InlineData("-  - name: gone", "notes:\n  - |\n    text: a\nother: true\n")]
    [InlineData("-gone: true", "notes:\n  - |\n    text: a\nother: true\n")]
    public void RemovedKeyAfterAListEntryBlockScalar_StillCounts(string removed, string head)
    {
        // The block ends at a line indented no deeper than its dash, so the keys after it are read again.
        var diff = Diff("config/acme-policy.yml", 1, "notes:", "  - |", "    text: a", removed, "other: true");
        Assert.Equal(1, Count(Build(diff), CallerImpactCodes.PolicyKey));

        WriteHead("config/acme-policy.yml", head);
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Theory]
    [InlineData("  - - |", "      ")]
    [InlineData("  - - &a >-", "      ")]
    [InlineData("  - - - !!str |2+ # note", "        ")]
    public void ValueOnlyEditInsideANestedListEntryBlockScalar_RemovesNoKey(string opening, string text)
    {
        // In "- - |" the inner list entry is the block scalar; its lines are text that only looks like keys, so changing one of them removes no key.
        var diff = Diff("config/acme-policy.yml", 1, "notes:", opening, $"-{text}legacy: old", $"+{text}replacement: new", "other: true");
        Assert.Equal(0, Count(Build(diff), CallerImpactCodes.PolicyKey));

        WriteHead("config/acme-policy.yml", $"notes:\n{opening}\n{text}replacement: new\nother: true\n");
        Assert.Equal(0, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Theory]
    [InlineData("-    - name: gone", "notes:\n  - - |\n      text: a\nother: true\n")]
    [InlineData("-gone: true", "notes:\n  - - |\n      text: a\nother: true\n")]
    public void RemovedKeyAfterANestedListEntryBlockScalar_StillCounts(string removed, string head)
    {
        // The block ends at a line indented no deeper than the innermost dash, so the keys after it are read again.
        var diff = Diff("config/acme-policy.yml", 1, "notes:", "  - - |", "      text: a", removed, "other: true");
        Assert.Equal(1, Count(Build(diff), CallerImpactCodes.PolicyKey));

        WriteHead("config/acme-policy.yml", head);
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void ListEntryMappingWithABlockValue_KeepsItsBlockAndTheKeysAfterIt()
    {
        // In "- run: |" the entry is a mapping whose run value is a block scalar: its lines are text, and the next key of the entry is read again.
        var edit = Diff("config/acme-policy.yml", 1, "steps:", "  - run: |", "-      legacy: old", "+      replacement: new", "    name: build");
        Assert.Equal(0, Count(Build(edit), CallerImpactCodes.PolicyKey));

        var removed = Diff("config/acme-policy.yml", 1, "steps:", "  - run: |", "      echo: hi", "-    name: build");
        Assert.Equal(1, Count(Build(removed), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void HunkBelowAQuoteThatNeverCloses_IsPlacedFromTheHunk()
    {
        // At head the quoted value of note never closes, so the file's structure cannot be read; the hunk is read on its own.
        WriteHead("config/acme-policy.yml", "note: \"open\nother:\n  x: 2\n");
        var diff = Diff("config/acme-policy.yml", 2, "other:", "-  w: 1", "  x: 2");
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void FlowStyleEntryAtHead_KeepsTheKeysOfARemovedEntry()
    {
        WriteHead(".github/eip/policy.yml", "customRules:\n  - {id: a, mode: error}\n");
        var diff = Diff(".github/eip/policy.yml", 1, "customRules:", "  - {id: a, mode: error}", "-  - id: b", "-    mode: warning");
        Assert.Empty(Build(diff, repoRoot: _dir).Changes);
    }

    [Fact]
    public void RemovedFlowStyleEntry_CountsItsKeys_AndAFlowMappingValueCountsOnce()
    {
        var entry = Diff(".github/eip/policy.yml", 1, "customRules:", "  - id: a", "-  - {id: b, mode: warning}");
        Assert.Equal(2, Count(Build(entry), CallerImpactCodes.PolicyKey));

        var mapping = Diff("config/acme-policy.yml", 1, "gate:", "-  legacy: {enabled: true, level: high}");
        Assert.Equal(1, Count(Build(mapping), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void OldSideOfALaterHunk_KeepsTheParentsThatAnEarlierHunkRemoved()
    {
        // Hunk 1 renames old to new; hunk 2 removes child, which sat under old. Only the rename counts.
        WriteHead("config/acme-policy.yml", "new:\n  a: 1\n  b: 2\n  c: 3\n  d: 4\n  e: 5\n  f: 6\n  g: 7\n  h: 8\n");
        const string path = "config/acme-policy.yml";
        var diff = $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n" +
            "@@ -1,2 +1,2 @@\n-old:\n+new:\n   a: 1\n" +
            "@@ -8,3 +8,2 @@\n   g: 7\n-  child: 1\n   h: 8\n";
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void MappingWithAnAnchor_IsTheParentOfItsKeys()
    {
        // An anchor (&settings) names the mapping so other places can reuse it; gate is still the parent of legacy.
        WriteHead("config/acme-policy.yml", "gate: &settings\n  level: high\nlegacy: true\n");
        var diff = Diff("config/acme-policy.yml", 1, "gate: &settings", "  level: high", "-  legacy: true", "legacy: true");
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void MappingWithOnlyATag_IsTheParentOfItsKeys()
    {
        // A tag (!!map) names the type of the value; g is still the parent of legacy.
        WriteHead("config/acme-policy.yml", "g: !!map\n  level: high\nlegacy: true\n");
        var diff = Diff("config/acme-policy.yml", 1, "g: !!map", "  level: high", "-  legacy: true", "legacy: true");
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir), CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void RepositoryPolicyFile_IsAPolicyFile_WhateverItsName()
    {
        var diff = Diff("ops/review.yml", 1, "gate:", "-  failThreshold: Major", "+  threshold: Major");
        Assert.Equal(1, Count(Build(diff, policy: "ops/review.yml"), CallerImpactCodes.PolicyKey));
        Assert.Empty(Build(diff).Changes);
    }

    [Fact]
    public void SchemaProperty_Renamed_Counts_ButKeywordsDoNot()
    {
        var diff = Diff("schemas/acme-orders.schema.json", 3, "  \"properties\": {",
            "-    \"region\": {", "-      \"type\": \"string\",", "-      \"description\": \"Region.\"",
            "+    \"location\": {", "+      \"type\": \"string\",", "+      \"description\": \"Where.\"");
        var impact = Build(diff);
        Assert.Equal(1, Count(impact, CallerImpactCodes.PolicyKey));
    }

    [Fact]
    public void NewEnvironmentVariable_Counts_ForEachLanguageForm()
    {
        var diff = Diff("src/acme-orders-web/Settings.cs", 1, "+var url = Environment.GetEnvironmentVariable(\"ACME_ORDERS_URL\");")
                   + Diff("src/acme-orders-web/settings.py", 1, "+region = os.environ.get('ACME_REGION')", "+tenant = os.getenv(\"ACME_TENANT\")")
                   + Diff("src/acme-orders-web/config.ts", 1, "+const key = process.env.ACME_KEY;", "+// process.env.ACME_COMMENTED");
        var impact = Build(diff);
        Assert.Equal(4, Count(impact, CallerImpactCodes.NewEnvironmentVariable));
        Assert.Contains("4 environment variables that the changed code starts to read", impact.Changes.Select(c => c.Text));
    }

    [Fact]
    public void EnvironmentVariable_MovedOrStillRead_IsNoChange_AndOneNoLongerReadCounts()
    {
        var moved = Diff("src/a.ts", 1, "-const key = process.env.ACME_KEY;") + Diff("src/b.ts", 1, "+const key = process.env.ACME_KEY;");
        Assert.Empty(Build(moved).Changes);

        var context = Diff("src/a.ts", 1, "const a = process.env.ACME_KEY;", "+const b = process.env.ACME_KEY;");
        Assert.Empty(Build(context).Changes);

        var gone = Diff("src/a.ts", 1, "-const old = process.env.ACME_OLD;");
        Assert.Equal(1, Count(Build(gone), CallerImpactCodes.RemovedEnvironmentVariable));

        // The file at head still reads ACME_OLD further down, so the change does not stop reading it.
        WriteHead("src/a.ts", "const x = 1;\nconst again = process.env.ACME_OLD;\n");
        Assert.Empty(Build(gone, repoRoot: _dir).Changes);

        // The file at head reads ACME_KEY twice and the change adds one read, so the name was there before.
        WriteHead("src/c.ts", "const a = process.env.ACME_KEY;\nconst b = process.env.ACME_KEY;\n");
        Assert.Empty(Build(Diff("src/c.ts", 2, "+const b = process.env.ACME_KEY;"), repoRoot: _dir).Changes);
    }

    [Theory]
    [InlineData("src/a.ts", "+console.log(\"set process.env.ACME_TOKEN first\");")]
    [InlineData("src/a.ts", "+const help = 'read process.env[\"ACME_TOKEN\"] at start';")]
    [InlineData("src/a.py", "+print(\"call os.getenv('ACME_TOKEN') first\")")]
    [InlineData("src/a.py", "+print(f\"{{os.environ['ACME_TOKEN']}}\")")]
    [InlineData("src/A.cs", "+var help = \"set Environment.GetEnvironmentVariable(\\\"ACME_TOKEN\\\") first\";")]
    [InlineData("src/A.cs", "+var help = $\"value: {{Environment.GetEnvironmentVariable(\\\"X\\\")}}\".Replace(\"process.env.ACME_TOKEN\", \"\");")]
    [InlineData("src/a.py", "+print(f\"{value:os.getenv('ACME_TOKEN')}\")")]
    public void VariableNameInsideAString_IsNoRead(string file, string line)
    {
        Assert.Empty(Build(Diff(file, 1, line)).Changes);
    }

    [Theory]
    [InlineData("src/a.ts", "+const key = process.env.ACME_TOKEN ?? \"none\";")]
    [InlineData("src/a.ts", "+const url = `${process.env.ACME_TOKEN}/v1`;")]
    [InlineData("src/a.ts", "+const url = `${a ? \"x\" : process.env.ACME_TOKEN}/v1`;")]
    [InlineData("src/a.ts", "+log(\"before\", process.env.ACME_TOKEN, 'after');")]
    [InlineData("src/a.py", "+region = os.environ['ACME_TOKEN']")]
    [InlineData("src/a.py", "+print(f\"{os.environ['ACME_TOKEN']}\")")]
    [InlineData("src/A.cs", "+var token = Environment.GetEnvironmentVariable(\"ACME_TOKEN\");")]
    [InlineData("src/A.cs", "+var text = $\"token {Environment.GetEnvironmentVariable(\"ACME_TOKEN\")}\";")]
    [InlineData("src/a.rb", "+puts \"token #{ENV['ACME_TOKEN']}\"")]
    [InlineData("src/a.rs", "+fn token<'a>(x: &'a str) -> String { env::var(\"ACME_TOKEN\").unwrap() }")]
    [InlineData("src/A.cs", "+var p = @\"C:\\temp\\\"; var x = Environment.GetEnvironmentVariable(\"HOME\");")]
    [InlineData("src/A.cs", "+var p = @\"say \"\"hi\"\" \\\"; var x = Environment.GetEnvironmentVariable(\"HOME\");")]
    [InlineData("src/a.go", "+re := `\\d+\\`; v := os.Getenv(\"HOME\")")]
    [InlineData("src/a.rs", "+if c == '\"' { let v = env::var(\"HOME\"); }")]
    [InlineData("src/A.cs", "+var t = $\"\"\"{Environment.GetEnvironmentVariable(\"HOME\")}\"\"\";")]
    [InlineData("src/a.ts", "+line two` + process.env.HOME;")]
    [InlineData("src/a.py", "+\"\"\" + os.environ[\"HOME\"]")]
    [InlineData("src/a.ts", "+const t = \"#{\" + process.env.HOME;")]
    [InlineData("src/a.ts", "+const v = /* it's */ process.env.HOME;")]
    [InlineData("src/A.kt", "+val s = \"${System.getenv(\"HOME\")}\"")]
    [InlineData("src/a.groovy", "+def s = \"${System.getenv(\"HOME\")}\"")]
    [InlineData("src/a.py", "+print(f\"{value:'{os.getenv('ACME_TOKEN')}'}\")")]
    [InlineData("src/a.py", "+print(f\"{value:>{len(x)}} {os.environ['ACME_TOKEN']}\")")]
    public void RealRead_StillCounts_NextToStrings(string file, string line)
    {
        Assert.Equal(1, Count(Build(Diff(file, 1, line)), CallerImpactCodes.NewEnvironmentVariable));
    }

    // A line that uses a string form that can run over several lines may start or end inside a string of another line, so it is never masked: every
    // read on it counts, also one that is really text.
    [Theory]
    [InlineData("src/a.ts", "+end`; const key = process.env.ACME_TOKEN; const tail = `more")]
    [InlineData("src/a.ts", "+const help = `set process.env.ACME_TOKEN first`;")]
    [InlineData("src/a.go", "+fmt.Println(`run os.Getenv(\"ACME_TOKEN\") first`)")]
    [InlineData("src/a.rs", "+let help = r#\"call env::var(\"ACME_TOKEN\") first\"#;")]
    [InlineData("src/a.py", "+help = \"\"\"call os.getenv('ACME_TOKEN') first\"\"\"")]
    [InlineData("src/A.cs", "+var help = @\"set process.env.ACME_TOKEN first\";")]
    [InlineData("src/a.rb", "+puts \"call ENV['ACME_TOKEN'] first\"")]
    public void StringFormThatCanSpanLines_IsNeverMasked(string file, string line)
    {
        Assert.Equal(1, Count(Build(Diff(file, 1, line)), CallerImpactCodes.NewEnvironmentVariable));
    }

    // Builds the change with every line added at line 1, with no checkout and with the same lines as the file at the head commit: the new-variable count of each.
    private (int WithoutCheckout, int WithHead) CountBoth(string file, params string[] lines)
    {
        var diff = Diff(file, 1, lines.Select(l => "+" + l).ToArray());
        WriteHead(file, string.Join("\n", lines) + "\n");
        var head = CommitHead();
        return (Count(Build(diff), CallerImpactCodes.NewEnvironmentVariable), Count(Build(diff, repoRoot: _dir, headSha: head), CallerImpactCodes.NewEnvironmentVariable));
    }

    [Fact]
    public void MergeCheckout_DoesNotHideARead_TheStateComesFromTheHeadCommit()
    {
        // The head commit reads ACME_TOKEN in code. The checkout is a test merge in which the target branch opens a triple-quoted string above it.
        WriteHead("src/a.py", "a = 1\nb = 2\nregion = os.getenv('ACME_TOKEN')\n");
        var head = CommitHead();
        WriteHead("src/a.py", "a = \"\"\"\nb = 2\nregion = os.getenv('ACME_TOKEN')\n\"\"\"\n");
        var diff = Diff("src/a.py", 3, "+region = os.getenv('ACME_TOKEN')");
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir, headSha: head), CallerImpactCodes.NewEnvironmentVariable));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("HEAD")]
    [InlineData("0123456789abcdef0123456789abcdef01234567")]
    public void HeadCommitMissingMalformedOrNotFound_ReadsTheLinesOnTheirOwn(string? headSha)
    {
        // Read on its own, the line holds a triple quote, so its read counts; only the state of the head commit would make it text.
        WriteHead("src/a.py", "help = \"\"\"start\nos.getenv('ACME_TOKEN') is read\"\"\"\n");
        CommitHead();
        var diff = Diff("src/a.py", 1, "+help = \"\"\"start", "+os.getenv('ACME_TOKEN') is read\"\"\"");
        Assert.Equal(1, Count(Build(diff, repoRoot: _dir, headSha: headSha), CallerImpactCodes.NewEnvironmentVariable));
    }

    [Fact]
    public void TemplateOverThreeLines_RealReadAfterItCounts_AndAReadInsideItIsText()
    {
        // A template opened on line 1 and closed on line 2 before a real read: the read counts. JavaScript and TypeScript are read line by line, so a
        // read inside the template counts too (one too many).
        Assert.Equal((1, 1), CountBoth("src/a.ts", "const help = `start", "end`; const k = process.env.ACME_TOKEN;", "const z = 1;"));
        Assert.Equal((1, 1), CountBoth("src/b.ts", "const help = `start", "process.env.ACME_TOKEN is read`; const z = 1;", "const y = 2;"));
        // A Go raw string carries its state: the read after it counts, and a read inside it is text once the file at head is read.
        Assert.Equal((1, 1), CountBoth("src/a.go", "help := `start", "end`; v := os.Getenv(\"ACME_TOKEN\")", "z := 1"));
        Assert.Equal((1, 0), CountBoth("src/b.go", "help := `start", "os.Getenv(\"ACME_TOKEN\") is read`; z := 1", "y := 2"));
    }

    [Fact]
    public void StringOverSeveralLines_IsMaskedFromTheFileAtHead()
    {
        // A C# verbatim string and a Python triple-quoted string that run over two lines, then a real read.
        Assert.Equal((2, 1), CountBoth("src/A.cs", "var help = @\"first line", "set process.env.ACME_TOKEN first\";", "var real = Environment.GetEnvironmentVariable(\"ACME_REAL\");"));
        Assert.Equal((2, 1), CountBoth("src/a.py", "help = \"\"\"first", "call os.getenv('ACME_TOKEN') first\"\"\"", "region = os.getenv('ACME_REAL')"));
        // A block comment over several lines leaves the string state as it was: the quote in it opens nothing.
        Assert.Equal((1, 1), CountBoth("src/C.cs", "var a = 1; /* it's", "still a comment */ var k = Environment.GetEnvironmentVariable(\"ACME_TOKEN\");"));
        // A format specification in a triple-quoted f-string runs over two lines: its text is text, and the read below it counts.
        Assert.Equal((2, 1), CountBoth("src/b.py", "help = f\"\"\"{value:>", "{width} os.getenv('ACME_TOKEN') is text}\"\"\"", "region = os.getenv('ACME_REAL')"));
    }

    [Fact]
    public void QuotedStringContinuedWithABackslash_KeepsTheRealReadBetweenTwoStrings()
    {
        // Read on its own, line 2 closes a string and opens another, so it ends balanced and the real read looks like text.
        Assert.Equal((0, 1), CountBoth("src/a.py", "a = 'start\\", "end'; k = os.getenv('ACME_TOKEN'); t = 'x\\", "y'"));
    }

    // Forms the scan does not know, in languages that are read line by line: each read counts, with and without the file at head.
    [Theory]
    [InlineData("src/a.ts", "const r = /`/;", "const k = process.env.ACME_TOKEN;")]
    [InlineData("src/b.ts", "const r = /\"/; const s = \"`\";", "const k = process.env.ACME_TOKEN;")]
    [InlineData("src/c.ts", "const r = /[/*]/;", "const k = process.env.ACME_TOKEN;")]
    [InlineData("src/d.tsx", "const p = <p>Use ` here</p>;", "const k = process.env.ACME_TOKEN;")]
    [InlineData("src/e.rs", "/* outer /* inner */ \" */", "let v = env::var(\"ACME_TOKEN\");")]
    [InlineData("src/Q.cs", "var q = @\"\"\"\";", "var x = Environment.GetEnvironmentVariable(\"ACME_TOKEN\");")]
    [InlineData("src/R.cs", "#region Use @\"paths", "var k = process.env.ACME_TOKEN;")]
    public void UnknownStringForm_DoesNotHideTheReadBelow(string file, string first, string second)
    {
        Assert.Equal((1, 1), CountBoth(file, first, second));
    }

    [Fact]
    public void VerbatimStringOfOneQuote_IsNoRawString()
    {
        // @"""" closes on its line, so the next line of the file starts in code.
        string[] head = ["var q = @\"\"\"\";", "var t = 1;"];
        Assert.False(SourceStringScan.FileState.Of(head, "src/Q.cs")!.MaskAt(1, head[1])![0]);
        Assert.Equal(1, Count(Build(Diff("src/Q.cs", 1, "+var q = @\"\"\"\"; var x = Environment.GetEnvironmentVariable(\"ACME_TOKEN\");")), CallerImpactCodes.NewEnvironmentVariable));
    }

    [Fact]
    public void FileAtHeadThatDoesNotFit_FallsBackToTheLineOnItsOwn()
    {
        var lines = new[] { "+help = \"\"\"start", "+os.getenv('ACME_TOKEN') is read\"\"\"" };
        // The file at head has one more line at the top, so line 2 of the hunk is not line 2 of the file: the line is read on its own and its read counts.
        WriteHead("src/a.py", "pad = 1\nhelp = \"\"\"start\nos.getenv('ACME_TOKEN') is read\"\"\"\n");
        Assert.Equal(1, Count(Build(Diff("src/a.py", 1, lines), repoRoot: _dir, headSha: CommitHead()), CallerImpactCodes.NewEnvironmentVariable));
        // A line above the hunk is over the length limit, so the state below it is unknown.
        WriteHead("src/b.py", "s = '" + new string('x', SafeFileReader.MaxLineLength) + "'\nhelp = \"\"\"start\nos.getenv('ACME_TOKEN') is read\"\"\"\n");
        Assert.Equal(1, Count(Build(Diff("src/b.py", 2, lines), repoRoot: _dir, headSha: CommitHead()), CallerImpactCodes.NewEnvironmentVariable));
        // A line that ends inside a plain string with no backslash leaves the state unknown from there on.
        WriteHead("src/c.py", "s = \"unclosed\nhelp = \"\"\"start\nos.getenv('ACME_TOKEN') is read\"\"\"\n");
        Assert.Equal(1, Count(Build(Diff("src/c.py", 2, lines), repoRoot: _dir, headSha: CommitHead()), CallerImpactCodes.NewEnvironmentVariable));
        // A removed line is not in the file at head, so it is read on its own.
        WriteHead("src/d.py", "help = \"\"\"start\nend\"\"\"\n");
        var removed = Diff("src/d.py", 1, "help = \"\"\"start", "-os.getenv('ACME_OLD') is text", "end\"\"\"");
        Assert.Equal(1, Count(Build(removed, repoRoot: _dir, headSha: CommitHead()), CallerImpactCodes.RemovedEnvironmentVariable));
    }

    // The time to walk the string state of a file of the test folder over every line, in this process. The git read of the head commit runs other
    // processes, so it is left out: a busy machine would slow it, not the scan.
    private TimeSpan TimeToScan(string file)
    {
        var lines = File.ReadAllText(Path.Combine(_dir, file)).Split('\n');
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var state = SourceStringScan.FileState.Of(lines, file)!;
        for (var i = 0; i < lines.Length; i++)
            state.MaskAt(i, lines[i]);
        return watch.Elapsed;
    }

    [Fact]
    public void WholeFileState_OfALargeFile_StaysFast()
    {
        // About 100,000 characters: one triple-quoted string over 2,000 lines, each holding a read in its text, and a line of 100,000 characters at the end.
        var lines = Enumerable.Range(0, 2_000).Select(i => $"os.getenv('ACME_{i % 50}') is text in the string {i,6}").Prepend("help = \"\"\"start").Append("\"\"\"").ToList();
        WriteHead("src/big.py", string.Join("\n", lines) + "\n" + new string('"', 100_000) + "\n");
        var diff = Diff("src/big.py", 1, lines.Select(l => "+" + l).ToArray());
        var impact = Build(diff, repoRoot: _dir, headSha: CommitHead());
        Assert.DoesNotContain(impact.Changes, c => c.Code == CallerImpactCodes.NewEnvironmentVariable);
        Assert.True(TimeToScan("src/big.py") is var elapsed && elapsed < TimeSpan.FromSeconds(1), elapsed.ToString());
    }

    // Lines that each open more strings and holes: past the most open frames that the state carries, the lines below are read on their own, so the
    // scan stays fast, its memory stays bounded, and the read at the end counts.
    [Theory]
    [InlineData("src/deep.py", "f\"\"\"{", 8_000, "region = os.getenv('ACME_TOKEN')")]
    [InlineData("src/Deep.cs", "$\"\"\"{", 8_000, "var x = Environment.GetEnvironmentVariable(\"ACME_TOKEN\");")]
    [InlineData("src/holes.py", "f\"\"\"{", 64, "region = os.getenv('ACME_TOKEN')")]
    public void ManyNestedHoles_StayFastAndBounded(string file, string opener, int count, string read)
    {
        var lines = Enumerable.Repeat(opener, count).Append(read).ToArray();
        WriteHead(file, string.Join("\n", lines) + "\n");
        var diff = Diff(file, 1, lines.Select(l => "+" + l).ToArray());
        var head = CommitHead();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var impact = Build(diff, repoRoot: _dir, headSha: head);
        Assert.True(TimeToScan(file) is var elapsed && elapsed < TimeSpan.FromSeconds(1), elapsed.ToString());
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 50_000_000, (GC.GetAllocatedBytesForCurrentThread() - before).ToString());
        Assert.Equal(1, Count(impact, CallerImpactCodes.NewEnvironmentVariable));
        // The same opener nested 64 times on one line.
        Assert.Equal((1, 1), CountBoth(file, string.Concat(Enumerable.Repeat(opener, 64)), read));
    }

    [Fact]
    public void LongRunOfDollarSigns_StaysFast_AndTheReadCounts()
    {
        var shortLine = "+var s = " + new string('$', 1_500) + "; var x = Environment.GetEnvironmentVariable(\"ACME_TOKEN\");";
        var longLine = "+var s = " + new string('$', 100_000) + "; var x = Environment.GetEnvironmentVariable(\"ACME_TOKEN\");";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(1, Count(Build(Diff("src/A.cs", 1, shortLine)), CallerImpactCodes.NewEnvironmentVariable));
        Assert.Equal(1, Count(Build(Diff("src/A.cs", 1, longLine)), CallerImpactCodes.NewEnvironmentVariable));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
        Assert.Null(SourceStringScan.StringMask(longLine, "src/A.cs"));
        // A short run that opens no string is passed over at once, so the strings after it are still masked.
        Assert.NotNull(SourceStringScan.StringMask("var s = " + new string('$', 1_500) + "; var t = \"text\";", "src/A.cs"));
    }

    [Fact]
    public void ExampleEnvironmentFile_NewKey_IsANewVariable_AndAConfigurationFile()
    {
        var impact = Build(Diff(".env.example", 1, "ACME_REGION=eu", "+ACME_TENANT=acme-co"));
        Assert.Equal(1, Count(impact, CallerImpactCodes.NewEnvironmentVariable));
        Assert.Equal(1, Count(impact, CallerImpactCodes.Configuration));
    }

    [Fact]
    public void Migration_Counts_OncePerMigration()
    {
        var files = new[]
        {
            "src/Acme.Orders/Migrations/20261201_AddRegion.cs", "src/Acme.Orders/Migrations/20261201_AddRegion.Designer.cs",
            "src/Acme.Orders/Migrations/OrdersContextModelSnapshot.cs", "db/V2__add_region.sql", "db/0002_region.up.sql", "alembic/versions/abc_region.py"
        };
        var impact = Build("", files: files);
        Assert.Equal(4, Count(impact, CallerImpactCodes.DatabaseMigration));
        Assert.Equal("4 database migrations", impact.Changes.Single().Text);
    }

    [Theory]
    [InlineData("Dockerfile", true)]
    [InlineData("services/api/Dockerfile.prod", true)]
    [InlineData("docker-compose.override.yml", true)]
    [InlineData("deploy/acme-orders.yaml", true)]
    [InlineData("infra/main.bicep", true)]
    [InlineData("terraform/vars.tfvars", true)]
    [InlineData("fly.toml", true)]
    [InlineData(".github/workflows/deploy.yml", false)]
    [InlineData("src/acme-orders-web/deployer.ts", false)]
    public void DeploymentFile_Rules(string path, bool expected) => Assert.Equal(expected, CallerImpactBuilder.IsDeploymentFile(path));

    [Theory]
    [InlineData("src/Acme.Orders/appsettings.Production.json", true)]
    [InlineData("config/orders.yml", true)]
    [InlineData("web.config", true)]
    [InlineData("setup.cfg", true)]
    [InlineData("src/main/resources/application.properties", true)]
    [InlineData("package.json", false)]
    [InlineData("packages.config", false)]
    [InlineData("tsconfig.json", false)]
    [InlineData(".github/eip/policy.yml", false)]
    [InlineData("schemas/acme.schema.json", false)]
    [InlineData("deploy/config/values.yaml", false)]
    public void ConfigurationFile_Rules(string path, bool expected) => Assert.Equal(expected, CallerImpactBuilder.IsConfigurationFile(path));

    [Fact]
    public void TestAndDocumentationFiles_NeverCount()
    {
        var diff = Diff("tests/Acme.Orders.Tests/SettingsTests.cs", 1, "+var url = Environment.GetEnvironmentVariable(\"ACME_TEST_URL\");", "+public class SettingsTests {")
                   + Diff("docs/deploy/action.yml", 1, "inputs:", "-  region:");
        var files = new[] { "tests/Acme.Orders.Tests/SettingsTests.cs", "docs/deploy/action.yml", "tests/fixtures/appsettings.json", "tests/Migrations/V1__seed.sql" };
        Assert.Empty(Build(diff, files: files).Changes);
    }

    [Fact]
    public void SeveralKinds_ComeInTheirOrder_AndTheLineSumsTheCounts()
    {
        var diff = Diff("action.yml", 2, "inputs:", "+  tenant:", "+    required: true") + Diff(".github/eip/policy.yml", 1, "gate:", "-  old: 1", "+  new: 1");
        var impact = Build(diff, files: ["action.yml", ".github/eip/policy.yml", "Dockerfile"]);
        Assert.Equal(new[] { CallerImpactCodes.RequiredInput, CallerImpactCodes.PolicyKey, CallerImpactCodes.Deployment }, impact.Changes.Select(c => c.Code).ToArray());
        Assert.Equal(3, impact.Total);
        Assert.StartsWith("**Callers and operators:** 3 changes (1 new required input of an action or reusable workflow; 1 removed or renamed key of a policy file or schema; 1 changed deployment file).",
            CallerImpactMarkdown.Line(impact));
    }

    [Fact]
    public void AiReading_SaysWhyItIsNotChecked()
    {
        Assert.Equal(CallerImpactMarkdown.AiOff, Build("").AiReading);
        Assert.Equal(CallerImpactMarkdown.AiNotBuilt, Build("", aiOn: true).AiReading);
        Assert.EndsWith("AI reading: not checked (the AI review does not read the impact on callers and operators).", CallerImpactMarkdown.Line(Build("", aiOn: true)));
    }

    [Fact]
    public void ReadCap_StopsReadingTheCheckout()
    {
        var rules = new CallerImpactFileRules(_dir, null);
        for (var i = 0; i <= CallerImpactBuilder.MaxFilesRead; i++)
            WriteHead($"src/s{i}.ts", "const v = 1;\n");
        for (var i = 0; i < CallerImpactBuilder.MaxFilesRead; i++)
            Assert.NotNull(rules.HeadLines($"src/s{i}.ts"));
        Assert.Null(rules.HeadLines($"src/s{CallerImpactBuilder.MaxFilesRead}.ts"));
        // A file read before the cap is still served from what was read.
        Assert.NotNull(rules.HeadLines("src/s0.ts"));
        Assert.Null(new CallerImpactFileRules(null, null).HeadLines("src/s0.ts"));
    }

    [Fact]
    public void APatternPastItsTimeLimit_IsCounted_AndRecorded()
    {
        var timeouts = new CallerImpactTimeouts();
        var slow = new System.Text.RegularExpressions.Regex("^(a+)+$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(1));
        Assert.Null(timeouts.Match(slow, new string('a', 5000) + "!"));
        Assert.Empty(timeouts.Matches(slow, new string('a', 5000) + "!"));
        Assert.Equal(2, timeouts.Count);
        var limits = new ReviewHost.Contracts.AnalysisLimits();
        CallerImpactBuilder.RecordTimeouts(timeouts.Count, limits);
        var entry = Assert.Single(limits.Snapshot());
        Assert.Equal((CallerImpactBuilder.LimitArea, ReviewHost.Contracts.AnalysisLimitKinds.Timeout, 2), (entry.Area, entry.Kind, entry.Count));
        CallerImpactBuilder.RecordTimeouts(0, limits);
        Assert.Single(limits.Snapshot());

        // A run whose patterns all finish in time records nothing.
        var quiet = new ReviewHost.Contracts.AnalysisLimits();
        CallerImpactBuilder.Build(new CallerImpactInput(["src/a.ts"], Diff("src/a.ts", 1, "+const k = process.env.ACME_KEY;"), false, Limits: quiet));
        Assert.True(quiet.IsEmpty);
    }

    [Fact]
    public void LargeChange_StaysFast()
    {
        var lines = Enumerable.Range(0, 20_000).Select(i => $"+  key{i}: value").Prepend("gate:").ToArray();
        var diff = Diff(".github/eip/policy.yml", 1, lines) + Diff("src/big.ts", 1, Enumerable.Range(0, 20_000).Select(i => $"+const v{i} = process.env.ACME_{i % 50};").ToArray());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var impact = Build(diff);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
        Assert.Equal(50, Count(impact, CallerImpactCodes.NewEnvironmentVariable));
    }

    [Fact]
    public void SecuritySurface_CarriesTheLine_UnderTheFoldedRating()
    {
        var surface = SecuritySurfaceBuilder.Build(new SecuritySurfaceInput(["db/V3__orders.sql"], null, [], false));
        Assert.Equal(1, surface.CallerImpact!.Total);
        var lines = new List<string>();
        SecuritySurfaceMarkdown.AppendSection(lines, surface);
        var details = lines.IndexOf("</details>");
        Assert.Equal("", lines[details + 1]);
        Assert.Equal("**Callers and operators:** 1 change (1 database migration). AI reading: not checked (AI review is off).", lines[details + 2]);
        Assert.Equal(SecuritySurfaceMarkdown.EndMarker, lines[details + 3]);
    }
}
