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
        // An exclude applies exactly where it applies to the name read as text, so it hides nothing more.
        Assert.True(PathExclusion.IsExcluded(["src/**"], lossy));
        Assert.False(PathExclusion.IsExcluded(["test/**"], lossy));
    }
}
