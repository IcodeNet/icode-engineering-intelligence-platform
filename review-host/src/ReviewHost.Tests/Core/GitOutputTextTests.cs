using System.Text;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The bytes of git output read as text by <see cref="GitOutputText"/>: a name that is not valid UTF-8 (the usual way of writing text as bytes) is
/// written in git's quoted form, and every valid name and every line of file content reads exactly as UTF-8.
/// </summary>
public class GitOutputTextTests
{
    // Text in which \xNN stands for one raw byte, the rest UTF-8.
    private static byte[] Bytes(string text)
    {
        var bytes = new List<byte>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 3 < text.Length && text[i + 1] == 'x')
            {
                bytes.Add(Convert.ToByte(text.Substring(i + 2, 2), 16));
                i += 3;
            }
            else
                bytes.AddRange(Encoding.UTF8.GetBytes(text[i].ToString()));
        }
        return bytes.ToArray();
    }

    [Fact]
    public void Diff_QuotesEveryNameThatIsNotValidUtf8_InEveryHeader()
    {
        var output = Bytes(string.Join("\n",
            "diff --git a/src/old\\xff.js b/src/new\\xfe.js",
            "similarity index 90%",
            "rename from src/old\\xff.js",
            "rename to src/new\\xfe.js",
            "--- a/src/old\\xff.js",
            "+++ b/src/new\\xfe.js",
            "@@ -1 +1,2 @@",
            " keep",
            "+added",
            "diff --git \"a/src/t\\tx\\xff\" \"b/src/t\\tx\\xff\"",
            "new file mode 100644",
            "Binary files /dev/null and \"b/src/t\\tx\\xff\" differ",
            "diff --git a/src/a b\\xff.js b/src/a b\\xff.js",
            "--- a/src/a b\\xff.js\t",
            "+++ b/src/a b\\xff.js\t",
            "@@ -1 +1 @@",
            "-x",
            "+y",
            ""));

        var text = GitOutputText.Diff(output);

        Assert.Equal(string.Join("\n",
            "diff --git \"a/src/old\\377.js\" \"b/src/new\\376.js\"",
            "similarity index 90%",
            "rename from \"src/old\\377.js\"",
            "rename to \"src/new\\376.js\"",
            "--- \"a/src/old\\377.js\"",
            "+++ \"b/src/new\\376.js\"",
            "@@ -1 +1,2 @@",
            " keep",
            "+added",
            "diff --git \"a/src/t\\tx\\377\" \"b/src/t\\tx\\377\"",
            "new file mode 100644",
            "Binary files /dev/null and \"b/src/t\\tx\\377\" differ",
            "diff --git \"a/src/a b\\377.js\" \"b/src/a b\\377.js\"",
            "--- \"a/src/a b\\377.js\"\t",
            "+++ \"b/src/a b\\377.js\"\t",
            "@@ -1 +1 @@",
            "-x",
            "+y",
            ""), text);
        var added = UnifiedDiffLines.ParseAddedLines(text);
        Assert.Equal(new[] { "\"src/new\\376.js\"", "\"src/a b\\377.js\"" }, added.Order);
    }

    [Fact]
    public void Diff_LeavesContentAndValidNames_AsUtf8_EvenWhenALineLooksLikeAHeader()
    {
        // In a hunk, "+++ " and "--- " start an added or a removed line of content, which keeps its replacement character as before.
        var output = Bytes(string.Join("\n",
            "diff --git a/src/caf\u00e9.js b/src/caf\u00e9.js",
            "--- a/src/caf\u00e9.js",
            "+++ b/src/caf\u00e9.js",
            "@@ -1 +1 @@",
            "--- old \\xff",
            "+++ new \\xff",
            ""));

        var text = GitOutputText.Diff(output);

        Assert.Equal(Encoding.UTF8.GetString(output), text);
        Assert.Contains("+++ new \uFFFD", text);
    }

    [Fact]
    public void NameList_QuotesOnlyANameThatIsNotValidUtf8()
    {
        var names = GitOutputText.NameList(Bytes("src/caf\u00e9.js\0src/bad\\xff.js\0src/a\tb\0\0src/bad\uFFFD.js\0"));

        Assert.Equal(new[] { "src/caf\u00e9.js", "\"src/bad\\377.js\"", "src/a\tb", "src/bad\uFFFD.js" }, names);
    }

    [Theory]
    [InlineData("a/x y and b/x y", "a/x y", "b/x y")]
    [InlineData("a/p and q and b/p and q", "a/p and q", "b/p and q")]
    [InlineData("/dev/null and b/x", "/dev/null", "b/x")]
    [InlineData("a/x and /dev/null", "a/x", "/dev/null")]
    [InlineData("\"a/x and y\" and \"b/z\"", "\"a/x and y\"", "\"b/z\"")]
    // A rename to a quoted name that holds " and ": the split is before the quoted right name, not at its last " and ".
    [InlineData("a/old.bin and \"b/new\\tx\\377 and tail.bin\"", "a/old.bin", "\"b/new\\tx\\377 and tail.bin\"")]
    public void BinarySides_SplitsTheTwoNames(string text, string left, string right)
    {
        Assert.Equal((left, right), GitOutputText.BinarySides(text));
    }

    [Fact]
    public void QuoteBytes_EscapesWhatGitEscapes()
    {
        Assert.Equal("\"a/b\\\\c\\\"d\\t\\001\\177\\303\\251\\377 e\"", GitQuotedPath.QuoteBytes(Bytes("a/b\\c\"d\t\\x01\\x7f\u00e9\\xff e")));
    }

    [Fact]
    public void AGlob_MatchesANameThatIsNotValidUtf8_AsItReadsAsText_WhileTheKeyStaysAsWritten()
    {
        const string lossy = "\"src/bad\\377.js\"";

        Assert.Equal("src/bad\uFFFD.js", GitQuotedPath.DisplayForm(lossy));
        Assert.Equal("src/caf\u00e9.js", GitQuotedPath.DisplayForm("src/caf\u00e9.js"));
        Assert.True(CustomRuleGlob.MatchesGitPath("src/**", lossy));
        Assert.True(CustomRuleGlob.MatchesGitPath("**/*.js", lossy));
        Assert.False(CustomRuleGlob.MatchesGitPath("lib/**", lossy));
        // An exclude or a suppression hides such a name only when the glob matches both readings, so it never hides more than before.
        Assert.False(CustomRuleGlob.MatchesEveryReading("src/**", lossy));
        Assert.True(CustomRuleGlob.MatchesEveryReading("**", lossy));
        Assert.False(PathExclusion.IsExcluded(["src/**"], lossy));
        Assert.False(SuppressionEngine.GlobMatches("src/**", lossy));
        Assert.True(PathExclusion.IsExcluded(["**"], lossy));
        // A valid name matches as before.
        Assert.True(CustomRuleGlob.MatchesEveryReading("src/**", "src/caf\u00e9.js"));
    }

    // .NET puts one U+FFFD in place of each maximal sequence that is not valid UTF-8, not one per byte: E2 82, the start of a three-byte letter cut
    // short, gives one; FF FE, two bytes that can never start a letter, give two.
    [Theory]
    [InlineData("\"src/\\342\\202.js\"", "src/\uFFFD.js")]
    [InlineData("\"src/\\377\\376.js\"", "src/\uFFFD\uFFFD.js")]
    public void DisplayForm_PutsOneReplacementCharacter_InPlaceOfEachMaximalInvalidSequence(string lossy, string shown)
    {
        Assert.Equal(shown, GitQuotedPath.DisplayForm(lossy));
    }

    // A glob that hides a file matches a name that is not valid UTF-8 only when it matches both readings. src/** matches only its display form,
    // "src/bad<U+FFFD>.js" (the name as written starts with a quote), so it neither puts the file in a scope area nor removes it from a custom rule.
    [Fact]
    public void AScopeAreaOrACustomRuleExclude_ThatMatchesOnlyTheDisplayForm_DoesNotHideTheFile()
    {
        const string lossy = "\"src/bad\\377.js\"";
        var srcOnly = new List<System.Text.RegularExpressions.Regex> { CustomRuleGlob.ToRegex("src/**") };
        var everything = new List<System.Text.RegularExpressions.Regex> { CustomRuleGlob.ToRegex("**") };
        var rule = new CustomRule { Id = "acme-rule", Pattern = new System.Text.RegularExpressions.Regex("x"), Exclude = srcOnly };
        var ruleForAll = new CustomRule { Id = "acme-rule", Pattern = new System.Text.RegularExpressions.Regex("x"), Exclude = everything };

        Assert.False(ReviewHost.Skills.PrScopeCheck.IsInScope(srcOnly, lossy));
        Assert.True(rule.AppliesTo(lossy));
        // A glob that matches both readings still applies, as for any name.
        Assert.True(ReviewHost.Skills.PrScopeCheck.IsInScope(everything, lossy));
        Assert.False(ruleForAll.AppliesTo(lossy));
        Assert.True(ReviewHost.Skills.PrScopeCheck.IsInScope(srcOnly, "src/caf\u00e9.js"));
        Assert.False(rule.AppliesTo("src/caf\u00e9.js"));
    }

    // In the -z file list the file named with the quoted text "\377" is keyed /"\377", and the file with the byte 0xFF "\377", as in the diff.
    [Fact]
    public void NameList_KeysAFileNamedWithAQuotedText_ApartFromTheLossyName()
    {
        var names = GitOutputText.NameList(Bytes("\"\\377\"\0\\xff\0src/a.cs\0"));

        Assert.Equal(new[] { "/\"\\377\"", "\"\\377\"", "src/a.cs" }, names);
    }

    // The key /"\377" has three readings: itself, the real name "\377", and the text that name read as when it was taken for a name kept as written.
    // A glob that selects matches any; an exclude must match every one, so it never hides the file where it would not hide each reading.
    [Fact]
    public void AGlob_MatchesTheKeyOfAFileNamedWithAQuotedText_AsTheRealName()
    {
        const string key = "/\"\\377\"";

        Assert.True(CustomRuleGlob.MatchesGitPath("\"*", key));
        Assert.False(CustomRuleGlob.MatchesEveryReading("\"*", key));
        Assert.False(PathExclusion.IsExcluded(["\"*"], key));
        Assert.True(PathExclusion.IsExcluded(["**"], key));
    }

    // The third reading of a marked key is the real name read as text: "src/\377" read as git's quoted form gives src/<U+FFFD>. A custom rule
    // include src/** matches only that reading (the key and the real name start with / and with a quote), and an include needs one reading,
    // so the rule still applies. An exclude src/** does not match every reading, so it does not hide the file.
    [Fact]
    public void ACustomRuleInclude_ThatMatchesOnlyTheThirdReading_StillApplies()
    {
        const string key = "/\"src/\\377\"";
        var srcOnly = new List<System.Text.RegularExpressions.Regex> { CustomRuleGlob.ToRegex("src/**") };
        var included = new CustomRule { Id = "acme-rule", Pattern = new System.Text.RegularExpressions.Regex("x"), Include = srcOnly };
        var excluded = new CustomRule { Id = "acme-rule", Pattern = new System.Text.RegularExpressions.Regex("x"), Exclude = srcOnly };

        Assert.Equal(new[] { key, "\"src/\\377\"", "src/\uFFFD" }, GitQuotedPath.Readings(key));
        Assert.True(included.AppliesTo(key));
        Assert.True(CustomRuleGlob.MatchesGitPath("src/**", key));
        Assert.True(excluded.AppliesTo(key));
        Assert.False(included.AppliesTo("lib/a.cs"));
    }
}
