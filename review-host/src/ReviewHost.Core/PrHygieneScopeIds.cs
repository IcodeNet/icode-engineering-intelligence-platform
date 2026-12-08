using System.Text;

namespace ReviewHost.Core;

/// <summary>
/// The fixed ids of the <c>prHygiene.scope</c> check. They live in <c>ReviewHost.Core</c> because the baseline decisions reader must know the one finding that
/// no dismissal applies to, <see cref="OutOfScopeId"/>, and the PrHygiene check (which is in another assembly) writes the same strings.
/// </summary>
public static class PrHygieneScopeIds
{
    /// <summary>Rule of the three scope findings: <c>PrHygiene-Scope</c>, the policy key <c>prHygiene.scope</c>.</summary>
    public const string Rule = "PrHygiene-Scope";
    /// <summary>
    /// Finding id: a changed file matches no declared area. It names a file but cannot be dismissed: a dismissal covers the rule in that file for every later
    /// pull request, so it would silence the check for the file for good. The only way past it is the one-pull-request override of the <c>scope</c> check.
    /// </summary>
    public const string OutOfScopeId = "PrHygiene-OutOfScope";
    /// <summary>Finding id: a declared name is not an area of <c>templates.areas</c>.</summary>
    public const string UnknownAreaId = "PrHygiene-ScopeUnknownArea";
    /// <summary>Finding id: <c>prHygiene.scope.requireDeclared</c> is true and the pull request declares no area.</summary>
    public const string MissingId = "PrHygiene-ScopeMissing";

    /// <summary>
    /// True when <paramref name="id"/> or <paramref name="rule"/> names the out-of-scope finding or its rule, however it is written: invisible characters and white
    /// space are removed, letter case is ignored, and the separators <c>-</c>, <c>_</c> and <c>.</c> do not matter, so <c>prhygiene_OUT-of-scope</c> and
    /// <c>PrHygiene-Out&#8203;OfScope</c> count. The rule <c>PrHygiene-Scope</c> counts too, which covers every finding of the check. Decisions are matched by
    /// fingerprint, so this is a second lock: a finding of the check is never dismissed, whatever the decisions file says about it.
    /// </summary>
    public static bool IsOutOfScope(string? id, string? rule) => Matches(id) || Matches(rule);

    private static bool Matches(string? text)
    {
        var key = Key(text);
        return key is "prhygieneoutofscope" or "prhygienescope";
    }

    /// <summary>The comparison key of a finding id or an alias: letters and digits only, in lower case, after invisible characters are removed.</summary>
    internal static string Key(string? text)
    {
        var plain = TextNormaliser.StripInvisibleCharacters(text).Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(plain.Length);
        foreach (var c in plain)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}
