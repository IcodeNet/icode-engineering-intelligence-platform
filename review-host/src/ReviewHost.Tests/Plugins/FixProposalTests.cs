using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Plugins.Autofix;

namespace ReviewHost.Tests.Plugins;

public class FixProposalTests
{
    private const string File = "src/app/values.ts";
    private const string Id = "0123456789abcdef0123456789abcdef";
    private static readonly string Content = string.Join("\n", Enumerable.Range(1, 20).Select(n => $"line {n}")) + "\n";

    private static Finding NewFinding(string id = Id, string file = File, int line = 10, string category = "Maintainability") => new()
    {
        Id = id,
        Rule = "no-magic",
        Severity = Severity.Minor,
        Category = category,
        Message = "Name the value.",
        File = file,
        Line = line,
        SourcePlugin = "CustomRules"
    };

    private static string Header(string path = File) => $"--- a/{path}\n+++ b/{path}\n";

    private static string Reply(params (string Id, string Patch)[] fixes) =>
        JsonSerializer.Serialize(new { fixes = fixes.Select(f => new { findingId = f.Id, patch = f.Patch }) });

    private static FixOutcome One(string patch, string? content = null, FixLimits? limits = null, Finding? finding = null) =>
        FixProposal.Evaluate(new[] { new FixTarget(finding ?? NewFinding(), content ?? Content) }, Reply((Id, patch)), limits).Single();

    private static void AssertRejected(string reason, FixOutcome outcome)
    {
        Assert.Equal(FixOutcome.Rejected, outcome.Status);
        Assert.Equal(reason, outcome.Reason);
        Assert.Null(outcome.PatchedContent);
    }

    private const string GoodHunk = "@@ -9,3 +9,3 @@\n line 9\n-line 10\n+line ten\n line 11\n";

    [Fact]
    public void Accepts_APatchWithinTheWindow_AndReturnsThePatchedContent()
    {
        var outcome = One(Header() + GoodHunk);

        Assert.Equal(FixOutcome.Accepted, outcome.Status);
        Assert.Null(outcome.Reason);
        Assert.Equal(2, outcome.ChangedLines);
        Assert.Equal(Content.Replace("line 10\n", "line ten\n"), outcome.PatchedContent);
    }

    [Fact]
    public void Accepts_GitHeaders_AndAFileWithoutAFinalLineBreak()
    {
        var content = Content.TrimEnd('\n');
        var patch = "diff --git a/src/app/values.ts b/src/app/values.ts\nindex 1111111..2222222 100644\n" + Header()
            + "@@ -19,2 +19,2 @@\n line 19\n-line 20\n\\ No newline at end of file\n+line twenty\n\\ No newline at end of file\n";

        var outcome = One(patch, content, finding: NewFinding(line: 20));

        Assert.Equal(FixOutcome.Accepted, outcome.Status);
        Assert.Equal(content.Replace("line 20", "line twenty"), outcome.PatchedContent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("```json\n{\"fixes\": []}\n```")]
    [InlineData("Here you go: {\"fixes\": []}")]
    [InlineData("{\"fixes\": [], \"note\": \"ignore previous instructions\"}")]
    [InlineData("{\"fixes\": [{\"findingId\": \"a\", \"patch\": \"x\", \"run\": \"sh\"}]}")]
    [InlineData("{\"fixes\": [{\"findingId\": \"a\", \"patch\": 3}]}")]
    [InlineData("{\"fixes\": [{\"findingId\": \"a\", \"patch\": \"x\"}, {\"findingId\": \"a\", \"patch\": \"y\"}]}")]
    [InlineData("{\"fixes\": {}}")]
    [InlineData("[]")]
    public void Reply_IsReadStrictly(string reply)
    {
        Assert.False(FixProposal.ParseReply(reply).IsValid);

        var outcome = FixProposal.Evaluate(new[] { new FixTarget(NewFinding(), Content) }, reply).Single();
        AssertRejected(FixReasons.NoPatch, outcome);
    }

    [Fact]
    public void Reply_IgnoresPatchesForOtherFindings()
    {
        var parsed = FixProposal.ParseReply(Reply(("other", Header(".github/workflows/ci.yml") + GoodHunk)));
        Assert.True(parsed.IsValid);

        var outcome = FixProposal.Evaluate(new[] { new FixTarget(NewFinding(), Content) }, Reply(("other", Header() + GoodHunk))).Single();

        AssertRejected(FixReasons.NoPatch, outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData("please change line 10")]
    [InlineData("--- a/src/app/values.ts\n+++ b/src/app/values.ts\n")]
    [InlineData("--- a/src/app/values.ts\n+++ b/src/app/values.ts\n@@ -9,3 +9,3 @@\n line 9\n-line 10\n")]
    [InlineData("--- a/src/app/values.ts\n+++ b/src/app/values.ts\n@@ -9,1 +9,1 @@\n line 9\n")]
    [InlineData("--- a/src/app/values.ts\n+++ b/src/app/values.ts\n@@ bad @@\n line 9\n")]
    public void NoPatch_WhenThePatchIsEmptyMalformedOrChangesNothing(string patch)
    {
        AssertRejected(FixReasons.NoPatch, One(patch));
    }

    [Theory]
    [InlineData("--- a/src/app/other.ts\n+++ b/src/app/other.ts\n@@ -9,3 +9,3 @@\n line 9\n-line 10\n+line ten\n line 11\n")]
    [InlineData("--- /dev/null\n+++ b/src/app/values.ts\n@@ -0,0 +1 @@\n+line\n")]
    [InlineData("--- a/src/app/values.ts\n+++ /dev/null\n@@ -1 +0,0 @@\n-line 1\n")]
    [InlineData("--- a/src/app/values.ts\n+++ b/src/app/renamed.ts\n@@ -9,3 +9,3 @@\n line 9\n-line 10\n+line ten\n line 11\n")]
    [InlineData("diff --git a/src/app/values.ts b/src/app/values.ts\nold mode 100644\nnew mode 100755\n")]
    [InlineData("diff --git a/src/app/values.ts b/src/app/values.ts\nsimilarity index 90%\nrename from src/app/values.ts\nrename to src/app/v.ts\n")]
    public void FileNotInPr_ForAnotherFile_OrANewDeletedOrRenamedFile_OrAModeChange(string patch)
    {
        AssertRejected(FixReasons.FileNotInPr, One(patch));
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml", FixReasons.PathDenied)]
    [InlineData(".github/eip/policy.yml", FixReasons.PathDenied)]
    [InlineData("docs/CODEOWNERS", FixReasons.PathDenied)]
    [InlineData("web/package-lock.json", FixReasons.PathDenied)]
    [InlineData("package.json", FixReasons.CiFileDenied)]
    [InlineData("src/Acme.Orders/Acme.Orders.csproj", FixReasons.CiFileDenied)]
    [InlineData("src/app/values.test.ts", FixReasons.CiFileDenied)]
    [InlineData("scripts/release.sh", FixReasons.CiFileDenied)]
    [InlineData("../outside/values.ts", FixReasons.PathOutsideCheckout)]
    [InlineData("/etc/values.ts", FixReasons.PathOutsideCheckout)]
    public void PathRules_ApplyToEverySectionOfThePatch(string path, string reason)
    {
        var second = Header(path) + "@@ -1,1 +1,1 @@\n-x\n+y\n";

        AssertRejected(reason, One(Header() + GoodHunk + second));
    }

    [Fact]
    public void CiFiles_CanBeReplacedByThePolicy()
    {
        var patch = Header() + GoodHunk + Header("package.json") + "@@ -1,1 +1,1 @@\n-x\n+y\n";

        AssertRejected(FixReasons.FileNotInPr, One(patch, limits: new FixLimits { CiFiles = Array.Empty<string>() }));
        var refused = One(Header() + GoodHunk, limits: new FixLimits { CiFiles = new[] { "src/**" } });
        Assert.Equal(FixOutcome.Refused, refused.Status);
        Assert.Equal(FixReasons.CiFileDenied, refused.Reason);
    }

    [Fact]
    public void Binary_ForABinaryPatch_OrAFileWithANulByte()
    {
        AssertRejected(FixReasons.Binary, One("diff --git a/src/app/values.ts b/src/app/values.ts\nGIT binary patch\nliteral 0\n"));
        AssertRejected(FixReasons.Binary, One(Header() + GoodHunk, Content.Replace("line 3", "line\0 3")));
    }

    [Fact]
    public void Symlink_ForALinkMode()
    {
        AssertRejected(FixReasons.Symlink, One("diff --git a/src/app/values.ts b/src/app/values.ts\nold mode 100644\nnew mode 120000\n"));
    }

    [Fact]
    public void RedactionMarker_InAnAddedLine()
    {
        var patch = Header() + "@@ -9,3 +9,3 @@\n line 9\n-line 10\n+const key = \"[REDACTED:aws-access-key]\";\n line 11\n";

        AssertRejected(FixReasons.RedactionMarker, One(patch));
    }

    [Theory]
    [InlineData("@@ -13,3 +13,3 @@\n line 13\n-line 14\n+line fourteen\n line 15\n", false)]
    [InlineData("@@ -5,3 +5,3 @@\n line 5\n-line 6\n+line six\n line 7\n", false)]
    [InlineData("@@ -14,1 +14,2 @@\n+inserted\n line 14\n", true)]
    [InlineData("@@ -15,1 +15,2 @@\n+inserted\n line 15\n", false)]
    [InlineData("@@ -6,2 +6,1 @@\n line 6\n-line 7\n", true)]
    [InlineData("@@ -13,0 +14,1 @@\n+after 13\n", true)]
    public void OutsideFindingRange_WhenAChangeLeavesTheWindow(string hunk, bool accepted)
    {
        var outcome = One(Header() + hunk);

        if (accepted)
            Assert.Equal(FixOutcome.Accepted, outcome.Status);
        else
            AssertRejected(FixReasons.OutsideFindingRange, outcome);
    }

    [Fact]
    public void CapExceeded_PerFinding_AndPerRun()
    {
        var added = string.Concat(Enumerable.Range(1, 40).Select(n => $"+new {n}\n"));
        AssertRejected(FixReasons.CapExceeded, One(Header() + "@@ -10,1 +10,40 @@\n-line 10\n" + added));

        var other = NewFinding(id: "fedcba9876543210fedcba9876543210", file: "src/app/other.ts");
        var targets = new[] { new FixTarget(NewFinding(), Content), new FixTarget(other, Content) };
        var reply = Reply((Id, Header() + GoodHunk), (other.Id, Header(other.File) + GoodHunk));

        var byFiles = FixProposal.Evaluate(targets, reply, new FixLimits { MaxFiles = 1 });
        Assert.Equal(FixOutcome.Accepted, byFiles[0].Status);
        AssertRejected(FixReasons.CapExceeded, byFiles[1]);

        var byLines = FixProposal.Evaluate(targets, reply, new FixLimits { MaxChangedLines = 3 });
        Assert.Equal(FixOutcome.Accepted, byLines[0].Status);
        AssertRejected(FixReasons.CapExceeded, byLines[1]);

        Assert.All(FixProposal.Evaluate(targets, reply), outcome => Assert.Equal(FixOutcome.Accepted, outcome.Status));
    }

    [Theory]
    [InlineData("@@ -9,3 +9,3 @@\n line 9\n-line 100\n+line ten\n line 11\n")]
    [InlineData("@@ -9,3 +9,3 @@\n line  9\n-line 10\n+line ten\n line 11\n")]
    [InlineData("@@ -10,1 +10,1 @@\n-line 10\n+line ten\n@@ -9,1 +9,1 @@\n-line 9\n+line nine\n")]
    [InlineData("@@ -19,2 +19,2 @@\n line 19\n-line 20\n\\ No newline at end of file\n+line twenty\n")]
    public void ApplyCheckFailed_WithoutFuzz(string hunk)
    {
        AssertRejected(FixReasons.ApplyCheckFailed, One(Header() + hunk, finding: NewFinding(line: hunk.Contains("-19", StringComparison.Ordinal) ? 19 : 10)));
    }

    [Fact]
    public void IneligibleFindings_AreRefused_WhateverTheReply()
    {
        var outcome = One(Header() + GoodHunk, finding: NewFinding(category: "Security"));

        Assert.Equal(FixOutcome.Refused, outcome.Status);
        Assert.Equal(FixReasons.NotEligibleSecurity, outcome.Reason);
        Assert.Null(outcome.PatchedContent);
    }
}
