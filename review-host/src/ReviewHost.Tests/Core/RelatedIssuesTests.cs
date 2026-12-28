using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The related issues (<see cref="RelatedIssueReferenceParser"/>, <see cref="RelatedIssuesMarkdown"/>): every reference form of the description, the branch
/// name forms, false matches, code blocks, the split from closing references, the cap and the section of report.md.
/// </summary>
public class RelatedIssuesTests
{
    private const string Repo = "acme-co/acme-orders-web";

    private static int[] Numbers(string? body, string? branch = null, string? title = "Round the totals", string? repo = Repo, string? server = null) =>
        RelatedIssueReferenceParser.Parse(title, body, branch, repo, server, RelatedIssuesMarkdown.MaxItems).Items.Select(i => i.Number).ToArray();

    [Theory]
    [InlineData("Part of #12")]
    [InlineData("part of: #12")]
    [InlineData("Related to #12")]
    [InlineData("Relates to #12")]
    [InlineData("Related: #12")]
    [InlineData("See #12")]
    [InlineData("See also #12")]
    [InlineData("see #12.")]
    [InlineData("Refs #12")]
    [InlineData("Ref: #12")]
    [InlineData("References #12")]
    [InlineData("REFERENCE #12")]
    [InlineData("This is part of\t#12, the rounding work.")]
    [InlineData("Part of acme-co/acme-orders-web#12")]
    [InlineData("Part of ACME-CO/Acme-Orders-Web#12")]
    [InlineData("See https://github.com/acme-co/acme-orders-web/issues/12")]
    [InlineData("- #12")]
    [InlineData("* the rounding of #12")]
    [InlineData("+ #12 and more")]
    [InlineData("1. #12")]
    [InlineData("  2) acme-co/acme-orders-web#12")]
    [InlineData("- [ ] #12")]
    public void EachDescriptionForm_IsRead(string body) => Assert.Equal([12], Numbers(body));

    [Theory]
    [InlineData("#12")]                                              // a bare number outside a list item
    [InlineData("Part of #12a")]                                     // not a number on its own
    [InlineData("Part of #0")]                                       // issue 0
    [InlineData("Part of other-co/other-repo#12")]                   // another repository
    [InlineData("See https://example.com/acme-co/acme-orders-web/issues/12")] // a URL on another host
    [InlineData("See https://github.com/other-co/other-repo/issues/12")]      // another repository's URL
    [InlineData("oversee #12")]                                      // the keyword inside a word
    [InlineData("pre-see #12")]
    [InlineData("See #12/files")]
    [InlineData("- issue&#12;")]                                      // an HTML entity
    [InlineData("- abc#12")]
    [InlineData("- foo/bar/baz#12")]
    [InlineData("See `#12`")]                                        // inline code
    [InlineData("<!-- Part of #12 -->")]                             // an HTML comment
    [InlineData("Part of")]
    public void FalseMatches_AreNotRead(string body) => Assert.Empty(Numbers(body));

    [Fact]
    public void OwnerRepoReferences_NeedTheRunsRepository()
    {
        Assert.Empty(Numbers("Part of acme-co/acme-orders-web#12", repo: null));
        Assert.Equal([12], Numbers("Part of #12", repo: null));
    }

    [Fact]
    public void IssueUrls_FollowTheRunsServer()
    {
        Assert.Equal([12], Numbers("See https://git.acme.test/acme-co/acme-orders-web/issues/12", server: "https://git.acme.test"));
        Assert.Empty(Numbers("See https://github.com/acme-co/acme-orders-web/issues/12", server: "https://git.acme.test"));
    }

    [Theory]
    [InlineData("```\nPart of #12\n```\n")]
    [InlineData("~~~ts\n- #12\n~~~\n")]
    [InlineData("  ```\nSee #12\n  ```\n")]
    [InlineData("````\n```\nSee #12\n```\n````\n")]
    public void ReferencesInCodeBlocks_AreIgnored(string body) => Assert.Empty(Numbers(body));

    [Theory]
    [InlineData("``See #12 `literal` ``")]                 // a code span with a shorter run of backticks in it
    [InlineData("Text `See\n#12` more")]                 // a code span over a line break
    [InlineData("~~~\n~~~not-a-close\nSee #12\n~~~\n")]   // a marker with text after it does not close the block
    [InlineData("```\n``` x\n- #12\n```\n")]
    public void CodeSpansAndFencesThatCommonMarkKeep_AreIgnored(string body) => Assert.Empty(Numbers(body));

    [Fact]
    public void ACodeSpan_DoesNotReachOverABlankLine_OrJoinTheLinesAroundIt()
    {
        Assert.Equal([3], Numbers("A lone ` backtick\n\nPart of #3\n\nand another `\n"));
        Assert.Equal([5], Numbers("`a\nb`\n- #5\n"));
    }

    [Fact]
    public void AClosingFence_MayHaveTrailingSpaces() => Assert.Equal([3], Numbers("```\nSee #9\n```  \t\nSee #3\n"));

    [Theory]
    [InlineData("See #\u0661\u0662")]              // Arabic-Indic digits
    [InlineData("- #\u0661\u0662")]
    [InlineData("Part of acme-co/acme-orders-web#\u0661\u0662")]
    public void NonAsciiDigits_AreNotRead_AndDoNotThrow(string body) => Assert.Empty(Numbers(body));

    [Theory]
    [InlineData("fix/\u0661\u0662-rounding")]
    [InlineData("issue-\u0661\u0662")]
    public void NonAsciiDigitsInTheBranch_AreNotRead_AndDoNotThrow(string branch) => Assert.Null(RelatedIssueReferenceParser.BranchNumber(branch));

    // A closing reference with non-ASCII digits (Arabic-Indic one and two, alone or after an ASCII 1) made the closing reference parser throw
    // FormatException before it read only the ASCII digits 0 to 9; the related issues list reads it on every pull request, so it must not throw.
    [Theory]
    [InlineData("Fixes #\u0661\u0662\nSee #3", "Round the totals")]
    [InlineData("Fixes #1\u0662\nSee #3", "Round the totals")]
    [InlineData("See #3", "Fix #\u0661\u0662: x")]
    public void AClosingReferenceWithNonAsciiDigits_DoesNotThrow_AndTheRelatedIssueIsStillListed(string body, string title) =>
        Assert.Equal([3], Numbers(body, title: title));

    [Theory]
    [InlineData("See #1\u0662")]             // an ASCII digit followed by an Arabic-Indic digit
    [InlineData("See #99999999999")]         // too large for an issue number
    public void ANumberThatIsNotAnIssueNumber_GivesNothing(string body) => Assert.Empty(Numbers(body));

    [Fact]
    public void ABranchNumberFollowedByANonAsciiDigit_GivesNothing() => Assert.Null(RelatedIssueReferenceParser.BranchNumber("fix/1\u0662-x"));

    [Fact]
    public void TextAfterACodeBlock_IsRead()
    {
        Assert.Equal([3, 12], Numbers("```\nSee #9\n```\nSee #3\n~~~\n- #10\n~~~\n- #12\n"));
    }

    [Fact]
    public void AnUnclosedFence_HidesTheRest() => Assert.Equal([3], Numbers("See #3\n```\nSee #12\n"));

    [Theory]
    [InlineData("Fixes #12\nPart of #12")]
    [InlineData("Closes #12\n- #12")]
    [InlineData("resolved: acme-co/acme-orders-web#12\nSee #12")]
    public void ClosingReferences_StaySeparate(string body) => Assert.Empty(Numbers(body));

    [Fact]
    public void AClosingReferenceInTheTitle_IsLeftOutToo() => Assert.Empty(Numbers("See #12", title: "Fix #12: round the totals"));

    [Fact]
    public void ClosingAndRelated_AreKeptApart()
    {
        var body = "Fixes #7\nPart of #3\n- #7 again\n- #5\n";

        Assert.Equal([3, 5], Numbers(body));
        // The closing parser, which the linked issue check uses, still reads only the closing reference.
        Assert.Equal([7], LinkedIssueReferenceParser.Parse(body, Repo).Select(r => r.Number));
    }

    [Theory]
    [InlineData("fix/417-split-reader", 417)]
    [InlineData("refactor/417", 417)]
    [InlineData("417-split-reader", 417)]
    [InlineData("issue-417", 417)]
    [InlineData("issues_417_reader", 417)]
    [InlineData("feature/issue-417-reader", 417)]
    [InlineData("feature/issues/417", 417)]
    [InlineData("gh-417", 417)]
    [InlineData("users/sam/issue417", 417)]
    [InlineData("refs/heads/fix/417-reader", 417)]
    [InlineData("FIX/417.reader", 417)]
    public void BranchNumber_IsRead(string branch, int expected) => Assert.Equal(expected, RelatedIssueReferenceParser.BranchNumber(branch));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("main")]
    [InlineData("release/2026-12")]       // a date after a word that is not a type prefix
    [InlineData("fix/rounding-417")]      // a number that does not start a segment
    [InlineData("fix/v2-reader")]
    [InlineData("fix/0-reader")]
    [InlineData("fix/417abc")]
    [InlineData("fix/417 reader")]        // white space
    [InlineData("fix/417\u202e-reader")]  // a format character
    [InlineData("fix/417\n-reader")]
    public void BranchNumber_FalseMatches_AreNotRead(string? branch) => Assert.Null(RelatedIssueReferenceParser.BranchNumber(branch));

    [Fact]
    public void ALongBranchName_IsNotRead()
    {
        var branch = "fix/417-" + new string('a', RelatedIssueReferenceParser.MaxBranchLength);

        Assert.Null(RelatedIssueReferenceParser.SafeBranch(branch));
        Assert.Null(RelatedIssueReferenceParser.BranchNumber(branch));
        Assert.Null(ChangeTypeBuilder.BranchType(branch));
    }

    [Fact]
    public void DescriptionThenBranch_InOrder_AndOneIssueNamedByBoth()
    {
        var (items, beyond) = RelatedIssueReferenceParser.Parse("Split the reader", "See #9\nPart of #41\n", "refactor/41-split", Repo, null, 10);

        Assert.Equal(0, beyond);
        Assert.Equal([new RelatedIssue(9, RelatedIssueSources.Description), new RelatedIssue(41, RelatedIssueSources.Description | RelatedIssueSources.Branch)], items);
    }

    [Fact]
    public void TheBranchNumber_IsLeftOutWhenTheDescriptionClosesIt() => Assert.Empty(Numbers("Fixes #12", "fix/12-rounding"));

    [Fact]
    public void TheList_IsCapped()
    {
        var body = string.Join("\n", Enumerable.Range(1, 14).Select(n => $"- #{n}"));

        var (items, beyond) = RelatedIssueReferenceParser.Parse(null, body, null, Repo, null, RelatedIssuesMarkdown.MaxItems);

        Assert.Equal(RelatedIssuesMarkdown.MaxItems, items.Count);
        Assert.Equal(4, beyond);
        Assert.Equal(Enumerable.Range(1, 10), items.Select(i => i.Number));
    }

    [Fact]
    public void Build_IsNull_WhenNothingIsNamed() => Assert.Null(RelatedIssuesMarkdown.Build("Round", "Fixes #3", "main", Repo, null, aiOn: false));

    [Fact]
    public void Section_ListsLinksSourcesTheCapAndTheAiLine()
    {
        var body = string.Join("\n", Enumerable.Range(1, 11).Select(n => $"- #{n}"));
        var related = RelatedIssuesMarkdown.Build(null, body, "fix/1-rounding", Repo, "https://git.acme.test", aiOn: false)!;
        var lines = new List<string>();

        RelatedIssuesMarkdown.AppendSection(lines, related);

        Assert.Equal(RelatedIssuesMarkdown.StartMarker, lines[0]);
        Assert.Equal("<summary><strong>Related issues: 11</strong></summary>", lines[2]);
        Assert.Equal("- [#1](https://git.acme.test/acme-co/acme-orders-web/issues/1), named in the description and the branch name", lines[4]);
        Assert.Equal("- [#2](https://git.acme.test/acme-co/acme-orders-web/issues/2), named in the description", lines[5]);
        Assert.Contains("- and 1 more, not listed", lines);
        Assert.Contains(RelatedIssuesMarkdown.AiOff, lines);
        Assert.Equal(RelatedIssuesMarkdown.EndMarker, lines[^2]);
    }

    [Fact]
    public void Section_HasNoLinks_WithoutAValidRepository_AndSaysTheAiLineWhenOn()
    {
        var related = RelatedIssuesMarkdown.Build(null, "See #4", "issue-6", "not a slug", null, aiOn: true)!;
        var lines = new List<string>();

        RelatedIssuesMarkdown.AppendSection(lines, related);

        Assert.Contains("- #4, named in the description", lines);
        Assert.Contains("- #6, from the branch name", lines);
        Assert.Contains(RelatedIssuesMarkdown.AiNotBuilt, lines);
        Assert.DoesNotContain(lines, l => l.Contains("](", StringComparison.Ordinal));
    }

    [Fact]
    public void Section_FollowsTheChangeTypeLine()
    {
        var change = ChangeTypeBuilder.Build("Split the reader", null, ["src/web/orders.ts"], aiOn: false, "refactor/split", "Part of #41") with
        {
            RelatedIssues = RelatedIssuesMarkdown.Build("Split the reader", "Part of #41", "refactor/split", Repo, null, aiOn: false)
        };
        var lines = new List<string>();

        ChangeTypeMarkdown.AppendSection(lines, change);

        var end = lines.IndexOf(ChangeTypeMarkdown.EndMarker);
        Assert.Equal(RelatedIssuesMarkdown.StartMarker, lines[end + 2]);
        Assert.Contains("- [#41](https://github.com/acme-co/acme-orders-web/issues/41), named in the description", lines);
    }

    [Fact]
    public void ArtifactWriter_WritesTheSectionInReportMd()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-related-issues-{Guid.NewGuid():N}");
        try
        {
            var change = ChangeTypeBuilder.Build("Split", null, ["src/a.ts"], aiOn: false) with
            {
                RelatedIssues = RelatedIssuesMarkdown.Build("Split", "Refs #8", null, Repo, null, aiOn: false)
            };

            ArtifactWriter.Write(dir, [], changeType: change);

            var report = File.ReadAllText(Path.Combine(dir, "report.md"));
            Assert.True(report.IndexOf(ChangeTypeMarkdown.EndMarker, StringComparison.Ordinal) < report.IndexOf(RelatedIssuesMarkdown.StartMarker, StringComparison.Ordinal));
            Assert.Contains("[#8](https://github.com/acme-co/acme-orders-web/issues/8), named in the description", report);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void TheBranchTypeWords_AreTheTitlePrefixWords() =>
        Assert.Equal(ChangeTypeBuilder.PrefixWords.OrderBy(w => w, StringComparer.Ordinal), BranchPrefixes.All.OrderBy(w => w, StringComparer.Ordinal));
}
