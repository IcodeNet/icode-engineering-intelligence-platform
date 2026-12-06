using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>Counts and resolved findings from comparing a run with a baseline (run-summary.json <c>Baseline</c>).</summary>
public sealed record BaselineSummary
{
    /// <summary>True when a baseline was loaded; false means every finding is new.</summary>
    public bool Provided { get; init; }
    public int NewFindings { get; init; }
    public int ExistingFindings { get; init; }
    /// <summary>Baseline findings absent from this run's active findings.</summary>
    public int ResolvedCount { get; init; }
    /// <summary>v2 fingerprints of resolved findings, sorted, at most <see cref="BaselineStore.MaxResolvedListed"/>.</summary>
    public IReadOnlyList<string> ResolvedFingerprints { get; init; } = [];
}

/// <summary>
/// Reads and writes the baseline: the v2 fingerprints of the active findings of an earlier run.
/// A baseline is either the compact <c>baseline.json</c> this host writes
/// (<c>{ "schemaVersion", "kind": "eip-baseline", ..., "fingerprints": [...] }</c>) or a previous <c>findings.json</c>.
/// </summary>
public static class BaselineStore
{
    public const string FileName = "baseline.json";
    public const string SchemaVersion = "1.0";
    public const int MaxResolvedListed = 100;
    private const long MaxBytes = 5 * 1024 * 1024;
    /// <summary>The schema versions <see cref="Load"/> accepts: major version 1 with any minor version.</summary>
    private static readonly Regex SupportedVersion = new(@"^1\.[0-9]+\z", RegexOptions.CultureInvariant);

    /// <summary>True for findings that take part in the baseline: not an AI finding and not an <c>EIP-Config</c> finding.</summary>
    public static bool IsBaselined(Finding f) => f.Rule != GateLogic.ConfigurationRule && !AIPluginNames.IsAIPlugin(f.SourcePlugin);

    /// <summary>
    /// Reads the v2 fingerprints from a baseline file. Returns null and sets <paramref name="error"/> when it cannot be used.
    /// The file must be a regular file of at most 5 MB reached through no symbolic link, and it must lie outside
    /// <paramref name="repoRoot"/> (the pull request checkout) so a pull request cannot supply its own baseline.
    /// The file's <c>schemaVersion</c> must be a string of the form <c>1.&lt;minor&gt;</c>; a missing, non-string or other-major version is refused.
    /// It never throws.
    /// </summary>
    public static IReadOnlySet<string>? Load(string path, out string? error, string? repoRoot = null)
    {
        error = null;
        try
        {
            var full = Path.GetFullPath(path);
            if (repoRoot != null)
            {
                var root = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (full.StartsWith(root, cmp) || PathContainment.IsInside(full, repoRoot)) { error = "is inside the checkout and is refused; the baseline must come from the default branch run artefact"; return null; }
            }
            if (!File.Exists(full)) { error = "file not found"; return null; }
            if (HasLinkComponent(full)) { error = "path contains a symbolic link"; return null; }
            var info = new FileInfo(full);
            if (info.Length > MaxBytes) { error = "file is larger than 5 MB"; return null; }
            using var doc = JsonDocument.Parse(File.ReadAllText(full));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { error = "not a JSON object"; return null; }
            if (!TryGet(doc.RootElement, "schemaVersion", out var version) || version.ValueKind != JsonValueKind.String
                || !SupportedVersion.IsMatch(version.GetString() ?? ""))
            { error = "has a missing, non-string or unsupported schemaVersion (major version 1, written as 1.<minor>, is required)"; return null; }
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (TryGet(doc.RootElement, "fingerprints", out var fps) && fps.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in fps.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(e.GetString()))
                        set.Add(e.GetString()!);
                return set;
            }
            if (TryGet(doc.RootElement, "findings", out var findings) && findings.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in findings.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object) continue;
                    if (TryGet(f, "isSuppressed", out var sup) && sup.ValueKind == JsonValueKind.True) continue;
                    if (TryGet(f, "rule", out var rule) && rule.ValueKind == JsonValueKind.String && rule.GetString() == GateLogic.ConfigurationRule) continue;
                    if (TryGet(f, "sourcePlugin", out var sp) && sp.ValueKind == JsonValueKind.String && AIPluginNames.IsAIPlugin(sp.GetString())) continue;
                    if (TryGet(f, "fingerprintV2", out var fp) && fp.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(fp.GetString()))
                        set.Add(fp.GetString()!);
                }
                return set;
            }
            error = "has no 'fingerprints' or 'findings' array";
            return null;
        }
        catch (Exception ex)
        {
            error = ex is JsonException ? "is not valid JSON or is nested too deeply" : "cannot be read";
            return null;
        }
    }

    internal static bool HasLinkComponent(string fullPath)
    {
        var current = Path.GetPathRoot(fullPath) ?? "";
        foreach (var part in fullPath[current.Length..].Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var info = new FileInfo(current);
            if (info.Exists || Directory.Exists(current))
            {
                if (info.LinkTarget != null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
        }
        return false;
    }

    private static bool TryGet(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    /// <summary>Sets <see cref="Finding.Status"/> on every finding and compares the run with the baseline (null: no baseline, all new).</summary>
    public static (IReadOnlyList<Finding> Findings, BaselineSummary Summary) Apply(IReadOnlyList<Finding> findings, IReadOnlySet<string>? baseline)
    {
        var result = findings
            .Select(f => f with
            {
                Status = baseline != null && f.FingerprintV2 != null && baseline.Contains(f.FingerprintV2)
                    ? FindingStatus.Existing
                    : FindingStatus.New
            })
            .ToList();
        var active = result.Where(f => !f.IsSuppressed && IsBaselined(f)).ToList();
        List<string> resolved = baseline == null
            ? new List<string>()
            : baseline.Except(result.Where(f => !f.IsSuppressed && f.FingerprintV2 != null).Select(f => f.FingerprintV2!), StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
        return (result, new BaselineSummary
        {
            Provided = baseline != null,
            NewFindings = active.Count(f => f.Status == FindingStatus.New),
            ExistingFindings = active.Count(f => f.Status == FindingStatus.Existing),
            ResolvedCount = resolved.Count,
            ResolvedFingerprints = resolved.Take(MaxResolvedListed).ToList()
        });
    }

    /// <summary>Writes baseline.json: the sorted distinct v2 fingerprints of the active findings.</summary>
    public static void Write(string outputDir, IReadOnlyList<Finding> findings, ArtifactMetadata? metadata)
    {
        Directory.CreateDirectory(outputDir);
        var payload = new
        {
            schemaVersion = SchemaVersion,
            kind = "eip-baseline",
            repository = metadata?.Repository,
            headSha = metadata?.HeadSha,
            branch = metadata?.Branch,
            timestamp = metadata?.Timestamp ?? DateTime.UtcNow,
            fingerprints = findings.Where(f => !f.IsSuppressed && IsBaselined(f) && f.FingerprintV2 != null)
                .Select(f => f.FingerprintV2!).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList()
        };
        File.WriteAllText(Path.Combine(outputDir, FileName), JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }
}
