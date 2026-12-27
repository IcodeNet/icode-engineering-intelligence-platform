namespace ReviewHost.Skills.Dimensions;

/// <summary>What a changed file is, for the dimensions that read history or imports.</summary>
internal enum ChangedFileKind
{
    /// <summary>Anything that is not documentation, a binary or a config-only file. Source code and every unknown extension.</summary>
    Source,

    /// <summary>Prose: <c>*.md</c>, <c>*.mdx</c>, <c>*.markdown</c>, <c>*.rst</c>, <c>*.txt</c>, <c>*.adoc</c>, <c>*.svg</c> (text, not binary), a file under a <c>docs</c> directory, and the extensionless <c>README</c>, <c>LICENSE</c>, <c>NOTICE</c>, <c>AUTHORS</c>, <c>COPYING</c> and <c>CHANGELOG</c>.</summary>
    Documentation,

    /// <summary>Images, fonts, archives, PDFs, media and compiled output.</summary>
    Binary,

    /// <summary>Data and settings files that hold no code: <c>*.json</c>, <c>*.yml</c>, <c>*.yaml</c>, <c>*.toml</c>, <c>*.ini</c> and similar, and lock files.</summary>
    Config
}

/// <summary>
/// The one classifier that hotspot churn, blast radius, the cognitive complexity diff proxy, the nesting depth diff proxy and the conditional, branching and cyclomatic keyword fallback use to leave out changed files that carry no code signal. It looks at the
/// repository-relative path only (directory names and extension, ignoring case), never at the content. <c>paths.exclude</c> is separate:
/// the host removes those files from the change before any check runs, so the classifier sees only what remains.
/// </summary>
internal static class ChangedFileClassifier
{
    private static readonly HashSet<string> DocumentationExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".md", ".mdx", ".markdown", ".rst", ".txt", ".adoc", ".asciidoc", ".svg" };

    private static readonly HashSet<string> DocumentationNames = new(StringComparer.OrdinalIgnoreCase)
        { "readme", "license", "licence", "notice", "authors", "copying", "changelog" };

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // images
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".tif", ".tiff", ".avif",
        // fonts
        ".woff", ".woff2", ".ttf", ".otf", ".eot",
        // archives and documents
        ".zip", ".gz", ".tgz", ".tar", ".7z", ".rar", ".pdf",
        // media
        ".mp3", ".mp4", ".mov", ".wav", ".webm",
        // compiled output
        ".dll", ".exe", ".so", ".dylib", ".pdb", ".class", ".jar", ".nupkg"
    };

    private static readonly HashSet<string> ConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".jsonc", ".json5", ".yml", ".yaml", ".toml", ".ini", ".cfg", ".conf", ".properties", ".lock",
        ".editorconfig", ".gitignore", ".gitattributes"
    };

    private static readonly HashSet<string> ConfigNames = new(StringComparer.OrdinalIgnoreCase)
        { "go.sum" };

    /// <summary>Classifies a repository-relative path.</summary>
    internal static ChangedFileKind Classify(string path)
    {
        var normalized = DiffAnalysisHelpers.NormalizePath(path);
        var slash = normalized.LastIndexOf('/');
        var name = slash < 0 ? normalized : normalized[(slash + 1)..];
        if (name.Length == 0)
            return ChangedFileKind.Source;

        if (slash > 0 && HasDocsDirectory(normalized[..slash]))
            return ChangedFileKind.Documentation;

        var extension = Path.GetExtension(name);
        if (extension.Length == 0)
            return DocumentationNames.Contains(name) ? ChangedFileKind.Documentation : ChangedFileKind.Source;

        if (DocumentationExtensions.Contains(extension))
            return ChangedFileKind.Documentation;
        if (BinaryExtensions.Contains(extension))
            return ChangedFileKind.Binary;
        if (ConfigExtensions.Contains(extension) || ConfigNames.Contains(name))
            return ChangedFileKind.Config;
        return ChangedFileKind.Source;
    }

    /// <summary>True when the file is documentation, a binary or a config-only file, so that importers of it say nothing about code risk. Blast radius skips every such file.</summary>
    internal static bool IsSkipped(string path) => Classify(path) != ChangedFileKind.Source;

    /// <summary>
    /// True when hotspot churn, the review effort estimate and the diff fallbacks (cognitive complexity, nesting depth, and the conditional, branching and cyclomatic keyword counts) skip the file: <see cref="IsSkipped"/>, except CI and deploy definitions and dependency manifests, whose frequent change is a
    /// real defect signal (<see cref="IsPipelineOrDependencyFile"/>). Blast radius still skips them, because nothing imports them.
    /// </summary>
    internal static bool IsSkippedForChurn(string path) => IsSkipped(path) && !IsPipelineOrDependencyFile(path);

    /// <summary>The summary note of a dimension that left out <paramref name="skipped"/> changed files as documentation, config or binary; empty when it left out none.</summary>
    internal static string SkippedFilesNote(int skipped) =>
        skipped > 0 ? $" {skipped} changed file(s) skipped as documentation, config or binary." : "";

    /// <summary>
    /// CI and deploy definitions (<c>.github/workflows/**</c>, <c>azure-pipelines*.yml</c>, <c>.gitlab-ci.yml</c>, <c>docker-compose*.yml</c>, YAML under a
    /// <c>deploy</c>, <c>k8s</c>, <c>charts</c> or <c>helm</c> directory) and dependency manifests (<c>package.json</c>; <c>*.csproj</c> is source already).
    /// </summary>
    internal static bool IsPipelineOrDependencyFile(string path)
    {
        var normalized = DiffAnalysisHelpers.NormalizePath(path).ToLowerInvariant();
        var segments = normalized.Split('/');
        var name = segments[^1];
        var isYaml = name.EndsWith(".yml", StringComparison.Ordinal) || name.EndsWith(".yaml", StringComparison.Ordinal);

        if (name == "package.json" || name.EndsWith(".csproj", StringComparison.Ordinal))
            return true;
        if (!isYaml)
            return false;
        if (name == ".gitlab-ci.yml" || name.StartsWith("azure-pipelines", StringComparison.Ordinal) || name.StartsWith("docker-compose", StringComparison.Ordinal))
            return true;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i] == ".github" && i + 1 < segments.Length - 1 && segments[i + 1] == "workflows")
                return true;
            if (segments[i] is "deploy" or "k8s" or "charts" or "helm")
                return true;
        }
        return false;
    }

    private static bool HasDocsDirectory(string directory)
    {
        foreach (var segment in directory.Split('/'))
        {
            if (segment.Equals("docs", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
