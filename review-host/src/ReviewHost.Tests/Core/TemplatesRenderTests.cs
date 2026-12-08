using System.Text.RegularExpressions;
using ReviewHost.Core;
using YamlDotNet.Serialization;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The rendered pull request template and issue forms: golden files under <c>Fixtures/Templates</c>, a deterministic output, the GitHub issue forms shape,
/// and <c>ReviewHost --render-templates</c>.
/// </summary>
public class TemplatesRenderTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), $"eip-render-{Guid.NewGuid():N}");
    private readonly string _cwd;
    private readonly string _basePath;

    public TemplatesRenderTests()
    {
        _cwd = Path.Combine(_parent, "checkout");
        Directory.CreateDirectory(_cwd);
        Directory.CreateDirectory(Path.Combine(_parent, "elsewhere"));
        _basePath = Path.Combine(_parent, "elsewhere", "base.yml");
        File.WriteAllText(_basePath, "schemaVersion: \"1.0\"\ngate:\n  advisoryOnly: true\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_parent, true); } catch { }
    }

    /// <summary>A golden file. The fixtures keep <c>.github</c> as <c>dot-github</c>, because the build does not copy folders whose name starts with a dot.</summary>
    private static string Golden(string name, string relative) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Templates", name, relative.Replace(".github/", "dot-github/", StringComparison.Ordinal))).Replace("\r\n", "\n");

    private string WritePolicy(string yaml)
    {
        var path = Path.Combine(_cwd, ".github", "eip", "policy.yml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, yaml);
        return path;
    }

    private static TemplatesConfig LoadYaml(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-render-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        try
        {
            return PolicyLoader.LoadTemplates(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void AssertSame(string expected, string actual, string what) =>
        Assert.True(expected == actual, $"{what} differs from its golden file. Rendered text:\n{actual}");

    // --- Golden files ---

    [Fact]
    public void DefaultPolicy_RendersTheDefaultPullRequestTemplate_AndNoIssueForms()
    {
        var files = TemplateRenderer.Render(new TemplatesConfig());

        var file = Assert.Single(files);
        Assert.Equal(".github/pull_request_template.md", file.Path);
        AssertSame(Golden("default", ".github/pull_request_template.md"), file.Content, file.Path);
    }

    [Fact]
    public void FullPolicy_RendersTheTemplateAndTheThreeForms_AsTheGoldenFiles()
    {
        var files = TemplateRenderer.Render(LoadYaml(TemplatesPolicyTests.FullPolicy));

        Assert.Equal(new[] { ".github/pull_request_template.md", ".github/ISSUE_TEMPLATE/bug.yml", ".github/ISSUE_TEMPLATE/feature.yml", ".github/ISSUE_TEMPLATE/chore.yml" }, files.Select(f => f.Path));
        foreach (var file in files)
            AssertSame(Golden("custom", file.Path), file.Content, file.Path);
    }

    [Theory]
    [InlineData("bug")]
    [InlineData("feature")]
    [InlineData("chore")]
    public void FormsWithoutAreas_UseATextBox_AsTheGoldenFiles(string form)
    {
        AssertSame(Golden("no-areas", $".github/ISSUE_TEMPLATE/{form}.yml"), TemplateRenderer.RenderIssueForm(form, []), form);
    }

    [Fact]
    public void Rendering_IsDeterministic()
    {
        var first = TemplateRenderer.Render(LoadYaml(TemplatesPolicyTests.FullPolicy));
        var second = TemplateRenderer.Render(LoadYaml(TemplatesPolicyTests.FullPolicy));

        Assert.Equal(first, second);
        foreach (var file in first)
        {
            Assert.DoesNotContain('\r', file.Content);
            Assert.EndsWith("\n", file.Content, StringComparison.Ordinal);
            Assert.NotEqual('\n', file.Content[^2]);
        }
    }

    [Fact]
    public void RepoFileSource_WritesNoPullRequestTemplate()
    {
        var files = TemplateRenderer.Render(LoadYaml("templates:\n  pullRequest:\n    source: repo-file\n  issueForms:\n    enabled: true\n    forms: [bug]\n"));

        Assert.Equal(new[] { ".github/ISSUE_TEMPLATE/bug.yml" }, files.Select(f => f.Path));
    }

    [Fact]
    public void RenderedTemplate_ReadsBackAsTheSameSections()
    {
        var config = LoadYaml(TemplatesPolicyTests.FullPolicy);
        var parsed = RepoFileTemplateParser.Parse(TemplateRenderer.RenderPullRequestTemplate(config.PullRequest.Sections));

        Assert.Equal(config.PullRequest.Sections.Select(s => (s.Heading, s.Required, s.Placeholder)), parsed.Select(s => (s.Heading, s.Required, s.Placeholder)));
        Assert.Equal(config.PullRequest.Sections.Select(s => s.Checkboxes), parsed.Select(s => s.Checkboxes));
    }

    // --- The GitHub issue forms shape ---

    private static readonly string[] TopLevelKeys = ["name", "description", "title", "labels", "assignees", "projects", "type", "body"];
    private static readonly string[] BodyTypes = ["markdown", "textarea", "input", "dropdown", "checkboxes"];
    private static readonly Regex FieldId = new("^[A-Za-z0-9_-]+$");

    /// <summary>The rules of GitHub's issue forms syntax that a form must meet for GitHub to show it.</summary>
    private static void AssertIssueFormShape(string yaml)
    {
        var root = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object>>(yaml);
        Assert.All(root.Keys, key => Assert.Contains(key, TopLevelKeys));
        Assert.False(string.IsNullOrWhiteSpace(root["name"] as string));
        Assert.False(string.IsNullOrWhiteSpace(root["description"] as string));
        var body = Assert.IsType<List<object>>(root["body"]);
        Assert.NotEmpty(body);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var labels = new HashSet<string>(StringComparer.Ordinal);
        var nonMarkdown = 0;
        foreach (var item in body)
        {
            var element = Assert.IsType<Dictionary<object, object>>(item);
            var type = Assert.IsType<string>(element["type"]);
            Assert.Contains(type, BodyTypes);
            var attributes = Assert.IsType<Dictionary<object, object>>(element["attributes"]);
            if (element.TryGetValue("id", out var id))
            {
                Assert.Matches(FieldId, Assert.IsType<string>(id));
                Assert.True(ids.Add((string)id), $"the id {id} is used twice");
            }
            if (type == "markdown")
            {
                Assert.False(string.IsNullOrWhiteSpace(attributes["value"] as string));
                continue;
            }
            nonMarkdown++;
            var label = Assert.IsType<string>(attributes["label"]);
            Assert.False(string.IsNullOrWhiteSpace(label));
            Assert.True(labels.Add(label), $"the label {label} is used twice");
            if (type == "dropdown")
            {
                var options = Assert.IsType<List<object>>(attributes["options"]).Cast<string>().ToList();
                Assert.NotEmpty(options);
                Assert.Equal(options.Count, options.Distinct(StringComparer.Ordinal).Count());
                Assert.DoesNotContain(options, o => string.Equals(o, "None", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(o));
                if (attributes.TryGetValue("multiple", out var multiple))
                    Assert.True(multiple is "true" or "false", "multiple is true or false");
            }
            if (element.TryGetValue("validations", out var validations))
            {
                var map = Assert.IsType<Dictionary<object, object>>(validations);
                Assert.True(map["required"] is "true" or "false", "required is true or false");
            }
        }
        Assert.True(nonMarkdown > 0, "a form needs at least one field that is not markdown");
    }

    [Theory]
    [InlineData("bug", true)]
    [InlineData("feature", true)]
    [InlineData("chore", true)]
    [InlineData("bug", false)]
    [InlineData("feature", false)]
    [InlineData("chore", false)]
    public void EveryForm_HasTheGitHubIssueFormShape_AndAnAffectedAreasField(string form, bool withAreas)
    {
        var areas = withAreas ? new[] { new TemplateArea("web", ["src/web/**"]), new TemplateArea("api-v2", ["src/api/**"]) } : Array.Empty<TemplateArea>();
        var yaml = TemplateRenderer.RenderIssueForm(form, areas);

        AssertIssueFormShape(yaml);
        var body = (List<object>)new DeserializerBuilder().Build().Deserialize<Dictionary<string, object>>(yaml)["body"];
        var field = body.Cast<Dictionary<object, object>>().Single(e => (string)e["id"] == TemplateRenderer.AffectedAreasId);
        var attributes = (Dictionary<object, object>)field["attributes"];
        Assert.Equal("Affected areas", attributes["label"]);
        Assert.Equal(withAreas ? "dropdown" : "textarea", field["type"]);
        if (withAreas)
            Assert.Equal(new[] { "web", "api-v2" }, ((List<object>)attributes["options"]).Cast<string>());
        Assert.StartsWith(TemplateRenderer.YamlBanner + "\n", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownForm_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => TemplateRenderer.RenderIssueForm("question", []));
    }

    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData("a\\b", "\"a\\\\b\"")]
    [InlineData("line\nbreak", "\"line\\nbreak\"")]
    [InlineData("bell\u0007", "\"bell\\u0007\"")]
    public void Quote_KeepsAnyTextOneYamlValue(string value, string expected)
    {
        var quoted = TemplateRenderer.Quote(value);

        Assert.Equal(expected, quoted);
        Assert.Equal(value, new DeserializerBuilder().Build().Deserialize<Dictionary<string, string>>("k: " + quoted)["k"]);
    }

    // --- The command ---

    private (int Exit, string Out, string Err) Render(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var env = new Dictionary<string, string?> { ["EIP_BASE_POLICY_PATH"] = _basePath };
        var exit = PolicyCommands.Run(args, output, error, _cwd, name => env.TryGetValue(name, out var value) ? value : null);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public void Command_WritesTheGoldenFiles_IntoTheDirectory()
    {
        WritePolicy(TemplatesPolicyTests.FullPolicy);

        var (exit, output, error) = Render("--render-templates", "out");

        Assert.Equal(PolicyCommands.ExitOk, exit);
        Assert.Equal("", error);
        foreach (var relative in new[] { ".github/pull_request_template.md", ".github/ISSUE_TEMPLATE/bug.yml", ".github/ISSUE_TEMPLATE/feature.yml", ".github/ISSUE_TEMPLATE/chore.yml" })
        {
            var bytes = File.ReadAllBytes(Path.Combine(_cwd, "out", relative));
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "no byte order mark");
            AssertSame(Golden("custom", relative), System.Text.Encoding.UTF8.GetString(bytes), relative);
            Assert.Contains($"Wrote {relative}", output);
        }
    }

    [Fact]
    public void Command_WithAnExplicitPolicy_AndAnInlineDirectory_WritesTheDefaultTemplate()
    {
        var policy = Path.Combine(_parent, "elsewhere", "repo.yml");
        File.WriteAllText(policy, "gate:\n  advisoryOnly: true\n");
        var target = Path.Combine(_parent, "rendered");

        var (exit, output, _) = Render($"--render-templates={target}", "--policy", policy);

        Assert.Equal(PolicyCommands.ExitOk, exit);
        AssertSame(Golden("default", ".github/pull_request_template.md"), File.ReadAllText(Path.Combine(target, ".github", "pull_request_template.md")), "default template");
        Assert.Contains("The issue forms are not written, because templates.issueForms.enabled is not true.", output);
        Assert.False(Directory.Exists(Path.Combine(target, ".github", "ISSUE_TEMPLATE")));
    }

    [Fact]
    public void Command_WithRepoFile_DoesNotWriteThePullRequestTemplate_AndPrintsTheNotes()
    {
        WritePolicy("templates:\n  pullRequest:\n    source: repo-file\n  issueForms:\n    enabled: true\n    directory: -forms\n");

        var (exit, output, _) = Render("--render-templates", "out");

        Assert.Equal(PolicyCommands.ExitOk, exit);
        Assert.Contains("because templates.pullRequest.source is repo-file; it is not written.", output);
        Assert.Contains("Note: templates.issueForms.directory: '-forms' is refused because it starts with '-'", output);
        Assert.Contains("No file was written.", output);
        Assert.False(Directory.Exists(Path.Combine(_cwd, "out", ".github")));
    }

    [Fact]
    public void Command_RefusesASymbolicLinkOnTheWay_AndWritesNothing()
    {
        if (OperatingSystem.IsWindows())
            return; // A symbolic link needs extra rights on Windows; CI runs on Linux.
        WritePolicy(TemplatesPolicyTests.FullPolicy);
        var elsewhere = Path.Combine(_parent, "elsewhere", "target");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(Path.Combine(_cwd, "out"));
        Directory.CreateSymbolicLink(Path.Combine(_cwd, "out", ".github"), elsewhere);

        var (exit, _, error) = Render("--render-templates", "out");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("a symbolic link is on the way", error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    [Fact]
    public void Command_RefusesAFileWhereAFolderIsNeeded_AndWritesNothing()
    {
        WritePolicy(TemplatesPolicyTests.FullPolicy);
        Directory.CreateDirectory(Path.Combine(_cwd, "out", ".github"));
        File.WriteAllText(Path.Combine(_cwd, "out", ".github", "ISSUE_TEMPLATE"), "a file, not a folder");

        var (exit, output, error) = Render("--render-templates", "out");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("a file is in the way where a folder is needed", error);
        Assert.DoesNotContain("Wrote", output);
        Assert.False(File.Exists(Path.Combine(_cwd, "out", ".github", "pull_request_template.md")));
    }

    [Fact]
    public void Command_RefusesASymbolicLinkAsTheFileItself_AndWritesNothing()
    {
        if (OperatingSystem.IsWindows())
            return; // A symbolic link needs extra rights on Windows; CI runs on Linux.
        WritePolicy(TemplatesPolicyTests.FullPolicy);
        var victim = Path.Combine(_parent, "elsewhere", "victim.md");
        File.WriteAllText(victim, "keep me");
        Directory.CreateDirectory(Path.Combine(_cwd, "out", ".github"));
        File.CreateSymbolicLink(Path.Combine(_cwd, "out", ".github", "pull_request_template.md"), victim);

        var (exit, _, error) = Render("--render-templates", "out");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("a symbolic link has that name", error);
        Assert.Equal("keep me", File.ReadAllText(victim));
        Assert.False(Directory.Exists(Path.Combine(_cwd, "out", ".github", "ISSUE_TEMPLATE")));
    }

    [Theory]
    [InlineData("path: .git/hooks/pre-commit", "it has a '.git' segment")]
    [InlineData("path: .github/workflows/release.yml", "where GitHub Actions reads workflows")]
    [InlineData("path: .github/ISSUE_TEMPLATE/bug.yml", "GitHub reads a pull request template only at")]
    public void Command_NeverWritesTheTemplateOutsideGitHubsPlaces(string pathLine, string note)
    {
        WritePolicy($"templates:\n  pullRequest:\n    {pathLine}\n  issueForms:\n    enabled: true\n");

        var (exit, output, _) = Render("--render-templates", "out");

        Assert.Equal(PolicyCommands.ExitOk, exit);
        Assert.Contains(note, output);
        Assert.False(Directory.Exists(Path.Combine(_cwd, "out", ".git")));
        Assert.False(Directory.Exists(Path.Combine(_cwd, "out", ".github", "workflows")));
        Assert.DoesNotContain("Wrote .github/pull_request_template.md", output);
        Assert.Equal(new[] { "bug.yml", "chore.yml", "feature.yml" },
            Directory.GetFiles(Path.Combine(_cwd, "out", ".github", "ISSUE_TEMPLATE")).Select(f => Path.GetFileName(f)).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void Command_WithAMissingExplicitPolicy_IsRefused()
    {
        var (exit, _, error) = Render("--render-templates", "out", "--policy", "missing.yml");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("the policy file was not found", error);
    }

    [Theory]
    [InlineData("--render-templates needs a directory", "--render-templates")]
    [InlineData("--render-templates needs a directory", "--render-templates --policy p.yml")]
    [InlineData("cannot be combined", "--render-templates out --explain-policy")]
    [InlineData("cannot be combined", "--explain-policy --render-templates out")]
    [InlineData("belong to --init-policy", "--render-templates out --force")]
    [InlineData("belong to --explain-policy and --render-templates", "--init-policy --org-policy o.yml")]
    public void Command_ArgumentsThatAreNotValid_AreReported(string expected, string arguments)
    {
        var parsed = ReviewHost.PolicyCommandLine.Parse(arguments.Split(' '));

        Assert.NotNull(parsed.Error);
        Assert.Contains(expected, parsed.Error);
    }

    [Fact]
    public void Command_ArgumentsAreParsed()
    {
        var parsed = ReviewHost.PolicyCommandLine.Parse(["--render-templates", "out", "--org-policy=/tmp/org.yml"]);

        Assert.Null(parsed.Error);
        Assert.Equal(ReviewHost.PolicyCommandKind.RenderTemplates, parsed.Kind);
        Assert.Equal("out", parsed.TemplatesDirectory);
        Assert.Equal("/tmp/org.yml", parsed.OrgPolicyPath);
        Assert.True(ReviewHost.PolicyCommandLine.IsPolicyCommand(["--render-templates=out"]));
    }
}
