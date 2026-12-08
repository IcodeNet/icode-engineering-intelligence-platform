using System.Security.Cryptography;
using ReviewHost.Contracts;
using YamlDotNet.Serialization;

namespace ReviewHost.Core;

/// <summary>What the host does when a repository policy sets a key that the organisation policy locks.</summary>
public enum OrgLockViolationMode
{
    /// <summary>An Info <c>EIP-Config</c> finding. It never gates. This is the default.</summary>
    Warn,
    /// <summary>A Major <c>EIP-Policy-Lock</c> finding, and a gating run fails.</summary>
    Block
}

/// <summary>
/// The organisation layer as read from its file: the policy keys it sets, the dotted keys it locks and the lock violation mode.
/// <c>locked</c> and <c>lockViolation</c> are settings of the layer itself and are not part of <see cref="Policy"/>.
/// </summary>
public sealed record OrgPolicyDocument
{
    /// <summary>The policy sections and keys the organisation sets, without <c>locked</c> and <c>lockViolation</c>.</summary>
    public required Dictionary<string, object> Policy { get; init; }

    /// <summary>The dotted policy keys a repository policy cannot set, such as <c>ai.allowedProviders</c> or a whole section such as <c>secretScan</c>.</summary>
    public required IReadOnlyList<string> Locked { get; init; }

    /// <summary>The built-in lock bundles the file names under <c>lockPresets</c>, lower-case. Their keys are part of <see cref="Locked"/>.</summary>
    public IReadOnlyList<string> Presets { get; init; } = [];

    /// <summary>What a repository policy that sets a locked key causes.</summary>
    public OrgLockViolationMode Mode { get; init; } = OrgLockViolationMode.Warn;

    /// <summary>SHA-256 of the organisation policy file bytes, in lower-case hexadecimal.</summary>
    public required string Sha256 { get; init; }
}

/// <summary>
/// The organisation policy facts of a run, written to <c>run-summary.json</c> as <c>Organisation</c>. The block is null when no organisation
/// policy is configured. <see cref="Applied"/> is false when one is configured but was refused.
/// </summary>
public sealed record OrgPolicySummary
{
    /// <summary>True when the organisation policy was read and merged.</summary>
    public bool Applied { get; init; }

    /// <summary>Where the organisation policy came from, <c>&lt;owner&gt;/&lt;repository&gt;@&lt;commit&gt;:&lt;path&gt;</c>, as the workflow states it. Null when it does not say.</summary>
    public string? Source { get; init; }

    /// <summary>SHA-256 of the organisation policy file, or null when it was refused.</summary>
    public string? Sha256 { get; init; }

    /// <summary><c>warn</c> or <c>block</c>.</summary>
    public string LockViolation { get; init; } = "warn";

    /// <summary>The lock presets the organisation policy names.</summary>
    public IReadOnlyList<string> LockPresets { get; init; } = [];

    /// <summary>The keys the organisation policy locks, its own and those of its presets.</summary>
    public IReadOnlyList<string> Locked { get; init; } = [];

    /// <summary>The locked keys that the repository policy set. Their repository values were ignored.</summary>
    public IReadOnlyList<string> LockViolations { get; init; } = [];
}

/// <summary>
/// The organisation layer of the policy. The effective policy is the EIP base policy, then the organisation policy, then the repository
/// policy. Maps merge key by key at every level and every other value (a scalar or a list) is replaced by the higher layer. Before the
/// repository policy is merged, every key the organisation policy locks is removed from it, so a repository cannot change it.
/// The organisation policy file must come from outside the pull request checkout, as the workflow arranges (a pinned repository commit).
/// </summary>
public static class OrgPolicyLayer
{
    /// <summary>Rule id of the Major finding that a lock violation raises when the organisation policy sets <c>lockViolation: block</c>.</summary>
    public const string LockViolationRule = "EIP-Policy-Lock";

    /// <summary>
    /// The built-in lock bundles. <c>security</c> locks the keys through which a repository policy can switch off or weaken the secret scan,
    /// the gate, the suppression routes, the path exclusion, the AI review governance, and the AI fix command's switch and its list of
    /// files that run in CI (so a repository cannot turn the command on or narrow that list; the organisation policy still can). A lock freezes a value; the organisation policy still sets it.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Presets { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        ["security"] =
        [
            "secretScan", "plugins.SecretScan",
            "gate.advisoryOnly", "gate.failThreshold", "gate.newFindingsOnly",
            "inlineSuppressions", "suppressions",
            "ai.allowedProviders", "ai.allowedModels", "ai.allowedHosts", "ai.maxCostPerRun",
            "ai.autofix.enabled", "ai.autofix.ciFiles",
            "paths.exclude"
        ]
    };

    /// <summary>The most nodes (map entries, list items and scalars) one policy layer may hold once its YAML aliases are expanded.</summary>
    public const int MaxNodes = PolicyYamlBudget.MaxNodes;

    /// <summary>The deepest nesting of maps and lists one policy layer may have.</summary>
    public const int MaxDepth = PolicyYamlBudget.MaxDepth;

    private const string LockedKey = "locked";
    private const string LockPresetsKey = "lockPresets";
    private const string LockViolationKey = "lockViolation";

    /// <summary>
    /// Reads the organisation policy file. Returns null when the file was read, with <paramref name="document"/> set, or one fragment that
    /// says why it was refused: the file is inside the pull request checkout <paramref name="repoRoot"/>, missing, a symbolic link, larger than
    /// <see cref="RepositoryPolicyGuard.MaxBytes"/>, not a YAML map, empty, or has a <c>locked</c> or <c>lockViolation</c> value that cannot be read.
    /// It never throws. A <c>lockViolation</c> that is not <c>warn</c> or <c>block</c> is refused instead of read as <c>warn</c>, so a misspelt
    /// <c>block</c> never weakens the lock.
    /// </summary>
    public static string? Load(string repoRoot, string orgPolicyPath, out OrgPolicyDocument? document)
    {
        document = null;
        try
        {
            var full = Path.GetFullPath(orgPolicyPath);
            var root = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (full.StartsWith(root, cmp) || PathContainment.IsInside(full, repoRoot))
                return "the file is inside the pull request checkout; it must come from a pinned repository outside the checkout";
            if (!File.Exists(full))
                return "the file was not found";
            var info = new FileInfo(full);
            if (info.LinkTarget != null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return "the file is a symbolic link";
            if (info.Length > RepositoryPolicyGuard.MaxBytes)
                return $"the file is larger than {RepositoryPolicyGuard.MaxBytes / 1024} KB";

            var bytes = File.ReadAllBytes(full);
            string text;
            using (var reader = new StreamReader(new MemoryStream(bytes), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                text = reader.ReadToEnd();
            if (PolicyYamlBudget.IsTooComplex(text))
                return TooComplexReason;
            Dictionary<string, object>? raw;
            try
            {
                raw = new DeserializerBuilder().IgnoreUnmatchedProperties().Build().Deserialize<Dictionary<string, object>>(text);
            }
            catch (Exception)
            {
                return "the file is not a valid YAML map";
            }
            if (raw == null || raw.Count == 0)
                return "the file is empty";

            Dictionary<string, object> policy;
            try
            {
                policy = NormaliseMap(raw, new Budget(), 1);
            }
            catch (PolicyYamlTooComplexException)
            {
                return TooComplexReason;
            }

            var locked = new List<string>();
            if (policy.Remove(LockedKey, out var lockedValue))
            {
                if (lockedValue is not List<object> items)
                    return "'locked' is not a list of dotted policy keys";
                foreach (var item in items)
                {
                    var key = (item as string)?.Trim();
                    if (string.IsNullOrEmpty(key) || key.Split('.').Any(segment => segment.Length == 0 || segment.Trim() != segment))
                        return "'locked' has an entry that is not a dotted policy key such as 'ai.allowedProviders'";
                    if (!locked.Contains(key, StringComparer.Ordinal))
                        locked.Add(key);
                }
            }

            var presets = new List<string>();
            if (policy.Remove(LockPresetsKey, out var presetValue))
            {
                if (presetValue is not List<object> presetItems)
                    return "'lockPresets' is not a list of preset names";
                foreach (var item in presetItems)
                {
                    var name = (item as string)?.Trim().ToLowerInvariant();
                    if (name == null || !Presets.TryGetValue(name, out var presetKeys))
                        return $"'lockPresets' has an entry that is not a preset ({string.Join(", ", Presets.Keys)})";
                    if (presets.Contains(name, StringComparer.Ordinal))
                        continue;
                    presets.Add(name);
                    foreach (var presetKey in presetKeys)
                        if (!locked.Contains(presetKey, StringComparer.Ordinal))
                            locked.Add(presetKey);
                }
            }

            var mode = OrgLockViolationMode.Warn;
            if (policy.Remove(LockViolationKey, out var modeValue))
            {
                var modeText = (modeValue as string)?.Trim().ToLowerInvariant();
                if (modeText == "block")
                    mode = OrgLockViolationMode.Block;
                else if (modeText != "warn")
                    return "'lockViolation' is not warn or block";
            }

            document = new OrgPolicyDocument
            {
                Policy = policy,
                Locked = locked,
                Presets = presets,
                Mode = mode,
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
            };
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "the file could not be read";
        }
    }

    /// <summary>
    /// The note for a refused organisation policy (<paramref name="reason"/> from <see cref="Load"/>). In a gating run it says the run fails,
    /// because continuing without the organisation layer would let a repository run under a weaker policy than the organisation set;
    /// in an advisory run it says the run continues without the layer.
    /// </summary>
    public static string RefusalNote(string reason, bool advisoryOnly) =>
        advisoryOnly
            ? $"Organisation policy: {reason}; the run continues without the organisation layer"
            : $"Organisation policy: {reason}; a gating run does not continue without the organisation layer, so the run fails";

    /// <summary>True when a refused organisation policy must fail the run: any gating run (<paramref name="advisoryOnly"/> false).</summary>
    public static bool RefusalFailsRun(string? refusalNote, bool advisoryOnly) => refusalNote != null && !advisoryOnly;

    /// <summary>
    /// True when lock violations fail the run: the organisation policy sets <c>lockViolation: block</c>, the repository policy set at least one
    /// locked key, and the run gates (neither the workflow nor the effective policy is advisory only).
    /// </summary>
    public static bool BlocksRun(OrgLockViolationMode mode, int violationCount, bool advisoryRun, bool gateAdvisoryOnly) =>
        mode == OrgLockViolationMode.Block && violationCount > 0 && !advisoryRun && !gateAdvisoryOnly;

    /// <summary>
    /// Returns one warning for each locked key that no policy key matches, for example a misspelt key. The lock still applies, so a key that a
    /// later EIP version adds is protected before this version knows it.
    /// </summary>
    public static IReadOnlyList<string> GetLockWarnings(IEnumerable<string> locked) =>
        locked.Where(key => !IsKnownKey(key.Split('.')))
            .Select(key => $"Organisation policy: '{PolicyLoader.SanitiseForMessage(key)}' in locked is not a key of the policy; the lock still applies")
            .ToList();

    /// <summary>The message for a repository policy that sets a locked key. The Info note and the Major finding share it.</summary>
    public static string ViolationMessage(string key) =>
        $"Organisation policy: the repository policy sets '{PolicyLoader.SanitiseForMessage(key)}', which the organisation policy locks; the organisation value applies and the repository value is ignored";

    /// <summary>The Major <see cref="LockViolationRule"/> findings for <paramref name="violations"/> (<c>lockViolation: block</c>). They are marked <see cref="Finding.AlwaysGates"/>.</summary>
    public static IEnumerable<Finding> ViolationFindings(IEnumerable<string> violations) =>
        violations.Select(key => new Finding
        {
            Id = LockViolationRule,
            Severity = Severity.Major,
            Rule = LockViolationRule,
            Message = ViolationMessage(key),
            File = "",
            Category = "Configuration",
            Suggestion = "Remove the key from the repository policy, or ask the owner of the organisation policy to unlock it.",
            Confidence = 1.0,
            AlwaysGates = true
        });

    /// <summary>
    /// Builds the effective policy of three layers and writes it to a temporary file. Order: <paramref name="basePath"/> (the EIP base policy),
    /// then <paramref name="org"/>, then <paramref name="repoPath"/> (the repository policy). A layer whose file is missing is empty. Maps merge key
    /// by key; scalars and lists are replaced by the higher layer; a null value is ignored. Keys that <paramref name="org"/> locks are removed from
    /// the repository layer first (names match without regard to case, so <c>plugins.Name</c> also catches <c>plugins.name</c>), and
    /// <paramref name="violations"/> lists each locked key whose repository value was removed, in the order of <see cref="OrgPolicyDocument.Locked"/>, followed by the
    /// <c>mode</c> keys that a lock on a pull request rule's <c>enabled</c> also locks (<see cref="EffectiveLocks"/>).
    /// </summary>
    public static string Compose(string? basePath, OrgPolicyDocument org, string? repoPath, out IReadOnlyList<string> violations) =>
        Compose(basePath, org, repoPath, out violations, out _);

    /// <summary>
    /// As <c>Compose</c> without the refusal output, and <paramref name="layerRefusal"/> says why a layer was left out: the
    /// base or repository policy is over the <see cref="PolicyYamlBudget"/> limits (<see cref="MaxNodes"/> nodes once its YAML aliases are expanded, <see cref="MaxDepth"/> levels) or is not a valid YAML map.
    /// A refused layer counts as empty. It is null when no layer was refused.
    /// </summary>
    public static string Compose(string? basePath, OrgPolicyDocument org, string? repoPath, out IReadOnlyList<string> violations, out string? layerRefusal, Action<string>? log = null)
    {
        Action<string> write = log ?? (message => Console.WriteLine(message));
        layerRefusal = null;
        var baseLayer = ReadLayer(basePath, "base", ref layerRefusal);
        var repoLayer = ReadLayer(repoPath, "repository", ref layerRefusal);

        var found = new List<string>();
        foreach (var key in EffectiveLocks(org.Locked))
            if (RemoveLocked(repoLayer, key.Split('.'), 0))
                found.Add(key);
        violations = found;

        write($"Policy layers: merging base ({basePath}) + organisation + repo ({repoPath}); maps merge key by key.");
        if (org.Locked.Count > 0)
            write($"  organisation locks: {string.Join(", ", org.Locked)}");
        if (found.Count > 0)
            write($"  repository values ignored (locked): {string.Join(", ", found)}");

        var merged = Merge(Merge(baseLayer, org.Policy), repoLayer);
        var yaml = new SerializerBuilder().Build().Serialize(merged);
        var tempPath = Path.Combine(Path.GetTempPath(), $"eip-effective-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(tempPath, yaml);
        return tempPath;
    }

    /// <summary>
    /// The note for a policy layer that <c>Compose</c> left out. A gating run fails, because a
    /// repository could otherwise drop its policy (and the gate in it) with a document built to be expensive; an advisory run continues without the layer.
    /// </summary>
    public static string LayerRefusalNote(string reason, bool advisoryOnly) =>
        advisoryOnly
            ? $"Policy: {reason}; the run continues without that layer"
            : $"Policy: {reason}; a gating run does not continue without that layer, so the run fails";

    /// <summary>Makes a workflow-stated source safe to echo: control and format characters become <c>?</c> and the text is cut at 200 characters. Null for blank text.</summary>
    public static string? CleanSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
            return null;
        var cleaned = new string(source.Trim().Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '?' : c).ToArray());
        return cleaned.Length <= 200 ? cleaned : cleaned[..200];
    }

    /// <summary>
    /// Reads one policy file as a map of string keys, lists and strings, the form in which the layers are merged (null values dropped). A missing file or an
    /// empty path gives an empty map. A file that is too complex or is not a YAML map gives an empty map and sets <paramref name="refusal"/> (when it is still null)
    /// to one fragment that says why. It never throws for a bad file.
    /// </summary>
    public static Dictionary<string, object> ReadLayer(string? path, string name, ref string? refusal)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new Dictionary<string, object>(StringComparer.Ordinal);
        try
        {
            return NormaliseMap(PolicyLoader.DeserializeRoot(path), new Budget(), 1);
        }
        catch (PolicyYamlTooComplexException)
        {
            refusal ??= $"the {name} policy is too complex: its {PolicyYamlBudget.Reason}";
        }
        catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or InvalidCastException)
        {
            refusal ??= $"the {name} policy is not a valid YAML map";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            refusal ??= $"the {name} policy could not be read";
        }
        return new Dictionary<string, object>(StringComparer.Ordinal);
    }

    /// <summary>
    /// The keys that <c>Compose</c> removes from the repository layer: every entry of <paramref name="locked"/>, and for each lock on
    /// <c>prHygiene.&lt;rule&gt;.enabled</c> also <c>prHygiene.&lt;rule&gt;.mode</c>. A rule's <c>mode</c> wins over its <c>enabled</c>, so without the second key a
    /// repository could turn a rule that the organisation locked on (or off) through <c>enabled</c> on or off again with <c>mode</c>. A repository <c>mode</c> under
    /// such a lock is removed and counts as a violation of <c>prHygiene.&lt;rule&gt;.mode</c>. Names match without regard to case.
    /// </summary>
    public static IReadOnlyList<string> EffectiveLocks(IReadOnlyList<string> locked)
    {
        var result = new List<string>(locked);
        foreach (var key in locked)
        {
            var segments = key.Split('.');
            if (segments.Length != 3
                || !string.Equals(segments[0], "prHygiene", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(segments[2], "enabled", StringComparison.OrdinalIgnoreCase))
                continue;
            var implied = $"{segments[0]}.{segments[1]}.mode";
            if (!result.Any(k => string.Equals(k, implied, StringComparison.OrdinalIgnoreCase)))
                result.Add(implied);
        }
        return result;
    }

    /// <summary>Removes <paramref name="segments"/> from <paramref name="node"/> and returns whether anything was removed. A value of the wrong shape on the way (a scalar where a map is needed) is removed whole, because it would replace the map that holds the locked key.</summary>
    private static bool RemoveLocked(Dictionary<string, object> node, string[] segments, int index)
    {
        var removed = false;
        foreach (var key in node.Keys.Where(k => string.Equals(k, segments[index], StringComparison.OrdinalIgnoreCase)).ToList())
        {
            if (index == segments.Length - 1)
            {
                node.Remove(key);
                removed = true;
            }
            else if (node[key] is Dictionary<string, object> child)
            {
                if (RemoveLocked(child, segments, index + 1))
                    removed = true;
            }
            else
            {
                node.Remove(key);
                removed = true;
            }
        }
        return removed;
    }

    private static Dictionary<string, object> Merge(Dictionary<string, object> lower, Dictionary<string, object> upper)
    {
        var result = new Dictionary<string, object>(lower, StringComparer.Ordinal);
        foreach (var kv in upper)
        {
            result[kv.Key] = lower.TryGetValue(kv.Key, out var lowerValue)
                && lowerValue is Dictionary<string, object> lowerMap
                && kv.Value is Dictionary<string, object> upperMap
                ? Merge(lowerMap, upperMap)
                : kv.Value;
        }
        return result;
    }

    private static string TooComplexReason => $"the file's {PolicyYamlBudget.Reason}";

    private sealed class Budget
    {
        public int Nodes;
    }

    /// <summary>
    /// Copies a deserialised map into string-keyed dictionaries and lists, dropping null values (a null key is ignored by the loaders).
    /// YamlDotNet returns one object for every occurrence of an alias, and the copy expands each occurrence, so the copy is bounded:
    /// more than <see cref="MaxNodes"/> nodes or more than <see cref="MaxDepth"/> levels throws <see cref="PolicyYamlTooComplexException"/>.
    /// </summary>
    private static Dictionary<string, object> NormaliseMap(System.Collections.IDictionary source, Budget budget, int depth)
    {
        if (depth > MaxDepth)
            throw new PolicyYamlTooComplexException();
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in source)
        {
            var key = entry.Key?.ToString();
            if (key == null)
                continue;
            if (++budget.Nodes > MaxNodes)
                throw new PolicyYamlTooComplexException();
            var value = NormaliseValue(entry.Value, budget, depth + 1);
            if (value != null)
                result[key] = value;
        }
        return result;
    }

    private static object? NormaliseValue(object? value, Budget budget, int depth)
    {
        switch (value)
        {
            case null:
                return null;
            case string:
                return value;
            case System.Collections.IDictionary map:
                return NormaliseMap(map, budget, depth);
            case System.Collections.IEnumerable sequence:
                if (depth > MaxDepth)
                    throw new PolicyYamlTooComplexException();
                var list = new List<object>();
                foreach (var item in sequence)
                {
                    if (++budget.Nodes > MaxNodes)
                        throw new PolicyYamlTooComplexException();
                    var normalised = NormaliseValue(item, budget, depth + 1);
                    if (normalised != null)
                        list.Add(normalised);
                }
                return list;
            default:
                return value;
        }
    }

    private static bool IsKnownKey(string[] segments) => segments.Length > 0 && Resolves(PolicySchema.Root.Children!, segments, 0);

    private static bool Resolves(IReadOnlyList<PolicyNode> children, string[] segments, int index)
    {
        var child = children.FirstOrDefault(c => string.Equals(c.Name, segments[index], StringComparison.Ordinal));
        return child != null && ResolvesBelow(child, segments, index + 1);
    }

    private static bool ResolvesBelow(PolicyNode node, string[] segments, int next)
    {
        if (next == segments.Length)
            return true;
        switch (node.Kind)
        {
            case PolicyKind.Object:
                return Resolves(node.Children!, segments, next);
            case PolicyKind.NamedObjects:
                // The next segment is a free-form name; keys of the entry may follow it.
                return next + 1 == segments.Length || Resolves(node.Children!, segments, next + 1);
            case PolicyKind.StringMap:
            case PolicyKind.ListMap:
                return next + 1 == segments.Length;
            default:
                return false;
        }
    }
}
