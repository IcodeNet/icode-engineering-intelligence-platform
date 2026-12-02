using ReviewHost.Core;

namespace ReviewHost;

/// <summary>The three policy layers as maps, plus the dotted keys that the organisation policy locks.</summary>
/// <param name="Base">The EIP base policy.</param>
/// <param name="Organisation">The organisation policy without <c>locked</c>, <c>lockPresets</c> and <c>lockViolation</c>, or null when no organisation layer applies.</param>
/// <param name="Repository">The repository policy as the run reads it (empty when it is missing or refused).</param>
/// <param name="Locked">The keys the organisation policy locks.</param>
public sealed record PolicyLayers(
    Dictionary<string, object> Base,
    Dictionary<string, object>? Organisation,
    Dictionary<string, object> Repository,
    IReadOnlyList<string> Locked);

/// <summary>Names the layer that set a key of the effective policy, and the keys that no layer sets.</summary>
public static class PolicyOrigins
{
    /// <summary>The EIP base policy set the value.</summary>
    public const string BaseLayer = "base";

    /// <summary>The organisation policy set the value.</summary>
    public const string OrgLayer = "org";

    /// <summary>The repository policy set the value.</summary>
    public const string RepoLayer = "repo";

    /// <summary>
    /// The layer that set the value at <paramref name="segments"/> in the effective policy. With an organisation layer the merge is key by key, so the highest layer that holds the key wins,
    /// and the repository layer is skipped for a locked key (the host removes it before the merge). Without one the merge is per section, so a section that the repository policy holds
    /// comes whole from it. <paramref name="locked"/> is true when the organisation policy locks the key.
    /// </summary>
    public static string Of(IReadOnlyList<string> segments, PolicyLayers layers, out bool locked)
    {
        locked = false;
        if (segments.Count == 0)
            return BaseLayer;

        if (layers.Organisation == null)
            return layers.Repository.ContainsKey(segments[0]) ? RepoLayer : BaseLayer;

        locked = IsLocked(segments, layers.Locked);
        if (!locked && Has(layers.Repository, segments))
            return RepoLayer;
        return Has(layers.Organisation, segments) ? OrgLayer : BaseLayer;
    }

    /// <summary>True when a lock entry is the key itself or a section above it. Names match without regard to case, as the host removes locked keys.</summary>
    public static bool IsLocked(IReadOnlyList<string> segments, IReadOnlyList<string> locked)
    {
        foreach (var entry in locked)
        {
            var lockSegments = entry.Split('.');
            if (lockSegments.Length > segments.Count)
                continue;
            var covers = true;
            for (var i = 0; i < lockSegments.Length; i++)
            {
                if (!string.Equals(lockSegments[i], segments[i], StringComparison.OrdinalIgnoreCase))
                {
                    covers = false;
                    break;
                }
            }
            if (covers)
                return true;
        }
        return false;
    }

    /// <summary>
    /// The keys of the policy schema that the effective policy does not set, so that the built-in default of the code that reads them applies. A section that is absent as a whole is one
    /// entry that ends in <c>.*</c>. A value of the wrong type is left to the validator.
    /// </summary>
    public static IReadOnlyList<string> UnsetKeys(Dictionary<string, object> effective)
    {
        var result = new List<string>();
        Collect(PolicySchema.Root, "", effective, result);
        return result;
    }

    private static void Collect(PolicyNode node, string path, Dictionary<string, object> present, List<string> result)
    {
        foreach (var child in node.Children!)
        {
            var childPath = path.Length == 0 ? child.Name : $"{path}.{child.Name}";
            if (!present.TryGetValue(child.Name, out var value))
            {
                result.Add(child.Kind == PolicyKind.Object ? childPath + ".*" : childPath);
                continue;
            }
            if (child.Kind == PolicyKind.Object && value is Dictionary<string, object> map)
                Collect(child, childPath, map, result);
        }
    }

    private static bool Has(Dictionary<string, object> layer, IReadOnlyList<string> segments)
    {
        object? node = layer;
        foreach (var segment in segments)
        {
            if (node is Dictionary<string, object> map && map.TryGetValue(segment, out var next))
                node = next;
            else
                return false;
        }
        return true;
    }
}
