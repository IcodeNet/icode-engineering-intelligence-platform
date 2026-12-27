using System.Text.Json;
using System.Text.RegularExpressions;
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
    [InlineData("{\"fixes\": [{\"findingId\": \"\\ud800\", \"patch\": \"x\"}]}")]
    [InlineData("{\"fixes\": [{\"findingId\": \"a\", \"patch\": \"x\\udc00y\"}]}")]
    [InlineData("{\"fixes\": [{\"\\ud800\": \"a\", \"patch\": \"x\"}]}")]
    [InlineData("{\"\\udfff\": []}")]
    [InlineData("{\"fixes\": [{\"findingId\": \"LONE\", \"patch\": \"x\"}]}")]
    [InlineData("{\"fixes\": [{\"LONE\": \"a\", \"patch\": \"x\"}]}")]
    public void Reply_IsReadStrictly(string reply)
    {
        // LONE stands for a raw lone surrogate, which an attribute argument cannot carry.
        reply = reply.Replace("LONE", "\uD800", StringComparison.Ordinal);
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
    [InlineData("azure-pipelines.yml", FixReasons.PathDenied)]
    [InlineData("Jenkinsfile", FixReasons.PathDenied)]
    [InlineData(".gitlab-ci.yml", FixReasons.PathDenied)]
    [InlineData("web/vite.config.ts", FixReasons.CiFileDenied)]
    [InlineData("jest.config.js", FixReasons.CiFileDenied)]
    [InlineData("web/vite.config.mjs", FixReasons.CiFileDenied)]
    [InlineData("eslint.config.cjs", FixReasons.CiFileDenied)]
    [InlineData("web/vitest.config.mts", FixReasons.CiFileDenied)]
    [InlineData("web/tailwind.config.cts", FixReasons.CiFileDenied)]
    [InlineData("Jenkinsfile.release", FixReasons.PathDenied)]
    [InlineData("ci/Jenkinsfile.nightly", FixReasons.PathDenied)]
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

    [Theory]
    [InlineData("azure-pipelines.yml")]
    [InlineData("deploy/.gitlab-ci.yml")]
    [InlineData("Jenkinsfile")]
    [InlineData("ci/Jenkinsfile.nightly")]
    [InlineData("Azure-Pipelines.yml")]
    [InlineData("azure-pipelines.yaml")]
    [InlineData("build/azure-pipelines-release.yml")]
    [InlineData("azure-pipelines.pr.YAML")]
    [InlineData(".gitlab-ci.yaml")]
    [InlineData("bitbucket-pipelines.yml")]
    [InlineData(".circleci/config.yml")]
    [InlineData("services/api/.circleci/jobs/test.yml")]
    [InlineData(".CircleCI/config.yml")]
    [InlineData(".travis.yml")]
    [InlineData("web/.Travis.yml")]
    public void CiPipelineFiles_StayDenied_WhateverTheCiFilesList(string path)
    {
        foreach (var ciFiles in new[] { Array.Empty<string>(), new[] { "src/**" } })
            Assert.Equal(FixReasons.PathDenied, FixPaths.Check(path, new FixLimits { CiFiles = ciFiles }));
        Assert.DoesNotContain(FixPaths.BuiltInCiFiles, glob => glob.Contains("Jenkinsfile", StringComparison.Ordinal) || glob.Contains("pipelines", StringComparison.Ordinal) || glob.Contains("gitlab", StringComparison.Ordinal));
    }

    [Fact]
    public void CiPipelineFiles_AreMatchedByNameOrFolder_NotByAPartOfAName()
    {
        foreach (var path in new[] { "docs/azure-pipelines.md", "src/travis.yml", "src/circleci/config.yml", "my-bitbucket-pipelines.yml" })
            Assert.False(FixPaths.IsCiPipelineFile(path), path);
    }

    [Theory]
    [InlineData("foo.circleci/x.yml")]
    [InlineData("src/my.circleci/config.yml")]
    [InlineData(".circleci")]
    [InlineData("src/.circleci")]
    public void CircleCiRule_DeniesOnlyWhatIsUnderAFolderNamedExactlyCircleCi(string path)
    {
        // Only a folder named .circleci holds CircleCI configuration; a folder name that ends in it, or a file that is itself named .circleci, is not denied.
        Assert.False(FixPaths.IsCiPipelineFile(path), path);
        Assert.False(FixPaths.IsDenied(path), path);
        Assert.Null(FixPaths.Check(path, new FixLimits { CiFiles = [] }));
    }

    [Fact]
    public void Binary_ForABinaryPatch_OrAFileWithANulByte()
    {
        AssertRejected(FixReasons.Binary, One("diff --git a/src/app/values.ts b/src/app/values.ts\nGIT binary patch\nliteral 0\n"));
        AssertRejected(FixReasons.Binary, One(Header() + GoodHunk, Content.Replace("line 3", "line\0 3")));
    }

    [Fact]
    public void Crlf_KeepsEveryLineEnding_AndAddsLinesWithTheFileEnding()
    {
        var crlf = Content.Replace("\n", "\r\n");
        Assert.Equal(crlf.Replace("line 10\r\n", "line ten\r\n"), One(Header() + GoodHunk, crlf).PatchedContent);

        var mixed = Content.Replace("line 2\n", "line 2\r\n").Replace("line 15\n", "line 15\r\n");
        var outcome = One(Header() + "@@ -9,3 +9,4 @@\n line 9\n-line 10\n+line ten\n+line ten b\n line 11\n", mixed);
        Assert.Equal(mixed.Replace("line 10\n", "line ten\nline ten b\n"), outcome.PatchedContent);
        Assert.Equal(3, outcome.ChangedLines);
    }

    [Fact]
    public void Crlf_FileWithoutAFinalLineBreak_KeepsItsEndings()
    {
        var content = Content.Replace("\n", "\r\n").TrimEnd('\r', '\n');
        var patch = Header() + "@@ -19,2 +19,2 @@\n line 19\n-line 20\n\\ No newline at end of file\n+line twenty\n\\ No newline at end of file\n";

        Assert.Equal(content.Replace("line 20", "line twenty"), One(patch, content, finding: NewFinding(line: 20)).PatchedContent);
    }

    [Fact]
    public void ApplyCheckFailed_ForAnInsertAfterALastLineWithoutALineBreak()
    {
        var content = Content.TrimEnd('\n');
        AssertRejected(FixReasons.ApplyCheckFailed, One(Header() + "@@ -20,0 +21,1 @@\n+line 21\n", content, finding: NewFinding(line: 19)));
        Assert.Equal(FixOutcome.Accepted, One(Header() + "@@ -20,0 +21,1 @@\n+line 21\n", finding: NewFinding(line: 19)).Status);
    }

    [Theory]
    [InlineData("line\u0000 ten")]
    [InlineData("line\r ten")]
    [InlineData("line \u202Eten")]
    [InlineData("line\u200B ten")]
    [InlineData("line \u2066ten")]
    [InlineData("// note\u2028evil();")]
    [InlineData("// note\u2029evil();")]
    [InlineData("// note\u0085evil();")]
    [InlineData("line \u001B[2Kten")]
    [InlineData("line\u0008 ten")]
    [InlineData("line\u007F ten")]
    [InlineData("line\u0080 ten")]
    [InlineData("line\u009B ten")]
    [InlineData("line\u009F ten")]
    [InlineData("line\u0001 ten")]
    [InlineData("line\u001F ten")]
    [InlineData("var \u115F = 1;")]
    [InlineData("var \u1160 = 1;")]
    [InlineData("var \u3164 = 1;")]
    [InlineData("var \uFFA0 = 1;")]
    public void UnsafeCharacter_InAnAddedLine(string added)
    {
        var patch = JsonSerializer.Serialize(new { fixes = new[] { new { findingId = Id, patch = Header() + "@@ -9,3 +9,3 @@\n line 9\n-line 10\n+" + added + "\n line 11\n" } } });

        AssertRejected(FixReasons.UnsafeCharacter, FixProposal.Evaluate(new[] { new FixTarget(NewFinding(), Content) }, patch).Single());
    }

    [Fact]
    public void Tab_InAnAddedLine_IsAccepted()
    {
        Assert.Equal(FixOutcome.Accepted, One(Header() + "@@ -9,3 +9,3 @@\n line 9\n-line 10\n+\tline ten\n line 11\n").Status);
    }

    [Fact]
    public void OneFixPerFile_InARun()
    {
        var second = NewFinding(id: "fedcba9876543210fedcba9876543210", line: 12);
        var targets = new[] { new FixTarget(NewFinding(), Content), new FixTarget(second, Content) };
        var reply = Reply((Id, Header() + GoodHunk), (second.Id, Header() + "@@ -12,1 +12,1 @@\n-line 12\n+line twelve\n"));

        var outcomes = FixProposal.Evaluate(targets, reply);

        Assert.Equal(FixOutcome.Accepted, outcomes[0].Status);
        AssertRejected(FixReasons.OneFixPerFile, outcomes[1]);
        Assert.Null(outcomes[1].Patch);
        Assert.Null(outcomes[1].Path);
    }

    [Fact]
    public void OneFixPerFile_ComparesPathsIgnoringCase()
    {
        var first = NewFinding(file: "src/A.cs");
        var second = NewFinding(id: "fedcba9876543210fedcba9876543210", file: "src/a.cs");
        var targets = new[] { new FixTarget(first, Content), new FixTarget(second, Content) };
        var reply = Reply((first.Id, Header("src/A.cs") + GoodHunk), (second.Id, Header("src/a.cs") + GoodHunk));

        var outcomes = FixProposal.Evaluate(targets, reply);

        Assert.Equal(FixOutcome.Accepted, outcomes[0].Status);
        Assert.Equal("src/A.cs", outcomes[0].Path);
        AssertRejected(FixReasons.OneFixPerFile, outcomes[1]);
    }

    [Fact]
    public void Accepted_ReturnsTheTrimmedValidatedPath()
    {
        var accepted = One(Header() + GoodHunk, finding: NewFinding(file: "  " + File + "\t"));
        Assert.Equal(FixOutcome.Accepted, accepted.Status);
        Assert.Equal(File, accepted.Path);

        Assert.Null(One(Header() + "@@ -9,3 +9,3 @@\n line 9\n-line 100\n+line ten\n line 11\n").Path);
        Assert.Null(One(Header() + GoodHunk, finding: NewFinding(category: "Security")).Path);
    }

    [Fact]
    public void FindingFile_IsTrimmed()
    {
        Assert.Equal(FixOutcome.Accepted, One(Header() + GoodHunk, finding: NewFinding(file: " " + File + " ")).Status);
        Assert.Equal(FixReasons.PathDenied, FixPaths.Check(" .github/workflows/ci.yml ", new FixLimits()));
    }

    [Fact]
    public void Symlink_ForALinkMode()
    {
        AssertRejected(FixReasons.Symlink, One("diff --git a/src/app/values.ts b/src/app/values.ts\nold mode 100644\nnew mode 120000\n"));
        AssertRejected(FixReasons.Symlink, One("diff --git a/src/app/values.ts b/src/app/values.ts\nindex 1111111..2222222 120000\n" + Header() + GoodHunk));
        Assert.Equal(FixOutcome.Accepted, One("diff --git a/src/app/values.ts b/src/app/values.ts\nindex 1111111..2222222 100644\n" + Header() + GoodHunk).Status);
    }

    [Theory]
    [InlineData("index 1111111..2222222 1120000\n")]
    [InlineData("index 1111111..2222222 0100644\n")]
    [InlineData("index 1111111..2222222 +100644\n")]
    [InlineData("index 1111111..2120000\n")]
    public void Symlink_NotForOtherModesOrIds(string indexLine)
    {
        Assert.Equal(FixOutcome.Accepted, One("diff --git a/src/app/values.ts b/src/app/values.ts\n" + indexLine + Header() + GoodHunk).Status);
    }

    [Theory]
    [InlineData("index 1111111..2222222 120000 \n")]
    [InlineData("index 1111111..2222222 120000\t \n")]
    [InlineData("index 1111111..2222222 120000\r\r\n")]
    [InlineData("index 1111111..2222222 120000\r\n")]
    [InlineData("new mode 120000 \r\r\n")]
    [InlineData("index 1111111..2222222 0120000\n")]
    [InlineData("index 1111111..2222222 000120000\n")]
    [InlineData("index 1111111..2222222 +120000\n")]
    [InlineData("index 1111111..2222222 +0120000 \r\n")]
    [InlineData("new mode 0120000\n")]
    [InlineData("old mode +120000\n")]
    public void Symlink_IgnoresTrailingWhiteSpaceAndACarriageReturn_OnTheModeLine(string modeLine)
    {
        AssertRejected(FixReasons.Symlink, One("diff --git a/src/app/values.ts b/src/app/values.ts\n" + modeLine + Header() + GoodHunk));
    }

    [Fact]
    public void Parse_RefusesAPatch_WhenTheHunkHeaderCheckTimesOut()
    {
        var parsed = FixPatch.Parse(Header() + GoodHunk, _ => throw new RegexMatchTimeoutException("@@", "^@@", TimeSpan.FromSeconds(1)));

        Assert.Equal(FixReasons.NoPatch, parsed.Reason);
        Assert.Empty(parsed.Files);
        Assert.Null(FixPatch.Parse(Header() + GoodHunk).Reason);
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
        Assert.Null(byFiles[1].Patch);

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

    // A path that git writes in quotes is decoded as the diff reader decodes it, so a fix for a file whose name holds é or a tab is read; a name that
    // is not valid UTF-8 (the byte 0xFF) stays quoted, and the patch is refused as before.
    [Fact]
    public void Parse_DecodesAQuotedPath_AndStillRefusesANameThatIsNotValidUtf8()
    {
        var parsed = FixPatch.Parse("--- \"a/src/app/caf\\303\\251\\tx.ts\"\n+++ \"b/src/app/caf\\303\\251\\tx.ts\"\n" + GoodHunk);

        Assert.Null(parsed.Reason);
        Assert.Equal("src/app/caf\u00e9\tx.ts", Assert.Single(parsed.Files).Path);
        var lossy = FixPatch.Parse("--- \"a/src/app/bad\\377.ts\"\n+++ \"b/src/app/bad\\377.ts\"\n" + GoodHunk);
        Assert.Equal((FixReasons.NoPatch, "quoted path"), (lossy.Reason, lossy.Detail));
    }
}
