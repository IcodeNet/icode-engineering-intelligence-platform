using System.Globalization;

namespace ReviewHost.Core;

/// <summary>
/// Checks a policy file against <see cref="PolicySchema"/> and reports unknown sections, unknown keys and values of the
/// wrong type as warning text for <see cref="ConfigFindings.FromWarnings"/>. It never throws and never changes how the
/// loaders read the policy. Boolean text that is not a boolean is reported by <see cref="PolicyLoader.GetBooleanWarnings"/>.
/// Names and values echoed in a message pass through <see cref="PolicyLoader.SanitiseForMessage"/>, because the policy can come from a pull request.
/// </summary>
public static class PolicyValidator
{
    /// <summary>The most problems listed individually; further problems are summarised in one closing warning.</summary>
    public const int MaxWarnings = 20;

    /// <summary>
    /// Returns one warning per problem found in the policy file, at most <see cref="MaxWarnings"/>, followed by one
    /// <c>Policy: N more problems not listed</c> warning when there are more. A missing file produces none.
    /// </summary>
    public static IReadOnlyList<string> Validate(string? policyPath)
    {
        var warnings = new List<string>();
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return warnings;
        try
        {
            var root = PolicyLoader.DeserializeRoot(policyPath);
            CheckObject(PolicySchema.Root, root, "", warnings);
        }
        catch (PolicyYamlTooComplexException)
        {
            warnings.Add($"Policy: its {PolicyYamlBudget.Reason}, so its keys were not checked.");
        }
        catch (Exception)
        {
            warnings.Add("Policy: could not be read as a YAML map, so its keys were not checked.");
        }
        if (warnings.Count > MaxWarnings)
        {
            var more = warnings.Count - MaxWarnings;
            warnings.RemoveRange(MaxWarnings, more);
            warnings.Add($"Policy: {more} more problem{(more == 1 ? "" : "s")} not listed");
        }
        return warnings;
    }

    private static void CheckNode(PolicyNode node, object? value, string path, List<string> warnings)
    {
        if (value == null)
            return;
        switch (node.Kind)
        {
            case PolicyKind.Bool:
                if (IsContainer(value))
                    Expected(path, "a boolean", value, warnings);
                break;
            case PolicyKind.String:
                if (IsContainer(value))
                    Expected(path, "a string", value, warnings);
                break;
            case PolicyKind.Int:
                if (IsContainer(value))
                    Expected(path, "a whole number", value, warnings);
                else if (!int.TryParse(Text(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    warnings.Add($"{path}: '{PolicyLoader.SanitiseForMessage(Text(value))}' is not a whole number; {Outcome(path)}");
                break;
            case PolicyKind.Number:
                if (IsContainer(value))
                    Expected(path, "a number", value, warnings);
                else if (!double.TryParse(Text(value), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    warnings.Add($"{path}: '{PolicyLoader.SanitiseForMessage(Text(value))}' is not a number; {Outcome(path)}");
                break;
            case PolicyKind.StringList:
                if (AsList(value) is not { } strings)
                    Expected(path, "a list", value, warnings);
                else
                    for (var i = 0; i < strings.Count; i++)
                        if (strings[i] != null && IsContainer(strings[i]!))
                            Expected($"{path}[{i}]", "a string", strings[i]!, warnings);
                break;
            case PolicyKind.StringMap:
                if (AsMap(value) is not { } map)
                    Expected(path, "a map", value, warnings);
                else
                    foreach (var kv in map)
                        if (kv.Value != null && IsContainer(kv.Value))
                            Expected($"{path}.{PolicyLoader.SanitiseForMessage(kv.Key)}", "a string", kv.Value!, warnings);
                break;
            case PolicyKind.ListMap:
                if (AsMap(value) is not { } lists)
                {
                    Expected(path, "a map", value, warnings);
                    break;
                }
                foreach (var kv in lists)
                {
                    if (kv.Value == null)
                        continue;
                    var entryPath = $"{path}.{PolicyLoader.SanitiseForMessage(kv.Key)}";
                    if (AsList(kv.Value!) is not { } entries)
                    {
                        Expected(entryPath, "a list", kv.Value!, warnings);
                        continue;
                    }
                    for (var i = 0; i < entries.Count; i++)
                        if (entries[i] != null && IsContainer(entries[i]!))
                            Expected($"{entryPath}[{i}]", "a string", entries[i]!, warnings);
                }
                break;
            case PolicyKind.Object:
                CheckObject(node, value, path, warnings);
                break;
            case PolicyKind.ObjectList:
                if (AsList(value) is not { } items)
                    Expected(path, "a list", value, warnings);
                else
                    for (var i = 0; i < items.Count; i++)
                        if (items[i] != null)
                            CheckObject(node, items[i]!, $"{path}[{i}]", warnings);
                break;
            case PolicyKind.NamedObjects:
                if (AsMap(value) is not { } named)
                    Expected(path, "a map", value, warnings);
                else
                    foreach (var kv in named)
                        if (kv.Value != null)
                            CheckObject(node, kv.Value!, $"{path}.{PolicyLoader.SanitiseForMessage(kv.Key)}", warnings);
                break;
        }
    }

    /// <summary>Checks a map against the keys of <paramref name="node"/>. An empty <paramref name="path"/> is the policy root.</summary>
    private static void CheckObject(PolicyNode node, object value, string path, List<string> warnings)
    {
        if (AsMap(value) is not { } map)
        {
            Expected(path, "a map", value, warnings);
            return;
        }
        var known = node.Children!.ToDictionary(c => c.Name, StringComparer.Ordinal);
        foreach (var kv in map)
        {
            if (known.TryGetValue(kv.Key, out var child))
            {
                CheckNode(child, kv.Value, path.Length == 0 ? child.Name : $"{path}.{child.Name}", warnings);
                continue;
            }
            if (path.Length > 0 && PolicySchema.NoEffectKeys.Contains($"{path}.{kv.Key}"))
            {
                warnings.Add($"{path}.{kv.Key}: has no effect; no check reads it. Remove it; use forbiddenCrossings to declare boundaries.");
                continue;
            }
            var name = PolicyLoader.SanitiseForMessage(kv.Key);
            warnings.Add(path.Length == 0
                ? $"Policy: unknown section '{name}'; ignored"
                : $"{path}.{name}: unknown key; ignored");
        }
    }

    private static void Expected(string path, string expected, object found, List<string> warnings) =>
        warnings.Add($"{path}: expected {expected}, found {Describe(found)}; {Outcome(path)}");

    /// <summary>The governance keys of the AI review: a value that cannot be read ends the AI review for the run (see <see cref="AIConfig.GovernanceInvalid"/>) instead of falling back to a default.</summary>
    private static readonly HashSet<string> GovernancePaths = new(StringComparer.Ordinal)
    {
        "ai.allowedProviders",
        "ai.allowedModels",
        "ai.allowedHosts",
        "ai.maxCostPerRun"
    };

    /// <summary>What happens with an unreadable value at <paramref name="path"/>: the AI review is skipped for a governance key (also for one entry of its list), the default applies otherwise.</summary>
    private static string Outcome(string path)
    {
        var bracket = path.IndexOf('[');
        var key = bracket < 0 ? path : path[..bracket];
        return GovernancePaths.Contains(key) ? "AI review skipped" : "using the default";
    }

    private static string Describe(object value) =>
        AsMap(value) != null ? "a map" : AsList(value) != null ? "a list" : "a single value";

    private static bool IsContainer(object value) => AsMap(value) != null || AsList(value) != null;

    private static string Text(object value) => value.ToString() ?? "";

    private static IReadOnlyList<object?>? AsList(object value) =>
        value is string || AsMap(value) != null ? null : value is IEnumerable<object> seq ? seq.Cast<object?>().ToList() : null;

    private static IReadOnlyDictionary<string, object?>? AsMap(object value)
    {
        switch (value)
        {
            case Dictionary<object, object> d:
                return d.ToDictionary(kv => kv.Key?.ToString() ?? "", kv => (object?)kv.Value);
            case Dictionary<string, object> s:
                return s.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
            default:
                return null;
        }
    }
}
