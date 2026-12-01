using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

public class AICodeReviewPluginTests
{
    [Fact]
    public void Name_IsAICodeReview()
    {
        var plugin = new AICodeReviewPlugin();
        Assert.Equal("AICodeReview", plugin.Name);
    }

    [Fact]
    public void ImplementsIAIReviewPlugin()
    {
        var plugin = new AICodeReviewPlugin();
        Assert.IsAssignableFrom<IAIReviewPlugin>(plugin);
    }

    [Fact]
    public void Run_NoCreds_ReturnsEmpty()
    {
        Environment.SetEnvironmentVariable("AZURE_AI_ENDPOINT", null);
        Environment.SetEnvironmentVariable("AZURE_AI_KEY", null);

        var plugin = new AICodeReviewPlugin();
        var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = "diff content" };

        var findings = plugin.Run(context);

        Assert.Empty(findings);
    }

    [Fact]
    public void Run_NoDiff_ReturnsEmpty()
    {
        Environment.SetEnvironmentVariable("AZURE_AI_ENDPOINT", "https://test.openai.azure.com/");
        Environment.SetEnvironmentVariable("AZURE_AI_KEY", "test-key");

        try
        {
            var plugin = new AICodeReviewPlugin();
            var context = new ReviewContext { RepoRoot = "." };

            var findings = plugin.Run(context);

            Assert.Empty(findings);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AZURE_AI_ENDPOINT", null);
            Environment.SetEnvironmentVariable("AZURE_AI_KEY", null);
        }
    }

    [Fact]
    public void ParseFindings_ValidJson_ReturnsFindings()
    {
        var json = """
        {
            "findings": [
                {
                    "rule": "AI-Security",
                    "severity": "Major",
                    "message": "SQL injection risk in query construction",
                    "file": "src/data/query.cs",
                    "line": 42,
                    "suggestion": "Use parameterized queries",
                    "category": "Security",
                    "confidence": 0.9
                },
                {
                    "rule": "AI-BugRisk",
                    "severity": "Minor",
                    "message": "Possible null reference",
                    "file": "src/utils/helper.cs",
                    "line": null,
                    "suggestion": "Add null check",
                    "category": "BugRisk",
                    "confidence": 0.75
                }
            ]
        }
        """;

        var findings = AICodeReviewPlugin.ParseFindings(json);

        Assert.Equal(2, findings.Count);

        Assert.Equal("AICodeReview-0", findings[0].Id);
        Assert.Equal("AI-Security", findings[0].Rule);
        Assert.Equal(Severity.Major, findings[0].Severity);
        Assert.Equal("src/data/query.cs", findings[0].File);
        Assert.Equal(42, findings[0].Line);
        Assert.Equal(0.9, findings[0].Confidence);

        Assert.Equal("AICodeReview-1", findings[1].Id);
        Assert.Equal("AI-BugRisk", findings[1].Rule);
        Assert.Equal(Severity.Minor, findings[1].Severity);
        Assert.Null(findings[1].Line);
    }

    [Fact]
    public void ParseFindings_MissingConfidence_IsNull_AndCountsAsZeroForMinConfidence()
    {
        var json = """
        { "findings": [ { "rule": "AI-Style", "severity": "Minor", "message": "m", "file": "src/a.cs", "line": 1, "category": "Style" } ] }
        """;

        var findings = AICodeReviewPlugin.ParseFindings(json);

        Assert.Null(Assert.Single(findings).Confidence);
        var kept = AiAuditBuilder.DropBelowMinConfidence(
            findings.Select(f => f with { SourcePlugin = "AICodeReview" }).ToList(), 0.1, out var dropped);
        Assert.Empty(kept);
        Assert.Equal(1, dropped);
    }

    [Fact]
    public void ParseFindings_EmptyFindings_ReturnsEmpty()
    {
        var json = """{ "findings": [] }""";
        var findings = AICodeReviewPlugin.ParseFindings(json);
        Assert.Empty(findings);
    }

    [Fact]
    public void ParseFindings_InvalidJson_ReturnsEmpty()
    {
        var findings = AICodeReviewPlugin.ParseFindings("not valid json");
        Assert.Empty(findings);
    }

    [Fact]
    public void ParseFindings_MissingFindingsProperty_ReturnsEmpty()
    {
        var findings = AICodeReviewPlugin.ParseFindings("""{ "other": true }""");
        Assert.Empty(findings);
    }

    [Fact]
    public void BuildPrIntentSection_WithTitleAndBody_ReturnsCombinedBlock()
    {
        var context = new ReviewContext
        {
            RepoRoot = ".",
            PrTitle = "feat: add login screen",
            PrBody = "Implements AB#123. Adds email/password form and validation."
        };

        var intent = AICodeReviewPlugin.BuildPrIntentSection(context, []);

        Assert.Contains("PR title: feat: add login screen", intent);
        Assert.Contains("PR description:", intent);
        Assert.Contains("Implements AB#123", intent);
    }

    [Fact]
    public void BuildPrIntentSection_WithLinkedWorkItems_IncludesPrimaryAndComments()
    {
        var context = new ReviewContext
        {
            RepoRoot = ".",
            PrTitle = "fix: null ref in parser",
            LinkedWorkItemSummary = new LinkedWorkItemSummary
            {
                Primary =
                [
                    new WorkItemRef(123, "Fix parser null reference", "Bug", "Active", "Description snippet")
                ],
                RecentComments =
                [
                    new WorkItemCommentRef("Consider using pattern matching", "alice", DateTimeOffset.UtcNow)
                ]
            }
        };

        var intent = AICodeReviewPlugin.BuildPrIntentSection(context, []);

        Assert.Contains("PR title: fix: null ref in parser", intent);
        Assert.Contains("Linked work items:", intent);
        Assert.Contains("AB#123:", intent);
        Assert.Contains("Fix parser null reference", intent);
        Assert.Contains("[alice]:", intent);
        Assert.Contains("Consider using pattern matching", intent);
    }

    [Fact]
    public void BuildPrIntentSection_EmptyContext_ReturnsEmpty()
    {
        var context = new ReviewContext { RepoRoot = "." };
        var intent = AICodeReviewPlugin.BuildPrIntentSection(context, []);
        Assert.Empty(intent);
    }

    [Fact]
    public void GetEffectiveSystemPrompt_NoOverrides_ReturnsDefault()
    {
        var config = new AIConfig { Enabled = true };
        var context = new ReviewContext { RepoRoot = ".", ChangedFiles = ["src/foo.cs"] };
        var prompt = AICodeReviewPlugin.GetEffectiveSystemPrompt(config, context);
        Assert.Contains("expert code reviewer", prompt);
        Assert.Contains("JSON", prompt);
    }

    [Fact]
    public void GetEffectiveSystemPrompt_RepoLevelSystemPrompt_ReturnsOverride()
    {
        var config = new AIConfig
        {
            Enabled = true,
            SystemPrompt = "You are a React specialist. Focus on hooks."
        };
        var context = new ReviewContext { RepoRoot = ".", ChangedFiles = ["src/foo.tsx"] };
        var prompt = AICodeReviewPlugin.GetEffectiveSystemPrompt(config, context);
        Assert.Equal("You are a React specialist. Focus on hooks.", prompt);
    }

    [Fact]
    public void GetEffectiveSystemPrompt_PathPrefixOverride_LongestMatchWins()
    {
        var config = new AIConfig
        {
            Enabled = true,
            SystemPromptOverrides = new Dictionary<string, string>
            {
                ["apps/web"] = "React/TS prompt",
                ["apps/web/src"] = "React/TS src prompt"
            }
        };
        var context = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = ["apps/web/src/pages/Login.tsx"]
        };
        var prompt = AICodeReviewPlugin.GetEffectiveSystemPrompt(config, context);
        Assert.Equal("React/TS src prompt", prompt);
    }

    [Fact]
    public void GetEffectiveSystemPrompt_PathPrefixOverride_NoMatch_FallsBackToDefault()
    {
        var config = new AIConfig
        {
            Enabled = true,
            SystemPromptOverrides = new Dictionary<string, string>
            {
                ["orders-api/"] = "C# backend prompt"
            }
        };
        var context = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = ["apps/web/README.md"]
        };
        var prompt = AICodeReviewPlugin.GetEffectiveSystemPrompt(config, context);
        Assert.Contains("expert code reviewer", prompt);
    }
}
