using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class IngestPolicyTests : IDisposable
{
    private readonly List<string> _files = new();

    public void Dispose()
    {
        foreach (var f in _files)
            File.Delete(f);
    }

    private string Write(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-ingest-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _files.Add(path);
        return path;
    }

    [Fact]
    public void MissingFileOrSection_GivesNoSourcesAndNoWarnings()
    {
        Assert.Empty(IngestPolicy.Load(null).Sources);
        Assert.Empty(IngestPolicy.Load("/no/such/policy.yml").Sources);
        var config = IngestPolicy.Load(Write("gate:\n  advisoryOnly: true\n"));
        Assert.Empty(config.Sources);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void Defaults_AreAdvisory_ChangedScope_AndTheDefaultMap()
    {
        var config = IngestPolicy.Load(Write("ingest:\n  - name: deps\n    path: ./scans\\deps.sarif\n"));
        var source = Assert.Single(config.Sources);
        Assert.Empty(config.Warnings);
        Assert.Equal("deps", source.Name);
        Assert.Equal("scans/deps.sarif", source.Pattern);
        Assert.True(source.Advisory);
        Assert.True(source.AllowInlineSuppression);
        Assert.Equal(IngestScope.Changed, source.Scope);
        Assert.Equal(IngestLimits.DefaultMaxFindings, source.MaxFindings);
        Assert.Equal(Severity.Major, source.SeverityMap["error"]);
        Assert.Equal(Severity.Minor, source.SeverityMap["warning"]);
        Assert.Equal(Severity.Info, source.SeverityMap["note"]);
        Assert.Equal(Severity.Info, source.SeverityMap["none"]);
    }

    [Fact]
    public void AllKeys_AreRead()
    {
        var config = IngestPolicy.Load(Write("""
            ingest:
              - name: iac
                path: scans/**/*.sarif
                advisory: false
                scope: LINES
                maxFindings: 50
                allowInlineSuppression: no
                severityMap:
                  ERROR: blocker
                  note: Minor
            """));
        var source = Assert.Single(config.Sources);
        Assert.Empty(config.Warnings);
        Assert.False(source.Advisory);
        Assert.False(source.AllowInlineSuppression);
        Assert.Equal(IngestScope.Lines, source.Scope);
        Assert.Equal(50, source.MaxFindings);
        Assert.Equal(Severity.Blocker, source.SeverityMap["error"]);
        Assert.Equal(Severity.Minor, source.SeverityMap["warning"]);
        Assert.Equal(Severity.Minor, source.SeverityMap["note"]);
    }

    [Fact]
    public void UnusableSources_AreSkippedWithWarnings()
    {
        var config = IngestPolicy.Load(Write("""
            ingest:
              - path: a.sarif
              - name: 1abc
                path: a.sarif
              - name: ok
                path: ok.sarif
              - name: OK
                path: again.sarif
              - name: nopath
              - name: absolute
                path: /etc/a.sarif
              - name: parent
                path: ../a.sarif
              - just-a-string
            """));
        Assert.Equal(new[] { "ok" }, config.Sources.Select(s => s.Name).ToArray());
        Assert.Equal(7, config.Warnings.Count);
        Assert.Contains(config.Warnings, w => w.Contains("name is missing"));
        Assert.Contains(config.Warnings, w => w.Contains("used by an earlier source"));
        Assert.Contains(config.Warnings, w => w.Contains("path is missing"));
        Assert.Contains(config.Warnings, w => w.Contains("expected a map"));
    }

    [Fact]
    public void BadValues_TakeTheSaferReading_WithWarnings()
    {
        var config = IngestPolicy.Load(Write("""
            ingest:
              - name: deps
                path: a.sarif
                advisory: maybe
                allowInlineSuppression: maybe
                scope: everywhere
                maxFindings: lots
                severityMap:
                  error: Severe
                  critical: Blocker
            """));
        var source = Assert.Single(config.Sources);
        Assert.True(source.Advisory);
        Assert.False(source.AllowInlineSuppression);
        Assert.Equal(IngestScope.Changed, source.Scope);
        Assert.Equal(IngestLimits.DefaultMaxFindings, source.MaxFindings);
        Assert.Equal(Severity.Major, source.SeverityMap["error"]);
        Assert.Equal(5, config.Warnings.Count);
    }

    [Fact]
    public void AllowInlineSuppression_DefaultsToTheAdvisorySetting()
    {
        var config = IngestPolicy.Load(Write("""
            ingest:
              - name: advisorysrc
                path: a.sarif
              - name: gatingsrc
                path: b.sarif
                advisory: false
              - name: optedin
                path: c.sarif
                advisory: false
                allowInlineSuppression: true
              - name: optedout
                path: d.sarif
                allowInlineSuppression: false
            """));
        Assert.Empty(config.Warnings);
        var byName = config.Sources.ToDictionary(s => s.Name);
        Assert.True(byName["advisorysrc"].AllowInlineSuppression);
        Assert.False(byName["gatingsrc"].AllowInlineSuppression);
        Assert.True(byName["optedin"].AllowInlineSuppression);
        Assert.False(byName["optedout"].AllowInlineSuppression);
    }

    [Fact]
    public void BadMaxFindings_IsReportedOnceByTheValidator_NotByTheLoader()
    {
        var path = Write("ingest:\n  - name: deps\n    path: a.sarif\n    maxFindings: many\n");
        Assert.Empty(IngestPolicy.Load(path).Warnings);
        Assert.Single(PolicyValidator.Validate(path));
    }

    [Fact]
    public void MaxFindings_IsLimited()
    {
        var config = IngestPolicy.Load(Write("ingest:\n  - name: deps\n    path: a.sarif\n    maxFindings: 999999\n"));
        Assert.Equal(IngestLimits.MaxFindingsCeiling, Assert.Single(config.Sources).MaxFindings);
        Assert.Single(config.Warnings);
    }

    [Fact]
    public void MoreThanTheLimit_AreIgnored()
    {
        var items = string.Join("\n", Enumerable.Range(0, IngestLimits.MaxSources + 3).Select(i => $"  - name: s{i}\n    path: s{i}.sarif"));
        var config = IngestPolicy.Load(Write("ingest:\n" + items + "\n"));
        Assert.Equal(IngestLimits.MaxSources, config.Sources.Count);
        Assert.Single(config.Warnings);
    }

    [Fact]
    public void NotAList_IsOneWarning()
    {
        var config = IngestPolicy.Load(Write("ingest:\n  name: deps\n"));
        Assert.Empty(config.Sources);
        Assert.Single(config.Warnings);
    }

    [Fact]
    public void Validator_AcceptsTheSection_AndReportsUnknownKeys()
    {
        var valid = Write("""
            ingest:
              - name: deps
                path: a.sarif
                advisory: false
                scope: all
                maxFindings: 10
                allowInlineSuppression: true
                severityMap:
                  error: Blocker
            """);
        Assert.Empty(PolicyValidator.Validate(valid));

        var invalid = Write("ingest:\n  - name: deps\n    path: a.sarif\n    colour: red\n    maxFindings: many\n");
        var warnings = PolicyValidator.Validate(invalid);
        Assert.Contains(warnings, w => w.Contains("ingest[0].colour: unknown key"));
        Assert.Contains(warnings, w => w.Contains("ingest[0].maxFindings"));
    }

    [Fact]
    public void Overlay_RepositoryIngestSection_ReplacesTheBaseSection()
    {
        var basePolicy = Write("ingest:\n  - name: base\n    path: base.sarif\n");
        var repoPolicy = Write("ingest:\n  - name: repo\n    path: repo.sarif\n");
        var effective = PolicyLoader.GetEffectivePolicyPath(basePolicy, repoPolicy);
        _files.Add(effective);
        Assert.Equal("repo", Assert.Single(IngestPolicy.Load(effective).Sources).Name);
    }
}
