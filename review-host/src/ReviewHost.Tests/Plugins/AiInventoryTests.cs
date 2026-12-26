using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;
using ReviewHost.Skills.AiInventory;

namespace ReviewHost.Tests.Plugins;

public class AiInventoryTests : IDisposable
{
    private readonly List<string> _paths = new();

    public void Dispose()
    {
        foreach (var p in _paths)
        {
            try
            {
                if (Directory.Exists(p)) Directory.Delete(p, recursive: true);
                else File.Delete(p);
            }
            catch { }
        }
    }

    private const string On = "aiInventory:\n  enabled: true\n";

    private string Policy(string yaml = On)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-ai-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _paths.Add(path);
        return path;
    }

    private string Repo()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-ai-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _paths.Add(dir);
        return dir;
    }

    /// <summary>A diff that adds <paramref name="lines"/> to a new file at <paramref name="path"/>.</summary>
    private static string NewFile(string path, params string[] lines) =>
        $"diff --git a/{path} b/{path}\nnew file mode 100644\n--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{lines.Length} @@\n"
        + string.Concat(lines.Select(l => "+" + l + "\n"));

    private ReviewContext Context(string diff, string? policy = null, string? repo = null, AnalysisLimits? limits = null)
    {
        var files = UnifiedDiffLines.ParseAddedLines(diff).Files.ToList();
        return new ReviewContext
        {
            RepoRoot = repo ?? Repo(),
            PolicyPath = policy ?? Policy(),
            ChangedFiles = files,
            UnifiedDiff = diff,
            Limits = limits ?? new AnalysisLimits(),
        };
    }

    private IReadOnlyList<Finding> Run(string diff, string? policy = null) => new AiInventorySkill().Evaluate(Context(diff, policy));

    private Finding Single(string path, params string[] lines)
    {
        var findings = Run(NewFile(path, lines));
        return Assert.Single(findings);
    }

    private void None(string path, params string[] lines) => Assert.Empty(Run(NewFile(path, lines)));

    // Policy

    [Fact]
    public void Disabled_ByDefault_GivesNothing()
    {
        Assert.Empty(Run(NewFile("src/chat.py", "import openai"), Policy("gate:\n  failThreshold: Major\n")));
    }

    [Fact]
    public void EnabledFalse_GivesNothing()
    {
        Assert.Empty(Run(NewFile("src/chat.py", "import openai"), Policy("aiInventory:\n  enabled: false\n")));
    }

    [Fact]
    public void Loader_ReadsExclude_AndWarnsOnANonList()
    {
        var config = PolicyLoader.LoadAiInventory(Policy("aiInventory:\n  enabled: true\n  exclude: [\"test/**\"]\n"));
        Assert.True(config.Enabled);
        Assert.Equal(["test/**"], config.Exclude);
        Assert.Empty(config.Warnings);

        var bad = PolicyLoader.LoadAiInventory(Policy("aiInventory:\n  enabled: true\n  exclude: test/**\n"));
        Assert.Empty(bad.Exclude);
        Assert.Contains(bad.Warnings, w => w.StartsWith("aiInventory.exclude: expected a list", StringComparison.Ordinal));
    }

    [Fact]
    public void Loader_WarnsOnANonBooleanEnabled()
    {
        var warnings = PolicyLoader.GetBooleanWarnings(Policy("aiInventory:\n  enabled: sometimes\n"));
        Assert.Contains(warnings, w => w.StartsWith("aiInventory.enabled", StringComparison.Ordinal));
    }

    [Fact]
    public void Exclude_LeavesFilesOut()
    {
        var policy = Policy(On + "  exclude: [\"test/fixtures/**\"]\n");
        Assert.Empty(Run(NewFile("test/fixtures/chat.py", "import openai"), policy));
        Assert.Single(Run(NewFile("src/chat.py", "import openai"), policy));
    }

    [Fact]
    public void Plugin_DelegatesToTheSkill()
    {
        var plugin = new AiInventoryPlugin();
        Assert.Equal("AiInventory", plugin.Name);
        Assert.Single(plugin.Run(Context(NewFile("src/chat.py", "import anthropic"))));
    }

    // The finding

    [Fact]
    public void Finding_IsInfo_OnTheFirstMatchingLine_AndListsEverything()
    {
        var f = Single("src/acme_assistant.py",
            "\"\"\"The acme-orders assistant.\"\"\"",
            "import os",
            "from anthropic import Anthropic",
            "import openai",
            "MODEL = \"claude-sonnet-4-5\"",
            "FALLBACK = \"gpt-4o-mini\"");
        Assert.Equal(AiInventorySkill.FindingId, f.Id);
        Assert.Equal("AiInventory", f.Rule);
        Assert.Equal(Severity.Info, f.Severity);
        Assert.Equal("Governance", f.Category);
        Assert.Equal("src/acme_assistant.py", f.File);
        Assert.Equal(3, f.Line);
        Assert.Contains("AI provider SDK or package: Anthropic, OpenAI", f.Message);
        Assert.Contains("model names: claude-sonnet-4-5, gpt-4o-mini", f.Message);
        Assert.Contains("4 added line(s) match; the first is line 3.", f.Message);
    }

    [Fact]
    public void OneFindingPerFile()
    {
        var diff = NewFile("src/a.py", "import openai", "import openai.types") + NewFile("src/b.ts", "import OpenAI from \"openai\";");
        var findings = Run(diff);
        Assert.Equal(["src/a.py", "src/b.ts"], findings.Select(f => f.File));
        Assert.All(findings, f => Assert.Equal(Severity.Info, f.Severity));
    }

    [Fact]
    public void Names_AreCappedAndCounted()
    {
        var lines = Enumerable.Range(1, 13).Select(i => $"MODEL_{i} = \"gpt-4o-{i:D4}\"").ToArray();
        var f = Single("src/models.py", lines);
        Assert.Contains("gpt-4o-0010 and 3 more", f.Message);
        Assert.DoesNotContain("gpt-4o-0011", f.Message);
    }

    [Fact]
    public void Findings_AreCappedPerRun_WithAnAnalysisLimit()
    {
        var diff = string.Concat(Enumerable.Range(1, AiInventorySkill.MaxFindings + 5).Select(i => NewFile($"src/m{i}.py", "import openai")));
        var limits = new AnalysisLimits();
        var findings = new AiInventorySkill().Evaluate(Context(diff, limits: limits));
        Assert.Equal(AiInventorySkill.MaxFindings, findings.Count);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal("AiInventory", limit.Area);
        Assert.Equal(AnalysisLimitKinds.Cap, limit.Kind);
        Assert.Equal(5, limit.Count);
    }

    // Added lines only

    [Fact]
    public void OnlyAddedLines_Count_NotRemovedOrContextLines()
    {
        const string diff =
            "diff --git a/src/chat.py b/src/chat.py\n--- a/src/chat.py\n+++ b/src/chat.py\n@@ -1,3 +1,3 @@\n"
            + " import anthropic\n-import openai\n+import os\n MODEL = \"claude-3-5-sonnet-20241022\"\n";
        Assert.Empty(Run(diff));
    }

    [Fact]
    public void AddedLine_InAModifiedFile_HasItsNewFileLineNumber()
    {
        const string diff =
            "diff --git a/src/chat.py b/src/chat.py\n--- a/src/chat.py\n+++ b/src/chat.py\n@@ -10,2 +10,3 @@\n"
            + " import os\n+import mistralai\n import sys\n";
        var f = Assert.Single(Run(diff));
        Assert.Equal(11, f.Line);
        Assert.Contains("Mistral", f.Message);
    }

    [Fact]
    public void WithoutADiff_ChangedFilesAreReadWhole()
    {
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        File.WriteAllText(Path.Combine(repo, "src", "chat.py"), "import os\nimport cohere\n");
        var context = new ReviewContext { RepoRoot = repo, PolicyPath = Policy(), ChangedFiles = ["src/chat.py"] };
        var f = Assert.Single(new AiInventorySkill().Evaluate(context));
        Assert.Equal(2, f.Line);
        Assert.Contains("Cohere", f.Message);
    }

    // Python

    [Theory]
    [InlineData("import openai", "OpenAI")]
    [InlineData("from openai import OpenAI", "OpenAI")]
    [InlineData("from openai import AzureOpenAI", "Azure OpenAI")]
    [InlineData("import anthropic", "Anthropic")]
    [InlineData("from google import genai", "Google GenAI")]
    [InlineData("import google.generativeai as genai", "Google GenAI")]
    [InlineData("import vertexai", "Google Vertex AI")]
    [InlineData("from google.cloud import aiplatform", "Google Vertex AI")]
    [InlineData("from azure.ai.inference import ChatCompletionsClient", "Azure AI Inference")]
    [InlineData("client = boto3.client(\"bedrock-runtime\")", "AWS Bedrock")]
    [InlineData("from mistralai import Mistral", "Mistral")]
    [InlineData("import cohere", "Cohere")]
    [InlineData("from huggingface_hub import InferenceClient", "Hugging Face")]
    [InlineData("from transformers import pipeline", "Hugging Face")]
    [InlineData("import ollama", "Ollama")]
    [InlineData("from langchain_openai import ChatOpenAI", "LangChain")]
    [InlineData("from langchain.chains import LLMChain", "LangChain")]
    [InlineData("from llama_index.core import VectorStoreIndex", "LlamaIndex")]
    [InlineData("import os, openai", "OpenAI")]
    public void Python_Imports(string line, string provider)
    {
        Assert.Contains(provider, Single("src/acme.py", line).Message);
    }

    [Theory]
    [InlineData("# import openai")]
    [InlineData("import openai_helpers")]
    [InlineData("from acme_openai import client")]
    [InlineData("import cohere_utils")]
    [InlineData("from .openai import client")]
    [InlineData("print(\"we call openai and anthropic here\")")]
    [InlineData("client = boto3.client(\"s3\")")]
    [InlineData("from langchainx import thing")]
    public void Python_NearMisses(string line)
    {
        None("src/acme.py", line);
    }

    // C#

    [Theory]
    [InlineData("using OpenAI;", "OpenAI")]
    [InlineData("using OpenAI.Chat;", "OpenAI")]
    [InlineData("global using Anthropic.SDK;", "Anthropic")]
    [InlineData("using Azure.AI.OpenAI;", "Azure OpenAI")]
    [InlineData("using Google.GenAI;", "Google GenAI")]
    [InlineData("using Google.Cloud.AIPlatform.V1;", "Google Vertex AI")]
    [InlineData("using Amazon.BedrockRuntime;", "AWS Bedrock")]
    [InlineData("using Mistral.SDK;", "Mistral")]
    [InlineData("using OllamaSharp;", "Ollama")]
    [InlineData("using Chat = OpenAI.Chat.ChatClient;", "OpenAI")]
    [InlineData("using Microsoft.SemanticKernel;", "Semantic Kernel")]
    [InlineData("using ModelContextProtocol.Server;", "MCP SDK")]
    public void CSharp_Usings(string line, string provider)
    {
        Assert.Contains(provider, Single("src/Acme.Orders/Chat.cs", line).Message);
    }

    [Theory]
    [InlineData("// using OpenAI;")]
    [InlineData("using Acme.OpenAI;")]
    [InlineData("using OpenAIExtensions;")]
    [InlineData("var note = \"we use OpenAI\";")]
    [InlineData("using Amazon.S3;")]
    public void CSharp_NearMisses(string line)
    {
        None("src/Acme.Orders/Chat.cs", line);
    }

    // JavaScript and TypeScript

    [Theory]
    [InlineData("import OpenAI from \"openai\";", "OpenAI")]
    [InlineData("import { AzureOpenAI } from \"openai\";", "Azure OpenAI")]
    [InlineData("import Anthropic from '@anthropic-ai/sdk';", "Anthropic")]
    [InlineData("import { GoogleGenAI } from \"@google/genai\";", "Google GenAI")]
    [InlineData("import { VertexAI } from \"@google-cloud/vertexai\";", "Google Vertex AI")]
    [InlineData("const { BedrockRuntimeClient } = require(\"@aws-sdk/client-bedrock-runtime\");", "AWS Bedrock")]
    [InlineData("import { Mistral } from \"@mistralai/mistralai\";", "Mistral")]
    [InlineData("import { CohereClient } from \"cohere-ai\";", "Cohere")]
    [InlineData("import { InferenceClient } from \"@huggingface/inference\";", "Hugging Face")]
    [InlineData("import ollama from \"ollama\";", "Ollama")]
    [InlineData("import { ChatOpenAI } from \"@langchain/openai\";", "LangChain")]
    [InlineData("const mod = await import(\"llamaindex\");", "LlamaIndex")]
    [InlineData("import { anthropic } from \"@ai-sdk/anthropic\";", "Anthropic")]
    [InlineData("import \"openai/shims/node\";", "OpenAI")]
    [InlineData("export * from \"@azure/openai\";", "Azure OpenAI")]
    public void JavaScript_Imports(string line, string provider)
    {
        Assert.Contains(provider, Single("web/src/chat.ts", line).Message);
    }

    [Theory]
    [InlineData("// import OpenAI from \"openai\";")]
    [InlineData("import x from \"openai-ish\";")]
    [InlineData("import x from \"./openai\";")]
    [InlineData("import x from \"@acme/openai\";")]
    [InlineData("const label = \"Powered by OpenAI and Claude\";")]
    [InlineData("import { S3Client } from \"@aws-sdk/client-s3\";")]
    public void JavaScript_NearMisses(string line)
    {
        None("web/src/chat.ts", line);
    }

    // Package manifests

    [Theory]
    [InlineData("package.json", "    \"@anthropic-ai/sdk\": \"^0.40.0\",", "Anthropic")]
    [InlineData("requirements.txt", "openai==1.50.0", "OpenAI")]
    [InlineData("requirements-dev.txt", "langchain-community>=0.3  # agents", "LangChain")]
    [InlineData("requirements.txt", "Google_GenerativeAI", "Google GenAI")]
    [InlineData("pyproject.toml", "  \"anthropic>=0.40\",", "Anthropic")]
    [InlineData("pyproject.toml", "mistralai = \"^1.0\"", "Mistral")]
    [InlineData("src/Acme.Orders/Acme.Orders.csproj", "    <PackageReference Include=\"Azure.AI.OpenAI\" Version=\"2.1.0\" />", "Azure OpenAI")]
    [InlineData("Directory.Packages.props", "    <PackageVersion Include=\"AWSSDK.BedrockRuntime\" Version=\"4.0.0\" />", "AWS Bedrock")]
    public void Manifests_NamePackages(string path, string line, string provider)
    {
        Assert.Contains(provider, Single(path, line).Message);
    }

    [Theory]
    [InlineData("package.json", "  \"name\": \"openai\",")]
    [InlineData("package.json", "    \"openai-ish\": \"^1.0.0\",")]
    [InlineData("requirements.txt", "# openai is not used")]
    [InlineData("requirements.txt", "openai-helpers==1.0")]
    [InlineData("src/Acme.Orders/Acme.Orders.csproj", "    <PackageReference Include=\"Acme.OpenAI.Helpers\" Version=\"1.0.0\" />")]
    public void Manifests_NearMisses(string path, string line)
    {
        None(path, line);
    }

    [Fact]
    public void Lockfiles_AreNotRead()
    {
        None("package-lock.json", "    \"node_modules/openai\": {", "      \"version\": \"4.0.0\"", "      \"description\": \"gpt-4o client\"");
    }

    // Model names

    [Theory]
    [InlineData("model: gpt-4o", "gpt-4o")]
    [InlineData("model: gpt-4.1-mini", "gpt-4.1-mini")]
    [InlineData("model: gpt-3.5-turbo", "gpt-3.5-turbo")]
    [InlineData("model: o3-mini", "o3-mini")]
    [InlineData("model: claude-3-5-sonnet-20241022", "claude-3-5-sonnet-20241022")]
    [InlineData("model: claude-sonnet-4-5", "claude-sonnet-4-5")]
    [InlineData("model: claude-opus-4-1-20250805", "claude-opus-4-1-20250805")]
    [InlineData("model: anthropic.claude-3-haiku-20240307-v1:0", "claude-3-haiku-20240307-v1:0")]
    [InlineData("model: gemini-1.5-pro", "gemini-1.5-pro")]
    [InlineData("model: gemini-2.0-flash", "gemini-2.0-flash")]
    [InlineData("model: llama3.1:8b", "llama3.1:8b")]
    [InlineData("model: meta-llama/Llama-3.1-8B-Instruct", "Llama-3.1-8B-Instruct")]
    [InlineData("model: mistral-large-latest", "mistral-large-latest")]
    [InlineData("model: mixtral-8x7b", "mixtral-8x7b")]
    [InlineData("model: command-r-plus", "command-r-plus")]
    [InlineData("model: text-embedding-3-small", "text-embedding-3-small")]
    public void ModelNames(string line, string model)
    {
        var f = Single("config/assistant.yaml", line);
        Assert.Contains("model names: " + model, f.Message);
    }

    [Theory]
    [InlineData("# We asked Claude to draft this file.")]
    [InlineData("assistant: claude")]
    [InlineData("tool: claude-code")]
    [InlineData("name: gemini")]
    [InlineData("tool: gemini-cli")]
    [InlineData("pet: llama")]
    [InlineData("package: llama-index")]
    [InlineData("wind: mistral")]
    [InlineData("vendor: mistral-ai")]
    [InlineData("summary: GPT-4 was evaluated")]
    [InlineData("encoder: gpt-3-encoder")]
    [InlineData("id: acme-gpt-4o")]
    [InlineData("id: claude_desktop")]
    [InlineData("release: o3")]
    public void ModelName_NearMisses(string line)
    {
        None("config/assistant.yaml", line);
    }

    [Fact]
    public void ModelNames_InDocumentation_DoNotCount()
    {
        None("docs/models.md", "We compared gpt-4o with claude-3-5-sonnet-20241022.");
        None("notes.txt", "gemini-1.5-pro was slower.");
    }

    // MCP server configuration

    [Theory]
    [InlineData(".mcp.json")]
    [InlineData("mcp.json")]
    [InlineData(".cursor/mcp.json")]
    [InlineData(".vscode/mcp.json")]
    [InlineData("config/claude_desktop_config.json")]
    [InlineData(".codeium/windsurf/mcp_config.json")]
    public void McpConfigFileNames_Count(string path)
    {
        var f = Single(path, "{", "  \"servers\": {}", "}");
        Assert.Contains("MCP server configuration: file " + path[(path.LastIndexOf('/') + 1)..], f.Message);
        Assert.Contains("The file name matches.", f.Message);
        Assert.Null(f.Line);
    }

    [Theory]
    [InlineData("src/mcp.ts")]
    [InlineData("docs/mcp.json.md")]
    [InlineData("config/mcp-settings.json")]
    [InlineData("acme-mcp.json")]
    public void McpConfigFileName_NearMisses(string path)
    {
        None(path, "{}");
    }

    [Fact]
    public void McpServersKey_InAnyConfigFile_Counts()
    {
        var f = Single(".claude/settings.json", "{", "  \"mcpServers\": {", "    \"acme-orders\": { \"command\": \"acme-mcp\" }", "  }", "}");
        Assert.Contains("MCP server configuration: mcpServers key", f.Message);
        Assert.Equal(2, f.Line);
        var toml = Single(".codex/config.toml", "[mcp_servers.acme-orders]", "command = \"acme-mcp\"");
        Assert.Equal(1, toml.Line);
    }

    [Fact]
    public void McpConfigFile_WithOnlyRemovedLines_DoesNotCount()
    {
        const string diff =
            "diff --git a/.mcp.json b/.mcp.json\n--- a/.mcp.json\n+++ b/.mcp.json\n@@ -1,3 +1,2 @@\n"
            + " {\n-  \"mcpServers\": {}\n }\n";
        Assert.Empty(Run(diff));
    }

    [Fact]
    public void McpConfigFile_RenamedTo_Counts()
    {
        const string diff = "diff --git a/old.json b/.mcp.json\nsimilarity index 100%\nrename from old.json\nrename to .mcp.json\n";
        var f = Assert.Single(Run(diff));
        Assert.Equal(".mcp.json", f.File);
    }

    [Fact]
    public void McpConfigFile_Deleted_DoesNotCount()
    {
        const string diff =
            "diff --git a/.mcp.json b/.mcp.json\ndeleted file mode 100644\n--- a/.mcp.json\n+++ /dev/null\n@@ -1,1 +0,0 @@\n-{}\n";
        Assert.Empty(Run(diff));
    }

    // Patterns

    [Fact]
    public void Patterns_StayFast_OnALongLine()
    {
        var line = "import x from \"" + new string('a', 100_000) + "\"; " + string.Concat(Enumerable.Repeat("gpt-4o-", 20_000)) + " claude-" + new string('9', 50_000);
        var scanner = new AiInventoryPatterns.Scanner();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        scanner.Scan(line, SourceKind.JavaScript, readModels: true);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public void InvisibleCharacters_AreStrippedFirst()
    {
        Assert.Contains("OpenAI", Single("src/acme.py", "import open\u200Bai").Message);
    }
}
