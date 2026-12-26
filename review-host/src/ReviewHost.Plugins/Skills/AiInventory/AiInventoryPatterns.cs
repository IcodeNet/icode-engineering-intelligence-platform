// The built-in pattern pack of the AI use inventory: AI provider SDK imports and package names, model names, and MCP server configuration.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReviewHost.Skills.AiInventory;

/// <summary>How the lines of a file are read for SDK imports and package names, chosen by its path.</summary>
internal enum SourceKind
{
    /// <summary>No SDK import or package shape is read; model names and MCP keys still are, unless the file is documentation or a lockfile.</summary>
    Other,
    /// <summary>C# (<c>.cs</c>): <c>using</c> directives.</summary>
    CSharp,
    /// <summary>JavaScript and TypeScript: <c>import ... from</c>, <c>import(...)</c>, <c>require(...)</c> and <c>export ... from</c>.</summary>
    JavaScript,
    /// <summary>Python (<c>.py</c>, <c>.pyi</c>): <c>import</c> and <c>from ... import</c> statements, and an AWS Bedrock client by its service name.</summary>
    Python,
    /// <summary><c>package.json</c>: dependency keys.</summary>
    NpmManifest,
    /// <summary>pip <c>requirements*.txt</c>: one requirement per line.</summary>
    PipRequirements,
    /// <summary><c>pyproject.toml</c>: dependency strings and Poetry dependency keys.</summary>
    PyProject,
    /// <summary>.NET project files (<c>.csproj</c>, <c>.fsproj</c>, <c>.vbproj</c>, <c>.props</c>, <c>packages.config</c>): package references.</summary>
    DotNetProject,
}

/// <summary>What one added line shows: the providers whose SDK or package it names, the model names on it, and whether it configures an MCP server.</summary>
internal sealed record LineHits(IReadOnlyList<string> Providers, IReadOnlyList<string> Models, bool McpKey)
{
    public static LineHits None { get; } = new(Array.Empty<string>(), Array.Empty<string>(), false);
    public bool Any => Providers.Count > 0 || Models.Count > 0 || McpKey;
}

/// <summary>
/// The pattern pack. Every regular expression is culture-invariant, has only bounded repeats and runs with <see cref="MatchTimeout"/>; a line on which a
/// pattern runs past it is skipped for that pattern and counted in <see cref="Scanner.Timeouts"/>. SDKs are found by the shape of an import or a package
/// name, never by a word in prose, so "we asked Claude" on a line is not AI use; a model is found only by the shape of its id (for example
/// <c>claude-3-5-sonnet-20241022</c>, not <c>claude</c>).
/// </summary>
internal static class AiInventoryPatterns
{
    /// <summary>The longest time one pattern may run on one line.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest model name kept; a longer match is cut, so a message stays short.</summary>
    public const int MaxModelNameLength = 80;

    private const RegexOptions Options = RegexOptions.CultureInvariant;

    // C#: `using X;`, `global using X;`, `using static X;` and `using Alias = X;`. A line comment does not start with `using`, so it is not read.
    private static readonly Regex CSharpUsing = new(
        @"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:[A-Za-z_][A-Za-z0-9_]{0,100}\s*=\s*)?(?<m>[A-Za-z_][A-Za-z0-9_.]{0,200})\s*;",
        Options, MatchTimeout);

    // JavaScript and TypeScript: a module specifier in quotes after `from`, `import`, `import(` or `require(`.
    private static readonly Regex JsModule = new(
        @"(?:\bfrom|\bimport|\brequire)\s*\(?\s*(?<q>[""'`])(?<m>[@A-Za-z0-9._\-/]{1,214})\k<q>",
        Options, MatchTimeout);

    // Python: `from X import a, b` (not a relative import) and `import X, Y as Z`.
    private static readonly Regex PyFrom = new(
        @"^\s*from\s+(?<m>[A-Za-z_][A-Za-z0-9_.]{0,200})\s+import\s+(?<names>[A-Za-z0-9_., ()*]{1,500})",
        Options, MatchTimeout);
    private static readonly Regex PyImport = new(
        @"^\s*import\s+(?<names>[A-Za-z_][A-Za-z0-9_., ]{0,500})",
        Options, MatchTimeout);

    // Python: an AWS SDK client for a Bedrock service, for example boto3.client("bedrock-runtime").
    private static readonly Regex PyBedrockClient = new(
        @"\bclient\(\s*(?:service_name\s*=\s*)?[""']bedrock(?:-runtime|-agent-runtime|-agent)?[""']",
        Options, MatchTimeout);

    // package.json: a dependency key, `"name": "version"`. Other keys ("name", "version") name no provider, so they are dropped by the table.
    private static readonly Regex NpmDependency = new(
        @"^\s*""(?<m>(?:@[a-z0-9][a-z0-9._\-]{0,100}/)?[a-z0-9][a-z0-9._\-]{0,213})""\s*:\s*""",
        Options, MatchTimeout);

    // requirements*.txt: a requirement at the start of a line (not an option, a comment or a URL).
    private static readonly Regex PipRequirement = new(
        @"^\s*(?<m>[A-Za-z0-9][A-Za-z0-9._\-]{0,100})\s*(?:\[[^\]]{0,200}\])?\s*(?:[=<>!~;@#]|$)",
        Options, MatchTimeout);

    // pyproject.toml: a dependency string ("openai>=1.0") or a Poetry key (openai = "^1.0").
    private static readonly Regex PyProjectString = new(
        @"^\s*[""'](?<m>[A-Za-z0-9][A-Za-z0-9._\-]{0,100})\s*(?:\[[^\]]{0,200}\])?\s*(?:[=<>!~;@]|[""'])",
        Options, MatchTimeout);
    private static readonly Regex PyProjectKey = new(
        @"^\s*[""']?(?<m>[A-Za-z0-9][A-Za-z0-9._\-]{0,100})[""']?\s*=\s*[{""']",
        Options, MatchTimeout);

    // .NET: <PackageReference Include="X" />, <PackageVersion Include="X" />, <package id="X" /> (packages.config).
    private static readonly Regex DotNetPackage = new(
        @"<(?:PackageReference|PackageVersion|package)\b[^>]{0,500}?\b(?:Include|Update|id)\s*=\s*""(?<m>[A-Za-z0-9_.\-]{1,200})""",
        Options | RegexOptions.IgnoreCase, MatchTimeout);

    // Model ids, in the lower-case shape the providers' APIs take (Llama also with a capital, as Hugging Face names it). Each needs a version, size or
    // family word after the name, so the bare word (claude, gemini, llama, mistral) is never a match. A provider prefix such as `anthropic.` or
    // `meta-llama/` may come before the id.
    private static readonly Regex ModelName = new(
        @"(?<![A-Za-z0-9_\-])(?<model>"
        + @"gpt-(?:3\.5|4(?:\.\d)?o?|5(?:\.\d)?|oss)(?:-[a-z0-9]{1,20}){0,5}"
        + @"|o[134]-(?:mini|preview|pro)(?:-[a-z0-9]{1,20}){0,3}"
        + @"|claude-(?:(?:\d(?:[.-]\d)?-)?(?:opus|sonnet|haiku|instant)(?:-\d{1,2}(?:[.-]\d{1,2})?)?|\d(?:\.\d)?)(?:-\d{8}|-latest)?(?:-v\d{1,2}(?::\d{1,2})?)?"
        + @"|gemini-(?:\d(?:\.\d)?|pro|ultra|nano|flash|exp)(?:-[a-z0-9.]{1,20}){0,5}"
        + @"|[Ll]lama-?\d(?:\.\d)?(?:[-:][A-Za-z0-9.]{1,20}){0,5}"
        + @"|(?:mistral|mixtral|codestral|ministral|pixtral)-(?:tiny|small|medium|large|embed|nemo|saba|latest|\d{1,3}x\d{1,3}b|\d{1,3}b)(?:-[a-z0-9.]{1,20}){0,4}"
        + @"|command-r(?:-plus)?(?:-\d{2}-\d{4})?"
        + @"|text-embedding-(?:3-small|3-large|ada-002)"
        + @")(?![A-Za-z0-9_])",
        Options, MatchTimeout);

    // An MCP server configuration inside a file: the `mcpServers` key (JSON or YAML) or a `[mcp_servers.x]` TOML table.
    private static readonly Regex McpKeyPattern = new(
        @"(?:[""']mcpServers[""']\s*:|^\s*mcpServers\s*:|^\s*\[mcp_servers[.\]])",
        Options, MatchTimeout);

    /// <summary>
    /// File names that are MCP server configuration files wherever they are: Claude Code's <c>.mcp.json</c>, Cursor's <c>.cursor/mcp.json</c>, VS Code's
    /// <c>.vscode/mcp.json</c> (both <c>mcp.json</c>), Claude Desktop's <c>claude_desktop_config.json</c> and Windsurf's <c>mcp_config.json</c>. Letter case is ignored.
    /// </summary>
    public static IReadOnlySet<string> McpConfigFileNames { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mcp.json", "mcp.json", "claude_desktop_config.json", "mcp_config.json",
    };

    // The table of SDKs and packages. Exact names, and a few prefixes (a name ending in / or - or _ or .) for families of packages.
    private static readonly (string Name, string Provider)[] NpmTable =
    [
        ("openai", "OpenAI"), ("@ai-sdk/openai", "OpenAI"),
        ("@anthropic-ai/", "Anthropic"), ("@ai-sdk/anthropic", "Anthropic"),
        ("@google/genai", "Google GenAI"), ("@google/generative-ai", "Google GenAI"), ("@ai-sdk/google", "Google GenAI"),
        ("@google-cloud/vertexai", "Google Vertex AI"), ("@google-cloud/aiplatform", "Google Vertex AI"), ("@ai-sdk/google-vertex", "Google Vertex AI"),
        ("@azure/openai", "Azure OpenAI"), ("@ai-sdk/azure", "Azure OpenAI"), ("@azure-rest/ai-inference", "Azure AI Inference"),
        ("@aws-sdk/client-bedrock", "AWS Bedrock"), ("@aws-sdk/client-bedrock-runtime", "AWS Bedrock"), ("@aws-sdk/client-bedrock-agent-runtime", "AWS Bedrock"),
        ("@ai-sdk/amazon-bedrock", "AWS Bedrock"),
        ("@mistralai/", "Mistral"), ("@ai-sdk/mistral", "Mistral"),
        ("cohere-ai", "Cohere"), ("@ai-sdk/cohere", "Cohere"),
        ("@huggingface/", "Hugging Face"),
        ("ollama", "Ollama"), ("ollama-ai-provider", "Ollama"),
        ("langchain", "LangChain"), ("@langchain/", "LangChain"),
        ("llamaindex", "LlamaIndex"), ("@llamaindex/", "LlamaIndex"),
        ("@modelcontextprotocol/sdk", "MCP SDK"),
    ];

    // pip names, compared after PEP 503 normalising (lower case, runs of - _ . as one -).
    private static readonly (string Name, string Provider)[] PipTable =
    [
        ("openai", "OpenAI"), ("anthropic", "Anthropic"),
        ("google-genai", "Google GenAI"), ("google-generativeai", "Google GenAI"),
        ("google-cloud-aiplatform", "Google Vertex AI"), ("vertexai", "Google Vertex AI"),
        ("azure-ai-inference", "Azure AI Inference"),
        ("mistralai", "Mistral"), ("cohere", "Cohere"),
        ("huggingface-hub", "Hugging Face"), ("transformers", "Hugging Face"),
        ("ollama", "Ollama"),
        ("langchain", "LangChain"), ("langchain-", "LangChain"),
        ("llama-index", "LlamaIndex"), ("llama-index-", "LlamaIndex"),
        ("semantic-kernel", "Semantic Kernel"),
        ("mcp", "MCP SDK"),
    ];

    // Python modules: the module or a dotted parent of it (google.genai matches google.genai.types); a name ending in _ is a prefix of the top-level module.
    private static readonly (string Name, string Provider)[] PyModuleTable =
    [
        ("openai", "OpenAI"), ("anthropic", "Anthropic"),
        ("google.genai", "Google GenAI"), ("google.generativeai", "Google GenAI"),
        ("vertexai", "Google Vertex AI"), ("google.cloud.aiplatform", "Google Vertex AI"),
        ("azure.ai.inference", "Azure AI Inference"),
        ("mistralai", "Mistral"), ("cohere", "Cohere"),
        ("huggingface_hub", "Hugging Face"), ("transformers", "Hugging Face"),
        ("ollama", "Ollama"),
        ("langchain", "LangChain"), ("langchain_", "LangChain"),
        ("llama_index", "LlamaIndex"),
        ("semantic_kernel", "Semantic Kernel"),
        ("mcp", "MCP SDK"),
    ];

    // .NET namespaces and NuGet package ids: the name or a dotted parent of it (OpenAI matches OpenAI.Chat).
    private static readonly (string Name, string Provider)[] DotNetTable =
    [
        ("OpenAI", "OpenAI"), ("Anthropic", "Anthropic"),
        ("Azure.AI.OpenAI", "Azure OpenAI"), ("Azure.AI.Inference", "Azure AI Inference"),
        ("Google.GenAI", "Google GenAI"), ("Google.Cloud.AIPlatform", "Google Vertex AI"),
        ("Amazon.BedrockRuntime", "AWS Bedrock"), ("Amazon.Bedrock", "AWS Bedrock"), ("Amazon.BedrockAgentRuntime", "AWS Bedrock"),
        ("AWSSDK.BedrockRuntime", "AWS Bedrock"), ("AWSSDK.Bedrock", "AWS Bedrock"), ("AWSSDK.BedrockAgentRuntime", "AWS Bedrock"),
        ("Mistral.SDK", "Mistral"), ("Cohere", "Cohere"),
        ("HuggingFace", "Hugging Face"), ("OllamaSharp", "Ollama"),
        ("LangChain", "LangChain"), ("LlamaIndex", "LlamaIndex"),
        ("Microsoft.SemanticKernel", "Semantic Kernel"),
        ("ModelContextProtocol", "MCP SDK"),
    ];

    private static readonly HashSet<string> JsExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".mts", ".cts", ".vue", ".svelte",
    };

    private static readonly HashSet<string> DotNetProjectExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".fsproj", ".vbproj", ".props",
    };

    // Prose files: model names in them are discussion, not use, so only SDK and MCP shapes count (none of which prose has).
    private static readonly HashSet<string> DocumentationExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".mdx", ".rst", ".adoc", ".txt",
    };

    // Lockfiles list every package with its integrity hash; a model-shaped package name there is not new AI use, and the manifest shows the dependency.
    private static readonly HashSet<string> LockfileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml", "bun.lock", "packages.lock.json", "poetry.lock", "uv.lock", "Pipfile.lock",
        "Cargo.lock", "go.sum", "composer.lock", "Gemfile.lock",
    };

    /// <summary>How the file at <paramref name="path"/> is read for SDK imports and package names.</summary>
    public static SourceKind KindOf(string path)
    {
        var name = FileName(path);
        var ext = Path.GetExtension(name);
        if (string.Equals(name, "package.json", StringComparison.OrdinalIgnoreCase))
            return SourceKind.NpmManifest;
        if (string.Equals(name, "pyproject.toml", StringComparison.OrdinalIgnoreCase))
            return SourceKind.PyProject;
        if (string.Equals(name, "packages.config", StringComparison.OrdinalIgnoreCase) || DotNetProjectExtensions.Contains(ext))
            return SourceKind.DotNetProject;
        if (name.StartsWith("requirements", StringComparison.OrdinalIgnoreCase) && string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase))
            return SourceKind.PipRequirements;
        if (string.Equals(ext, ".cs", StringComparison.OrdinalIgnoreCase))
            return SourceKind.CSharp;
        if (string.Equals(ext, ".py", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".pyi", StringComparison.OrdinalIgnoreCase))
            return SourceKind.Python;
        return JsExtensions.Contains(ext) ? SourceKind.JavaScript : SourceKind.Other;
    }

    /// <summary>True for a file whose lines are read for model names and MCP keys: not documentation (requirements files excepted) and not a lockfile.</summary>
    public static bool ReadsModelNames(string path)
    {
        var name = FileName(path);
        if (LockfileNames.Contains(name))
            return false;
        return KindOf(path) == SourceKind.PipRequirements || !DocumentationExtensions.Contains(Path.GetExtension(name));
    }

    /// <summary>True when the file name of <paramref name="path"/> is an MCP server configuration file (<see cref="McpConfigFileNames"/>).</summary>
    public static bool IsMcpConfigFile(string path) => McpConfigFileNames.Contains(FileName(path));

    private static string FileName(string path)
    {
        var slash = path.LastIndexOfAny(['/', '\\']);
        return slash < 0 ? path : path[(slash + 1)..];
    }

    /// <summary>Reads lines with the pack and counts the lines on which a pattern ran past its time limit. One scan owns one scanner, so the count needs no lock.</summary>
    internal sealed class Scanner
    {
        /// <summary>Lines on which a pattern ran past <see cref="MatchTimeout"/> and was skipped for that line.</summary>
        public int Timeouts { get; private set; }

        /// <summary>What <paramref name="text"/>, an added line of a file of kind <paramref name="kind"/>, shows.</summary>
        public LineHits Scan(string text, SourceKind kind, bool readModels)
        {
            var providers = Providers(text, kind);
            var models = readModels ? Models(text) : [];
            var mcp = readModels && Safe(() => McpKeyPattern.IsMatch(text), false);
            return providers.Count == 0 && models.Count == 0 && !mcp ? LineHits.None : new LineHits(providers, models, mcp);
        }

        private List<string> Providers(string text, SourceKind kind)
        {
            var found = new List<string>();
            switch (kind)
            {
                case SourceKind.CSharp:
                    if (First(CSharpUsing, text) is { } ns)
                        AddDotNet(ns, found);
                    break;
                case SourceKind.JavaScript:
                    if (IsJsComment(text))
                        break;
                    foreach (var module in Matches(JsModule, text))
                    {
                        AddFrom(NpmTable, NpmPackageOf(module), StringComparison.Ordinal, found);
                        if (NpmPackageOf(module) == "openai" && text.Contains("AzureOpenAI", StringComparison.Ordinal))
                            AddOnce("Azure OpenAI", found);
                    }
                    break;
                case SourceKind.Python:
                    var modules = PythonModules(text);
                    foreach (var module in modules)
                        AddPython(module, found);
                    if (modules.Contains("openai") && text.Contains("AzureOpenAI", StringComparison.Ordinal))
                        AddOnce("Azure OpenAI", found);
                    if (Safe(() => PyBedrockClient.IsMatch(text), false))
                        AddOnce("AWS Bedrock", found);
                    break;
                case SourceKind.NpmManifest:
                    if (First(NpmDependency, text) is { } npm)
                        AddFrom(NpmTable, npm, StringComparison.Ordinal, found);
                    break;
                case SourceKind.PipRequirements:
                    if (First(PipRequirement, text) is { } pip)
                        AddFrom(PipTable, PipName(pip), StringComparison.Ordinal, found);
                    break;
                case SourceKind.PyProject:
                    if ((First(PyProjectString, text) ?? First(PyProjectKey, text)) is { } py)
                        AddFrom(PipTable, PipName(py), StringComparison.Ordinal, found);
                    break;
                case SourceKind.DotNetProject:
                    if (First(DotNetPackage, text) is { } package)
                        AddDotNet(package, found);
                    break;
            }
            return found;
        }

        private List<string> Models(string text)
        {
            var found = new List<string>();
            foreach (var model in Matches(ModelName, text, "model"))
            {
                var name = model.TrimEnd('.');
                if (name.Length > MaxModelNameLength)
                    name = name[..MaxModelNameLength];
                if (!found.Contains(name, StringComparer.Ordinal))
                    found.Add(name);
            }
            return found;
        }

        // The modules a Python import line names: `from X import a, b` gives X, X.a and X.b (so `from google import genai` is google.genai); `import X, Y as Z` gives X and Y.
        private List<string> PythonModules(string text)
        {
            var modules = new List<string>();
            if (text.TrimStart().StartsWith('#'))
                return modules;
            var from = Safe(() => PyFrom.Match(text), System.Text.RegularExpressions.Match.Empty);
            if (from.Success)
            {
                var root = from.Groups["m"].Value;
                modules.Add(root);
                modules.AddRange(ImportedNames(from.Groups["names"].Value).Select(n => root + "." + n));
                return modules;
            }
            var import = Safe(() => PyImport.Match(text), System.Text.RegularExpressions.Match.Empty);
            if (import.Success)
                modules.AddRange(ImportedNames(import.Groups["names"].Value));
            return modules;
        }

        private static IEnumerable<string> ImportedNames(string names) =>
            names.Replace("(", " ").Replace(")", " ").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Take(50)
                .Select(n => n.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "")
                .Where(n => n.Length > 0 && n != "*");

        private static void AddPython(string module, List<string> found)
        {
            var top = module.Split('.')[0];
            foreach (var (name, provider) in PyModuleTable)
            {
                var hit = name.EndsWith('_')
                    ? top.StartsWith(name, StringComparison.Ordinal)
                    : module == name || module.StartsWith(name + ".", StringComparison.Ordinal);
                if (hit)
                    AddOnce(provider, found);
            }
        }

        private static void AddDotNet(string name, List<string> found)
        {
            foreach (var (entry, provider) in DotNetTable)
            {
                if (string.Equals(name, entry, StringComparison.OrdinalIgnoreCase) || name.StartsWith(entry + ".", StringComparison.OrdinalIgnoreCase))
                    AddOnce(provider, found);
            }
        }

        // An exact name, or a prefix entry (ending in / or -) that the name starts with.
        private static void AddFrom((string Name, string Provider)[] table, string name, StringComparison comparison, List<string> found)
        {
            foreach (var (entry, provider) in table)
            {
                var prefix = entry.EndsWith('/') || entry.EndsWith('-');
                if (prefix ? name.StartsWith(entry, comparison) && name.Length > entry.Length : string.Equals(name, entry, comparison))
                    AddOnce(provider, found);
            }
        }

        private static void AddOnce(string provider, List<string> found)
        {
            if (!found.Contains(provider, StringComparer.Ordinal))
                found.Add(provider);
        }

        // `@scope/name/sub` is the package @scope/name; `name/sub` is name.
        private static string NpmPackageOf(string module)
        {
            var parts = module.Split('/');
            return module.StartsWith('@') && parts.Length >= 2 ? parts[0] + "/" + parts[1] : parts[0];
        }

        // PEP 503: lower case, and each run of -, _ and . is one -.
        private static string PipName(string name) => Regex.Replace(name.ToLowerInvariant(), "[-_.]+", "-", Options, MatchTimeout);

        private static bool IsJsComment(string text)
        {
            var trimmed = text.TrimStart();
            return trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("/*", StringComparison.Ordinal) || trimmed.StartsWith('*');
        }

        private string? First(Regex regex, string text)
        {
            var match = Safe(() => regex.Match(text), System.Text.RegularExpressions.Match.Empty);
            return match.Success ? match.Groups["m"].Value : null;
        }

        // At most 20 matches per line, so a very long line cannot make one finding's work unbounded.
        private List<string> Matches(Regex regex, string text, string group = "m") =>
            Safe(() => regex.Matches(text).Take(20).Select(m => m.Groups[group].Value).ToList(), new List<string>());

        private T Safe<T>(Func<T> run, T fallback)
        {
            try
            {
                return run();
            }
            catch (RegexMatchTimeoutException)
            {
                Timeouts++;
                return fallback;
            }
        }
    }
}
