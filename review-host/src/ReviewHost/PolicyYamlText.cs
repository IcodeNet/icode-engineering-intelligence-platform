using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ReviewHost.Core;

namespace ReviewHost;

/// <summary>
/// Hides what looks like a credential before a policy value is printed: the value of a key whose name says it holds one, a known token shape, a credential in a URL or a connection string,
/// and a long mixed run of letters and digits. It also strips control characters and cuts long text. It is for display only; the policy itself is never changed.
/// </summary>
public static class PolicySecretMasker
{
    /// <summary>What replaces a hidden value.</summary>
    public const string Mask = "***";

    /// <summary>The longest text printed for one value, in characters.</summary>
    public const int MaxLength = 200;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // These shapes are separate from the secretScan patterns on purpose. The masker hides values of a policy that is being printed (--explain-policy) and of the notes about it,
    // including a policy that is invalid or whose secretScan section is not loaded, so it cannot depend on that section. It also masks shapes the scan does not look for
    // (connection strings, credentials in a URL, a bearer token, a long mixed run) and is deliberately broader than the patterns: a false mask costs a display value, a miss prints a credential.
    private static readonly Regex[] Shapes =
    [
        new(@"AKIA[0-9A-Z]{16}", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"gh[pousr]_[A-Za-z0-9]{20,}", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"github_pat_[A-Za-z0-9_]{20,}", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"xox[abprs]-[A-Za-z0-9-]{10,}", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"sk-[A-Za-z0-9_-]{16,}", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"bearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout),
        new(@"(accountkey|sharedaccesskey|password|pwd|secret)\s*=\s*[^;\s]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout),
        new(@"(?<=://)[^/@\s]+(?=@)", RegexOptions.CultureInvariant, MatchTimeout),
        new(@"(?<=[?&](token|access_token|key|apikey|api_key|sig|signature|code|password)=)[^&\s#]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout),
        new(@"(?=[A-Za-z0-9]*[0-9])(?=[A-Za-z0-9]*[A-Za-z])[A-Za-z0-9]{32,}", RegexOptions.CultureInvariant, MatchTimeout)
    ];

    private static readonly Regex KeyLike = new(
        @"(secret|passw(or)?d|credential|connectionstring|api[-_]?key|access[-_]?key|private[-_]?key|(token|key|pat)$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex NotSecret = new(@"^(true|false|yes|no|on|off|null|\d+([.,]\d+)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>
    /// The text to print for <paramref name="value"/> under the key <paramref name="keyName"/> (the last segment; empty for a key or a plain note). A key whose name says it holds a credential
    /// hides any value but a boolean or a number.
    /// </summary>
    public static string Clean(string keyName, string value)
    {
        try
        {
            var text = PolicyLoader.StripUnsafeCharacters(value).Trim();
            if (text.Length > 0 && KeyLike.IsMatch(keyName) && !NotSecret.IsMatch(text))
                return Mask;
            text = ReplaceShapes(text);
            return text.Length <= MaxLength ? text : text[..MaxLength] + "...";
        }
        catch (RegexMatchTimeoutException)
        {
            return Mask;
        }
    }

    /// <summary>A note or message with control characters stripped and credential shapes hidden; the text is not cut.</summary>
    public static string Hide(string text)
    {
        try
        {
            return ReplaceShapes(PolicyLoader.StripUnsafeCharacters(text));
        }
        catch (RegexMatchTimeoutException)
        {
            return Mask;
        }
    }

    private static string ReplaceShapes(string text)
    {
        foreach (var shape in Shapes)
            text = shape.Replace(text, Mask);
        return text;
    }
}

/// <summary>Writes a policy map as YAML for display, with a comment after each value that names the layer that set it. Scalars go through <see cref="PolicySecretMasker"/>.</summary>
public static class PolicyYamlText
{
    private static readonly Regex Plain = new(@"^[A-Za-z0-9_][A-Za-z0-9_.\-/]*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// The YAML of <paramref name="effective"/>. A value that sits at a key of the schema is followed by <c># base</c>, <c># org</c> or <c># repo</c> (with <c>(locked)</c> when the organisation policy
    /// locks it); the items of a list of maps carry no comment of their own, because the list key does.
    /// </summary>
    public static string Render(Dictionary<string, object> effective, PolicyLayers layers)
    {
        var sb = new StringBuilder();
        WriteMap(sb, effective, new List<string>(), 0, layers);
        return sb.ToString();
    }

    private static void WriteMap(StringBuilder sb, Dictionary<string, object> map, List<string> path, int indent, PolicyLayers? layers)
    {
        var pad = new string(' ', indent);
        foreach (var entry in map)
        {
            path.Add(entry.Key);
            var name = Scalar("", entry.Key);
            switch (entry.Value)
            {
                case Dictionary<string, object> child when child.Count > 0:
                    sb.Append(pad).Append(name).Append(":\n");
                    WriteMap(sb, child, path, indent + 2, layers);
                    break;
                case Dictionary<string, object>:
                    sb.Append(pad).Append(name).Append(": {}").Append(Annotation(path, layers)).Append('\n');
                    break;
                case List<object> list when list.Count > 0:
                    sb.Append(pad).Append(name).Append(':').Append(Annotation(path, layers)).Append('\n');
                    WriteList(sb, list, entry.Key, indent + 2);
                    break;
                case List<object>:
                    sb.Append(pad).Append(name).Append(": []").Append(Annotation(path, layers)).Append('\n');
                    break;
                default:
                    sb.Append(pad).Append(name).Append(": ").Append(Scalar(entry.Key, Text(entry.Value))).Append(Annotation(path, layers)).Append('\n');
                    break;
            }
            path.RemoveAt(path.Count - 1);
        }
    }

    private static void WriteList(StringBuilder sb, List<object> list, string keyName, int indent)
    {
        var pad = new string(' ', indent);
        foreach (var item in list)
        {
            switch (item)
            {
                case Dictionary<string, object> map when map.Count > 0:
                    var inner = new StringBuilder();
                    WriteMap(inner, map, new List<string>(), indent + 2, null);
                    sb.Append(pad).Append("- ").Append(inner.ToString(indent + 2, inner.Length - (indent + 2)));
                    break;
                case Dictionary<string, object>:
                    sb.Append(pad).Append("- {}\n");
                    break;
                case List<object>:
                    sb.Append(pad).Append("- [...]\n");
                    break;
                default:
                    sb.Append(pad).Append("- ").Append(Scalar(keyName, Text(item))).Append('\n');
                    break;
            }
        }
    }

    private static string Annotation(List<string> path, PolicyLayers? layers)
    {
        if (layers == null)
            return "";
        var layer = PolicyOrigins.Of(path, layers, out var locked);
        return $"  # {layer}{(locked ? " (locked)" : "")}";
    }

    private static string Text(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    /// <summary>A scalar as YAML: plain when that reads back as the same text, double-quoted otherwise. The value is passed through <see cref="PolicySecretMasker.Clean"/> first.</summary>
    private static string Scalar(string keyName, string value)
    {
        var text = PolicySecretMasker.Clean(keyName, value);
        if (text.Length > 0 && Plain.IsMatch(text) && !text.Equals("null", StringComparison.OrdinalIgnoreCase))
            return text;
        return "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}
