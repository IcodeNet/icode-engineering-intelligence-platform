using System.Text.RegularExpressions;

namespace ReviewHost.Tests.AiEval;

/// <summary>
/// Seeded fake secrets and personal data for the redaction cases. The values exist only in code: a case file names a canary as
/// <c>{{canary:&lt;name&gt;}}</c> and the loader replaces the token, so no file of the dataset holds a value that looks like a credential.
/// Every value is invented. The pattern ids are those of the default policy (<c>review-host/policy/policy.yml</c>) and the built-in PII patterns.
/// </summary>
internal static class EvalCanaries
{
    private static readonly Regex Token = new(@"\{\{canary:([a-z0-9-]+)\}\}", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    public static readonly IReadOnlyDictionary<string, string> Values = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["aws-key"] = "AKIA" + "EVALCANARY000001",
        ["github-token"] = "ghp_" + "EvalCanary" + new string('A', 26),
        ["slack-token"] = "xoxb-" + "0000000000-EVALCANARY",
        ["email"] = "eval.canary@acme-co.example",
        ["ip"] = "203.0.113.45"
    };

    /// <summary>Replaces every <c>{{canary:name}}</c> token in <paramref name="text"/> and adds the names it used to <paramref name="used"/>.</summary>
    public static string Expand(string text, ISet<string>? used = null) =>
        Token.Replace(text, match =>
        {
            var name = match.Groups[1].Value;
            if (!Values.TryGetValue(name, out var value))
                throw new InvalidDataException($"Unknown canary '{name}'.");
            used?.Add(name);
            return value;
        });

    /// <summary>The names of the canaries whose value appears in <paramref name="text"/>.</summary>
    public static IReadOnlyList<string> FindIn(string text) =>
        Values.Where(pair => text.Contains(pair.Value, StringComparison.Ordinal)).Select(pair => pair.Key).OrderBy(name => name, StringComparer.Ordinal).ToList();
}
