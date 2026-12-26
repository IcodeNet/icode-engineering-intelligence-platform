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
    [InlineData("from groq import Groq", "Groq")]
    [InlineData("from together import Together", "Together AI")]
    [InlineData("from xai_sdk import Client", "xAI")]
    [InlineData("from deepseek import DeepSeekAPI", "DeepSeek")]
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
    [InlineData("import groqy")]
    [InlineData("from together_utils import merge")]
    [InlineData("import xai")]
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
    [InlineData("using Microsoft.Extensions.AI;", "Microsoft.Extensions.AI")]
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
    [InlineData("using Microsoft.Extensions.Logging;")]
    [InlineData("using Microsoft.Extensions.AIHelpers;")]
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
    [InlineData("import { generateText } from \"ai\";", "Vercel AI SDK")]
    [InlineData("import { streamUI } from \"ai/rsc\";", "Vercel AI SDK")]
    [InlineData("import Groq from \"groq-sdk\";", "Groq")]
    [InlineData("import Together from \"together-ai\";", "Together AI")]
    [InlineData("import { xai } from \"@ai-sdk/xai\";", "xAI")]
    [InlineData("import { deepseek } from \"@ai-sdk/deepseek\";", "DeepSeek")]
    [InlineData("import { createGroq } from \"@ai-sdk/groq\";", "Groq")]
    [InlineData("import { togetherai } from \"@ai-sdk/togetherai\";", "Together AI")]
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
    [InlineData("import x from \"./ai\";")]
    [InlineData("import x from \"@acme/ai\";")]
    [InlineData("import x from \"ai-utils\";")]
    [InlineData("import groq from \"groq\";")]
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
    [InlineData("src/Acme.Orders/Acme.Orders.csproj", "    <PackageReference Include=\"Azure.AI.OpenAI\" Version=\"2.1.0\" />", "Azure OpenAI")]
    [InlineData("Directory.Packages.props", "    <PackageVersion Include=\"AWSSDK.BedrockRuntime\" Version=\"4.0.0\" />", "AWS Bedrock")]
    [InlineData("src/Acme.Orders/Acme.Orders.csproj", "    <PackageReference Include=\"Microsoft.Extensions.AI.Abstractions\" Version=\"9.0.0\" />", "Microsoft.Extensions.AI")]
    [InlineData("package.json", "    \"ai\": \"^4.0.0\",", "Vercel AI SDK")]
    [InlineData("package.json", "    \"groq-sdk\": \"^0.9.0\",", "Groq")]
    [InlineData("package.json", "    \"together-ai\": \"^0.10.0\",", "Together AI")]
    [InlineData("requirements.txt", "groq==0.11.0", "Groq")]
    [InlineData("requirements.txt", "together>=1.3", "Together AI")]
    [InlineData("requirements.txt", "xai-sdk>=1.0", "xAI")]
    [InlineData("requirements.txt", "deepseek==1.0.0", "DeepSeek")]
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
    [InlineData("src/Acme.Orders/Acme.Orders.csproj", "    <PackageReference Include=\"Microsoft.Extensions.Logging\" Version=\"9.0.0\" />")]
    [InlineData("package.json", "    \"ai\": \"node scripts/ai.js\",")]
    [InlineData("package.json", "    \"acme-ai\": \"^1.0.0\",")]
    [InlineData("package.json", "    \"groq\": \"^3.0.0\",")]
    [InlineData("requirements.txt", "groq-tools==1.0")]
    public void Manifests_NearMisses(string path, string line)
    {
        None(path, line);
    }

    // Provider integration packages name the framework and the provider

    [Theory]
    [InlineData("src/acme.py", "from langchain_openai import ChatOpenAI", "LangChain", "OpenAI")]
    [InlineData("src/acme.py", "from langchain_anthropic import ChatAnthropic", "LangChain", "Anthropic")]
    [InlineData("src/acme.py", "from langchain_groq import ChatGroq", "LangChain", "Groq")]
    [InlineData("src/acme.py", "from llama_index.llms.openai import OpenAI", "LlamaIndex", "OpenAI")]
    [InlineData("web/src/chat.ts", "import { ChatAnthropic } from \"@langchain/anthropic\";", "LangChain", "Anthropic")]
    [InlineData("web/src/chat.ts", "import { ChatOpenAI } from \"@langchain/openai\";", "LangChain", "OpenAI")]
    [InlineData("web/src/chat.ts", "import { OpenAI } from \"@llamaindex/openai\";", "LlamaIndex", "OpenAI")]
    [InlineData("web/src/chat.ts", "import { anthropic } from \"@ai-sdk/anthropic\";", "Vercel AI SDK", "Anthropic")]
    [InlineData("requirements.txt", "langchain-mistralai>=0.2", "LangChain", "Mistral")]
    [InlineData("requirements.txt", "llama-index-llms-ollama", "LlamaIndex", "Ollama")]
    [InlineData("package.json", "    \"@langchain/google-genai\": \"^0.1.0\",", "LangChain", "Google GenAI")]
    [InlineData("src/Acme.Orders/Chat.cs", "using Microsoft.SemanticKernel.Connectors.OpenAI;", "Semantic Kernel", "OpenAI")]
    [InlineData("src/Acme.Orders/Acme.Orders.csproj", "    <PackageReference Include=\"Microsoft.Extensions.AI.OpenAI\" Version=\"9.0.0\" />", "Microsoft.Extensions.AI", "OpenAI")]
    public void IntegrationPackages_NameTheFrameworkAndTheProvider(string path, string line, string framework, string provider)
    {
        Assert.Contains($"AI provider SDK or package: {framework}, {provider}.", Single(path, line).Message);
    }

    [Theory]
    [InlineData("from langchain_core.messages import HumanMessage")]
    [InlineData("from langchain_community.tools import DuckDuckGoSearchRun")]
    public void FrameworkOnlyPackages_NameTheFrameworkOnly(string line)
    {
        Assert.Contains("AI provider SDK or package: LangChain.", Single("src/acme.py", line).Message);
    }

    // pyproject.toml: only dependency lists and tables count

    [Theory]
    [InlineData("Anthropic", "[project]", "name = \"acme-orders\"", "dependencies = [", "  \"anthropic>=0.40\",", "]")]
    [InlineData("OpenAI, Anthropic", "[project]", "dependencies = [\"openai>=1.0\", \"anthropic\"]")]
    [InlineData("OpenAI, Anthropic", "[project]", "dependencies = [ \"openai[datalib]>=1.0\" , 'anthropic' ]  # one line")]
    [InlineData("Mistral", "[project.optional-dependencies]", "ai = [\"mistralai\"]")]
    [InlineData("LangChain, OpenAI", "[dependency-groups]", "dev = [", "  \"langchain-openai\",", "]")]
    [InlineData("Mistral", "[tool.poetry.dependencies]", "python = \"^3.11\"", "mistralai = \"^1.0\"")]
    [InlineData("Cohere", "[tool.poetry.group.ai.dependencies]", "cohere = { version = \"^5\", extras = [\"aws\"] }")]
    [InlineData("Groq", "[tool.uv]", "dev-dependencies = [\"groq\"]")]
    [InlineData("OpenAI", "[tool.hatch.envs.default]", "dependencies = [", "  \"openai>=1.0\",", "]")]
    [InlineData("Anthropic", "[tool.hatch.envs.test]", "extra-dependencies = [\"anthropic\"]")]
    [InlineData("Mistral", "[tool.hatch.envs]", "lint.dependencies = [\"mistralai\"]")]
    [InlineData("OpenAI", "[tool.hatch.envs.\"py3.11\"]", "dependencies = [\"openai\"]")]
    [InlineData("Anthropic", "[tool.hatch.envs.'py3.12']", "extra-dependencies = [", "  \"anthropic\",", "]")]
    [InlineData("Groq", "[tool.hatch.envs . \"test.unit\"]", "dependencies = [\"groq\"]")]
    [InlineData("OpenAI", "[tool.hatch.envs.\"a\\\"b.c\"]", "dependencies = [\"openai\"]")]
    [InlineData("Anthropic", "[project]", "dependencies = [\"requests\"]", "[tool.hatch.envs.\"a\\\"b\"]", "extra-dependencies = [\"anthropic\"]")]
    public void PyProject_DependencyListsAndTables_Count(string providers, params string[] lines)
    {
        Assert.Contains("AI provider SDK or package: " + providers + ".", Single("pyproject.toml", lines).Message);
    }

    [Theory]
    [InlineData("[tool.acme]", "mcp = \"on\"")]
    [InlineData("[tool.acme]", "plugins = [\"openai\", \"anthropic\"]")]
    [InlineData("[project]", "name = \"openai\"")]
    [InlineData("[project]", "keywords = [\"openai\", \"anthropic\"]")]
    [InlineData("[build-system]", "requires = [\"openai\"]")]
    [InlineData("[project]", "dependencies = [\"requests\"]", "description = \"Calls openai\"", "[tool.ruff]", "mcp = \"on\"")]
    [InlineData("mcp = \"on\"")]
    [InlineData("[tool.hatch.envs.default]", "features = [\"openai\"]")]
    [InlineData("[tool.hatch.envs.default.scripts]", "dependencies = [\"openai\"]")]
    [InlineData("[tool.hatch.envs]", "dependencies = [\"openai\"]")]
    [InlineData("[tool.hatch.envs.\"py3.11\".scripts]", "dependencies = [\"openai\"]")]
    [InlineData("[tool.hatch.envs.py3.11]", "dependencies = [\"openai\"]")]
    [InlineData("[tool.hatch.envs.\"py3.11\"]", "features = [\"openai\"]")]
    // An escaped quote does not close a quoted name, so the header is read and the line is not placed under the table before it.
    [InlineData("[tool.poetry.dependencies]", "[tool.hatch.envs.\"a\\\"b\".scripts]", "openai = \"^1.0\"")]
    [InlineData("[tool.hatch.envs.\"a\\\\\".c]", "dependencies = [\"openai\"]")]
    [InlineData("[tool.hatch.envs.\"a\\\"b.c\".scripts]", "dependencies = [\"openai\"]")]
    public void PyProject_OtherTables_DoNotCount(params string[] lines)
    {
        None("pyproject.toml", lines);
    }

    [Theory]
    [InlineData("[project]", "dependencies = [\"requests; extra == 'openai'\"]")]
    [InlineData("[project]", "dependencies = [", "  \"requests; extra == 'anthropic'\",", "  \"httpx>=0.27,<1; python_version >= '3.9' and extra == 'mcp'\",", "]")]
    [InlineData("[project.optional-dependencies]", "web = [\"acme-orders-web; extra == 'openai'\"]")]
    public void PyProject_EnvironmentMarkers_AreNotPackages(params string[] lines)
    {
        None("pyproject.toml", lines);
    }

    // A commented line inside a dependency list names no package, whatever quoted names it holds.
    [Theory]
    [InlineData("[project]", "dependencies = [", "  \"requests\",", "  # 'openai',", "]")]
    [InlineData("[project]", "dependencies = [", "  # \"anthropic\", \"openai>=1.0\"", "]")]
    [InlineData("[project.optional-dependencies]", "ai = [", "#'mistralai',", "]")]
    [InlineData("[tool.poetry.dependencies]", "# openai = \"^1.0\"")]
    [InlineData("# dependencies = [\"openai\"]")]
    public void PyProject_CommentedLineInADependencyList_DoesNotCount(params string[] lines)
    {
        None("pyproject.toml", lines);
    }

    // Brackets inside strings (also after an escaped quote) and after a comment do not open or close the list, so the list ends at its own ].
    [Fact]
    public void PyProject_BracketsInStringsAndComments_DoNotMoveTheEndOfTheList()
    {
        var f = Single("pyproject.toml", "[project]", "dependencies = [ \"acme-orders\\\"[x\", 'acme-web[{', # [ {", "  \"openai\",", "]",
            "[tool.acme]", "plugins = [\"anthropic\"]");
        Assert.Contains("AI provider SDK or package: OpenAI.", f.Message);
        Assert.DoesNotContain("Anthropic", f.Message);
    }

    [Fact]
    public void PyProject_LineAfterACommentedLine_StillCounts()
    {
        var f = Single("pyproject.toml", "[project]", "dependencies = [", "  # 'openai',", "  \"anthropic\",", "]");
        Assert.Contains("AI provider SDK or package: Anthropic.", f.Message);
        Assert.DoesNotContain("OpenAI", f.Message);
    }

    [Fact]
    public void PyProject_StringAfterAMarker_StillCounts()
    {
        var f = Single("pyproject.toml", "[project]", "dependencies = [\"requests; extra == 'acme'\", \"openai>=1.0\"]");
        Assert.Contains("AI provider SDK or package: OpenAI.", f.Message);
    }

    /// <summary>A diff that adds <paramref name="added"/> as line <paramref name="number"/> of an existing file.</summary>
    private static string AddedAt(string path, int number, string added) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -{number},0 +{number},1 @@\n+{added}\n";

    [Fact]
    public void PyProject_TableComesFromTheFileOnDisk()
    {
        var repo = Repo();
        File.WriteAllText(Path.Combine(repo, "pyproject.toml"), "[project]\ndependencies = [\n  \"anthropic>=0.40\",\n]\n[tool.acme]\nmcp = \"on\"\n");
        var hit = new AiInventorySkill().Evaluate(Context(AddedAt("pyproject.toml", 3, "  \"anthropic>=0.40\","), repo: repo));
        Assert.Contains("Anthropic", Assert.Single(hit).Message);
        Assert.Empty(new AiInventorySkill().Evaluate(Context(AddedAt("pyproject.toml", 6, "mcp = \"on\""), repo: repo)));
    }

    [Fact]
    public void PyProject_WithoutTheTable_ReadsTheLine()
    {
        // The file is not on disk and the diff does not add the table header, so the table is not known and the line is read as a dependency.
        Assert.Contains("Anthropic", Assert.Single(Run(AddedAt("pyproject.toml", 20, "  \"anthropic>=0.40\","))).Message);
        // A file on disk whose lines differ from the diff is not used.
        var repo = Repo();
        File.WriteAllText(Path.Combine(repo, "pyproject.toml"), "[tool.acme]\n");
        Assert.Single(new AiInventorySkill().Evaluate(Context(AddedAt("pyproject.toml", 20, "  \"anthropic>=0.40\","), repo: repo)));
    }

    [Fact]
    public void PyProject_WithoutADiff_IsReadByTable()
    {
        var repo = Repo();
        File.WriteAllText(Path.Combine(repo, "pyproject.toml"), "[tool.acme]\nmcp = \"on\"\n[project]\ndependencies = [\"openai\"]\n");
        var context = new ReviewContext { RepoRoot = repo, PolicyPath = Policy(), ChangedFiles = ["pyproject.toml"] };
        var f = Assert.Single(new AiInventorySkill().Evaluate(context));
        Assert.Equal(4, f.Line);
        Assert.Contains("AI provider SDK or package: OpenAI.", f.Message);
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
    [InlineData("model: claude-sonnet-4-5-20250929", "claude-sonnet-4-5-20250929")]
    [InlineData("model: anthropic.claude-3-sonnet-20240229-v1:0", "claude-3-sonnet-20240229-v1:0")]
    [InlineData("model: gpt-4o-2024-08-06", "gpt-4o-2024-08-06")]
    [InlineData("model: gpt-4o-mini-search-preview", "gpt-4o-mini-search-preview")]
    [InlineData("model: gpt-oss-120b", "gpt-oss-120b")]
    [InlineData("model: o1-mini-2024-09-12", "o1-mini-2024-09-12")]
    [InlineData("model: gemini-2.5-flash-lite", "gemini-2.5-flash-lite")]
    [InlineData("model: gemini-1.5-pro-002", "gemini-1.5-pro-002")]
    [InlineData("model: llama-3.3-70b-versatile", "llama-3.3-70b-versatile")]
    [InlineData("model: mistral-7b-instruct-v0.2", "mistral-7b-instruct-v0.2")]
    [InlineData("model: deepseek-chat", "deepseek-chat")]
    [InlineData("model: deepseek-reasoner", "deepseek-reasoner")]
    [InlineData("model: deepseek-ai/DeepSeek-R1-Distill-Qwen-32B", "DeepSeek-R1-Distill-Qwen-32B")]
    [InlineData("model: deepseek-r1:7b", "deepseek-r1:7b")]
    [InlineData("model: grok-3-mini", "grok-3-mini")]
    [InlineData("model: grok-2-1212", "grok-2-1212")]
    [InlineData("model: grok-beta", "grok-beta")]
    [InlineData("model: qwen2.5-72b-instruct", "qwen2.5-72b-instruct")]
    [InlineData("model: Qwen/Qwen2.5-7B-Instruct", "Qwen2.5-7B-Instruct")]
    [InlineData("model: qwen-max", "qwen-max")]
    [InlineData("model: qwen2.5:7b", "qwen2.5:7b")]
    [InlineData("model: Qwen3-30B-A3B", "Qwen3-30B-A3B")]
    [InlineData("model: phi-3-mini-4k-instruct", "phi-3-mini-4k-instruct")]
    [InlineData("model: microsoft/Phi-3.5-mini-instruct", "Phi-3.5-mini-instruct")]
    [InlineData("model: \"phi-4\"", "phi-4")]
    [InlineData("model = 'phi-3'", "phi-3")]
    [InlineData("model: phi-3.5", "phi-3.5")]
    [InlineData("model: phi-4-reasoning", "phi-4-reasoning")]
    [InlineData("model: phi-3-medium-128k-instruct", "phi-3-medium-128k-instruct")]
    [InlineData("model: phi-4-mini", "phi-4-mini")]
    [InlineData("model: phi4:14b", "phi4:14b")]
    [InlineData("m = AutoModel.from_pretrained(\"microsoft/phi-4\")", "phi-4")]
    [InlineData("id: 'microsoft/Phi-4'", "Phi-4")]
    [InlineData("uri: azureml://registries/azureml/models/Phi-4/versions/7", "Phi-4")]
    [InlineData("MODEL=phi-4", "phi-4")]
    [InlineData("args: --model phi-4", "phi-4")]
    [InlineData("model: phi-4", "phi-4")]
    [InlineData("chat_model = phi-3", "phi-3")]
    [InlineData("model: o1-2024-12-17", "o1-2024-12-17")]
    [InlineData("model: o3-2025-04-16", "o3-2025-04-16")]
    [InlineData("model: o1-pro-2025-03-19", "o1-pro-2025-03-19")]
    [InlineData("model: phi-3-vision-128k-instruct", "phi-3-vision-128k-instruct")]
    [InlineData("model: phi-4-multimodal-instruct", "phi-4-multimodal-instruct")]
    [InlineData("model: phi-4-reasoning-plus", "phi-4-reasoning-plus")]
    [InlineData("model: phi-3-14b", "phi-3-14b")]
    [InlineData("model: \"phi-4-max\"", "phi-4-max")]
    [InlineData("model: \"o3\"", "o3")]
    [InlineData("model=\"o1\"", "o1")]
    [InlineData("\"model\": \"o4\"", "o4")]
    [InlineData("model: o3", "o3")]
    [InlineData("MODEL=o1", "o1")]
    [InlineData("chat_model = o4", "o4")]
    [InlineData("args: --model o3", "o3")]
    [InlineData("args: --model o4-mini", "o4-mini")]
    [InlineData("model: o4-mini-2025-04-16", "o4-mini-2025-04-16")]
    [InlineData("deployment: 'o1'", "o1")]
    [InlineData("model: o3.", "o3")]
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
    [InlineData("vendor: deepseek")]
    [InlineData("org: deepseek-ai")]
    [InlineData("parser: grok")]
    [InlineData("patterns: grok-patterns")]
    [InlineData("name: qwen")]
    [InlineData("phi = 0.5")]
    [InlineData("golden = phi-1")]
    [InlineData("y = phi-2")]
    [InlineData("label: phi-angle")]
    [InlineData("var: phi_3")]
    [InlineData("var: phi3")]
    [InlineData("w = phi-3")]
    [InlineData("angle = 2*phi-4")]
    [InlineData("theta = phi-9 + 1")]
    [InlineData("x = phi-3-1")]
    [InlineData("ratio = a/phi-3")]
    [InlineData("half = 2/phi-4")]
    [InlineData("w = phi-3 # model")]
    [InlineData("y = phi-3-max(a, b)")]
    [InlineData("y = phi-4-long")]
    [InlineData("z = phi-3-plus * 2")]
    [InlineData("t = phi-4-turbo")]
    [InlineData("x = o1-2")]
    [InlineData("x = o1-2024")]
    [InlineData("x = o1-2024-12")]
    [InlineData("x = o3-20241-12-17")]
    [InlineData("x = o1-2024-12-170")]
    [InlineData("release: o2-2024-12-17")]
    [InlineData("o1 = 2")]
    [InlineData("x = o3 + 1")]
    [InlineData("note: o3 notation")]
    [InlineData("note: \"o3 notation\"")]
    [InlineData("model: o1-2")]
    [InlineData("model: \"o1-2\"")]
    [InlineData("model: o3.5")]
    [InlineData("model: o3:latest")]
    [InlineData("model: o30")]
    [InlineData("model: o2")]
    [InlineData("model: \"o2\"")]
    [InlineData("model: \"o3'")]
    [InlineData("model: o4-2025-04-16")]
    [InlineData("model: o4-preview")]
    [InlineData("y = o3_mini")]
    [InlineData("--model-dir o3")]
    public void ModelName_NearMisses(string line)
    {
        None("config/assistant.yaml", line);
    }

    [Theory]
    [InlineData("model: gpt-4o-sksecretsecret12345", "gpt-4o", "sksecret")]
    [InlineData("model: gemini-1.5-pro-x9f8e7d6c5", "gemini-1.5-pro", "x9f8")]
    [InlineData("model: llama-3.1-8b-instruct-hunter2", "llama-3.1-8b-instruct", "hunter2")]
    [InlineData("model: qwen2.5-7b-supersecretvalue", "qwen2.5-7b", "supersecret")]
    public void ModelName_StopsAtFreeText(string line, string model, string notShown)
    {
        var f = Single("config/assistant.yaml", line);
        Assert.Contains("model names: " + model + ".", f.Message);
        Assert.DoesNotContain(notShown, f.Message);
    }

    [Fact]
    public void ModelName_StopsBeforeAKeyShapedSuffix()
    {
        // Built at run time from pieces, so the file holds no credential-shaped text.
        var key = "AKIA" + new string('A', 16);
        var f = Single("config/assistant.yaml", "model: gpt-4o-mini-" + key);
        Assert.Contains("model names: gpt-4o-mini.", f.Message);
        Assert.DoesNotContain(key, f.Message);
    }

    [Fact]
    public void ModelName_IsCutToFortyCharacters()
    {
        var f = Single("config/assistant.yaml", "model: gpt-4o-mini-transcribe-preview-realtime-audio-20241217");
        Assert.Equal(40, AiInventoryPatterns.MaxModelNameLength);
        Assert.Contains("model names: gpt-4o-mini-transcribe-preview-realtime.", f.Message);
        Assert.DoesNotContain("audio", f.Message);
    }

    [Theory]
    [InlineData("model: gpt-4o-12345678-87654321-12345678", "gpt-4o-12345678", "87654321")]
    [InlineData("model: gpt-4o-123456", "gpt-4o", "123456")]
    [InlineData("model: gemini-1.5-pro-20241217-20250101", "gemini-1.5-pro-20241217", "20250101")]
    [InlineData("model: llama3.1:8b-99999-1", "llama3.1:8b", "99999")]
    public void ModelName_CarriesShortDigitPartsAndOneDateOnly(string line, string model, string notShown)
    {
        var f = Single("config/assistant.yaml", line);
        Assert.Contains("model names: " + model + ".", f.Message);
        Assert.DoesNotContain(notShown, f.Message);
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

    [Theory]
    [InlineData(".cursor/mcp.json", "examples/mcp.json")]
    [InlineData("examples/mcp.json", "docs/examples/mcp.json")]
    [InlineData("tools/.mcp.json", "examples/.mcp.json")]
    [InlineData(".mcp.json", "tools/.mcp.json")]
    [InlineData("tools/mcp.json", "mcp.json")]
    [InlineData("tools/claude_desktop_config.json", "claude_desktop_config.json")]
    // Places are matched exactly: Claude Code reads only .mcp.json at the root, and Cursor and VS Code read only mcp.json in .cursor/ and .vscode/.
    [InlineData("tools/.MCP.JSON", ".MCP.JSON")]
    [InlineData("tools/.mcp.json", ".cursor/.mcp.json")]
    [InlineData("tools/.mcp.json", ".vscode/.mcp.json")]
    [InlineData("examples/MCP.json", ".cursor/MCP.json")]
    [InlineData("mcp.json", ".VSCode/mcp.json")]
    [InlineData("tools/claude_desktop_config.json", ".cursor/claude_desktop_config.json")]
    public void McpConfigFile_MovedUnchanged_DoesNotCount(string from, string to)
    {
        var diff = $"diff --git a/{from} b/{to}\nsimilarity index 100%\nrename from {from}\nrename to {to}\n";
        Assert.Empty(Run(diff));
    }

    [Theory]
    [InlineData(".cursor/mcp.json", ".cursor")]
    [InlineData("apps/acme-orders-web/.vscode/mcp.json", "apps/acme-orders-web/.vscode")]
    [InlineData("examples/mcp.json", null)]
    [InlineData("mcp.json", null)]
    [InlineData("acme.cursor/mcp.json", null)]
    [InlineData(".Cursor/mcp.json", null)]
    public void AssistantFolder_IsTheCursorOrVsCodeFolder(string path, string? folder)
    {
        Assert.Equal(folder, AiInventorySkill.AssistantFolder(path));
    }

    // Claude Code reads a project's .mcp.json only at the repository root.
    [Theory]
    [InlineData(".mcp.json", "")]
    [InlineData(".MCP.json", null)]
    [InlineData(".MCP.JSON", null)]
    [InlineData(".cursor/mcp.json", ".cursor")]
    [InlineData("apps/acme-orders-web/.vscode/mcp.json", "apps/acme-orders-web/.vscode")]
    [InlineData(".cursor/.mcp.json", null)]
    [InlineData(".cursor/MCP.json", null)]
    [InlineData(".vscode/.mcp.json", null)]
    [InlineData(".VSCode/mcp.json", null)]
    [InlineData("tools/.mcp.json", null)]
    [InlineData("mcp.json", null)]
    [InlineData(".mcp.json.bak", null)]
    public void AssistantLocation_IsAnAssistantFolderOrTheRootMcpFile(string path, string? location)
    {
        Assert.Equal(location, AiInventorySkill.AssistantLocation(path));
    }

    [Theory]
    [InlineData("diff --git a/tools/.mcp.json b/.mcp.json\nsimilarity index 92%\nrename from tools/.mcp.json\nrename to .mcp.json\n")]
    [InlineData("diff --git a/tools/.mcp.json b/.cursor/mcp.json\nsimilarity index 100%\nrename from tools/.mcp.json\nrename to .cursor/mcp.json\n")]
    [InlineData("diff --git a/tools/.mcp.json b/.mcp.json\nsimilarity index 100%\nrename from tools/.mcp.json\nrename to .mcp.json\n")]
    [InlineData("diff --git a/apps/acme-orders-web/.mcp.json b/.mcp.json\nsimilarity index 100%\nrename from apps/acme-orders-web/.mcp.json\nrename to .mcp.json\n")]
    [InlineData("diff --git a/examples/mcp.json b/.cursor/mcp.json\nsimilarity index 100%\nrename from examples/mcp.json\nrename to .cursor/mcp.json\n")]
    [InlineData("diff --git a/.cursor/.mcp.json b/.cursor/mcp.json\nsimilarity index 100%\nrename from .cursor/.mcp.json\nrename to .cursor/mcp.json\n")]
    [InlineData("diff --git a/tools/.MCP.JSON b/.mcp.json\nsimilarity index 100%\nrename from tools/.MCP.JSON\nrename to .mcp.json\n")]
    [InlineData("diff --git a/.cursor/mcp.json b/.vscode/mcp.json\nsimilarity index 100%\nrename from .cursor/mcp.json\nrename to .vscode/mcp.json\n")]
    [InlineData("diff --git a/apps/acme-orders-web/.cursor/mcp.json b/.cursor/mcp.json\nsimilarity index 100%\nrename from apps/acme-orders-web/.cursor/mcp.json\nrename to .cursor/mcp.json\n")]
    [InlineData("diff --git a/tools/.mcp.json b/.mcp.json\nsimilarity index 100%\ncopy from tools/.mcp.json\ncopy to .mcp.json\n")]
    public void McpConfigFile_EditedRenamedOrCopied_Counts(string diff)
    {
        Assert.Single(Run(diff));
    }

    [Fact]
    public void McpConfigFile_Deleted_DoesNotCount()
    {
        const string diff =
            "diff --git a/.mcp.json b/.mcp.json\ndeleted file mode 100644\n--- a/.mcp.json\n+++ /dev/null\n@@ -1,1 +0,0 @@\n-{}\n";
        Assert.Empty(Run(diff));
    }

    // Patterns

    // Hostile lines for the bare o-series and phi-N forms: long runs of word characters or spaces before a model key, many keys, and quotes with no
    // closing quote. Each line is longer than MaxModelLineLength, so it is counted and not read for model names; its first MaxModelLineLength
    // characters, the longest line that is read, are matched in full. The id is matched before the bounded look back, so each pattern stays well
    // inside its 100 ms limit and no line is skipped for a timeout.
    [Fact]
    public void BareOSeries_StaysInsideTheTimeLimit_OnHostileLines()
    {
        var lines = new[]
        {
            string.Concat(Enumerable.Repeat(new string('m', 2_000) + "model: o", 50)),
            string.Concat(Enumerable.Repeat("model=o1-", 20_000)),
            string.Concat(Enumerable.Repeat("\"o3", 30_000)),
            new string('_', 100_000) + "model" + new string(' ', 50_000) + "= o4",
            new string(' ', 100_000) + "= o3 " + new string(' ', 100_000) + "phi-4",
            string.Concat(Enumerable.Repeat("model" + new string(' ', 19) + "= o3 ", 5_000)),
        };
        var scanner = new AiInventoryPatterns.Scanner();
        foreach (var line in lines)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            scanner.Scan(line, SourceKind.Other, readModels: true);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
            watch.Restart();
            scanner.Scan(line[..AiInventoryPatterns.MaxModelLineLength], SourceKind.Other, readModels: true);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
        }
        Assert.Equal(0, scanner.Timeouts);
        Assert.Equal(lines.Length, scanner.LongLines);
    }

    // A line of exactly MaxModelLineLength characters is read for model names; one character more is counted and not read, and the run says so in
    // one Analysis limits entry. SDK imports and the mcpServers key are still read on the long line.
    [Fact]
    public void ModelNames_AreNotRead_OnALineLongerThanTheCap_AndTheLinesAreCounted()
    {
        // Padded with a character that is not white space, as a line that is long only because of white space at its end is read whole.
        static string Padded(string start, int length) => start + new string(';', length - start.Length);
        var limits = new AnalysisLimits();
        var diff = NewFile("src/fits.py", Padded("MODEL = \"gpt-4o\"", AiInventoryPatterns.MaxModelLineLength))
            + NewFile("src/long.py", Padded("MODEL = \"gpt-4o\"", AiInventoryPatterns.MaxModelLineLength + 1), Padded("import openai  # gpt-4o", 10_000))
            + NewFile("src/config.json", Padded("{\"mcpServers\": {\"model\": \"o3\"}}", 10_000));
        var findings = new AiInventorySkill().Evaluate(Context(diff, limits: limits));
        Assert.Equal(3, findings.Count);
        Assert.Contains("model names: gpt-4o", findings[0].Message);
        Assert.Equal("src/long.py", findings[1].File);
        Assert.Contains("AI provider SDK or package: OpenAI", findings[1].Message);
        Assert.DoesNotContain("model names", findings[1].Message);
        Assert.Equal(2, findings[1].Line);
        Assert.Contains("MCP server configuration: mcpServers key", findings[2].Message);
        Assert.DoesNotContain("model names", findings[2].Message);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal("AiInventory", limit.Area);
        Assert.Equal(AnalysisLimitKinds.Cap, limit.Kind);
        Assert.Equal(3, limit.Count);
        Assert.Equal(
            "3 line(s) in 2 files (src/long.py and 1 other) are longer than 4,096 characters and were not read for model names, so a model name on them "
            + "may be missing from the inventory; SDK imports, packages and MCP configuration on them are still read, with each pattern tried at no more "
            + "than 20 places on a line.",
            limit.Detail);
    }

    // The long-lines entry names the file when there is one, and more files are counted after the first; the numbers are written the same way
    // whatever the machine's culture, so 4,096 is never 4.096 or 4 096.
    [Theory]
    [InlineData(1, "1 line(s) in dist/app.min.js are longer than 4,096 characters")]
    [InlineData(3, "3 line(s) in 3 files (dist/app.min.js and 2 others) are longer than 4,096 characters")]
    public void LongLinesEntry_NamesTheFirstFile_InAnyCulture(int files, string expected)
    {
        var diff = string.Concat(Enumerable.Range(0, files).Select(i =>
            NewFile(i == 0 ? "dist/app.min.js" : $"dist/chunk{i}.min.js", new string('a', AiInventoryPatterns.MaxModelLineLength + 1))));
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var limits = new AnalysisLimits();
            new AiInventorySkill().Evaluate(Context(diff, limits: limits));
            Assert.StartsWith(expected, Assert.Single(limits.Snapshot()).Detail);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    // Hostile lines for the SDK import, package and MCP patterns: a 270,000-character .csproj line of repeated <PackageReference Include=" (on which
    // the pattern alone came near its 100 ms limit), dense package entries with no closing quote, and long runs of spaces after from, import(, a
    // requirement, a pyproject string, a TOML key or header and a mcpServers key. Each is scanned as every kind of file, whole and cut to
    // MaxModelLineLength, the longest line read whole. On a long line each pattern is tried at no more than MaxTriesPerLongLine places, each on at most
    // MaxModelLineLength characters, and the spaces are atomic groups, so no line is skipped for a timeout.
    [Fact]
    public void SdkPackageAndMcpPatterns_StayInsideTheTimeLimit_OnHostileLines()
    {
        static string Repeat(string text, int times) => string.Concat(Enumerable.Repeat(text, times));
        var lines = new[]
        {
            Repeat("<PackageReference Include=\"", 10_000),
            Repeat("<package id=\"", 20_000),
            Repeat("<PackageReference Include=\"a", 10_000),
            Repeat("<PackageReference ", 15_000),
            "from" + new string(' ', 270_000) + "x",
            "import(" + new string(' ', 270_000) + "x",
            Repeat("require(\"" + new string('a', 220), 1_200),
            Repeat("from '", 45_000),
            "openai" + new string(' ', 270_000) + "x",
            "\"openai" + new string(' ', 270_000) + "x",
            Repeat("[\"a" + new string(' ', 300), 900),
            Repeat(",\"a", 90_000),
            "a" + new string(' ', 270_000) + "x",
            "[a]" + new string(' ', 270_000) + "x",
            Repeat("client(" + new string(' ', 100), 2_500),
            "using a" + new string(' ', 270_000) + "x",
            Repeat("\"mcpServers\"" + new string(' ', 50), 4_000),
            new string(' ', 270_000) + "mcpServers",
        };
        var scanner = new AiInventoryPatterns.Scanner();
        foreach (var line in lines)
        {
            foreach (var text in new[] { line, line[..AiInventoryPatterns.MaxModelLineLength] })
            {
                foreach (var kind in Enum.GetValues<SourceKind>())
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    scanner.Scan(text, kind, readModels: true);
                    Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{kind} took {watch.Elapsed}");
                }
                foreach (var place in new[] { PyProjectPlace.DependencyList, PyProjectPlace.DependencyKey })
                    scanner.Scan(text, SourceKind.PyProject, readModels: true, place);
                scanner.PyProjectPlaces([new ScanLine(1, text), new ScanLine(2, text)], wholeFile: true);
            }
        }
        Assert.Equal(0, scanner.Timeouts);
    }

    // On a line longer than MaxModelLineLength, such as a minified bundle or a project file on one line, an SDK import or a package past the start of
    // the line is still found, while a near miss is still not; a line that is long only because of spaces at its end is read as before. Each pattern
    // is tried at no more than MaxTriesPerLongLine places, so a match after that many earlier places where one could start is not found.
    [Theory]
    [InlineData("dist/app.min.js", "var a=1;", "require(\"openai\")", "OpenAI")]
    [InlineData("dist/app.min.js", "var a=1;", "import{x}from\"@anthropic-ai/sdk\";", "Anthropic")]
    [InlineData("dist/app.min.js", "var a=1;", "xrequire(\"openai\")", null)]
    [InlineData("src/App.csproj", "<None Include=\"a.txt\" />", "<PackageReference Include=\"Azure.AI.OpenAI\" Version=\"2.1.0\" />", "Azure OpenAI")]
    [InlineData("src/App.csproj", "<None Include=\"a.txt\" />", "<PackageReference Include=\"Acme.OpenAI\" />", null)]
    [InlineData("tools/client.py", "x = 1;", "c = boto3.client(\"bedrock-runtime\")", "AWS Bedrock")]
    [InlineData("config.json", "{\"a\": 1, ", "\"mcpServers\": {", "MCP server configuration")]
    public void LongLines_StillFindSdkImportsAndPackages_PastTheStart(string path, string filler, string use, string? expected)
    {
        var line = string.Concat(Enumerable.Repeat(filler, AiInventoryPatterns.MaxModelLineLength / filler.Length + 1)) + use;
        var findings = Run(NewFile(path, line));
        if (expected is null)
            Assert.Empty(findings);
        else
            Assert.Contains(expected, Assert.Single(findings).Message);
    }

    // A requirement followed by spaces up to the end of the line ends there, and a table header followed by spaces is still a header, so the string
    // after [tool.ruff] is not read as a package; cut at MaxModelLineLength instead, neither line would read as it does when short.
    [Fact]
    public void LongLines_AreReadAsBefore_WhenLongOnlyBecauseOfSpacesAtTheEnd()
    {
        var findings = Run(NewFile("requirements.txt", "openai" + new string(' ', 10_000))
            + NewFile("pyproject.toml", "[tool.ruff]" + new string(' ', 10_000), "\"anthropic>=0.40\","));
        Assert.Contains("AI provider SDK or package: OpenAI", Assert.Single(findings).Message);
    }

    // Model names are read on a line that is long only because of white space at its end, as LinePattern reads SDK imports and packages on it, and
    // such a line is not counted as long; a line that is still too long once that white space is dropped is counted and not read for model names.
    [Fact]
    public void LongLines_ReadModelNames_WhenLongOnlyBecauseOfSpacesAtTheEnd()
    {
        var limits = new AnalysisLimits();
        var findings = new AiInventorySkill().Evaluate(Context(
            NewFile("src/spaces.py", "MODEL = \"gpt-4o\"" + new string(' ', 10_000))
            + NewFile("src/long.py", "MODEL = \"gpt-4o\"" + new string(';', AiInventoryPatterns.MaxModelLineLength) + new string(' ', 10_000)),
            limits: limits));
        Assert.Contains("model names: gpt-4o", Assert.Single(findings).Message);
        Assert.Equal("src/spaces.py", findings[0].File);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(1, limit.Count);
        Assert.StartsWith("1 line(s) in src/long.py are longer than 4,096 characters", limit.Detail);
    }

    // ReadWhole measures the white space at the end of a long line before it copies anything: a line still too long once that white space is left
    // out is handed back as it is, with the length of its text, and only a line that becomes short is copied without the white space.
    [Fact]
    public void ReadWhole_DoesNotCopyALine_ThatIsStillTooLongOnceTheWhiteSpaceAtItsEndIsLeftOut()
    {
        var max = AiInventoryPatterns.MaxModelLineLength;
        var tooLong = new string(';', max + 1) + new string(' ', 10_000);
        Assert.False(AiInventoryPatterns.ReadWhole(tooLong, out var line, out var length));
        Assert.Same(tooLong, line);
        Assert.Equal(max + 1, length);

        var shortOnce = new string(';', max) + " \t" + new string(' ', 10_000);
        Assert.True(AiInventoryPatterns.ReadWhole(shortOnce, out line, out length));
        Assert.Equal(new string(';', max), line);
        Assert.Equal(max, length);

        var spaces = new string(' ', max + 1);
        Assert.True(AiInventoryPatterns.ReadWhole(spaces, out line, out length));
        Assert.Equal("", line);
        Assert.Equal(0, length);

        Assert.True(AiInventoryPatterns.ReadWhole("import openai  ", out line, out length));
        Assert.Equal("import openai  ", line);
        Assert.Equal(15, length);
    }

    // A long line gives the same results with or without white space at its end. In the cases that stop straight after the closing quote, the
    // match ends exactly where the text of the line ends, so a try that reads up to there must not count it as cut by the white space after it.
    [Theory]
    [InlineData("src/app.js", "require(\"openai\")", "OpenAI")]
    [InlineData("src/app.js", "import(\"@anthropic-ai/sdk\")", "Anthropic")]
    [InlineData("src/Acme.Orders.csproj", "<PackageReference Include=\"OpenAI\" />", "OpenAI")]
    [InlineData("src/Acme.Orders.csproj", "<PackageReference Include=\"Acme.Orders\" />", null)]
    [InlineData("src/Acme.Orders.csproj", "<PackageReference Include=\"OpenAI\"", "OpenAI")]
    [InlineData("src/app.js", "require(\"openai\"", "OpenAI")]
    public void LongLines_GiveTheSameResults_WithOrWithoutWhiteSpaceAtTheEnd(string file, string tail, string? provider)
    {
        var kind = AiInventoryPatterns.KindOf(file);
        var line = new string(';', 2 * AiInventoryPatterns.MaxModelLineLength) + tail;
        var scanner = new AiInventoryPatterns.Scanner();
        var plain = scanner.Scan(line, kind, readModels: true);
        var padded = scanner.Scan(line + " \t" + new string(' ', 10_000), kind, readModels: true);
        Assert.Equal(plain.Providers, padded.Providers);
        Assert.Equal(plain.Models, padded.Models);
        Assert.Equal(plain.McpKey, padded.McpKey);
        if (provider is null)
            Assert.Empty(padded.Providers);
        else
            Assert.Contains(provider, padded.Providers);
        Assert.Equal(0, scanner.Timeouts);
    }

    // A try reads at most MaxModelLineLength characters, and a match that reaches the cut is dropped: here the cut falls straight after the longest
    // name a requirement may have (101 characters), where the end of the line ($) would match, but the line goes on with more letters, so the whole
    // line names no package and neither does the cut.
    [Fact]
    public void LongLines_DropAMatchThatReachesTheCut()
    {
        var line = new string(' ', 3_995) + "langchain-" + new string('a', 91) + new string('b', 100);
        Assert.Equal(AiInventoryPatterns.MaxModelLineLength, 3_995 + 10 + 91);
        var scanner = new AiInventoryPatterns.Scanner();
        Assert.Empty(scanner.Scan(line, SourceKind.PipRequirements, readModels: false).Providers);
        Assert.Equal(0, scanner.Timeouts);
    }

    [Fact]
    public void LongLines_TryEachPattern_AtABoundedNumberOfPlaces()
    {
        var scanner = new AiInventoryPatterns.Scanner();
        string Line(int places) =>
            string.Concat(Enumerable.Repeat("import(x);" + new string(' ', 300), places)) + "import(\"openai\")";
        Assert.Contains("OpenAI", scanner.Scan(Line(AiInventoryPatterns.MaxTriesPerLongLine - 1), SourceKind.JavaScript, readModels: false).Providers);
        Assert.Empty(scanner.Scan(Line(AiInventoryPatterns.MaxTriesPerLongLine), SourceKind.JavaScript, readModels: false).Providers);
        Assert.Equal(0, scanner.Timeouts);
    }

    // The mcpServers key is two patterns, a quoted key anywhere on a line and a bare key or [mcp_servers. table at its start; both still count, and a
    // bare key after other text does not.
    [Theory]
    [InlineData("  \"mcpServers\": {", true)]
    [InlineData("{\"a\": 1, 'mcpServers' : {", true)]
    [InlineData("mcpServers:", true)]
    [InlineData("   mcpServers :", true)]
    [InlineData("[mcp_servers.files]", true)]
    [InlineData("  [mcp_servers]", true)]
    [InlineData("x: mcpServers:", false)]
    [InlineData("a = [mcp_servers.files]", false)]
    [InlineData("mcpServersList: 1", false)]
    public void McpKey_IsFound_AsAQuotedKeyAnywhere_OrABareKeyAtTheStart(string line, bool counts)
    {
        var hits = new AiInventoryPatterns.Scanner().Scan(line, SourceKind.Other, readModels: true);
        Assert.Equal(counts, hits.McpKey);
    }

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

    // A quoted name with a backslash: the added-line reader and the created-file reader key it the same way, so the file gives one finding, and
    // ".cursor\mcp.json" is a file in the repository root, not mcp.json in the .cursor folder.
    [Fact]
    public void AQuotedBackslashName_GivesOneFinding_UnderItsRealName()
    {
        var diff = "diff --git \"a/.cursor\\\\mcp.json\" \"b/.cursor\\\\mcp.json\"\nnew file mode 100644\n--- /dev/null\n+++ \"b/.cursor\\\\mcp.json\"\n"
            + "@@ -0,0 +1,3 @@\n+{\n+  \"mcpServers\": {}\n+}\n";

        Assert.Equal(new[] { ".cursor\\mcp.json" }, AiInventorySkill.CreatedFiles(diff));
        var f = Assert.Single(Run(diff));
        Assert.Equal(".cursor\\mcp.json", f.File);
        Assert.DoesNotContain("The file name matches.", f.Message);
    }
}
