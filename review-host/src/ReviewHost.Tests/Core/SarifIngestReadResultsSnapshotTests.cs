using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// Characterisation tests of the private <c>SarifIngest.ReadResults</c> and of <see cref="SarifIngest.NormalizeLocation"/>. Each test pins the exact
/// output for good and bad input: every result in its order with its rule id, level, message, location and line and secret mark, and the truncated
/// flag; and the kind and file of every location. They hold the behaviour still while the two methods are split into helpers, so a change to a
/// fallback, a check, a cap or an order fails one of them. <c>ReadResults</c> is private and is called through reflection, found by its name
/// only (it must stay the one private static method of that name).
/// </summary>
public sealed class SarifIngestReadResultsSnapshotTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "eip-ingest-root")).Replace('\\', '/').TrimEnd('/');

    private static readonly MethodInfo ReadResultsMethod =
        typeof(SarifIngest).GetMethod("ReadResults", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("SarifIngest.ReadResults was not found");

    /// <summary>The severity function of a source with the default map: an unknown level counts as <c>warning</c>.</summary>
    private static Severity DefaultSeverity(string level) => level switch
    {
        "error" => Severity.Major,
        "warning" => Severity.Minor,
        "note" or "none" => Severity.Info,
        _ => Severity.Minor
    };

    /// <summary>A SARIF document with single quotes for double quotes, so the JSON reads more easily.</summary>
    private static string J(string json) => json.Replace('\'', '"');

    /// <summary>Calls <c>ReadResults</c> on the <c>runs</c> array of <paramref name="json"/> and writes one line per result, then the truncated flag.</summary>
    private static string Read(string json, Func<string, Severity>? severityOf = null)
    {
        using var document = JsonDocument.Parse(json);
        var runs = document.RootElement.GetProperty("runs");
        var args = new object?[] { runs, severityOf ?? DefaultSeverity, null };
        var list = (IEnumerable)ReadResultsMethod.Invoke(null, args)!;
        var sb = new StringBuilder();
        foreach (var item in list)
            sb.Append(Line(item)).Append('\n');
        sb.Append("truncated=").Append((bool)args[2]! ? 1 : 0).Append('\n');
        return sb.ToString();
    }

    private static List<string> ReadLines(string json, out bool truncated)
    {
        using var document = JsonDocument.Parse(json);
        var args = new object?[] { document.RootElement.GetProperty("runs"), (Func<string, Severity>)DefaultSeverity, null };
        var list = (IEnumerable)ReadResultsMethod.Invoke(null, args)!;
        truncated = (bool)args[2]!;
        return list.Cast<object>().Select(Line).ToList();
    }

    private static string Line(object result)
    {
        string Get(string name)
        {
            var value = result.GetType().GetProperty(name)!.GetValue(result);
            return value switch
            {
                null => "(null)",
                bool b => b ? "1" : "0",
                string s => "[" + s + "]",
                _ => value.ToString()!
            };
        }
        return $"rule={Get("RuleId")} level={Get("Level")} message={Get("Message")} uri={Get("Uri")} line={Get("Line")} secret={Get("Secret")}";
    }

    private static void Pin(string expected, string actual) => Assert.Equal(expected.ReplaceLineEndings("\n"), actual);

    private static string Location(string uri, int? line = null) =>
        "'locations':[{'physicalLocation':{'artifactLocation':{'uri':'" + uri + "'}" + (line == null ? "" : ",'region':{'startLine':" + line + "}") + "}}]";

    [Fact]
    public void TheRuleId_ComesFromRuleId_ThenRuleDotId_ThenTheRuleAtRuleIndex_ThenIsUnknown()
    {
        var json = J("{'runs':[{'tool':{'driver':{'name':'t','rules':[{'id':'IDX0'},{'id':'IDX1','shortDescription':{'text':'one'}},5]}},'results':["
            + "{'ruleId':'A','rule':{'id':'B'},'ruleIndex':1,'message':{'text':'a'}},"
            + "{'ruleId':'  ','rule':{'id':'B'},'ruleIndex':1,'message':{'text':'b'}},"
            + "{'rule':{'id':' '},'ruleIndex':1,'message':{'text':'c'}},"
            + "{'rule':'B','ruleIndex':0,'message':{'text':'d'}},"
            + "{'ruleIndex':3,'message':{'text':'e'}},"
            + "{'ruleIndex':-1,'message':{'text':'f'}},"
            + "{'ruleIndex':'1','message':{'text':'g'}},"
            + "{'ruleIndex':1.5,'message':{'text':'h'}},"
            + "{'ruleId':7,'ruleIndex':0,'message':{'text':'i'}},"
            + "{'ruleId':' R ','message':{'text':'j'}},"
            + "{'ruleId':'IDX1'},"
            + "{'ruleIndex':2},"
            + "{'message':{'text':''}}"
            + "]},{'results':[{'ruleIndex':0,'message':{'text':'k'}},{'ruleId':'IDX1'}]}]}");
        Pin("""
            rule=[A] level=[warning] message=[a] uri=(null) line=(null) secret=0
            rule=[B] level=[warning] message=[b] uri=(null) line=(null) secret=0
            rule=[IDX1] level=[warning] message=[c] uri=(null) line=(null) secret=0
            rule=[IDX0] level=[warning] message=[d] uri=(null) line=(null) secret=0
            rule=[unknown] level=[warning] message=[e] uri=(null) line=(null) secret=0
            rule=[unknown] level=[warning] message=[f] uri=(null) line=(null) secret=0
            rule=[unknown] level=[warning] message=[g] uri=(null) line=(null) secret=0
            rule=[unknown] level=[warning] message=[h] uri=(null) line=(null) secret=0
            rule=[IDX0] level=[warning] message=[i] uri=(null) line=(null) secret=0
            rule=[ R ] level=[warning] message=[j] uri=(null) line=(null) secret=0
            rule=[IDX1] level=[warning] message=[one] uri=(null) line=(null) secret=0
            rule=[unknown] level=[warning] message=[unknown] uri=(null) line=(null) secret=0
            rule=[unknown] level=[warning] message=[unknown] uri=(null) line=(null) secret=0
            rule=[unknown] level=[warning] message=[k] uri=(null) line=(null) secret=0
            rule=[IDX1] level=[warning] message=[IDX1] uri=(null) line=(null) secret=0
            truncated=0

            """, Read(json));
    }

    [Fact]
    public void TheRuleAtRuleIndex_WinsOverTheRuleWithTheSameId_ForTheLevelTheDescriptionAndTheSecretMark()
    {
        var json = J("{'runs':[{'tool':{'driver':{'name':'t','rules':["
            + "{'id':'A','defaultConfiguration':{'level':'error'},'shortDescription':{'text':'rule A'}},"
            + "{'id':'B','defaultConfiguration':{'level':'note'},'shortDescription':{'text':'rule B'},'properties':{'tags':['secret']}}]}},'results':["
            + "{'ruleId':'A','ruleIndex':1},"
            + "{'ruleId':'A'},"
            + "{'ruleId':'B','ruleIndex':0},"
            + "{'ruleId':'B','ruleIndex':9}"
            + "]}]}");
        Pin("""
            rule=[A] level=[note] message=[rule B] uri=(null) line=(null) secret=1
            rule=[A] level=[error] message=[rule A] uri=(null) line=(null) secret=0
            rule=[B] level=[error] message=[rule A] uri=(null) line=(null) secret=0
            rule=[B] level=[note] message=[rule B] uri=(null) line=(null) secret=1
            truncated=0

            """, Read(json));
    }

    [Fact]
    public void EveryLevel_IsTrimmedAndLowerCased_AndAMissingLevelFallsBackToTheRuleDefault_ThenWarning()
    {
        var json = J("{'runs':[{'tool':{'driver':{'name':'t','rules':[{'id':'D','defaultConfiguration':{'level':' Note '}},{'id':'E','defaultConfiguration':{'level':5}}]}},'results':["
            + "{'ruleId':'R','level':'error'},"
            + "{'ruleId':'R','level':'warning'},"
            + "{'ruleId':'R','level':'note'},"
            + "{'ruleId':'R','level':'none'},"
            + "{'ruleId':'R','level':' ERROR '},"
            + "{'ruleId':'R','level':'Bogus'},"
            + "{'ruleId':'R','level':''},"
            + "{'ruleId':'R'},"
            + "{'ruleId':'R','level':null},"
            + "{'ruleId':'D'},"
            + "{'ruleId':'D','level':7},"
            + "{'ruleId':'D','level':'error'},"
            + "{'ruleId':'E'}"
            + "]}]}");
        Pin("""
            rule=[R] level=[error] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[note] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[none] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[error] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[bogus] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=(null) line=(null) secret=0
            rule=[D] level=[note] message=[D] uri=(null) line=(null) secret=0
            rule=[D] level=[note] message=[D] uri=(null) line=(null) secret=0
            rule=[D] level=[error] message=[D] uri=(null) line=(null) secret=0
            rule=[E] level=[warning] message=[E] uri=(null) line=(null) secret=0
            truncated=0

            """, Read(json));
    }

    [Fact]
    public void TheMessage_IsTheText_ThenTheMarkdown_ThenTheRuleDescription_ThenTheRuleId_AndIsCleanedAndCut()
    {
        var words = string.Concat(Enumerable.Repeat("word ", 120));
        var json = J("{'runs':[{'tool':{'driver':{'name':'t','rules':[{'id':'D','shortDescription':{'text':' described '}},{'id':'L','shortDescription':{'text':'" + words + "'}}]}},'results':["
            + "{'ruleId':'R','message':{'text':'text','markdown':'md'}},"
            + "{'ruleId':'R','message':{'markdown':'md'}},"
            + "{'ruleId':'R','message':{'text':'','markdown':'md'}},"
            + "{'ruleId':'R','message':{'text':5,'markdown':'md'}},"
            + "{'ruleId':'D','message':{'text':'   '}},"
            + "{'ruleId':'R','message':{'text':'   '}},"
            + "{'ruleId':'R','message':'plain'},"
            + "{'ruleId':'R','message':{'text':'  padded  '}},"
            + "{'ruleId':'R','message':{'text':'a\\u0007b\\u202Ec'}},"
            + "{'ruleId':'R','message':{'text':'" + words + "'}},"
            + "{'ruleId':'L'}"
            + "]}]}");
        var cut = string.Concat(Enumerable.Repeat("word ", 100)).TrimEnd() + "...";
        Pin($"""
            rule=[R] level=[warning] message=[text] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[md] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[md] uri=(null) line=(null) secret=0
            rule=[D] level=[warning] message=[described] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[padded] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[abc] uri=(null) line=(null) secret=0
            rule=[R] level=[warning] message=[{cut}] uri=(null) line=(null) secret=0
            rule=[L] level=[warning] message=[{cut}] uri=(null) line=(null) secret=0
            truncated=0

            """, Read(json));
    }

    [Fact]
    public void TheStartLine_IsKeptOnlyWhenItIsAWholeNumberFromOneToIntMax()
    {
        string Region(string region) => "{'ruleId':'R','locations':[{'physicalLocation':{'artifactLocation':{'uri':'a.cs'}" + region + "}}]}";
        var json = J("{'runs':[{'results':["
            + string.Join(",",
                Region(""),
                Region(",'region':{}"),
                Region(",'region':{'startLine':0}"),
                Region(",'region':{'startLine':-1}"),
                Region(",'region':{'startLine':1}"),
                Region(",'region':{'startLine':2147483647}"),
                Region(",'region':{'startLine':2147483648}"),
                Region(",'region':{'startLine':99999999999999999999}"),
                Region(",'region':{'startLine':1.5}"),
                Region(",'region':{'startLine':2.0}"),
                Region(",'region':{'startLine':'3'}"),
                Region(",'region':{'startLine':null}"),
                Region(",'region':5"))
            + "]}]}");
        Pin("""
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=1 secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=2147483647 secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            rule=[R] level=[warning] message=[R] uri=[a.cs] line=(null) secret=0
            truncated=0

            """, Read(json));
    }

    [Fact]
    public void TheLocation_IsTheFirstPhysicalLocation_WithItsUriAsWritten_AndUriBaseIdIsNotRead()
    {
        var json = J("{'runs':[{'results':["
            + "{'ruleId':'A'},"
            + "{'ruleId':'B','locations':{}},"
            + "{'ruleId':'C','locations':[]},"
            + "{'ruleId':'D','locations':[5]},"
            + "{'ruleId':'E','locations':[{'physicalLocation':{}}]},"
            + "{'ruleId':'F','locations':[{'logicalLocations':[{'name':'x'}]},{'physicalLocation':{'artifactLocation':{'uri':'second.cs'},'region':{'startLine':4}}}]},"
            + "{'ruleId':'G','locations':[{'physicalLocation':{'artifactLocation':{'uri':'first.cs'},'region':{'startLine':3}}},{'physicalLocation':{'artifactLocation':{'uri':'second.cs'},'region':{'startLine':4}}}]},"
            + "{'ruleId':'H','locations':[{'physicalLocation':{'artifactLocation':{'uri':5}}}]},"
            + "{'ruleId':'I','locations':[{'physicalLocation':{'artifactLocation':{'uri':'src/a.cs','uriBaseId':'SRCROOT'}}}]},"
            + "{'ruleId':'J','locations':[{'physicalLocation':{'artifactLocation':{'uri':'  ./src\\\\a.cs '}}}]},"
            + "{'ruleId':'K','locations':[{'physicalLocation':{'artifactLocation':{'uri':''}}}]},"
            + "{'ruleId':'L','locations':[{'physicalLocation':{'region':{'startLine':6}}}]},"
            + "{'ruleId':'M','locations':[{'physicalLocation':{'artifactLocation':{'uri':'file:///x/%2e%2e/y%20z.cs'},'region':{'startLine':7}}}]}"
            + "]}]}");
        Pin("""
            rule=[A] level=[warning] message=[A] uri=(null) line=(null) secret=0
            rule=[B] level=[warning] message=[B] uri=(null) line=(null) secret=0
            rule=[C] level=[warning] message=[C] uri=(null) line=(null) secret=0
            rule=[D] level=[warning] message=[D] uri=(null) line=(null) secret=0
            rule=[E] level=[warning] message=[E] uri=(null) line=(null) secret=0
            rule=[F] level=[warning] message=[F] uri=(null) line=(null) secret=0
            rule=[G] level=[warning] message=[G] uri=[first.cs] line=3 secret=0
            rule=[H] level=[warning] message=[H] uri=(null) line=(null) secret=0
            rule=[I] level=[warning] message=[I] uri=[src/a.cs] line=(null) secret=0
            rule=[J] level=[warning] message=[J] uri=[  ./src\a.cs ] line=(null) secret=0
            rule=[K] level=[warning] message=[K] uri=[] line=(null) secret=0
            rule=[L] level=[warning] message=[L] uri=(null) line=6 secret=0
            rule=[M] level=[warning] message=[M] uri=[file:///x/%2e%2e/y%20z.cs] line=7 secret=0
            truncated=0

            """, Read(json));
    }

    [Fact]
    public void RunsAndResultsThatAreNotObjects_PassAndNotApplicableResults_AndSuppressedResults_AreSkipped()
    {
        var json = J("{'runs':[5,{'results':{}},{'tool':{}},{'results':["
            + "5,"
            + "{'ruleId':'P','kind':'PASS'},"
            + "{'ruleId':'N','kind':'notapplicable'},"
            + "{'ruleId':'F','kind':'fail'},"
            + "{'ruleId':'I','kind':'informational'},"
            + "{'ruleId':'K','kind':7},"
            + "{'ruleId':'S0','suppressions':[]},"
            + "{'ruleId':'S1','suppressions':[{}]},"
            + "{'ruleId':'S2','suppressions':{}},"
            + "'text'"
            + "]}]}");
        Pin("""
            rule=[F] level=[warning] message=[F] uri=(null) line=(null) secret=0
            rule=[I] level=[warning] message=[I] uri=(null) line=(null) secret=0
            rule=[K] level=[warning] message=[K] uri=(null) line=(null) secret=0
            rule=[S0] level=[warning] message=[S0] uri=(null) line=(null) secret=0
            rule=[S2] level=[warning] message=[S2] uri=(null) line=(null) secret=0
            truncated=0

            """, Read(json));
    }

    [Fact]
    public void TheSecretMark_ComesFromTheToolName_TheRuleTags_OrTheResultTags()
    {
        var rules = "[{'id':'T','properties':{'tags':['Secret-Leak']}},{'id':'P','properties':{'tags':'secret'}},{'id':'O','properties':{'tags':['other',7]}}]";
        var results = "{'ruleId':'T'},{'ruleIndex':0},{'ruleId':'P'},{'ruleId':'O'},{'ruleId':'X','properties':{'tags':['a','api-secrets']}},"
            + "{'ruleId':'Y','properties':{'tags':[1,'secret']}},{'ruleId':'Z','properties':{'tags':['secure']}},{'ruleId':'W','properties':{}}";
        var json = J("{'runs':[{'tool':{'driver':{'name':'scanner','rules':" + rules + "}},'results':[" + results + "]},"
            + "{'tool':{'driver':{'name':'Gitleaks'}},'results':[{'ruleId':'G'}]},"
            + "{'tool':{'driver':{'name':5}},'results':[{'ruleId':'Q'}]}]}");
        Pin("""
            rule=[T] level=[warning] message=[T] uri=(null) line=(null) secret=1
            rule=[T] level=[warning] message=[T] uri=(null) line=(null) secret=1
            rule=[P] level=[warning] message=[P] uri=(null) line=(null) secret=0
            rule=[O] level=[warning] message=[O] uri=(null) line=(null) secret=0
            rule=[X] level=[warning] message=[X] uri=(null) line=(null) secret=1
            rule=[Y] level=[warning] message=[Y] uri=(null) line=(null) secret=1
            rule=[Z] level=[warning] message=[Z] uri=(null) line=(null) secret=0
            rule=[W] level=[warning] message=[W] uri=(null) line=(null) secret=0
            rule=[G] level=[warning] message=[G] uri=(null) line=(null) secret=1
            rule=[Q] level=[warning] message=[Q] uri=(null) line=(null) secret=0
            truncated=0

            """, Read(json));
    }

    private static string Many(int count, string prefix, string level, int start = 0) =>
        string.Join(",", Enumerable.Range(start, count).Select(i => "{'ruleId':'" + prefix + i + "','level':'" + level + "'}"));

    [Fact]
    public void ResultsPerFile_AtTheCap_AreAllKept_AndNotTruncated()
    {
        var max = IngestLimits.MaxResultsPerFile;
        var lines = ReadLines(J("{'runs':[{'results':[" + Many(max, "N", "note") + "]}]}"), out var truncated);
        Assert.False(truncated);
        Assert.Equal(max, lines.Count);
        Assert.Equal("rule=[N0] level=[note] message=[N0] uri=(null) line=(null) secret=0", lines[0]);
        Assert.Equal($"rule=[N{max - 1}] level=[note] message=[N{max - 1}] uri=(null) line=(null) secret=0", lines[^1]);
    }

    [Fact]
    public void ResultsPerFile_AtTheCap_AcrossTwoRuns_AreAllKept_AndOneMore_IsTruncated()
    {
        var max = IngestLimits.MaxResultsPerFile;
        var half = max / 2;
        var atCap = ReadLines(J("{'runs':[{'results':[" + Many(half, "A", "note") + "]},{'results':[" + Many(max - half, "B", "note") + "]}]}"), out var atCapTruncated);
        Assert.False(atCapTruncated);
        Assert.Equal(max, atCap.Count);

        var over = ReadLines(J("{'runs':[{'results':[" + Many(half, "A", "note") + "]},{'results':[" + Many(max - half, "B", "note") + ",{'ruleId':'LAST','level':'bogus'}]}]}"), out var overTruncated);
        Assert.True(overTruncated);
        Assert.Equal(max, over.Count);
        Assert.Equal("rule=[LAST] level=[bogus] message=[LAST] uri=(null) line=(null) secret=0", over[0]);
        Assert.Equal("rule=[A0] level=[note] message=[A0] uri=(null) line=(null) secret=0", over[1]);
        Assert.Equal($"rule=[B{max - half - 2}] level=[note] message=[B{max - half - 2}] uri=(null) line=(null) secret=0", over[^1]);
    }

    [Fact]
    public void ResultsPerFile_OneOverTheCap_KeepTheMostSevere_InFileOrderAmongEquals_AndAreTruncated()
    {
        var max = IngestLimits.MaxResultsPerFile;
        var results = "{'ruleId':'W0','level':'warning'}," + Many(max - 1, "N", "note") + ",{'ruleId':'E','level':'error'}";
        var lines = ReadLines(J("{'runs':[{'results':[" + results + "]}]}"), out var truncated);
        Assert.True(truncated);
        Assert.Equal(max, lines.Count);
        Assert.Equal("rule=[E] level=[error] message=[E] uri=(null) line=(null) secret=0", lines[0]);
        Assert.Equal("rule=[W0] level=[warning] message=[W0] uri=(null) line=(null) secret=0", lines[1]);
        Assert.Equal("rule=[N0] level=[note] message=[N0] uri=(null) line=(null) secret=0", lines[2]);
        Assert.Equal($"rule=[N{max - 3}] level=[note] message=[N{max - 3}] uri=(null) line=(null) secret=0", lines[^1]);
        Assert.DoesNotContain(lines, l => l.StartsWith($"rule=[N{max - 2}]", StringComparison.Ordinal));
    }

    [Fact]
    public void ResultsPerFile_TwiceTheCap_AreCutAsTheyAreRead_AndTheMostSevereAreKept()
    {
        var max = IngestLimits.MaxResultsPerFile;
        // Twice the cap of notes, then a pass result (which still triggers the cut), a warning and an error.
        var results = Many(2 * max, "N", "note") + ",{'ruleId':'P','kind':'pass'},{'ruleId':'W','level':'warning'},{'ruleId':'E','level':'error'}";
        var lines = ReadLines(J("{'runs':[{'results':[" + results + "]}]}"), out var truncated);
        Assert.True(truncated);
        Assert.Equal(max, lines.Count);
        Assert.Equal("rule=[E] level=[error] message=[E] uri=(null) line=(null) secret=0", lines[0]);
        Assert.Equal("rule=[W] level=[warning] message=[W] uri=(null) line=(null) secret=0", lines[1]);
        Assert.Equal("rule=[N0] level=[note] message=[N0] uri=(null) line=(null) secret=0", lines[2]);
        Assert.Equal($"rule=[N{max - 3}] level=[note] message=[N{max - 3}] uri=(null) line=(null) secret=0", lines[^1]);
    }

    [Fact]
    public void ResultsPerFile_TwiceTheCapOfNotes_ThenErrors_KeepEveryError()
    {
        var max = IngestLimits.MaxResultsPerFile;
        // The cut while reading keeps the first notes, and the errors read after it all fit, so none is lost.
        var results = Many(2 * max, "N", "note") + "," + Many(max, "E", "error");
        var lines = ReadLines(J("{'runs':[{'results':[" + results + "]}]}"), out var truncated);
        Assert.True(truncated);
        Assert.Equal(max, lines.Count);
        Assert.All(lines, l => Assert.Contains("level=[error]", l, StringComparison.Ordinal));
        Assert.Equal("rule=[E0] level=[error] message=[E0] uri=(null) line=(null) secret=0", lines[0]);
        Assert.Equal($"rule=[E{max - 1}] level=[error] message=[E{max - 1}] uri=(null) line=(null) secret=0", lines[^1]);
    }

    [Theory]
    // Relative paths, `./`, backslashes, empty segments and spaces around the text.
    [InlineData("src/a.cs", "Repository", "src/a.cs")]
    [InlineData("  src/a.cs  ", "Repository", "src/a.cs")]
    [InlineData("./src/a.cs", "Repository", "src/a.cs")]
    [InlineData(".\\src\\a.cs", "Repository", "src/a.cs")]
    [InlineData("././src/./a.cs", "Repository", "src/a.cs")]
    [InlineData("src\\\\a.cs", "Repository", "src/a.cs")]
    [InlineData("src/a.cs/", "Repository", "src/a.cs")]
    [InlineData("...", "Repository", "...")]
    [InlineData("a..b/c", "Repository", "a..b/c")]
    [InlineData("src/C:/a.cs", "Repository", "src/C:/a.cs")]
    [InlineData("mailto:a.cs", "Repository", "mailto:a.cs")]
    [InlineData(".", "None", "")]
    [InlineData("./.", "None", "")]
    [InlineData("//", "Refused", "")]
    // Parent segments, also percent-encoded and with backslashes.
    [InlineData("src/..", "Refused", "")]
    [InlineData("src\\..\\..\\a.cs", "Refused", "")]
    [InlineData("..\\a.cs", "Refused", "")]
    [InlineData("src/%2E%2E/a.cs", "Refused", "")]
    [InlineData("src%2F..%2Fa.cs", "Refused", "")]
    [InlineData("src%5C..%5Ca.cs", "Refused", "")]
    // Decoded once: an encoded percent sign stays a percent sign.
    [InlineData("%252e%252e/a.cs", "Repository", "%2e%2e/a.cs")]
    [InlineData("src/a%2541.cs", "Repository", "src/a%41.cs")]
    [InlineData("src%2Fa.cs", "Repository", "src/a.cs")]
    [InlineData("src%5Ca.cs", "Repository", "src/a.cs")]
    [InlineData("%2Fetc/passwd", "Refused", "")]
    // Valid and lossy percent-encoding: bytes that are not valid UTF-8 stay encoded.
    [InlineData("src/caf%C3%A9.js", "Repository", "src/café.js")]
    [InlineData("src/bad%FF.js", "Repository", "src/bad%FF.js")]
    [InlineData("src/half%C3.js", "Repository", "src/half%C3.js")]
    [InlineData("src/100%.js", "Repository", "src/100%.js")]
    [InlineData("src/a%2.js", "Repository", "src/a%2.js")]
    // Control characters, literal or encoded.
    [InlineData("src/a%00.cs", "Refused", "")]
    [InlineData("src/a%0A.cs", "Refused", "")]
    [InlineData("src/a%09.cs", "Refused", "")]
    [InlineData("src/a%7F.cs", "Refused", "")]
    // Schemes, hosts, drives and UNC paths.
    [InlineData("file:src/a.cs", "Repository", "src/a.cs")]
    [InlineData("FILE:src/a.cs", "Repository", "src/a.cs")]
    [InlineData("file://", "None", "")]
    [InlineData("file://localhost", "None", "")]
    [InlineData("file://host", "Refused", "")]
    [InlineData("file://LocalHost/etc/passwd", "Refused", "")]
    [InlineData("file:///", "Refused", "")]
    [InlineData("file:../a.cs", "Refused", "")]
    [InlineData("src/a://b.cs", "Refused", "")]
    [InlineData("HTTPS://example.test/a.cs", "Refused", "")]
    [InlineData("C:", "Refused", "")]
    [InlineData("c:\\a.cs", "Refused", "")]
    [InlineData("/C:/a.cs", "Refused", "")]
    [InlineData("./C:/a.cs", "Refused", "")]
    [InlineData("./C:", "Refused", "")]
    [InlineData("\\\\server\\share\\a.cs", "Refused", "")]
    [InlineData("%3F", "Repository", "?")]
    [InlineData("a?", "Refused", "")]
    [InlineData("#", "Refused", "")]
    public void NormalizeLocation_GivesThisKindAndFile(string uri, string kind, string expected)
    {
        var actual = SarifIngest.NormalizeLocation(uri, Root, out var file);
        Assert.Equal(kind + " " + expected, actual + " " + file);
    }

    [Theory]
    [InlineData("{root}/src/a.cs", "Repository", "src/a.cs")]
    [InlineData("{root}/./src//a.cs", "Repository", "src/a.cs")]
    [InlineData("{root}\\src\\a.cs", "Repository", "src/a.cs")]
    [InlineData("{root}", "None", "")]
    [InlineData("{root}/", "None", "")]
    [InlineData("{root}//", "None", "")]
    [InlineData("{root}/.", "None", "")]
    [InlineData("{root}/..", "Refused", "")]
    [InlineData("{root}/src/../../a.cs", "Refused", "")]
    [InlineData("{root}-other/a.cs", "Refused", "")]
    [InlineData("{root}other/a.cs", "Refused", "")]
    [InlineData("file://{root}/src/a.cs", "Repository", "src/a.cs")]
    [InlineData("file://localhost{root}/src/a.cs", "Repository", "src/a.cs")]
    [InlineData("file://LOCALHOST{root}/src/a.cs", "Repository", "src/a.cs")]
    [InlineData("file://other{root}/src/a.cs", "Refused", "")]
    [InlineData("file://{root}/src/my%20file.cs", "Repository", "src/my file.cs")]
    [InlineData("file://{root}%2Fsrc%2Fa.cs", "Repository", "src/a.cs")]
    [InlineData("{root}/src/a.cs?x", "Refused", "")]
    public void NormalizeLocation_OfAnAbsolutePath_IsRelativeToTheRoot_OrRefused(string template, string kind, string expected)
    {
        var uri = template.Replace("{root}", Root.StartsWith('/') ? Root : "/" + Root, StringComparison.Ordinal);
        var actual = SarifIngest.NormalizeLocation(uri, Root, out var file);
        Assert.Equal(kind + " " + expected, actual + " " + file);
    }

    [Fact]
    public void NormalizeLocation_AtTheLengthLimit_IsRead_AndOneOver_IsRefused_AfterTrimming()
    {
        var max = IngestLimits.MaxPathLength;
        var atLimit = "src/" + new string('a', max - 4);
        Assert.Equal(SarifIngest.LocationKind.Repository, SarifIngest.NormalizeLocation(atLimit, Root, out var file));
        Assert.Equal(atLimit, file);
        Assert.Equal(SarifIngest.LocationKind.Repository, SarifIngest.NormalizeLocation("  " + atLimit + "  ", Root, out var padded));
        Assert.Equal(atLimit, padded);
        Assert.Equal(SarifIngest.LocationKind.Refused, SarifIngest.NormalizeLocation(atLimit + "a", Root, out var over));
        Assert.Equal("", over);
    }

    [Fact]
    public void NormalizeLocation_WithTheFileSystemRootAsTheRepository_RefusesEveryAbsolutePath_AndReadsRelativeOnes()
    {
        if (OperatingSystem.IsWindows())
            return; // On Windows the root is a drive such as C:\, and /C:/src/a.cs is read as inside it; CI runs on Linux, where the root is /.
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var absolute = root.TrimEnd('/') + "/src/a.cs";
        Assert.Equal(SarifIngest.LocationKind.Refused, SarifIngest.NormalizeLocation(absolute, root, out var abs));
        Assert.Equal("", abs);
        Assert.Equal(SarifIngest.LocationKind.Repository, SarifIngest.NormalizeLocation("src/a.cs", root, out var rel));
        Assert.Equal("src/a.cs", rel);
    }

    [Fact]
    public void NormalizeLocation_ComparesTheRootCaseSensitively_WhereTheCodeDoes()
    {
        // NormalizeLocation compares the root ignoring case only on Windows (OperatingSystem.IsWindows()); everywhere else the case must match.
        if (OperatingSystem.IsWindows())
            return;
        var upper = Root.ToUpperInvariant();
        Assert.NotEqual(Root, upper);
        Assert.Equal(SarifIngest.LocationKind.Refused, SarifIngest.NormalizeLocation(upper + "/src/a.cs", Root, out var file));
        Assert.Equal("", file);
        Assert.Equal(SarifIngest.LocationKind.Refused, SarifIngest.NormalizeLocation("file://" + upper + "/src/a.cs", Root, out var fromUri));
        Assert.Equal("", fromUri);
        Assert.Equal(SarifIngest.LocationKind.Refused, SarifIngest.NormalizeLocation(upper, Root, out var rootItself));
        Assert.Equal("", rootItself);
        Assert.Equal(SarifIngest.LocationKind.Repository, SarifIngest.NormalizeLocation(Root + "/SRC/A.cs", Root, out var below));
        Assert.Equal("SRC/A.cs", below);
    }

    [Theory]
    // A plus sign is not a space in a URI path: it is kept, and %2B is decoded to it.
    [InlineData("src/a+b.cs", "Repository", "src/a+b.cs")]
    [InlineData("src/a%2Bb.cs", "Repository", "src/a+b.cs")]
    [InlineData("src/a%20b.cs", "Repository", "src/a b.cs")]
    [InlineData("file:src/c++/a.cs", "Repository", "src/c++/a.cs")]
    [InlineData("+", "Repository", "+")]
    public void NormalizeLocation_KeepsAPlusSign(string uri, string kind, string expected)
    {
        var actual = SarifIngest.NormalizeLocation(uri, Root, out var file);
        Assert.Equal(kind + " " + expected, actual + " " + file);
    }

    [Fact]
    public void ARuleIndexOutOfRange_TakesNothingFromTheLastRule_EvenWhenThatRuleHasAnId()
    {
        // The last rule has an id, a level, a description and a secret tag: an index one past it, or further, must use none of them.
        var json = J("{'runs':[{'tool':{'driver':{'name':'t','rules':["
            + "{'id':'FIRST'},"
            + "{'id':'LAST','defaultConfiguration':{'level':'error'},'shortDescription':{'text':'last rule'},'properties':{'tags':['secret']}}]}},'results':["
            + "{'ruleIndex':2},"
            + "{'ruleIndex':3,'message':{'text':'m'}},"
            + "{'ruleIndex':2147483648},"
            + "{'ruleIndex':-1},"
            + "{'ruleIndex':1},"
            + "{'ruleId':'LAST','ruleIndex':2}"
            + "]}]}");
        Pin("""
            rule=[unknown] level=[warning] message=[unknown] uri=(null) line=(null) secret=0
            rule=[unknown] level=[warning] message=[m] uri=(null) line=(null) secret=0
            rule=[unknown] level=[warning] message=[unknown] uri=(null) line=(null) secret=0
            rule=[unknown] level=[warning] message=[unknown] uri=(null) line=(null) secret=0
            rule=[LAST] level=[error] message=[last rule] uri=(null) line=(null) secret=1
            rule=[LAST] level=[error] message=[last rule] uri=(null) line=(null) secret=1
            truncated=0

            """, Read(json));
    }
}
