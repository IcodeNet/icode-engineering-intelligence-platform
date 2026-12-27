using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// Characterisation test: the exact text that <see cref="PreMergeChecksBuilder.Reasons"/> gives for every PrHygiene finding id, once and twice, for an unknown id,
/// and for all of them together, so a change to how the reasons are organised cannot change them.
/// </summary>
public class PreMergeChecksReasonsSnapshotTests
{
    private static readonly string[] Ids =
    [
        PrHygieneSkill.TitleTooShortId, PrHygieneSkill.TitlePatternId, PrHygieneSkill.DescriptionEmptyId, PrHygieneSkill.DescriptionTooShortId,
        PrHygieneSkill.DescriptionMissingLineId, PrHygieneSkill.DescriptionSectionEmptyId, PrHygieneSkill.DescriptionPlaceholderId, PrHygieneSkill.NoWorkItemId,
        PrHygieneSkill.LinkedIssueMissingId, PrHygieneSkill.LinkedIssueNotFoundId, PrHygieneSkill.LinkedIssueIsPullRequestId, PrHygieneSkill.LinkedIssueClosedId,
        PrHygieneSkill.LinkedIssueMovedId, PrHygieneSkill.LinkedIssueDisabledId, PrHygieneSkill.LinkedIssueRepositoryId, PrHygieneSkill.LinkedIssueLabelId,
        PrHygieneSkill.OutOfScopeId, PrHygieneSkill.ScopeUnknownAreaId, PrHygieneSkill.ScopeMissingId, "PrHygiene-Unknown",
    ];

    private static Finding Make(string id) => new()
    {
        Id = id, Severity = Severity.Minor, Rule = "PrHygiene", Message = "m", File = "", Category = "PrHygiene"
    };

    private static string ReasonsFor(string id, int count) => PreMergeChecksBuilder.Reasons(Enumerable.Range(0, count).Select(_ => Make(id)).ToList());

    [Fact]
    public void EveryId_OnceAndTwice_GivesThisText()
    {
        var actual = Ids.SelectMany(id => new[] { ReasonsFor(id, 1), ReasonsFor(id, 2) }).ToList();

        Assert.Equal(Expected, actual);
    }

    [Fact]
    public void AllIdsTogether_AreJoinedWithAnd_InTheOrderTheyFirstAppear()
    {
        var findings = Ids.Concat(Ids.Reverse()).Select(Make).ToList();

        Assert.Equal(ExpectedJoined, PreMergeChecksBuilder.Reasons(findings));
    }

    private static readonly string[] Expected =
    [
        "The title is shorter than the policy minimum",
        "The title is shorter than the policy minimum",
        "The title does not match the policy title pattern",
        "The title does not match the policy title pattern",
        "The description is empty",
        "The description is empty",
        "The description is shorter than the policy minimum",
        "The description is shorter than the policy minimum",
        "The description lacks 1 required line",
        "The description lacks 2 required lines",
        "1 required section of the pull request template is empty",
        "2 required sections of the pull request template are empty",
        "1 required section of the pull request template still holds only its example text",
        "2 required sections of the pull request template still hold only their example text",
        "No issue or work item is referenced",
        "No issue or work item is referenced",
        "The pull request closes no issue",
        "The pull request closes no issue",
        "1 linked issue does not exist or cannot be seen",
        "2 linked issues do not exist or cannot be seen",
        "1 closing reference names a pull request",
        "2 closing references name pull requests",
        "1 linked issue is closed",
        "2 linked issues are closed",
        "1 linked issue has moved to another repository",
        "2 linked issues have moved to another repository",
        "1 linked issue is in a repository with issues turned off",
        "2 linked issues are in repositories with issues turned off",
        "1 linked issue is in a repository the policy does not allow",
        "2 linked issues are in repositories the policy does not allow",
        "1 linked issue lacks the required label",
        "2 linked issues lack the required label",
        "1 changed file is outside the declared scope",
        "2 changed files are outside the declared scope",
        "The scope names 1 area that the policy does not define",
        "The scope names 2 areas that the policy does not define",
        "The pull request declares no scope",
        "The pull request declares no scope",
        "The rule reported a problem",
        "The rule reported a problem",
    ];
    private static readonly string ExpectedJoined = string.Join(" and ",
    [
        "The title is shorter than the policy minimum",
        "the title does not match the policy title pattern",
        "the description is empty",
        "the description is shorter than the policy minimum",
        "the description lacks 2 required lines",
        "2 required sections of the pull request template are empty",
        "2 required sections of the pull request template still hold only their example text",
        "no issue or work item is referenced",
        "the pull request closes no issue",
        "2 linked issues do not exist or cannot be seen",
        "2 closing references name pull requests",
        "2 linked issues are closed",
        "2 linked issues have moved to another repository",
        "2 linked issues are in repositories with issues turned off",
        "2 linked issues are in repositories the policy does not allow",
        "2 linked issues lack the required label",
        "2 changed files are outside the declared scope",
        "the scope names 2 areas that the policy does not define",
        "the pull request declares no scope",
        "the rule reported a problem",
    ]);
}
