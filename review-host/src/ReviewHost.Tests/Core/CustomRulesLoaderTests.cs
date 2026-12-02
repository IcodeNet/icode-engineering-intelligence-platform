using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class CustomRulesLoaderTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles)
        {
            try { File.Delete(f); } catch { }
        }
    }

    private string WriteTemp(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-custom-rules-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    private CustomRulesConfig Load(string yaml) => PolicyLoader.LoadCustomRules(WriteTemp(yaml));

    private static string OneRule(string id, string pattern, string extra = "") =>
        $"customRules:\n  rules:\n    - id: '{id}'\n      pattern: '{pattern}'\n{extra}";

    [Fact]
    public void MissingFile_IsDisabled()
    {
        var config = PolicyLoader.LoadCustomRules(Path.Combine(Path.GetTempPath(), $"eip-missing-{Guid.NewGuid():N}.yml"));
        Assert.False(config.Enabled);
        Assert.Empty(config.Rules);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void MissingSection_IsDisabled()
    {
        var config = Load("gate:\n  failThreshold: Major\n");
        Assert.False(config.Enabled);
        Assert.Empty(config.Rules);
    }

    [Fact]
    public void EnabledFalse_LoadsNothingAndWarnsAboutNothing()
    {
        var config = Load("customRules:\n  enabled: false\n  rules:\n    - id: x\n      pattern: '(bad'\n");
        Assert.False(config.Enabled);
        Assert.Empty(config.Rules);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void FullRule_IsParsed()
    {
        var config = Load("""
            customRules:
              enabled: true
              rules:
                - id: no-console-log
                  pattern: 'console\.log\('
                  include: ['src/**']
                  exclude: ['**/*.test.ts', 'src/legacy/**']
                  severity: major
                  message: 'No console.log in server code.'
                  suggestion: 'Use the structured logger.'
                  addedLinesOnly: false
            """);

        Assert.True(config.Enabled);
        Assert.Empty(config.Warnings);
        var rule = Assert.Single(config.Rules);
        Assert.Equal("no-console-log", rule.Id);
        Assert.Equal("Custom-no-console-log", rule.RuleName);
        Assert.Equal(Severity.Major, rule.Severity);
        Assert.Equal("No console.log in server code.", rule.Message);
        Assert.Equal("Use the structured logger.", rule.Suggestion);
        Assert.False(rule.AddedLinesOnly);
        Assert.Single(rule.Include);
        Assert.Equal(2, rule.Exclude.Count);
        Assert.Equal(CustomRuleLimits.MatchTimeout, rule.Pattern.MatchTimeout);
        Assert.True((rule.Pattern.Options & System.Text.RegularExpressions.RegexOptions.CultureInvariant) != 0);
        Assert.Matches(rule.Pattern, "console.log('x')");
    }

    [Fact]
    public void Defaults_AreMinorAddedLinesOnlyAndEveryFile()
    {
        var config = Load(OneRule("todo", "TODO"));
        var rule = Assert.Single(config.Rules);
        Assert.Equal(Severity.Minor, rule.Severity);
        Assert.True(rule.AddedLinesOnly);
        Assert.Null(rule.Message);
        Assert.Null(rule.Suggestion);
        Assert.Empty(rule.Include);
        Assert.Empty(rule.Exclude);
        Assert.True(rule.AppliesTo("any/path/at/all.txt"));
        Assert.Empty(config.Warnings);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1abc")]
    [InlineData("has space")]
    [InlineData("a/b")]
    [InlineData("-lead")]
    [InlineData("café")]
    public void InvalidId_SkipsTheRule_WithAWarning(string id)
    {
        var config = Load(OneRule(id, "x") + "    - id: ok\n      pattern: 'y'\n");
        var rule = Assert.Single(config.Rules);
        Assert.Equal("ok", rule.Id);
        var warning = Assert.Single(config.Warnings);
        Assert.StartsWith("customRules.rules[0]: id", warning);
        Assert.EndsWith("rule skipped", warning);
    }

    [Fact]
    public void IdLength_AllowsSixtyFourCharactersAndRejectsMore()
    {
        var ok = new string('a', 64);
        var tooLong = new string('a', 65);
        Assert.Single(Load(OneRule(ok, "x")).Rules);
        var config = Load(OneRule(tooLong, "x"));
        Assert.Empty(config.Rules);
        Assert.Single(config.Warnings);
    }

    [Fact]
    public void IdWithDotsUnderscoresAndHyphens_IsValid()
    {
        var config = Load(OneRule("Acme.no_eval-1", "eval\\("));
        Assert.Equal("Custom-Acme.no_eval-1", Assert.Single(config.Rules).RuleName);
    }

    [Fact]
    public void DuplicateId_SkipsTheLaterRule_IgnoringCase()
    {
        var config = Load(OneRule("dup", "a") + "    - id: DUP\n      pattern: 'b'\n");
        Assert.Equal("a", Assert.Single(config.Rules).Pattern.ToString());
        Assert.Contains("used by an earlier rule", Assert.Single(config.Warnings));
    }

    [Fact]
    public void InvalidRegex_IsAWarning_AndOtherRulesStillLoad()
    {
        var config = Load(OneRule("broken", "(unclosed") + "    - id: fine\n      pattern: 'ok'\n");
        Assert.Equal("fine", Assert.Single(config.Rules).Id);
        var warning = Assert.Single(config.Warnings);
        Assert.Contains("id 'broken'", warning);
        Assert.Contains("not a valid regular expression", warning);
        Assert.EndsWith("rule skipped", warning);
    }

    [Fact]
    public void MissingPattern_SkipsTheRule()
    {
        var config = Load("customRules:\n  rules:\n    - id: nopattern\n");
        Assert.Empty(config.Rules);
        Assert.Contains("pattern is missing", Assert.Single(config.Warnings));
    }

    [Fact]
    public void MissingId_SkipsTheRule()
    {
        var config = Load("customRules:\n  rules:\n    - pattern: 'x'\n");
        Assert.Empty(config.Rules);
        Assert.Contains("id is missing", Assert.Single(config.Warnings));
    }

    [Fact]
    public void PatternLength_LimitIsEnforced()
    {
        var atLimit = new string('a', CustomRuleLimits.MaxPatternLength);
        var overLimit = new string('a', CustomRuleLimits.MaxPatternLength + 1);
        Assert.Single(Load(OneRule("fits", atLimit)).Rules);
        var config = Load(OneRule("long", overLimit));
        Assert.Empty(config.Rules);
        Assert.Contains("longer than 500 characters", Assert.Single(config.Warnings));
    }

    [Fact]
    public void RuleCount_IsCappedAtFifty()
    {
        var yaml = "customRules:\n  rules:\n" + string.Concat(Enumerable.Range(0, 51).Select(i => $"    - id: r{i}\n      pattern: 'x{i}'\n"));
        var config = Load(yaml);
        Assert.Equal(CustomRuleLimits.MaxRules, config.Rules.Count);
        Assert.Contains("more than 50 rules", Assert.Single(config.Warnings));
    }

    [Fact]
    public void UnknownSeverity_UsesMinor_WithAWarning()
    {
        var config = Load(OneRule("sev", "x", "      severity: critical\n"));
        Assert.Equal(Severity.Minor, Assert.Single(config.Rules).Severity);
        Assert.Contains("using Minor", Assert.Single(config.Warnings));
    }

    [Fact]
    public void NumericSeverity_IsNotAccepted()
    {
        var config = Load(OneRule("sev", "x", "      severity: 3\n"));
        Assert.Equal(Severity.Minor, Assert.Single(config.Rules).Severity);
        Assert.Single(config.Warnings);
    }

    [Theory]
    [InlineData("no", false)]
    [InlineData("off", false)]
    [InlineData("YES", true)]
    public void AddedLinesOnly_AcceptsBooleanSpellings(string text, bool expected)
    {
        var config = Load(OneRule("b", "x", $"      addedLinesOnly: {text}\n"));
        Assert.Equal(expected, Assert.Single(config.Rules).AddedLinesOnly);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void AddedLinesOnly_NotABoolean_UsesTrue_WithAWarning()
    {
        var config = Load(OneRule("b", "x", "      addedLinesOnly: maybe\n"));
        Assert.True(Assert.Single(config.Rules).AddedLinesOnly);
        Assert.Contains("is not a boolean; using true", Assert.Single(config.Warnings));
    }

    [Fact]
    public void TooManyGlobs_SkipsTheRule_SoItNeverWidens()
    {
        var globs = string.Join(", ", Enumerable.Range(0, CustomRuleLimits.MaxGlobsPerList + 1).Select(i => $"'src/{i}/**'"));
        var config = Load(OneRule("scoped", "x", $"      include: [{globs}]\n"));
        Assert.Empty(config.Rules);
        Assert.Contains("include has more than 20 globs", Assert.Single(config.Warnings));
    }

    [Fact]
    public void OverLongGlob_SkipsTheRule()
    {
        var config = Load(OneRule("scoped", "x", $"      exclude: ['{new string('a', CustomRuleLimits.MaxGlobLength + 1)}']\n"));
        Assert.Empty(config.Rules);
        Assert.Contains("a glob in exclude is longer than 200 characters", Assert.Single(config.Warnings));
    }

    [Fact]
    public void LongMessage_IsCut()
    {
        var config = Load(OneRule("msg", "x", $"      message: '{new string('m', 900)}'\n"));
        Assert.Equal(CustomRuleLimits.MaxTextLength, Assert.Single(config.Rules).Message!.Length);
    }

    [Fact]
    public void RuleThatIsNotAMap_IsReported()
    {
        var config = Load("customRules:\n  rules:\n    - just-text\n");
        Assert.Empty(config.Rules);
        Assert.Contains("customRules.rules[0]: expected a map", Assert.Single(config.Warnings));
    }

    [Fact]
    public void ListShapedSection_IsNotRead_AndTheValidatorSaysSo()
    {
        var path = WriteTemp("customRules:\n  - id: x\n    pattern: 'y'\n");
        Assert.False(PolicyLoader.LoadCustomRules(path).Enabled);
        Assert.Contains("customRules: expected a map, found a list; using the default", PolicyValidator.Validate(path));
    }

    [Fact]
    public void Validator_AcceptsEveryCustomRulesKey_AndNamesUnknownOnes()
    {
        var known = WriteTemp("""
            customRules:
              enabled: true
              rules:
                - id: a
                  pattern: 'x'
                  include: ['src/**']
                  exclude: ['docs/**']
                  severity: Major
                  message: 'm'
                  suggestion: 's'
                  addedLinesOnly: true
            """);
        Assert.Empty(PolicyValidator.Validate(known));

        var unknown = WriteTemp("customRules:\n  rules:\n    - id: a\n      pattern: 'x'\n      regex: 'y'\n");
        Assert.Contains("customRules.rules[0].regex: unknown key; ignored", PolicyValidator.Validate(unknown));
    }

    [Fact]
    public void NonBooleanEnabled_IsReportedByTheBooleanWarnings()
    {
        var path = WriteTemp("customRules:\n  enabled: sometimes\n");
        Assert.Contains(PolicyLoader.GetBooleanWarnings(path), w => w.StartsWith("customRules.enabled: 'sometimes' is not a boolean"));
    }

    [Fact]
    public void RepositorySection_ReplacesTheBaseSectionWhole()
    {
        var basePath = WriteTemp(OneRule("from-base", "a"));
        var repoPath = WriteTemp(OneRule("from-repo", "b"));
        var effective = PolicyLoader.GetEffectivePolicyPath(basePath, repoPath);
        _tempFiles.Add(effective);

        var rule = Assert.Single(PolicyLoader.LoadCustomRules(effective).Rules);
        Assert.Equal("from-repo", rule.Id);
    }

    [Theory]
    [InlineData("**/*.ts", "a.ts", true)]
    [InlineData("**/*.ts", "src/deep/a.ts", true)]
    [InlineData("**/*.ts", "src/a.tsx", false)]
    [InlineData("src/**", "src/a/b.ts", true)]
    [InlineData("src/**", "srcs/a.ts", false)]
    [InlineData("*.md", "README.md", true)]
    [InlineData("*.md", "docs/README.md", false)]
    [InlineData("SRC/*.CS", "src/Program.cs", true)]
    [InlineData("src/?.ts", "src/a.ts", true)]
    [InlineData("src/?.ts", "src/ab.ts", false)]
    [InlineData("./src/a.ts", "src/a.ts", true)]
    [InlineData("a+b(1).ts", "a+b(1).ts", true)]
    public void Glob_MatchesWholePathsOnly(string glob, string path, bool expected)
    {
        Assert.Equal(expected, CustomRuleGlob.ToRegex(glob).IsMatch(path));
    }

    [Fact]
    public void AppliesTo_RequiresAnIncludeMatch_AndNoExcludeMatch()
    {
        var rule = Assert.Single(Load(OneRule("scope", "x", "      include: ['src/**']\n      exclude: ['**/*.test.ts']\n")).Rules);
        Assert.True(rule.AppliesTo("src/a.ts"));
        Assert.False(rule.AppliesTo("scripts/a.ts"));
        Assert.False(rule.AppliesTo("src/a.test.ts"));
    }

    [Fact]
    public void SimplePattern_UsesTheNonBacktrackingEngine()
    {
        var rule = Assert.Single(Load(OneRule("simple", "console\\.log\\(")).Rules);
        Assert.True((rule.Pattern.Options & System.Text.RegularExpressions.RegexOptions.NonBacktracking) != 0);
        Assert.Equal(CustomRuleLimits.MatchTimeout, rule.Pattern.MatchTimeout);
    }

    [Theory]
    [InlineData("TODO(?!\\()")]
    [InlineData("(a)\\1")]
    [InlineData("(?>a+)b")]
    public void PatternWithLookaroundOrBackreference_FallsBackToTheBacktrackingEngine(string pattern)
    {
        var config = Load(OneRule("fallback", pattern));
        var rule = Assert.Single(config.Rules);
        Assert.Equal(System.Text.RegularExpressions.RegexOptions.None, rule.Pattern.Options & System.Text.RegularExpressions.RegexOptions.NonBacktracking);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void MessageAndSuggestion_LoseBidiZeroWidthAndControlCharacters()
    {
        var config = Load(OneRule("text", "x", "      message: \"a\\u202Eb\\u200Bc\\nd\"\n      suggestion: \"\\uFEFFfix\\u2028it\"\n"));
        var rule = Assert.Single(config.Rules);
        Assert.Equal("abc d", rule.Message);
        Assert.Equal("fixit", rule.Suggestion);
    }


    private const string GroupedPattern = @"^(\s*)var\s+(\w+)";

    private static string ReplacementLine(string yamlValue) => $"      replacement: {yamlValue}\n";

    [Fact]
    public void Replacement_IsReadWithItsGroupSubstitutions()
    {
        var config = Load(OneRule("no-var", GroupedPattern, ReplacementLine("'${1}let $2'")));

        Assert.Empty(config.Warnings);
        Assert.Equal("${1}let $2", Assert.Single(config.Rules).Replacement);
    }

    [Fact]
    public void Replacement_Missing_IsNull()
    {
        Assert.Null(Assert.Single(Load(OneRule("no-var", GroupedPattern)).Rules).Replacement);
    }

    [Fact]
    public void Replacement_Empty_IsValidAndRemovesTheLine()
    {
        var config = Load(OneRule("no-debugger", "debugger;", ReplacementLine("''")));

        Assert.Empty(config.Warnings);
        Assert.Equal("", Assert.Single(config.Rules).Replacement);
    }

    [Fact]
    public void Replacement_TrailingLineBreakOfABlockScalarIsDropped()
    {
        var config = Load("""
            customRules:
              rules:
                - id: two-lines
                  pattern: 'x'
                  replacement: |
                    first
                    second
            """);

        Assert.Empty(config.Warnings);
        Assert.Equal("first\nsecond", Assert.Single(config.Rules).Replacement);
    }

    [Theory]
    [InlineData("'$$ and $& and $0 and $1 and ${2}'")]
    [InlineData("'cost: $ 5 and a lone $'")]
    public void Replacement_SupportedSubstitutions_AreAccepted(string yamlValue)
    {
        var config = Load(OneRule("subs", GroupedPattern, ReplacementLine(yamlValue)));

        Assert.Empty(config.Warnings);
        Assert.NotNull(Assert.Single(config.Rules).Replacement);
    }

    [Fact]
    public void Replacement_CanNameAGroupOfThePattern()
    {
        var config = Load(OneRule("named", @"(?<kw>var)\s+(?<id>\w+)", ReplacementLine("'let ${id}'")));

        Assert.Empty(config.Warnings);
        Assert.Equal("let ${id}", Assert.Single(config.Rules).Replacement);
    }

    [Theory]
    [InlineData("'$3'")]
    [InlineData("'${nope}'")]
    [InlineData("'${}'")]
    [InlineData("'${1'")]
    [InlineData("'$1234'")]
    [InlineData("'a $` b'")]
    [InlineData("\"a $' b\"")]
    [InlineData("'a $+ b'")]
    [InlineData("'a $_ b'")]
    public void Replacement_ThatNamesAMissingGroupOrAnUnsupportedSubstitution_IsDroppedAndTheRuleStillRuns(string yamlValue)
    {
        var config = Load(OneRule("bad", GroupedPattern, ReplacementLine(yamlValue)));

        var rule = Assert.Single(config.Rules);
        Assert.Null(rule.Replacement);
        var warning = Assert.Single(config.Warnings);
        Assert.Contains("replacement is not usable", warning);
        Assert.Contains("the rule runs without a fix", warning);
    }

    [Fact]
    public void Replacement_WithGroupReferenceAndNoGroupsInThePattern_IsDropped()
    {
        var config = Load(OneRule("nogroups", "console", ReplacementLine("'$1'")));

        Assert.Null(Assert.Single(config.Rules).Replacement);
        Assert.Single(config.Warnings);
    }

    [Fact]
    public void Replacement_LongerThanTheLimit_IsDropped()
    {
        var config = Load(OneRule("long", "x", ReplacementLine($"'{new string('a', CustomRuleLimits.MaxReplacementLength + 1)}'")));

        Assert.Null(Assert.Single(config.Rules).Replacement);
        Assert.Contains("longer than 500 characters", Assert.Single(config.Warnings));
    }

    [Fact]
    public void Replacement_AtTheLengthLimit_IsAccepted()
    {
        var config = Load(OneRule("long", "x", ReplacementLine($"'{new string('a', CustomRuleLimits.MaxReplacementLength)}'")));

        Assert.Empty(config.Warnings);
        Assert.Equal(CustomRuleLimits.MaxReplacementLength, Assert.Single(config.Rules).Replacement!.Length);
    }

    [Fact]
    public void Replacement_WithMoreLinesThanTheCap_IsDropped_AndTheCapItselfIsAccepted()
    {
        string Lines(int count) => "\"" + string.Join("\\n", Enumerable.Repeat("x", count)) + "\"";

        var over = Load(OneRule("over", "x", ReplacementLine(Lines(CustomRuleLimits.MaxFixLines + 1))));
        Assert.Null(Assert.Single(over.Rules).Replacement);
        Assert.Contains("more than 10 lines", Assert.Single(over.Warnings));

        var atCap = Load(OneRule("cap", "x", ReplacementLine(Lines(CustomRuleLimits.MaxFixLines))));
        Assert.Empty(atCap.Warnings);
        Assert.Equal(CustomRuleLimits.MaxFixLines, Assert.Single(atCap.Rules).Replacement!.Split('\n').Length);
    }

    [Theory]
    [InlineData("\"a\\x07b\"")]
    [InlineData("\"a\\u202Eb\"")]
    [InlineData("\"a\\u200Bb\"")]
    [InlineData("\"a\\rb\"")]
    public void Replacement_WithControlOrInvisibleCharacters_IsDropped(string yamlValue)
    {
        var config = Load(OneRule("hidden", "x", ReplacementLine(yamlValue)));

        Assert.Null(Assert.Single(config.Rules).Replacement);
        Assert.Contains("control, invisible or direction-changing", Assert.Single(config.Warnings));
    }

    [Fact]
    public void Replacement_KeepsTabsAndLineBreaks()
    {
        var config = Load(OneRule("layout", "x", ReplacementLine("\"a\\n\\tb\"")));

        Assert.Empty(config.Warnings);
        Assert.Equal("a\n\tb", Assert.Single(config.Rules).Replacement);
    }

    [Fact]
    public void LoadReviewSuggestions_IsOffUnlessTheKeyIsTrue()
    {
        Assert.False(PolicyLoader.LoadReviewSuggestions(WriteTemp("gate:\n  failThreshold: Major\n")).Enabled);
        Assert.False(PolicyLoader.LoadReviewSuggestions(WriteTemp("review:\n  suggestions:\n    enabled: false\n")).Enabled);
        Assert.False(PolicyLoader.LoadReviewSuggestions(WriteTemp("review:\n  suggestions:\n    enabled: maybe\n")).Enabled);
        Assert.False(PolicyLoader.LoadReviewSuggestions(WriteTemp("review:\n  suggestions: true\n")).Enabled);
        Assert.False(PolicyLoader.LoadReviewSuggestions(WriteTemp("review: {}\n")).Enabled);
        Assert.False(PolicyLoader.LoadReviewSuggestions(Path.Combine(Path.GetTempPath(), $"eip-missing-{Guid.NewGuid():N}.yml")).Enabled);
        Assert.True(PolicyLoader.LoadReviewSuggestions(WriteTemp("review:\n  suggestions:\n    enabled: true\n")).Enabled);
        Assert.True(PolicyLoader.LoadReviewSuggestions(WriteTemp("review:\n  suggestions:\n    enabled: yes\n")).Enabled);
    }
}
