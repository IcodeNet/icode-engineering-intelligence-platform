using System.Text.Json;

namespace ReviewHost.Core;

/// <summary>
/// The <c>baseUrl</c> and <c>paths</c> of one <c>tsconfig.json</c>, enough to resolve a TypeScript or JavaScript import such as
/// <c>@db/orders</c> to the repository path it stands for. Comments and trailing commas are accepted. <c>extends</c> is not followed.
/// </summary>
public sealed class TsConfigPaths
{
    private const int MaxPatterns = 200;
    private const int MaxTargets = 10;

    private readonly string? _baseUrlDirectory;
    private readonly string _pathsBase;
    private readonly List<(string Pattern, List<string> Targets)> _paths;

    private TsConfigPaths(string? baseUrlDirectory, string pathsBase, List<(string Pattern, List<string> Targets)> paths)
    {
        _baseUrlDirectory = baseUrlDirectory;
        _pathsBase = pathsBase;
        _paths = paths;
    }

    /// <summary>Reads a tsconfig file located in <paramref name="directory"/> (repository-relative, empty for the root). Returns null when it has no usable <c>baseUrl</c> or <c>paths</c>, or is not valid JSON.</summary>
    public static TsConfigPaths? Parse(string json, string directory)
    {
        try
        {
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 32 };
            using var document = JsonDocument.Parse(json, options);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("compilerOptions", out var compilerOptions)
                || compilerOptions.ValueKind != JsonValueKind.Object)
                return null;

            string? baseUrlDirectory = null;
            if (compilerOptions.TryGetProperty("baseUrl", out var baseUrl) && baseUrl.ValueKind == JsonValueKind.String)
                baseUrlDirectory = ImportResolver.Combine(directory, baseUrl.GetString() ?? "");

            var paths = new List<(string Pattern, List<string> Targets)>();
            if (compilerOptions.TryGetProperty("paths", out var pathsElement) && pathsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in pathsElement.EnumerateObject())
                {
                    if (paths.Count >= MaxPatterns)
                        break;
                    if (entry.Value.ValueKind != JsonValueKind.Array)
                        continue;
                    var targets = new List<string>();
                    foreach (var target in entry.Value.EnumerateArray())
                    {
                        if (target.ValueKind == JsonValueKind.String && targets.Count < MaxTargets)
                        {
                            var text = target.GetString();
                            if (!string.IsNullOrEmpty(text))
                                targets.Add(text);
                        }
                    }
                    if (targets.Count > 0)
                        paths.Add((entry.Name, targets));
                }
            }

            if (baseUrlDirectory == null && paths.Count == 0)
                return null;
            return new TsConfigPaths(baseUrlDirectory, baseUrlDirectory ?? directory, paths);
        }
        catch (Exception)
        {
            // Malformed JSON, or text the JSON reader cannot decode (a lone surrogate escape): the file only turns alias resolution off.
            return null;
        }
    }

    /// <summary>The repository paths a non-relative import specifier can stand for.</summary>
    public IReadOnlyList<string> Resolve(string specifier)
    {
        var result = new List<string>();
        foreach (var (pattern, targets) in _paths)
        {
            string? captured;
            var star = pattern.IndexOf('*');
            if (star < 0)
            {
                captured = string.Equals(pattern, specifier, StringComparison.Ordinal) ? "" : null;
            }
            else
            {
                var prefix = pattern[..star];
                var suffix = pattern[(star + 1)..];
                captured = specifier.Length >= prefix.Length + suffix.Length
                    && specifier.StartsWith(prefix, StringComparison.Ordinal)
                    && specifier.EndsWith(suffix, StringComparison.Ordinal)
                    ? specifier.Substring(prefix.Length, specifier.Length - prefix.Length - suffix.Length)
                    : null;
            }
            if (captured == null)
                continue;
            foreach (var target in targets)
            {
                var path = ImportResolver.Combine(_pathsBase, target.Replace("*", captured));
                if (path != null && !result.Contains(path))
                    result.Add(path);
            }
        }
        if (_baseUrlDirectory != null)
        {
            var viaBase = ImportResolver.Combine(_baseUrlDirectory, specifier);
            if (viaBase != null && !result.Contains(viaBase))
                result.Add(viaBase);
        }
        return result;
    }
}
