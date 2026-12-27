// The built-in pattern pack of the AI use inventory: AI provider SDK imports and package names, model names, and MCP server configuration.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ReviewHost.Core;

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
    /// <summary><c>pyproject.toml</c>: the strings of dependency lists and the keys of Poetry dependency tables (see <see cref="PyProjectPlace"/>).</summary>
    PyProject,
    /// <summary>.NET project files (<c>.csproj</c>, <c>.fsproj</c>, <c>.vbproj</c>, <c>.props</c>, <c>packages.config</c>): package references.</summary>
    DotNetProject,
}

/// <summary>Where a line of a <c>pyproject.toml</c> sits, which decides how it is read for package names.</summary>
internal enum PyProjectPlace
{
    /// <summary>The table is not known (the file could not be read and the pull request does not add the table header): every string and key is read.</summary>
    Unknown,
    /// <summary>Not a dependency list or table, for example <c>[tool.ruff]</c> or <c>[build-system]</c>: nothing is read.</summary>
    Other,
    /// <summary>A key of a Poetry dependency table (<c>[tool.poetry.dependencies]</c>, <c>[tool.poetry.group.x.dependencies]</c>): the key is the package.</summary>
    DependencyKey,
    /// <summary>Inside a dependency list (<c>[project] dependencies</c>, <c>[project.optional-dependencies]</c>, <c>[dependency-groups]</c>): every string is a package.</summary>
    DependencyList,
}

/// <summary>What one added line shows: the providers whose SDK or package it names, the model names on it, and whether it configures an MCP server.</summary>
internal sealed record LineHits(IReadOnlyList<string> Providers, IReadOnlyList<string> Models, bool McpKey)
{
    public static LineHits None { get; } = new(Array.Empty<string>(), Array.Empty<string>(), false);
    public bool Any => Providers.Count > 0 || Models.Count > 0 || McpKey;
}

/// <summary>
/// The pattern pack. Every regular expression is culture-invariant, has only bounded repeats and runs with <see cref="MatchTimeout"/>; a line on which a
/// pattern runs past it is skipped for that pattern and counted in <see cref="Scanner.Timeouts"/>. The work on one line is bounded as well: model names
/// are not read on a line longer than <see cref="MaxModelLineLength"/>, and the other patterns are tried at a bounded number of places on it
/// (<see cref="LinePattern"/>). SDKs are found by the shape of an import or a package
/// name, never by a word in prose, so "we asked Claude" on a line is not AI use; a model is found only by the shape of its id (for example
/// <c>claude-3-5-sonnet-20241022</c>, not <c>claude</c>).
/// </summary>
internal static class AiInventoryPatterns
{
    /// <summary>The longest time one pattern may run on one line.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The longest line read for model names. A longer line, such as a minified bundle, is not read for them and is counted in
    /// <see cref="Scanner.LongLines"/>, so the work per line stays small and a model name pattern cannot come near <see cref="MatchTimeout"/>. The
    /// length is checked after the white space at the end of the line is dropped (<see cref="ReadWhole"/>), as it is for <see cref="LinePattern"/>.
    /// </summary>
    public const int MaxModelLineLength = 4096;

    /// <summary>
    /// On a line longer than <see cref="MaxModelLineLength"/>, the most places at which each SDK, package and MCP pattern is tried (see
    /// <see cref="LinePattern"/>), so the work of one pattern on one line stays bounded however long the line is.
    /// </summary>
    public const int MaxTriesPerLongLine = 20;

    /// <summary>The longest model name kept; a longer match is cut, so a message stays short and quotes as little of a line as it can.</summary>
    public const int MaxModelNameLength = 40;

    private const RegexOptions Options = RegexOptions.CultureInvariant;

    // C#: `using X;`, `global using X;`, `using static X;` and `using Alias = X;`. A line comment does not start with `using`, so it is not read.
    private static readonly LinePattern CSharpUsing = new(
        @"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:[A-Za-z_][A-Za-z0-9_]{0,100}\s*=\s*)?(?<m>[A-Za-z_][A-Za-z0-9_.]{0,200})\s*;",
        Options, atLineStart: true);

    // JavaScript and TypeScript: a module specifier in quotes after `from`, `import`, `import(` or `require(`. The spaces before and after the ( are
    // each one atomic group ((?>...), which gives back nothing once matched): nothing after them can be a space, so this matches the same text, and a
    // long run of spaces is read once rather than split two ways at every length.
    private static readonly LinePattern JsModule = new(
        @"(?:\bfrom|\bimport|\brequire)(?>\s*)(?:\((?>\s*))?(?<q>[""'`])(?<m>[@A-Za-z0-9._\-/]{1,214})\k<q>",
        Options, atLineStart: false, "from", "import", "require");

    // Python: `from X import a, b` (not a relative import) and `import X, Y as Z`.
    private static readonly LinePattern PyFrom = new(
        @"^\s*from\s+(?<m>[A-Za-z_][A-Za-z0-9_.]{0,200})\s+import\s+(?<names>[A-Za-z0-9_., ()*]{1,500})",
        Options, atLineStart: true);
    private static readonly LinePattern PyImport = new(
        @"^\s*import\s+(?<names>[A-Za-z_][A-Za-z0-9_., ]{0,500})",
        Options, atLineStart: true);

    // Python: an AWS SDK client for a Bedrock service, for example boto3.client("bedrock-runtime").
    private static readonly LinePattern PyBedrockClient = new(
        @"\bclient\(\s*(?:service_name\s*=\s*)?[""']bedrock(?:-runtime|-agent-runtime|-agent)?[""']",
        Options, atLineStart: false, "client(");

    // package.json: a dependency key, `"name": "version"`. Other keys ("name", "version") name no provider, so they are dropped by the table.
    private static readonly LinePattern NpmDependency = new(
        @"^\s*""(?<m>(?:@[a-z0-9][a-z0-9._\-]{0,100}/)?[a-z0-9][a-z0-9._\-]{0,213})""\s*:\s*""(?<v>[^""]{0,100})",
        Options, atLineStart: true);

    // requirements*.txt: a requirement at the start of a line (not an option, a comment or a URL). The spaces are atomic groups, as in JsModule: a
    // name, the extras ([...]) and the end each start with something that is not a space, so the same text matches.
    private static readonly LinePattern PipRequirement = new(
        @"^(?>\s*)(?<m>[A-Za-z0-9][A-Za-z0-9._\-]{0,100})(?>\s*)(?:\[[^\]]{0,200}\](?>\s*))?(?:[=<>!~;@#]|$)",
        Options, atLineStart: true);

    // A version, as the value of an npm dependency must be for the short name `ai` to count: ^4.0.0, ~1, >=1, 4.x, *, latest, next, workspace:, npm:.
    private static readonly Regex NpmVersion = new(
        @"^(?:[\^~<>=*]|\d|v\d|latest$|next$|beta$|canary$|workspace:|npm:)",
        Options, MatchTimeout);

    // pyproject.toml: a dependency string ("openai>=1.0") at the start of a line, the same after a [ or a , anywhere on a line (a list on one line), or
    // a Poetry key (openai = "^1.0"). A string must start at the start of the line, a [ or a , (spaces aside), so a quoted word in an environment marker
    // ("requests; extra == 'openai'") is not read as a package. The spaces are atomic groups, as in PipRequirement.
    private static readonly LinePattern PyProjectString = new(
        @"^(?>\s*)[""'](?<m>[A-Za-z0-9][A-Za-z0-9._\-]{0,100})(?>\s*)(?:\[[^\]]{0,200}\](?>\s*))?(?:[=<>!~;@]|[""'])",
        Options, atLineStart: true);
    private static readonly LinePattern PyProjectStringAnywhere = new(
        @"(?:^|[\[,])(?>\s*)[""'](?<m>[A-Za-z0-9][A-Za-z0-9._\-]{0,100})(?>\s*)(?:\[[^\]]{0,200}\](?>\s*))?(?:[=<>!~;@]|[""'])",
        Options, atLineStart: true, "[", ",");
    private static readonly LinePattern PyProjectKey = new(
        @"^\s*[""']?(?<m>[A-Za-z0-9][A-Za-z0-9._\-]{0,100})[""']?\s*=\s*[{""']",
        Options, atLineStart: true);

    // pyproject.toml: a table header, [x.y] or [[x.y]], and a key with the first character of its value. Quotes and spaces are dropped from both names.
    // A header may hold a backslash, for an escaped quote inside a quoted name ([tool.hatch.envs."a\"b.c"]).
    private static readonly LinePattern TomlHeader = new(
        @"^\s*\[\[?(?<t>[A-Za-z0-9_.\-""'\\ ]{1,200})\]\]?\s*(?:#.{0,2000})?$",
        Options, atLineStart: true);
    private static readonly LinePattern TomlKey = new(
        @"^\s*(?<k>[A-Za-z0-9_\-""'][A-Za-z0-9_.\-""' ]{0,200}?)\s*=\s*(?<v>\S)",
        Options, atLineStart: true);

    // .NET: <PackageReference Include="X" />, <PackageVersion Include="X" />, <package id="X" /> (packages.config).
    // The pattern ignores letter case by .NET's regex rules, which also match a Kelvin sign (U+212A, a look-alike of K) in place of the k of <package, while on a long line
    // the start text "<package" is found by an ordinal search that ignores case, which does not. So <pac\u212Aage id="X" /> is read on a short line
    // but not past the start of a long one. No build tool writes such an element, so the gap is noted and left: changing the regex would change what
    // short lines give.
    private static readonly LinePattern DotNetPackage = new(
        @"<(?:PackageReference|PackageVersion|package)\b[^>]{0,500}?\b(?:Include|Update|id)\s*=\s*""(?<m>[A-Za-z0-9_.\-]{1,200})""",
        Options | RegexOptions.IgnoreCase, atLineStart: false, "<package");

    // The words a model id may carry after its name and version: sizes, variants and release words. Anything else ends the id, so a model name in a
    // message never carries free text taken from the line (gpt-4o-sksecretsecret12345 is reported as gpt-4o).
    private const string ModelWord =
        "mini|turbo|preview|latest|instruct|chat|vision|pro|flash|lite|sonnet|opus|haiku|nano|large|small|medium|max|plus|long|experimental|exp"
        + "|thinking|reasoner|reasoning|coder|codex|code|fast|audio|realtime|search|transcribe|tts|embedding|embed|image|beta|base|hf|vl|omni"
        + "|multimodal|distill|llama|qwen|moe|versatile|instant";

    // One part after a model id: a size (8b, 70B, 1.5b, 128k, 8x7b, a3b), short version digits or a date part (2024, 08, 0125, 1212), a v-version (v0.2)
    // or a known word. Digit parts have at most four digits; a whole date (20241217) may come once, as DatePart, so a run of digits is not carried along.
    private const string ModelPart =
        @"(?:\d{1,3}(?:\.\d)?[bBkKmM]|\d{1,2}x\d{1,3}[bB]|[aA]\d{1,2}[bB]|\d{1,4}(?:\.\d{1,2})?|[vV]\d{1,2}(?:\.\d{1,2})?|(?i:" + ModelWord + "))";

    // A part that names a size or one of Phi's own variants, not a number or another word: the first part after a bare phi-N must be one, as phi-3-1
    // is a sum and phi-3-max(a, b) or phi-4-long is maths with a function or type name (max and long are model words of other families).
    private const string PhiWord = "mini|small|medium|vision|reasoning|multimodal|instruct|moe|flash";
    private const string ModelWordPart = @"(?:\d{1,3}(?:\.\d)?[bBkKmM]|(?i:" + PhiWord + "))";

    // Up to six parts, after a dash, then at most one whole date with up to three parts after it; and the same after a dash or a colon, for the families
    // Ollama tags as name:tag (llama3.1:8b, qwen2.5:7b).
    private const string DashParts = "(?:-" + ModelPart + "){0,6}(?:-\\d{8}(?:-" + ModelPart + "){0,3})?";
    private const string TagParts = "(?:[-:]" + ModelPart + "){0,6}(?:[-:]\\d{8}(?:[-:]" + ModelPart + "){0,3})?";

    // Model ids, in the lower-case shape the providers' APIs take (some also with a capital, as Hugging Face names them). Each needs a version, size or
    // family word after the name, so the bare word (claude, gemini, llama, mistral, deepseek, grok, qwen, phi) is never a match. A provider prefix such
    // as `anthropic.` or `meta-llama/` may come before the id. Phi needs version 3 or later, and a bare phi-N reads as a sum (w = phi-3), so it needs a
    // minor version (phi-3.5), a size or one of Phi's own variants after it (phi-3-mini, phi-4-reasoning; see PhiWord) or, straight before it, a quote
    // ("phi-4"), the microsoft/ prefix, an Azure /models/ path, a key whose name contains "model" in any letter case (model: phi-4, MODEL=phi-4,
    // chat_model = phi-3) or --model; an Ollama tag (phi4:14b) counts.
    // OpenAI's o-series: o1 and o3 with -mini, -preview, -pro or a whole date, and o4 only as o4-mini, the only o4 id there is (so o4-2025-04-16 does
    // not count). A bare o1, o3 or o4 is a common variable name (o1 = 2), so alone it counts only in two places. It counts straight after a model key
    // or --model, the same ModelKey as a bare phi-N (model: o3, MODEL=o1, --model o4), unless a -, . or : with a letter or digit follows (model: o1-2
    // is a sum), or inside matching quotes ("o3", 'o1'), so "o3 notation" in prose does not count. Unlike a bare phi-N, a quote before the id is not
    // enough: the same quote must close it.
    // What may stand straight before a bare phi-N or o-series id: a key whose name contains "model" in any letter case, then : or =, or --model. The
    // id is matched first and this is checked behind it, and every repeat is bounded (a key name of up to 40 characters each side of "model", up to 20
    // spaces), so a long run of spaces or word characters cannot make the look back run for every position of the line.
    private const string ModelKey = @"(?i:\w{0,40}model\w{0,40})[""']?\s{0,20}[:=]\s{0,20}|--model\s{1,20}";

    private static readonly Regex ModelName = new(
        @"(?<![A-Za-z0-9_\-])(?<model>"
        + @"gpt-(?:3\.5|4(?:\.\d)?o?|5(?:\.\d)?|oss)" + DashParts
        + @"|o[13]-(?:mini|preview|pro|20\d{2}-\d{2}-\d{2})" + DashParts
        + @"|o4-mini" + DashParts
        + @"|o[134](?<=(?:" + ModelKey + @")o[134])(?![-.:]?[A-Za-z0-9_])"
        + @"|o[134](?<=(?<oq>[""'`])o[134])(?=\k<oq>)"
        + @"|claude-(?:(?:\d(?:[.-]\d)?-)?(?:opus|sonnet|haiku|instant)(?:-\d{1,2}(?:[.-]\d{1,2})?)?|\d(?:\.\d)?)(?:-\d{8}|-latest)?(?:-v\d{1,2}(?::\d{1,2})?)?"
        + @"|gemini-(?:\d(?:\.\d)?|pro|ultra|nano|flash|exp)" + DashParts
        + @"|[Ll]lama-?\d(?:\.\d)?" + TagParts
        + @"|(?:mistral|mixtral|codestral|ministral|pixtral)-(?:tiny|small|medium|large|embed|nemo|saba|latest|\d{1,3}x\d{1,3}b|\d{1,3}b)" + DashParts
        + @"|command-r(?:-plus)?(?:-\d{2}-\d{4})?"
        + @"|text-embedding-(?:3-small|3-large|ada-002)"
        + @"|[Dd]eep[Ss]eek-(?i:chat|reasoner|coder|r1|v\d(?:\.\d{1,2})?|vl2?|math|prover|llm)" + TagParts
        + @"|grok-(?:\d(?:\.\d)?|beta|code|vision)" + DashParts
        + @"|[Qq]wen(?:\d(?:\.\d)?|-(?i:max|plus|turbo|long|vl|coder|math|audio|omni))" + TagParts
        + @"|[Pp]hi-[3-9]\.\d" + TagParts
        + @"|[Pp]hi-[3-9][-:]" + ModelWordPart + TagParts
        + @"|[Pp]hi-[3-9](?<=(?:[""'`]|(?i:microsoft)/|/models/|" + ModelKey + @")[Pp]hi-[3-9])" + TagParts
        + @"|[Pp]hi[3-9](?:\.\d)?:" + ModelPart + TagParts
        + @")(?![A-Za-z0-9_])",
        Options, MatchTimeout);

    // An MCP server configuration inside a file: the `mcpServers` key (JSON or YAML) or a `[mcp_servers.x]` TOML table. The quoted key may be anywhere
    // on the line and the other two only at its start, so they are two patterns: each is searched for only where it can match, not at every space.
    private static readonly LinePattern McpQuotedKey = new(
        @"[""']mcpServers[""']\s*:",
        Options, atLineStart: false, "\"mcpServers", "'mcpServers");
    private static readonly LinePattern McpKeyAtStart = new(
        @"^\s*(?:mcpServers\s*:|\[mcp_servers[.\]])",
        Options, atLineStart: true);

    /// <summary>
    /// File names that are MCP server configuration files wherever they are: Claude Code's <c>.mcp.json</c>, Cursor's <c>.cursor/mcp.json</c>, VS Code's
    /// <c>.vscode/mcp.json</c> (both <c>mcp.json</c>), Claude Desktop's <c>claude_desktop_config.json</c> and Windsurf's <c>mcp_config.json</c>.
    /// Letter case is ignored here, so a file named <c>.MCP.JSON</c> is still MCP configuration; where an assistant reads one is matched exactly
    /// (<c>AiInventorySkill.AssistantLocation</c>).
    /// </summary>
    public static IReadOnlySet<string> McpConfigFileNames { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mcp.json", "mcp.json", "claude_desktop_config.json", "mcp_config.json",
    };

    // The LangChain provider packages (pip langchain-<name>, module langchain_<name>), all on PyPI.
    private static readonly (string Suffix, string Provider)[] LangChainIntegrations =
    [
        ("openai", "OpenAI"), ("anthropic", "Anthropic"), ("google-genai", "Google GenAI"), ("google-vertexai", "Google Vertex AI"),
        ("aws", "AWS Bedrock"), ("mistralai", "Mistral"), ("cohere", "Cohere"), ("huggingface", "Hugging Face"), ("ollama", "Ollama"),
        ("groq", "Groq"), ("together", "Together AI"), ("xai", "xAI"), ("deepseek", "DeepSeek"),
    ];

    // The LlamaIndex model packages (pip llama-index-llms-<name>, module llama_index.llms.<name>), all on PyPI.
    private static readonly (string Suffix, string Provider)[] LlamaIndexIntegrations =
    [
        ("openai", "OpenAI"), ("azure-openai", "Azure OpenAI"), ("anthropic", "Anthropic"), ("google-genai", "Google GenAI"),
        ("vertex", "Google Vertex AI"), ("bedrock-converse", "AWS Bedrock"), ("mistralai", "Mistral"), ("cohere", "Cohere"),
        ("huggingface", "Hugging Face"), ("ollama", "Ollama"), ("groq", "Groq"), ("together", "Together AI"), ("deepseek", "DeepSeek"),
    ];

    // The table of SDKs and packages. Exact names, and a few prefixes (a name ending in / or - or _ or .) for families of packages.
    private static readonly (string Name, string Provider)[] NpmTable =
    [
        ("ai", "Vercel AI SDK"), ("@ai-sdk/", "Vercel AI SDK"),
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
        ("groq-sdk", "Groq"), ("@ai-sdk/groq", "Groq"),
        ("together-ai", "Together AI"), ("@ai-sdk/togetherai", "Together AI"),
        ("@ai-sdk/xai", "xAI"), ("@ai-sdk/deepseek", "DeepSeek"),
        ("langchain", "LangChain"), ("@langchain/", "LangChain"),
        ("llamaindex", "LlamaIndex"), ("@llamaindex/", "LlamaIndex"),
        ("@modelcontextprotocol/sdk", "MCP SDK"),
        // Provider integration packages of a framework: the framework comes from its prefix above and the provider from these.
        ("@langchain/openai", "OpenAI"), ("@langchain/anthropic", "Anthropic"), ("@langchain/google-genai", "Google GenAI"),
        ("@langchain/google-vertexai", "Google Vertex AI"), ("@langchain/aws", "AWS Bedrock"), ("@langchain/mistralai", "Mistral"),
        ("@langchain/cohere", "Cohere"), ("@langchain/ollama", "Ollama"), ("@langchain/groq", "Groq"), ("@langchain/xai", "xAI"),
        ("@langchain/deepseek", "DeepSeek"),
        ("@llamaindex/openai", "OpenAI"), ("@llamaindex/anthropic", "Anthropic"), ("@llamaindex/mistral", "Mistral"), ("@llamaindex/ollama", "Ollama"),
        ("@llamaindex/groq", "Groq"), ("@llamaindex/google", "Google GenAI"), ("@llamaindex/deepseek", "DeepSeek"), ("@llamaindex/together", "Together AI"),
    ];

    // pip names, compared after PEP 503 normalising (Python's rule for normalising package names: lower case, runs of - _ . as one -).
    private static readonly (string Name, string Provider)[] PipTable =
    [
        ("openai", "OpenAI"), ("anthropic", "Anthropic"),
        ("google-genai", "Google GenAI"), ("google-generativeai", "Google GenAI"),
        ("google-cloud-aiplatform", "Google Vertex AI"), ("vertexai", "Google Vertex AI"),
        ("azure-ai-inference", "Azure AI Inference"),
        ("mistralai", "Mistral"), ("cohere", "Cohere"),
        ("huggingface-hub", "Hugging Face"), ("transformers", "Hugging Face"),
        ("ollama", "Ollama"),
        // `deepseek` on PyPI is a third party's client, not DeepSeek's own SDK (DeepSeek documents the OpenAI SDK). It still calls DeepSeek, and the
        // inventory answers "which provider is used", so it maps to DeepSeek.
        ("groq", "Groq"), ("together", "Together AI"), ("xai-sdk", "xAI"), ("deepseek", "DeepSeek"),
        ("langchain", "LangChain"), ("langchain-", "LangChain"),
        ("llama-index", "LlamaIndex"), ("llama-index-", "LlamaIndex"),
        ("semantic-kernel", "Semantic Kernel"),
        ("mcp", "MCP SDK"),
        // Provider integration packages of a framework: the framework comes from its prefix above and the provider from these.
        .. LangChainIntegrations.Select(i => ("langchain-" + i.Suffix, i.Provider)),
        .. LlamaIndexIntegrations.Select(i => ("llama-index-llms-" + i.Suffix, i.Provider)),
        ("llama-index-embeddings-openai", "OpenAI"),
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
        ("groq", "Groq"), ("together", "Together AI"), ("xai_sdk", "xAI"), ("deepseek", "DeepSeek"),
        ("langchain", "LangChain"), ("langchain_", "LangChain"),
        ("llama_index", "LlamaIndex"),
        ("semantic_kernel", "Semantic Kernel"),
        ("mcp", "MCP SDK"),
        // Provider integration modules of a framework: the framework comes from its entry above and the provider from these.
        .. LangChainIntegrations.Select(i => ("langchain_" + i.Suffix.Replace('-', '_'), i.Provider)),
        .. LlamaIndexIntegrations.Select(i => ("llama_index.llms." + i.Suffix.Replace('-', '_'), i.Provider)),
        ("llama_index.embeddings.openai", "OpenAI"),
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
        ("Microsoft.Extensions.AI", "Microsoft.Extensions.AI"),
        ("ModelContextProtocol", "MCP SDK"),
        // Provider integration packages of a framework: the framework comes from its entry above and the provider from these.
        ("Microsoft.SemanticKernel.Connectors.OpenAI", "OpenAI"), ("Microsoft.SemanticKernel.Connectors.AzureOpenAI", "Azure OpenAI"),
        ("Microsoft.SemanticKernel.Connectors.Ollama", "Ollama"), ("Microsoft.SemanticKernel.Connectors.Google", "Google GenAI"),
        ("Microsoft.SemanticKernel.Connectors.MistralAI", "Mistral"),
        ("Microsoft.Extensions.AI.OpenAI", "OpenAI"), ("Microsoft.Extensions.AI.Ollama", "Ollama"),
        ("Microsoft.Extensions.AI.AzureAIInference", "Azure AI Inference"),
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

    // Only / separates folders in a path from git; a backslash is part of the name. A name that is not valid UTF-8 is classified in the form it reads
    // as text (GitQuotedPath.DisplayForm): kept as written it ends with a quote, which no file name or extension here matches.
    private static string FileName(string path)
    {
        var shown = GitQuotedPath.DisplayForm(path);
        var slash = shown.LastIndexOf('/');
        return slash < 0 ? shown : shown[(slash + 1)..];
    }

    /// <summary>
    /// An SDK, package or MCP pattern with the places where its match can start: the start of the line, the start texts given, or both. A line of up to
    /// <see cref="MaxModelLineLength"/> characters is matched whole, exactly as by the pattern alone. On a longer line, such as a minified bundle or a
    /// project file on one line, the pattern is tried only at the places where a fast text search (<c>IndexOf</c>) finds a start text, or at the start of
    /// the line, at most <see cref="MaxTriesPerLongLine"/> places, and each try reads at most the next <see cref="MaxModelLineLength"/> characters (and
    /// the one before, so a word boundary is seen). A match that runs to the cut end of what a try reads is dropped, as the text after the cut could
    /// change it; this also drops a genuine match that happens to end exactly at the cut, as the try cannot tell the two apart. So the work of one pattern on one line is bounded however long the line is: on a 270,000-character line of repeated
    /// <c>&lt;PackageReference Include="</c> the pattern alone tries every place and comes near its time limit.
    /// </summary>
    internal sealed class LinePattern
    {
        private readonly Regex _whole;
        private readonly Regex _here;
        private readonly bool _atLineStart;
        private readonly string[] _starts;
        private readonly StringComparison _comparison;

        public LinePattern(string pattern, RegexOptions options, bool atLineStart, params string[] starts)
        {
            _whole = new Regex(pattern, options, MatchTimeout);
            // The same pattern, matched only at the place a try starts from (\G).
            _here = new Regex(@"\G(?:" + pattern + ")", options, MatchTimeout);
            _atLineStart = atLineStart;
            _starts = starts;
            _comparison = options.HasFlag(RegexOptions.IgnoreCase) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        }

        public bool IsMatch(string text) => ReadWhole(text, out var line, out var length) ? _whole.IsMatch(line) : Tries(line, length).Any();

        /// <summary>The first match. On a long line, group indexes count from the start of what the try read, which is the start of the line for a pattern tried only there.</summary>
        public Match Match(string text) =>
            ReadWhole(text, out var line, out var length)
                ? _whole.Match(line)
                : Tries(line, length).FirstOrDefault() ?? System.Text.RegularExpressions.Match.Empty;

        public IEnumerable<Match> Matches(string text) =>
            ReadWhole(text, out var line, out var length) ? _whole.Matches(line) : Tries(line, length);

        // The matches of a long line, one try at each place a match can start, from the start of the line on; a match ends the places it covers.
        // Only the first `length` characters are read: the line without the white space at its end, as ReadWhole measured it.
        private IEnumerable<Match> Tries(string text, int length)
        {
            var next = new int[_starts.Length];
            Array.Fill(next, NotSearched);
            var from = 0;
            for (var tries = 0; tries < MaxTriesPerLongLine; tries++)
            {
                var start = NextStart(text, length, from, next);
                if (start < 0)
                    yield break;
                var match = TryAt(text, length, start);
                if (match is not null)
                    yield return match;
                from = start + Math.Max(1, match?.Length ?? 0);
            }
        }

        private const int NotSearched = -2;

        // The first place at or after `from` where a match can start, or -1. `next` keeps where each start text was last found (-1 for nowhere after),
        // so each text is searched for again only once the place found is passed, and the line is read about once per start text.
        private int NextStart(string text, int length, int from, int[] next)
        {
            if (_atLineStart && from == 0)
                return 0;
            var first = -1;
            for (var i = 0; i < _starts.Length; i++)
            {
                if (next[i] != -1 && next[i] < from)
                    next[i] = from < length ? text.IndexOf(_starts[i], from, length - from, _comparison) : -1;
                if (next[i] >= 0 && (first < 0 || next[i] < first))
                    first = next[i];
            }
            return first;
        }

        // One try: the pattern at `start` only, on at most MaxModelLineLength characters from there and the one character before it. A match that
        // ends at the cut is dropped, a genuine one too, as what follows the cut could change it. `end` is where the line's text ends (white space at its
        // end left out), so the white space is never read and a match that ends where the text ends is not at a cut.
        private Match? TryAt(string text, int end, int start)
        {
            var begin = Math.Max(0, start - 1);
            var length = Math.Min(end - begin, start - begin + MaxModelLineLength);
            var match = _here.Match(text.Substring(begin, length), start - begin);
            var cut = begin + length < end;
            return match.Success && !(cut && match.Index + match.Length == length) ? match : null;
        }
    }

    /// <summary>
    /// True for a line read whole, for model names and by <see cref="LinePattern"/>: one of up to <see cref="MaxModelLineLength"/> characters, or one
    /// that is no longer once the white space at its end is dropped; <paramref name="line"/> is the line to read. A line that is long only because of
    /// spaces at its end is read as a short one is. Dropping them seldom changes what is found, but it can: a pattern that limits the end of a line,
    /// such as <c>TomlHeader</c> with its comment of at most 2,000 characters, matches a header followed by a comment and a long run of spaces once
    /// the spaces are gone, where it would not on the line as written. <paramref name="length"/> is the length of the line without that white space.
    /// The white space is measured before anything is copied, so a line that is still too long once it is dropped is not copied:
    /// <paramref name="line"/> is then <paramref name="text"/> itself, and only its first <paramref name="length"/> characters are read.
    /// </summary>
    internal static bool ReadWhole(string text, out string line, out int length)
    {
        line = text;
        length = text.Length;
        if (length <= MaxModelLineLength)
            return true;
        while (length > 0 && char.IsWhiteSpace(text[length - 1]))
            length--;
        if (length > MaxModelLineLength)
            return false;
        line = text[..length];
        return true;
    }

    /// <summary>Reads lines with the pack and counts the lines on which a pattern ran past its time limit. One scan owns one scanner, so the count needs no lock.</summary>
    internal sealed class Scanner
    {
        /// <summary>Lines on which a pattern ran past <see cref="MatchTimeout"/> and was skipped for that line.</summary>
        public int Timeouts { get; private set; }

        /// <summary>Lines longer than <see cref="MaxModelLineLength"/> that would have been read for model names and were not.</summary>
        public int LongLines { get; private set; }

        private readonly HashSet<string> _longLineFiles = new(StringComparer.Ordinal);

        /// <summary>The first file, in the order scanned, with a line counted in <see cref="LongLines"/>; null when none was named.</summary>
        public string? FirstLongLineFile { get; private set; }

        /// <summary>How many files have a line counted in <see cref="LongLines"/>.</summary>
        public int LongLineFiles => _longLineFiles.Count;

        /// <summary>
        /// What <paramref name="text"/>, an added line of a file of kind <paramref name="kind"/>, shows. <paramref name="place"/> is where the line sits in a
        /// <c>pyproject.toml</c> (<see cref="PyProjectPlaces"/>); other kinds ignore it. <paramref name="file"/> is the file the line is in, named when
        /// the line is too long to read for model names (<see cref="FirstLongLineFile"/>).
        /// </summary>
        public LineHits Scan(string text, SourceKind kind, bool readModels, PyProjectPlace place = PyProjectPlace.Unknown, string? file = null)
        {
            var providers = Providers(text, kind, place);
            var models = readModels ? Models(text, file) : [];
            var mcp = readModels && Safe(() => McpQuotedKey.IsMatch(text) || McpKeyAtStart.IsMatch(text), false);
            return providers.Count == 0 && models.Count == 0 && !mcp ? LineHits.None : new LineHits(providers, models, mcp);
        }

        private List<string> Providers(string text, SourceKind kind, PyProjectPlace place)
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
                    var dependency = Safe(() => NpmDependency.Match(text), System.Text.RegularExpressions.Match.Empty);
                    // The short name `ai` counts only with a version as its value, so a script called "ai" ("ai": "node ai.js") is not the Vercel AI SDK.
                    if (dependency.Success
                        && (dependency.Groups["m"].Value != "ai" || Safe(() => NpmVersion.IsMatch(dependency.Groups["v"].Value.Trim()), false)))
                        AddFrom(NpmTable, dependency.Groups["m"].Value, StringComparison.Ordinal, found);
                    break;
                case SourceKind.PipRequirements:
                    if (First(PipRequirement, text) is { } pip)
                        AddFrom(PipTable, PipName(pip), StringComparison.Ordinal, found);
                    break;
                case SourceKind.PyProject:
                    foreach (var py in PyProjectNames(text, place))
                        AddFrom(PipTable, PipName(py), StringComparison.Ordinal, found);
                    break;
                case SourceKind.DotNetProject:
                    if (First(DotNetPackage, text) is { } package)
                        AddDotNet(package, found);
                    break;
            }
            return found;
        }

        // The package names a pyproject.toml line gives at its place: every string in a dependency list (also a list on one line), the key in a Poetry
        // dependency table, nothing elsewhere; where the table is not known, a string or key at the start of the line and every string of a list on it.
        // A comment line gives none.
        private List<string> PyProjectNames(string text, PyProjectPlace place)
        {
            // A comment line names no package, even when it holds a quoted name ("# 'openai',") or a whole list.
            if (text.TrimStart().StartsWith('#'))
                return [];
            switch (place)
            {
                case PyProjectPlace.DependencyList:
                    return Matches(PyProjectStringAnywhere, text);
                case PyProjectPlace.DependencyKey:
                    return First(PyProjectKey, text) is { } key ? [key] : [];
                case PyProjectPlace.Unknown:
                    var names = new List<string>();
                    if ((First(PyProjectString, text) ?? First(PyProjectKey, text)) is { } first)
                        names.Add(first);
                    if (text.Contains('['))
                        names.AddRange(Matches(PyProjectStringAnywhere, text));
                    return names;
                default:
                    return [];
            }
        }

        /// <summary>
        /// Where each of <paramref name="lines"/> sits in a <c>pyproject.toml</c>, by the table headers and dependency keys before it. With
        /// <paramref name="wholeFile"/> the lines are the whole file, so the first line is in the root table; otherwise they are the added lines, and the
        /// place is <see cref="PyProjectPlace.Unknown"/> until a table header is seen, and again after a gap in the line numbers (an unchanged part of the
        /// file could hold a header). The dependency lists are <c>dependencies</c> under <c>[project]</c> and <c>dev-dependencies</c> under
        /// <c>[tool.uv]</c>, and every key under <c>[project.optional-dependencies]</c>, <c>[dependency-groups]</c> and <c>[tool.pdm.dev-dependencies]</c>;
        /// the dependency tables are Poetry's <c>[tool.poetry.dependencies]</c>, <c>[tool.poetry.dev-dependencies]</c> and
        /// <c>[tool.poetry.group.&lt;name&gt;.dependencies]</c>. Hatch's <c>dependencies</c> and <c>extra-dependencies</c> under
        /// <c>[tool.hatch.envs.&lt;name&gt;]</c> are dependency lists too; a quoted environment name with a dot, such as
        /// <c>[tool.hatch.envs."py3.11"]</c>, is one name, also with an escaped quote in it (<c>[tool.hatch.envs."a\"b.c"]</c>).
        /// <c>[build-system] requires</c> lists build tools, not what the code uses, so it is not read. Multi-line strings (<c>"""</c> and
        /// <c>'''</c>) are not followed, so a line inside one that looks like a table header or a key is read as one; that is rare, and it can only
        /// report more, never less.
        /// </summary>
        public IReadOnlyDictionary<int, PyProjectPlace> PyProjectPlaces(IEnumerable<ScanLine> lines, bool wholeFile)
        {
            var places = new Dictionary<int, PyProjectPlace>();
            var state = new TomlState(wholeFile ? "" : null);
            int? previous = null;
            foreach (var line in lines)
            {
                if (!wholeFile && !(previous is { } p && line.Number == p + 1))
                    state = TomlState.AfterGap(previous, line.Number);
                previous = line.Number;
                places[line.Number] = PlaceOfLine(line.Text, state);
            }
            return places;
        }

        /// <summary>What the lines read so far say: the table (null when not known), how many brackets are open, and whether they open a dependency list.</summary>
        private sealed class TomlState(string? table)
        {
            public string? Table { get; set; } = table;
            public int Depth { get; set; }
            public bool InList { get; set; }

            /// <summary>The place of a line that is in no dependency list: unknown when the table is not known, else other.</summary>
            public PyProjectPlace UnknownOr => Table is null ? PyProjectPlace.Unknown : PyProjectPlace.Other;

            // The first added line, or one after a gap: only the first line of the file is known to be in the root table, and no list is open.
            public static TomlState AfterGap(int? previous, int number) => new(previous is null && number == 1 ? "" : null);
        }

        // One line: a continuation of an open list or table, a blank line or comment, a table header, or a key.
        private PyProjectPlace PlaceOfLine(string text, TomlState state)
        {
            if (state.Depth > 0)
                return Continuation(text, state);
            var trimmed = text.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                return state.UnknownOr;
            var header = Safe(() => TomlHeader.Match(text), System.Text.RegularExpressions.Match.Empty);
            if (!header.Success)
                return KeyLine(text, state);
            state.Table = TomlName(header.Groups["t"].Value);
            return PyProjectPlace.Other;
        }

        // A line inside brackets opened on an earlier line: in the dependency list they opened, or not in one.
        private static PyProjectPlace Continuation(string text, TomlState state)
        {
            var place = state.InList ? PyProjectPlace.DependencyList : state.UnknownOr;
            state.Depth = Math.Max(0, state.Depth + Brackets(text));
            state.InList &= state.Depth > 0;
            return place;
        }

        // A key line: its place comes from the table and the key, and a value that opens brackets carries the place to the next lines.
        private PyProjectPlace KeyLine(string text, TomlState state)
        {
            var key = Safe(() => TomlKey.Match(text), System.Text.RegularExpressions.Match.Empty);
            if (!key.Success)
                return state.UnknownOr;
            var place = state.Table is null ? PyProjectPlace.Unknown : PlaceOf(state.Table, key.Groups["k"].Value);
            state.Depth = Math.Max(0, Brackets(text[key.Groups["v"].Index..]));
            state.InList = place == PyProjectPlace.DependencyList && state.Depth > 0;
            return place;
        }

        // Where a key line sits, by the table it is in and its key: a dependency list, a Poetry dependency key, or neither.
        private static PyProjectPlace PlaceOf(string table, string key)
        {
            var name = TomlName(key);
            var full = table.Length == 0 ? name : table + "." + name;
            var dot = full.LastIndexOf('.');
            var parent = dot < 0 ? "" : full[..dot];
            if (DependencyListKeys.Contains(full) || DependencyListTables.Contains(parent) || IsHatchEnvironmentList(parent, full[(dot + 1)..]))
                return PyProjectPlace.DependencyList;
            return IsPoetryDependencyTable(parent) ? PyProjectPlace.DependencyKey : PyProjectPlace.Other;
        }

        private const string HatchEnvironments = "tool.hatch.envs.";

        // [tool.hatch.envs.<name>] dependencies = [...] and extra-dependencies = [...]: the packages of a Hatch environment.
        private static bool IsHatchEnvironmentList(string table, string key) =>
            table.StartsWith(HatchEnvironments, StringComparison.OrdinalIgnoreCase)
            && table.Length > HatchEnvironments.Length
            && !table[HatchEnvironments.Length..].Contains('.')
            && (string.Equals(key, "dependencies", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "extra-dependencies", StringComparison.OrdinalIgnoreCase));

        private static readonly HashSet<string> DependencyListKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "project.dependencies", "project.optional-dependencies", "dependency-groups", "tool.uv.dev-dependencies",
        };

        private static readonly HashSet<string> DependencyListTables = new(StringComparer.OrdinalIgnoreCase)
        {
            "project.optional-dependencies", "dependency-groups", "tool.pdm.dev-dependencies",
        };

        private static bool IsPoetryDependencyTable(string table) =>
            string.Equals(table, "tool.poetry.dependencies", StringComparison.OrdinalIgnoreCase)
            || string.Equals(table, "tool.poetry.dev-dependencies", StringComparison.OrdinalIgnoreCase)
            || (table.StartsWith("tool.poetry.group.", StringComparison.OrdinalIgnoreCase) && table.EndsWith(".dependencies", StringComparison.OrdinalIgnoreCase));

        // A dot inside a quoted name ([tool.hatch.envs."py3.11"]), kept apart from the dots that separate names, so "py3.11" stays one name.
        private const char QuotedDot = '\u0001';

        // A TOML table or key name without its quotes and the spaces around its dots; a dot inside quotes becomes QuotedDot. Inside double quotes a
        // backslash escapes the next character, so "a\"b.c" is the one name a"b.c, and its \" does not close the quotes.
        private static string TomlName(string name)
        {
            var result = new System.Text.StringBuilder(name.Length);
            char? quote = null;
            for (var i = 0; i < name.Length; i++)
            {
                if (quote == '"' && name[i] == '\\' && i + 1 < name.Length)
                    AppendQuoted(name[++i], result);
                else
                    quote = TomlNameChar(name[i], quote, result);
            }
            return result.ToString();
        }

        // A character inside quotes is kept, a dot as QuotedDot.
        private static void AppendQuoted(char c, System.Text.StringBuilder result) => result.Append(c == '.' ? QuotedDot : c);

        // Adds one character of a name to the result and gives the quote that is open after it: inside quotes every character but the closing quote
        // is kept (a dot as QuotedDot); outside them a quote opens a string and white space is dropped.
        private static char? TomlNameChar(char c, char? quote, System.Text.StringBuilder result)
        {
            if (quote is { } q)
            {
                if (c == q)
                    return null;
                AppendQuoted(c, result);
                return q;
            }
            if (c is '"' or '\'')
                return c;
            if (!char.IsWhiteSpace(c))
                result.Append(c);
            return null;
        }

        // How many brackets ([ and {) the text opens less those it closes, outside strings and before a comment.
        private static int Brackets(string text)
        {
            var depth = 0;
            char? quote = null;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (quote is { } q)
                    (quote, i) = InString(c, i, q);
                else if (c == '#')
                    break;
                else if (c is '"' or '\'')
                    quote = c;
                else
                    depth += BracketStep(c);
            }
            return depth;
        }

        // Inside a string opened by q: a backslash in a double-quoted string skips the next character, and q closes the string.
        private static (char? Quote, int Index) InString(char c, int i, char q)
        {
            if (c == '\\' && q == '"')
                return (q, i + 1);
            return (c == q ? null : q, i);
        }

        // +1 for a bracket that opens ([ or {), -1 for one that closes, 0 for any other character.
        private static int BracketStep(char c) => c switch
        {
            '[' or '{' => 1,
            ']' or '}' => -1,
            _ => 0,
        };

        // The model names on a line, or none on a line longer than MaxModelLineLength once the white space at its end is dropped (ReadWhole), which
        // is counted instead of read. A model name never ends in white space, so dropping it changes no name found.
        private List<string> Models(string text, string? file)
        {
            var found = new List<string>();
            if (!ReadWhole(text, out var line, out _))
            {
                CountLongLine(file);
                return found;
            }
            foreach (var model in Safe(() => Values(ModelName.Matches(line), "model"), []))
            {
                var name = model.TrimEnd('.');
                if (name.Length > MaxModelNameLength)
                    name = name[..MaxModelNameLength].TrimEnd('.', '-', ':');
                if (!found.Contains(name, StringComparer.Ordinal))
                    found.Add(name);
            }
            return found;
        }

        private void CountLongLine(string? file)
        {
            LongLines++;
            if (file is not null && _longLineFiles.Add(file))
                FirstLongLineFile ??= file;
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

        // PEP 503 (Python's rule for normalising package names): lower case, and each run of -, _ and . is one -.
        private static string PipName(string name) => Regex.Replace(name.ToLowerInvariant(), "[-_.]+", "-", Options, MatchTimeout);

        private static bool IsJsComment(string text)
        {
            var trimmed = text.TrimStart();
            return trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("/*", StringComparison.Ordinal) || trimmed.StartsWith('*');
        }

        private string? First(LinePattern pattern, string text)
        {
            var match = Safe(() => pattern.Match(text), System.Text.RegularExpressions.Match.Empty);
            return match.Success ? match.Groups["m"].Value : null;
        }

        private List<string> Matches(LinePattern pattern, string text) => Safe(() => Values(pattern.Matches(text), "m"), []);

        // At most 20 matches per line, so a very long line cannot make one finding's work unbounded.
        private static List<string> Values(IEnumerable<Match> matches, string group) => matches.Take(20).Select(m => m.Groups[group].Value).ToList();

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
