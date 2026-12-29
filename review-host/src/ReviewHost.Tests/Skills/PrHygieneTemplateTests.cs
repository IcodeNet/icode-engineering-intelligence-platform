using System.Diagnostics;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The template-aware description check (<c>prHygiene.description.template</c>): a required section of the effective pull request template that is empty, or that
/// keeps the template's example text. The template is defined in the policy (<c>source: policy</c>) or read from the repository's file at the base commit
/// (<c>source: repo-file</c>), and the tests run each case both ways where the template allows it.
/// </summary>
public class PrHygieneTemplateTests : IDisposable
{
    private readonly List<string> _tempPaths = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-prh-tpl-{Guid.NewGuid():N}");

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch (IOException) { }
        }
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Policy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-prh-tpl-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    private static string Lines(params string[] lines) => string.Join("\n", lines);

    // The template as the policy defines it: Summary (hint only), Testing (example text), Checks (a required section of one unticked box) and Notes (optional).
    private const string PolicyTemplate = """
        templates:
          pullRequest:
            sections:
              - { heading: Summary, required: true, hint: 'What does the change do, and why?' }
              - { heading: Testing, required: true, placeholder: Describe how you tested the change. }
              - { heading: Checks, required: true, checkboxes: [No secrets or personal data in the diff] }
              - { heading: Notes, required: false, placeholder: Anything else a reviewer should know. }
        """;

    // The same template as the repository's own file; the first line after a heading with the optional mark makes that section optional.
    private static readonly string TemplateFile = Lines(
        "# Pull request",
        "",
        "## Summary",
        "<!-- What does the change do, and why? -->",
        "",
        "## Testing",
        "",
        "Describe how you tested the change.",
        "",
        "## Checks",
        "",
        "- [ ] No secrets or personal data in the diff",
        "",
        "## Notes",
        "<!-- eip: optional -->",
        "",
        "Anything else a reviewer should know.");

    private const string RuleOn = """
        prHygiene:
          description:
            mode: warning
            minLength: 0
            template: { enabled: true }
        """;

    private string PolicyDefined(string rule = RuleOn) => Policy(rule + "\n" + PolicyTemplate);

    private string PolicyRepoFile(string rule = RuleOn) => Policy(rule + "\ntemplates:\n  pullRequest:\n    source: repo-file\n");

    /// <summary>A reader that answers one path with one file, as the base commit would.</summary>
    private sealed class FakeReader(string path, BaseFileResult result) : IBaseCommitReader
    {
        public BaseFileResult Read(string requested) =>
            string.Equals(requested, path, StringComparison.Ordinal) ? result : new BaseFileResult(BaseFileStatus.NotFound);
    }

    private static IBaseCommitReader TemplateAtBase() =>
        new FakeReader(TemplatesLimits.DefaultPullRequestPath, new BaseFileResult(BaseFileStatus.Read, TemplateFile));

    private static IReadOnlyList<Finding> Run(string policy, string body, IBaseCommitReader? reader = null, ReviewContext? context = null) =>
        new PrHygieneSkill(_ => reader).Evaluate((context ?? new ReviewContext { RepoRoot = "/tmp" }) with { PolicyPath = policy, PrTitle = "feat: add the order export", PrBody = body });

    private static string[] Ids(IEnumerable<Finding> findings) => findings.Where(f => f.Rule == PrHygieneSkill.DescriptionRule).Select(f => f.Id).ToArray();

    private static readonly string Filled = Lines(
        "## Summary", "Adds the order export for the acme-orders-web back office.", "",
        "## Testing", "Ran the export against the sample orders and compared the totals.", "",
        "## Checks", "- [x] No secrets or personal data in the diff");

    /// <summary>Runs the case with the template defined in the policy and again with the repository's own file, and returns both results.</summary>
    private (IReadOnlyList<Finding> FromPolicy, IReadOnlyList<Finding> FromFile) RunBoth(string body, string rule = RuleOn) =>
        (Run(PolicyDefined(rule), body), Run(PolicyRepoFile(rule), body, TemplateAtBase()));

    // --- A filled-in description passes ---

    [Fact]
    public void AFilledInDescription_Passes_WithTheTemplateInThePolicyAndInAFile()
    {
        var (fromPolicy, fromFile) = RunBoth(Filled);

        Assert.Empty(Ids(fromPolicy));
        Assert.Empty(Ids(fromFile));
    }

    // --- Empty section ---

    [Fact]
    public void AnEmptySection_IsAFinding_WithTheTemplateInThePolicyAndInAFile()
    {
        var body = Lines("## Summary", "Adds the order export.", "", "## Testing", "", "## Checks", "- [x] No secrets or personal data in the diff");
        var (fromPolicy, fromFile) = RunBoth(body);

        foreach (var findings in new[] { fromPolicy, fromFile })
        {
            var finding = Assert.Single(findings, f => f.Rule == PrHygieneSkill.DescriptionRule);
            Assert.Equal("PrHygiene-DescriptionSectionEmpty", finding.Id);
            Assert.Equal("The section 'Testing' of the pull request template is empty.", finding.Message);
            Assert.Equal("", finding.File);
            Assert.Equal(Severity.Minor, finding.Severity);
        }
    }

    [Fact]
    public void ASectionOfOnlyAComment_IsEmpty()
    {
        var body = Lines("## Summary", "<!-- What does the change do, and why? -->", "", "## Testing", "Ran the sample orders through the export.", "", "## Checks", "- [x] No secrets or personal data in the diff");
        var (fromPolicy, fromFile) = RunBoth(body);

        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(fromPolicy));
        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(fromFile));
    }

    // --- Links: a link with words of its own counts; a bare address or a link with no text does not ---

    [Theory]
    [InlineData("https://ci.example.test/acme-orders-web/runs/1")]
    [InlineData("www.example.test/acme-orders-web/runs/1")]
    [InlineData("[](https://ci.example.test/acme-orders-web/runs/1)")]
    [InlineData("[https://ci.example.test/runs/1](https://ci.example.test/runs/1)")]
    [InlineData("<https://ci.example.test/acme-orders-web/runs/1>")]
    [InlineData("- https://ci.example.test/runs/1\n- https://ci.example.test/runs/2")]
    [InlineData("[][1]\n\n[1]: https://ci.example.test/runs/1")]
    [InlineData("[1]: https://ci.example.test/runs/1 \"The export run\"")]
    [InlineData("[](https://en.wikipedia.org/wiki/Foo_(bar)_baz)")]
    [InlineData("<img width=\"400\" alt=\"Screenshot\" src=\"https://github.com/user-attachments/assets/1a2b\">")]
    [InlineData("h\u200Bttps://ci.example.test/runs/1")]
    public void ASectionOfOnlyAddresses_IsEmpty(string testing)
    {
        // A section that is only a web address, or a link with no words, does not say what was done.
        var body = Lines("## Summary", "Adds the order export.", "", "## Testing", testing, "", "## Checks", "- [x] No secrets or personal data in the diff");
        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(Run(PolicyDefined(), body)));
    }

    [Theory]
    [InlineData("[CI run 1](https://ci.example.test/acme-orders-web/runs/1)")]
    [InlineData("See https://ci.example.test/acme-orders-web/runs/1 for the export run.")]
    [InlineData("![Export totals match](https://ci.example.test/totals.png)")]
    [InlineData("[ci][1]\n\n[1]: https://ci.example.test/runs/1")]
    [InlineData("[Result]: all 12 export tests pass")]
    public void ALinkWithWordsOfItsOwn_IsFilled(string testing)
    {
        var body = Lines("## Summary", "Adds the order export.", "", "## Testing", testing, "", "## Checks", "- [x] No secrets or personal data in the diff");
        Assert.Empty(Ids(Run(PolicyDefined(), body)));
    }

    // --- A heading inside a collapsed <details> block counts as the section ---

    [Fact]
    public void AHeadingInsideDetails_CountsAsTheSection()
    {
        var body = Lines("## Summary", "Adds the order export.", "", "<details><summary>Test notes</summary>", "", "## Testing",
            "Ran the export against the sample orders and compared the totals.", "", "</details>", "", "## Checks", "- [x] No secrets or personal data in the diff");
        Assert.Empty(Ids(Run(PolicyDefined(), body)));

        var empty = body.Replace("Ran the export against the sample orders and compared the totals.", "");
        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(Run(PolicyDefined(), empty)));
    }

    [Fact]
    public void ASectionOfOnlyUntickedTemplateBoxes_IsEmpty_ButATickedBoxIsText()
    {
        var unticked = Lines("## Summary", "Adds the order export.", "", "## Testing", "Ran the sample orders through the export.", "", "## Checks", "- [ ] No secrets or personal data in the diff");
        var ticked = unticked.Replace("- [ ] No", "- [x] No");
        var (untickedPolicy, untickedFile) = RunBoth(unticked);
        var (tickedPolicy, tickedFile) = RunBoth(ticked);

        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(untickedPolicy));
        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(untickedFile));
        Assert.Empty(Ids(tickedPolicy));
        Assert.Empty(Ids(tickedFile));
    }

    [Fact]
    public void AnUntickedBoxThatIsNotInTheTemplate_IsText()
    {
        var body = Lines("## Summary", "Adds the order export.", "", "## Testing", "Ran the sample orders through the export.", "", "## Checks", "- [ ] Product owner informed");
        Assert.Empty(Ids(Run(PolicyDefined(), body)));
    }

    [Fact]
    public void ASection_EndsAtTheNextHeadingOfTheSameOrAHigherLevel_ButNotAtADeeperOne()
    {
        // "## Testing" is empty: the "## Checks" heading ends it, so the text after "## Checks" is not Testing's.
        var emptyThenText = Lines("## Summary", "Adds the order export.", "", "## Testing", "## Checks", "- [x] No secrets or personal data in the diff");
        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(Run(PolicyDefined(), emptyThenText)));

        // A level-1 heading also ends a section.
        var levelOne = Lines("## Summary", "# Release", "Notes for the release.", "", "## Testing", "Ran it.", "", "## Checks", "- [x] No secrets or personal data in the diff");
        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(Run(PolicyDefined(), levelOne)));

        // A deeper heading belongs to the section, so its text counts.
        var deeper = Lines("## Summary", "Adds the order export.", "", "## Testing", "### Automated", "Ran the sample orders through the export.", "", "## Checks", "- [x] No secrets or personal data in the diff");
        Assert.Empty(Ids(Run(PolicyDefined(), deeper)));
    }

    // --- Placeholder left unchanged ---

    [Fact]
    public void TheTemplatesExampleText_IsAFinding_WithTheTemplateInThePolicyAndInAFile()
    {
        var body = Filled.Replace("Ran the export against the sample orders and compared the totals.", "Describe how you tested the change.");
        var (fromPolicy, fromFile) = RunBoth(body);

        foreach (var findings in new[] { fromPolicy, fromFile })
        {
            var finding = Assert.Single(findings, f => f.Rule == PrHygieneSkill.DescriptionRule);
            Assert.Equal("PrHygiene-DescriptionPlaceholder", finding.Id);
            Assert.Equal("The section 'Testing' still holds the template's example text.", finding.Message);
        }
    }

    [Theory]
    [InlineData("describe how you tested the change.")]
    [InlineData("DESCRIBE HOW YOU TESTED THE CHANGE.")]
    [InlineData("Describe   how  you\ttested the\nchange.")]
    [InlineData("  Describe how you tested the change.  ")]
    public void TheExampleText_WithOtherWhiteSpaceAndCase_IsStillTheExampleText(string text)
    {
        var body = Filled.Replace("Ran the export against the sample orders and compared the totals.", text);
        var (fromPolicy, fromFile) = RunBoth(body);

        Assert.Equal(["PrHygiene-DescriptionPlaceholder"], Ids(fromPolicy));
        Assert.Equal(["PrHygiene-DescriptionPlaceholder"], Ids(fromFile));
    }

    [Theory]
    [InlineData("Describe how you tested the change. Ran it.", true)]
    [InlineData("Describe how you tested the change. 123456789", true)]
    [InlineData("Describe how you tested the change. 1234567890", false)]
    [InlineData("Describe how you tested the change. Ran the unit tests and the smoke run.", false)]
    [InlineData("Ran the unit tests. Describe how you tested the change.", false)]
    [InlineData("Ran it. Describe how you tested the change.", true)]
    public void TheExampleTextPlusAnAddition_PassesOnlyWhenTheAdditionHasMinSectionLengthCharacters(string text, bool finding)
    {
        var body = Filled.Replace("Ran the export against the sample orders and compared the totals.", text);
        var (fromPolicy, fromFile) = RunBoth(body);

        var expected = finding ? new[] { "PrHygiene-DescriptionPlaceholder" } : [];
        Assert.Equal(expected, Ids(fromPolicy));
        Assert.Equal(expected, Ids(fromFile));
    }

    [Fact]
    public void MinSectionLength_IsConfigurable_AndZeroAcceptsAnyAddition()
    {
        var body = Filled.Replace("Ran the export against the sample orders and compared the totals.", "Describe how you tested the change. Ran it.");

        Assert.Empty(Ids(Run(PolicyDefined(RuleOn.Replace("{ enabled: true }", "{ enabled: true, minSectionLength: 0 }")), body)));
        Assert.Equal(["PrHygiene-DescriptionPlaceholder"], Ids(Run(PolicyDefined(RuleOn.Replace("{ enabled: true }", "{ enabled: true, minSectionLength: 30 }")), body)));
    }

    [Fact]
    public void ASectionWithoutExampleText_OnlyHasTheEmptyTest()
    {
        // Summary has a hint and no example text, so a short answer is enough.
        var body = Filled.Replace("Adds the order export for the acme-orders-web back office.", "ok");
        var (fromPolicy, fromFile) = RunBoth(body);

        Assert.Empty(Ids(fromPolicy));
        Assert.Empty(Ids(fromFile));
    }

    // --- Extra placeholders ---

    [Theory]
    [InlineData("TBD", true)]
    [InlineData("tbd", true)]
    [InlineData("  T B D  ", false)]
    [InlineData("n/a", true)]
    [InlineData("N/A", true)]
    public void ExtraPlaceholders_CountAsExampleText_InAnySection(string text, bool finding)
    {
        var rule = RuleOn.Replace("{ enabled: true }", "{ enabled: true, placeholders: ['TBD', 'n/a'] }");
        var body = Filled.Replace("Adds the order export for the acme-orders-web back office.", text);
        var (fromPolicy, fromFile) = RunBoth(body, rule);

        var expected = finding ? new[] { "PrHygiene-DescriptionPlaceholder" } : [];
        Assert.Equal(expected, Ids(fromPolicy));
        Assert.Equal(expected, Ids(fromFile));
    }

    [Fact]
    public void AnExtraPlaceholder_WithOtherWords_IsNotAPlaceholder()
    {
        var rule = RuleOn.Replace("{ enabled: true }", "{ enabled: true, placeholders: ['TBD'] }");
        var body = Filled.Replace("Adds the order export for the acme-orders-web back office.", "TBD after the review of the export format");
        Assert.Empty(Ids(Run(PolicyDefined(rule), body)));
    }

    [Fact]
    public void WithoutExtraPlaceholders_TbdIsText()
    {
        var body = Filled.Replace("Adds the order export for the acme-orders-web back office.", "TBD");
        Assert.Empty(Ids(Run(PolicyDefined(), body)));
    }

    // --- Invisible characters ---

    [Theory]
    [InlineData("\u200B")]
    [InlineData("\u200D")]
    [InlineData("\u2060")]
    [InlineData("\uFEFF")]
    [InlineData("\u2800")]
    [InlineData("\u3164")]
    public void InvisibleCharacters_DoNotFillInASection(string invisible)
    {
        var body = Filled.Replace("Ran the export against the sample orders and compared the totals.", invisible + invisible);
        var (fromPolicy, fromFile) = RunBoth(body);

        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(fromPolicy));
        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(fromFile));
    }

    // --- Text with no letter or digit ---

    [Theory]
    [InlineData("<p></p>")]
    [InlineData("<br>")]
    [InlineData("<br/> <br />")]
    [InlineData("&nbsp;")]
    [InlineData("&#160; &nbsp;")]
    [InlineData("-")]
    [InlineData(". . .")]
    [InlineData("<p>&nbsp;</p> --")]
    [InlineData("<")]
    [InlineData("&")]
    [InlineData("<<p>>")]
    [InlineData("\u2705")]
    public void TagsReferencesOrPunctuationOnly_DoNotFillInASection(string blank)
    {
        var body = Filled.Replace("Ran the export against the sample orders and compared the totals.", blank);
        var (fromPolicy, fromFile) = RunBoth(body);

        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(fromPolicy));
        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(fromFile));
    }

    [Theory]
    [InlineData("<p>Ran it.</p>")]
    [InlineData("Ran it & checked it")]
    [InlineData("a < b and c > d: 1 < 2")]
    [InlineData("1")]
    [InlineData("[the run](https://example.com/run/1)")]
    [InlineData("R&D")]
    [InlineData("a <b")]
    [InlineData("<< x")]
    [InlineData("é")]
    [InlineData("日本語")]
    [InlineData("\U00020000")]
    public void AnyLetterOrDigit_OutsideTagsAndReferences_FillsInASection(string text)
    {
        Assert.True(PrHygieneSkill.HasLetterOrDigit(text));
    }

    [Fact]
    public void ManyOpeningBrackets_WithNoClosingOne_AreScannedQuickly()
    {
        var text = new string('<', 60_000) + "x";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(PrHygieneSkill.HasLetterOrDigit(text));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void AnExtraPlaceholder_WithAnInvisibleCharacter_IsStillAPlaceholder()
    {
        var rule = RuleOn.Replace("{ enabled: true }", "{ enabled: true, placeholders: ['TBD'] }");
        var body = Filled.Replace("Adds the order export for the acme-orders-web back office.", "T\u200BBD\u200D");
        var (fromPolicy, fromFile) = RunBoth(body, rule);

        Assert.Equal(["PrHygiene-DescriptionPlaceholder"], Ids(fromPolicy));
        Assert.Equal(["PrHygiene-DescriptionPlaceholder"], Ids(fromFile));
    }

    [Fact]
    public void TheExampleText_PlusInvisibleCharacters_DoesNotReachMinSectionLength()
    {
        var body = Filled.Replace("Ran the export against the sample orders and compared the totals.", "Describe how you tested the change." + new string('\u200B', 10) + new string('\u2800', 10));
        var (fromPolicy, fromFile) = RunBoth(body);

        Assert.Equal(["PrHygiene-DescriptionPlaceholder"], Ids(fromPolicy));
        Assert.Equal(["PrHygiene-DescriptionPlaceholder"], Ids(fromFile));
    }

    [Fact]
    public void AnInvisibleCharacter_InsideAHeading_DoesNotHideIt()
    {
        var body = Filled.Replace("## Testing", "## Tes\u200Bting");
        Assert.Empty(Ids(Run(PolicyDefined(), body)));
    }

    // --- Missing heading, levels, optional sections ---

    [Fact]
    public void AMissingRequiredHeading_IsAMissingLine_AndAnOptionalOneIsNot()
    {
        var body = Lines("## Summary", "Adds the order export.", "", "## Checks", "- [x] No secrets or personal data in the diff");
        var (fromPolicy, fromFile) = RunBoth(body);

        foreach (var findings in new[] { fromPolicy, fromFile })
        {
            var finding = Assert.Single(findings, f => f.Rule == PrHygieneSkill.DescriptionRule);
            Assert.Equal("PrHygiene-DescriptionMissingLine", finding.Id);
            Assert.Equal("The pull request description lacks the line '## Testing' that the pull request template requires.", finding.Message);
        }
    }

    [Fact]
    public void AHeadingAtAnotherLevel_DoesNotMatch_AndLetterCaseDoes()
    {
        var otherLevel = Filled.Replace("## Testing", "### Testing");
        Assert.Equal(["PrHygiene-DescriptionMissingLine"], Ids(Run(PolicyDefined(), otherLevel)));

        var otherCase = Filled.Replace("## Testing", "## TESTING");
        Assert.Empty(Ids(Run(PolicyDefined(), otherCase)));

        var closingMarks = Filled.Replace("## Testing", "## Testing ##");
        Assert.Empty(Ids(Run(PolicyDefined(), closingMarks)));
    }

    [Fact]
    public void AHeadingInsideACodeFence_IsNotAHeading()
    {
        var body = Lines("## Summary", "Adds the order export.", "", "```", "## Testing", "Ran it.", "```", "", "## Checks", "- [x] No secrets or personal data in the diff");
        Assert.Equal(["PrHygiene-DescriptionMissingLine"], Ids(Run(PolicyDefined(), body)));
    }

    [Fact]
    public void AnOptionalSection_IsNeverChecked()
    {
        var body = Filled + "\n\n## Notes\n";
        var (fromPolicy, fromFile) = RunBoth(body);

        Assert.Empty(Ids(fromPolicy));
        Assert.Empty(Ids(fromFile));
    }

    [Fact]
    public void RequiredLines_StillWork_AndAHeadingBothNameItIsAskedForOnce()
    {
        var rule = RuleOn.Replace("minLength: 0", "minLength: 0\n    requiredLines: ['## Testing', '## Rollback']");
        var body = Lines("## Summary", "Adds the order export.", "", "## Checks", "- [x] No secrets or personal data in the diff");
        var findings = Run(PolicyDefined(rule), body).Where(f => f.Rule == PrHygieneSkill.DescriptionRule).ToList();

        Assert.Equal(["PrHygiene-DescriptionMissingLine", "PrHygiene-DescriptionMissingLine"], findings.Select(f => f.Id).ToArray());
        Assert.Equal(
            ["The pull request description lacks the line '## Testing' that the policy requires.", "The pull request description lacks the line '## Rollback' that the policy requires."],
            findings.Select(f => f.Message).ToArray());
    }

    [Fact]
    public void OneFindingForEachSection()
    {
        var body = Lines("## Summary", "", "## Testing", "Describe how you tested the change.", "", "## Checks", "- [ ] No secrets or personal data in the diff");
        var findings = Run(PolicyDefined(), body).Where(f => f.Rule == PrHygieneSkill.DescriptionRule).ToList();

        Assert.Equal(["PrHygiene-DescriptionSectionEmpty", "PrHygiene-DescriptionPlaceholder", "PrHygiene-DescriptionSectionEmpty"], findings.Select(f => f.Id).ToArray());
        Assert.Equal(["Summary", "Testing", "Checks"], findings.Select(f => f.Message.Split('\'')[1]).ToArray());
    }

    // --- No template, template off, no usable template ---

    [Fact]
    public void WithoutATemplatesSection_NoTemplateTestRuns_AndTheRowKeepsTodaysReasons()
    {
        var policy = Policy(RuleOn);
        var findings = Run(policy, "## Summary\n\n## Testing\n");

        Assert.Empty(Ids(findings));
        var note = Assert.Single(findings, f => f.Rule == "EIP-Config");
        Assert.Contains("prHygiene.description.template.enabled is true, but the policy has no templates section", note.Message, StringComparison.Ordinal);
        Assert.Equal(Severity.Info, note.Severity);
    }

    [Fact]
    public void WithTheTemplateOff_TheDescriptionIsJudgedAsToday()
    {
        var off = RuleOn.Replace("template: { enabled: true }", "template: { enabled: false }");
        Assert.Empty(Run(PolicyDefined(off), "## Summary\n\n## Testing\nDescribe how you tested the change.\n"));
        Assert.Empty(Run(PolicyDefined("prHygiene:\n  description: { mode: warning, minLength: 0 }"), "## Summary\n\n## Testing\nDescribe how you tested the change.\n"));
    }

    [Fact]
    public void WithTheDescriptionRuleOff_TheTemplateKeyIsIgnored()
    {
        var policy = PolicyDefined("prHygiene:\n  description: { mode: off, template: { enabled: true } }\n  title: { enabled: true }");
        Assert.Empty(Ids(Run(policy, "")));
    }

    [Fact]
    public void ARepoFile_ThatIsMissingOrTooLarge_GivesNoTemplateFinding()
    {
        var missing = Run(PolicyRepoFile(), "## Summary\n", new FakeReader(TemplatesLimits.DefaultPullRequestPath, new BaseFileResult(BaseFileStatus.NotFound)));
        var tooLarge = Run(PolicyRepoFile(), "## Summary\n", new FakeReader(TemplatesLimits.DefaultPullRequestPath, new BaseFileResult(BaseFileStatus.TooLarge)));

        Assert.Empty(Ids(missing));
        Assert.Empty(Ids(tooLarge));
    }

    [Fact]
    public void WhenTheBaseCommitIsNotInTheCheckout_TheTemplateTestsDoNotRun_AndTheLimitSaysWhy()
    {
        var context = new ReviewContext { RepoRoot = "/tmp" };
        var findings = Run(PolicyRepoFile(), "## Summary\n", new FakeReader(TemplatesLimits.DefaultPullRequestPath, new BaseFileResult(BaseFileStatus.BaseUnavailable)), context);

        Assert.Empty(Ids(findings));
        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal(PrHygieneSkill.DescriptionTemplateLimitArea, limit.Area);
        Assert.Equal(AnalysisLimitKinds.Skip, limit.Kind);
        Assert.Contains("base-unavailable", limit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePolicyTemplate_NeedsNoBaseCommit()
    {
        var context = new ReviewContext { RepoRoot = "/tmp" };
        var findings = Run(PolicyDefined(), "## Summary\n", reader: null, context: context);

        Assert.Contains("PrHygiene-DescriptionMissingLine", Ids(findings));
        Assert.True(context.Limits.IsEmpty);
    }

    [Fact]
    public void TheDefaultTemplate_OfATemplatesSectionWithoutSections_IsUsed()
    {
        var policy = Policy(RuleOn + "\ntemplates:\n  areas:\n    web: ['src/web/**']\n");
        var body = Lines("## Summary", "Adds the order export.", "", "## Scope", "web", "", "## Testing", "Describe how you tested the change.");

        Assert.Equal(["PrHygiene-DescriptionPlaceholder"], Ids(Run(policy, body)));
    }

    // --- The template is read at the base commit ---

    [Fact]
    public void ARepoFile_IsReadAtTheBaseCommit_NotFromThePullRequest()
    {
        Directory.CreateDirectory(_root);
        Git("init", "-q");
        Write(TemplatesLimits.DefaultPullRequestPath, TemplateFile);
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");
        // The pull request rewrites its own template to ask for nothing.
        Write(TemplatesLimits.DefaultPullRequestPath, "## Anything\n\nOptional.\n");
        Git("commit", "-q", "-am", "head");

        var body = Lines("## Summary", "Adds the order export.", "", "## Testing", "", "## Checks", "- [x] No secrets or personal data in the diff");
        var findings = new PrHygieneSkill().Evaluate(new ReviewContext { RepoRoot = _root, BaseSha = baseSha, PolicyPath = PolicyRepoFile(), PrTitle = "feat: add the order export", PrBody = body });

        Assert.Equal(["PrHygiene-DescriptionSectionEmpty"], Ids(findings));
    }

    // --- Modes ---

    [Fact]
    public void TheFindings_FollowTheModeOfTheRule()
    {
        var body = Lines("## Summary", "", "## Testing", "Describe how you tested the change.", "", "## Checks", "- [ ] No secrets or personal data in the diff");

        var warning = Run(PolicyDefined(), body).Where(f => f.Rule == PrHygieneSkill.DescriptionRule).ToList();
        Assert.All(warning, f => { Assert.True(f.Advisory); Assert.False(f.BlocksAtAnySeverity); });

        var error = Run(PolicyDefined(RuleOn.Replace("mode: warning", "mode: error")), body).Where(f => f.Rule == PrHygieneSkill.DescriptionRule).ToList();
        Assert.All(error, f => { Assert.False(f.Advisory); Assert.True(f.BlocksAtAnySeverity); });

        var bySeverity = Run(PolicyDefined(RuleOn.Replace("mode: warning", "enabled: true").Replace("minLength: 0", "severity: Major")), body).Where(f => f.Rule == PrHygieneSkill.DescriptionRule).ToList();
        Assert.All(bySeverity, f => { Assert.False(f.Advisory); Assert.False(f.BlocksAtAnySeverity); Assert.Equal(Severity.Major, f.Severity); });
    }

    // --- Text of the description never reaches a message ---

    [Fact]
    public void TheMessages_NameTheTemplatesHeading_NeverTheDescriptionsText()
    {
        var body = Lines("## Summary", "<img src=x onerror=alert(1)> @acme-co/admins", "", "## Testing", "describe how you tested the change.", "", "## Checks", "- [x] No secrets or personal data in the diff");
        var findings = Run(PolicyDefined(), body).Where(f => f.Rule == PrHygieneSkill.DescriptionRule).ToList();

        var finding = Assert.Single(findings);
        Assert.DoesNotContain("onerror", finding.Message + finding.Suggestion, StringComparison.Ordinal);
        Assert.DoesNotContain("acme-co", finding.Message + finding.Suggestion, StringComparison.Ordinal);
        Assert.DoesNotContain("describe how", finding.Message + finding.Suggestion, StringComparison.Ordinal);
    }

    // --- Policy keys ---

    [Fact]
    public void PolicyKeys_HaveDefaults_AndReadValues()
    {
        var none = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  description: { enabled: true }\n")).Description.Template;
        Assert.False(none.Enabled);
        Assert.Equal(10, none.MinSectionLength);
        Assert.Empty(none.Placeholders);

        var set = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  description:\n    enabled: true\n    template: { enabled: true, minSectionLength: 25, placeholders: [TBD, 'n/a'] }\n"));
        Assert.True(set.Description.Template.Enabled);
        Assert.Equal(25, set.Description.Template.MinSectionLength);
        Assert.Equal(["TBD", "n/a"], set.Description.Template.Placeholders.ToArray());
        Assert.Empty(set.Warnings);
    }

    [Theory]
    [InlineData("minSectionLength: 2001", "prHygiene.description.template.minSectionLength: '2001' is not a whole number from 0 to 2000; using 10")]
    [InlineData("minSectionLength: -1", "prHygiene.description.template.minSectionLength: '-1' is not a whole number from 0 to 2000; using 10")]
    [InlineData("minSectionLength: lots", "prHygiene.description.template.minSectionLength: 'lots' is not a whole number from 0 to 2000; using 10")]
    [InlineData("placeholders: ['']", "prHygiene.description.template.placeholders[0]: empty; ignored")]
    public void BadValues_AreNotes_AndTheDefaultApplies(string keys, string note)
    {
        var config = PolicyLoader.LoadPrHygiene(Policy($"prHygiene:\n  description:\n    enabled: true\n    template: {{ enabled: true, {keys} }}\n"));

        Assert.Equal(note, Assert.Single(config.Warnings));
        Assert.Equal(10, config.Description.Template.MinSectionLength);
        Assert.Empty(config.Description.Template.Placeholders);
    }

    [Fact]
    public void Placeholders_AreCappedAtTwentyTextsOfTwoHundredCharacters()
    {
        var many = string.Join(", ", Enumerable.Range(1, 21).Select(i => $"'text {i}'"));
        var tooLong = new string('x', 201);
        var config = PolicyLoader.LoadPrHygiene(Policy($"prHygiene:\n  description:\n    enabled: true\n    template: {{ enabled: true, placeholders: [{many}, '{tooLong}'] }}\n"));

        Assert.Equal(20, config.Description.Template.Placeholders.Count);
        Assert.Equal("prHygiene.description.template.placeholders: more than 20 texts; the texts from number 21 onward are ignored", Assert.Single(config.Warnings));

        var long1 = PolicyLoader.LoadPrHygiene(Policy($"prHygiene:\n  description:\n    enabled: true\n    template: {{ enabled: true, placeholders: ['{tooLong}'] }}\n"));
        Assert.Equal("prHygiene.description.template.placeholders[0]: longer than 200 characters; ignored", Assert.Single(long1.Warnings));
        Assert.Empty(long1.Description.Template.Placeholders);
    }

    [Fact]
    public void TheValidator_AcceptsTheKeys_AndFlagsAnUnknownOne()
    {
        var ok = PolicyValidator.Validate(Policy(RuleOn + "\n"));
        Assert.DoesNotContain(ok, m => m.Contains("template", StringComparison.Ordinal));

        var bad = PolicyValidator.Validate(Policy("prHygiene:\n  description:\n    template: { enabled: true, minSection: 3 }\n"));
        Assert.Contains(bad, m => m.Contains("prHygiene.description.template.minSection", StringComparison.Ordinal));
    }

    // --- Pre-merge checks table ---

    private static readonly GateConfig MinorGate = new() { FailThreshold = Severity.Minor, AdvisoryOnly = false };

    private PreMergeCheck DescriptionRow(string policy, string body, bool templateChecked = true, IBaseCommitReader? reader = null)
    {
        var findings = Run(policy, body, reader).Select(f => f with { SourcePlugin = PrHygieneSkill.PluginName }).ToList();
        var checks = PreMergeChecksBuilder.Build(PolicyLoader.LoadPrHygiene(policy), findings, "feat: add the order export", "success", MinorGate, descriptionTemplateChecked: templateChecked);
        return Assert.Single(checks!.Checks);
    }

    [Fact]
    public void TheRow_Passes_AndSaysTheSectionsWereFilledIn()
    {
        var row = DescriptionRow(PolicyDefined(), Filled);

        Assert.Equal(PreMergeCheckResult.Pass, row.Result);
        Assert.Equal("The description is not empty and fills in every required section of the pull request template beyond its example text.", row.Why);
    }

    [Fact]
    public void TheRow_KeepsTodaysReason_WhenNoTemplateWasUsed()
    {
        var row = DescriptionRow(Policy(RuleOn), "## Summary\nAdds it.", templateChecked: false);

        Assert.Equal(PreMergeCheckResult.Pass, row.Result);
        Assert.Equal("The description is not empty.", row.Why);
    }

    [Fact]
    public void ASkillGivenTheRunsTemplate_JudgesByItAndReadsNoFile()
    {
        // The host works the template out once and hands it to the skill, so the skill and the Pre-merge checks row agree. The checkout here has no git
        // repository and no base commit: a skill that read the file itself would record the base-unavailable limit and judge no section.
        var policy = PolicyRepoFile();
        var template = PrHygieneSkill.ResolveDescriptionTemplate(PolicyLoader.LoadPrHygiene(policy).Description, policy, TemplateAtBase());
        var body = Lines("## Summary", "Adds the order export.", "", "## Testing", "", "## Checks", "- [x] No secrets or personal data in the diff");
        var context = new ReviewContext { RepoRoot = _root, BaseSha = "0123456789abcdef0123456789abcdef01234567", PolicyPath = policy, PrTitle = "feat: add the order export", PrBody = body };

        var findings = PrHygieneSkill.WithResolvedTemplate(template).Evaluate(context);

        Assert.Equal(Ids(Run(policy, body, TemplateAtBase())), Ids(findings));
        Assert.Contains(PrHygieneSkill.DescriptionSectionEmptyId, Ids(findings));
        Assert.DoesNotContain(context.Limits.Snapshot(), entry => entry.Area == PrHygieneSkill.DescriptionTemplateLimitArea);
    }

    [Fact]
    public void ASkillGivenNoTemplate_SaysThePolicyHasNone()
    {
        // The host passes null when the policy has no templates section; the skill gives the same configuration note as when it looks for itself.
        var policy = Policy(RuleOn);
        var findings = PrHygieneSkill.WithResolvedTemplate(null).Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "feat: add the order export", PrBody = "Adds the order export." });

        Assert.Contains(findings, f => f.Message.Contains("the policy has no templates section", StringComparison.Ordinal));
        Assert.Equal(Run(policy, "Adds the order export.").Select(f => f.Id + "|" + f.Message), findings.Select(f => f.Id + "|" + f.Message));
    }

    [Fact]
    public void TheRow_NamesNoSectionsWhenTheTemplateHasNoRequiredSection()
    {
        // The host passes descriptionTemplateChecked only when the template has a required section.
        var policy = Policy(RuleOn + "\ntemplates:\n  pullRequest:\n    sections:\n      - { heading: Notes, required: false }\n");
        var template = PrHygieneSkill.ResolveDescriptionTemplate(PolicyLoader.LoadPrHygiene(policy).Description, policy, null);

        Assert.Equal(EffectiveTemplateStatus.Ready, template!.Status);
        Assert.DoesNotContain(template.Sections, section => section.Required);
        Assert.Equal("The description is not empty.", DescriptionRow(policy, "## Notes\nAnything.", templateChecked: false).Why);
    }

    [Fact]
    public void TheRow_JoinsEveryPartOfThePassReason()
    {
        var rule = RuleOn.Replace("minLength: 0", "minLength: 20\n    requiredLines: ['## Summary']");
        Assert.Equal("The description meets the policy minimum length, holds every required line and fills in every required section of the pull request template beyond its example text.",
            DescriptionRow(PolicyDefined(rule), Filled).Why);
    }

    [Fact]
    public void TheRow_FailsInErrorMode_AndWarnsInWarningMode_WithAFixedReasonForEachCase()
    {
        var empty = Lines("## Summary", "Adds the order export.", "", "## Testing", "", "## Checks", "- [x] No secrets or personal data in the diff");
        var placeholder = Filled.Replace("Ran the export against the sample orders and compared the totals.", "Describe how you tested the change.");
        var both = Lines("## Summary", "", "## Testing", "Describe how you tested the change.", "", "## Checks", "- [ ] No secrets or personal data in the diff");
        var missing = Lines("## Summary", "Adds the order export.", "", "## Checks", "- [x] No secrets or personal data in the diff");

        var errorRule = RuleOn.Replace("mode: warning", "mode: error");
        var emptyError = DescriptionRow(PolicyDefined(errorRule), empty);
        Assert.Equal(PreMergeCheckResult.Fail, emptyError.Result);
        Assert.Equal("1 required section of the pull request template is empty, so it blocks the merge.", emptyError.Why);

        var emptyWarning = DescriptionRow(PolicyDefined(), empty);
        Assert.Equal(PreMergeCheckResult.Warning, emptyWarning.Result);
        Assert.Equal("1 required section of the pull request template is empty, but it does not block the merge.", emptyWarning.Why);

        Assert.Equal("1 required section of the pull request template still holds only its example text, but it does not block the merge.", DescriptionRow(PolicyDefined(), placeholder).Why);
        Assert.Equal("2 required sections of the pull request template are empty and 1 required section of the pull request template still holds only its example text, but it does not block the merge.",
            DescriptionRow(PolicyDefined(), both).Why);
        Assert.Equal("The description lacks 1 required line, but it does not block the merge.", DescriptionRow(PolicyDefined(), missing).Why);
    }

    [Fact]
    public void TheRow_CountsSeveralPlaceholderSections()
    {
        var rule = RuleOn.Replace("{ enabled: true }", "{ enabled: true, placeholders: ['TBD'] }");
        var body = Lines("## Summary", "TBD", "", "## Testing", "Describe how you tested the change.", "", "## Checks", "- [x] No secrets or personal data in the diff");

        Assert.Equal("2 required sections of the pull request template still hold only their example text, but it does not block the merge.", DescriptionRow(PolicyDefined(rule), body).Why);
    }

    [Fact]
    public void TheSummary_CarriesTheSameReasonAsTheRow()
    {
        var empty = Lines("## Summary", "Adds the order export.", "", "## Testing", "", "## Checks", "- [x] No secrets or personal data in the diff");
        var policy = PolicyDefined(RuleOn.Replace("mode: warning", "mode: error"));
        var findings = Run(policy, empty).Select(f => f with { SourcePlugin = PrHygieneSkill.PluginName }).ToList();

        var summary = PreMergeChecksBuilder.BuildSummary(PolicyLoader.LoadPrHygiene(policy), findings, "feat: add the order export", "success", MinorGate, false, descriptionTemplateChecked: true);
        var entry = Assert.Single(summary.Checks, c => c.Id == PreMergeCheckCodes.DescriptionId);

        Assert.Equal(PreMergeCheckCodes.ResultFail, entry.Result);
        Assert.Equal("1 required section of the pull request template is empty, so it blocks the merge.", entry.Reason);
    }

    // --- The section reader ---

    [Theory]
    [InlineData("## Testing\nRan it.", "Testing", "Ran it.")]
    [InlineData("## Testing ##\nRan it.", "Testing", "Ran it.")]
    [InlineData("   ## Testing\nRan it.", "Testing", "Ran it.")]
    [InlineData("## Testing\nRan it.\n## Next\nOther.", "Testing", "Ran it.")]
    [InlineData("## Testing\nRan it.\n#### Deep\nMore.", "Testing", "Ran it.|#### Deep|More.")]
    [InlineData("##Testing\nRan it.", "Testing", null)]
    [InlineData("    ## Testing\nRan it.", "Testing", null)]
    [InlineData("#### Testing\nRan it.", "Testing", null)]
    [InlineData("## Testing\nRan it.", "Scope", null)]
    public void SectionLines_FindsTheTextUnderALevelTwoHeading(string body, string heading, string? expected)
    {
        var lines = PrHygieneSkill.SectionLines(body, heading);

        Assert.Equal(expected, lines == null ? null : string.Join("|", lines));
    }

    [Fact]
    public void SectionLines_UsesTheFirstOfTwoEqualHeadings()
    {
        Assert.Equal("First.", string.Join("|", PrHygieneSkill.SectionLines("## Testing\nFirst.\n## Testing\nSecond.", "Testing")!));
    }

    // --- git helpers for the base commit test ---

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-c", "user.name=EIP Test", "-c", "user.email=test@example.test", "-c", "commit.gpgsign=false" }.Concat(args))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        // Both streams are read at the same time, so a long error message cannot fill its pipe while the output is read.
        var errorRead = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        var error = errorRead.GetAwaiter().GetResult();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
        return output.Trim();
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
