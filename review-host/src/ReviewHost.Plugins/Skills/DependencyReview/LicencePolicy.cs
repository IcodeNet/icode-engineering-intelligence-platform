// Checks a licence as a lockfile gives it (an SPDX identifier or expression, such as "MIT" or "(MIT OR Apache-2.0)") against the
// allowed and denied licences of the dependencyReview policy section.

namespace ReviewHost.Skills.DependencyReview;

/// <summary>What the policy says about one package's licence.</summary>
public enum LicenceVerdict
{
    /// <summary>The lockfile gives no licence.</summary>
    Unknown,
    /// <summary>The lockfile gives text that is not an SPDX licence expression (for example <c>SEE LICENSE IN LICENSE.md</c>).</summary>
    Unreadable,
    /// <summary>The licence is allowed: it is not denied and, when there is an allowed list, it is on it.</summary>
    Allowed,
    /// <summary>There is an allowed list and the licence is not on it.</summary>
    NotAllowed,
    /// <summary>The licence is on the denied list.</summary>
    Denied,
}

/// <summary>
/// Reads an SPDX licence expression (identifiers joined by <c>OR</c>, <c>AND</c> and <c>WITH</c>, with brackets) and checks it against the policy lists.
/// A choice (<c>A OR B</c>) is as good as its best side, because the user may pick either licence; a combination (<c>A AND B</c>) is as bad as its worst
/// side, because both apply. <c>A WITH exception</c> is checked as <c>A</c>. Identifiers are matched exactly, letter case ignored, so
/// <c>GPL-3.0-only</c> and <c>GPL-3.0-or-later</c> are different entries. Deprecated GNU identifiers are read as their current form first
/// (see <see cref="Canonical"/>), in the lockfile and in the policy lists alike. npm's <see cref="Unlicensed"/> is not a licence but the owner's word that
/// no licence is granted, so it is never allowed by default (see <see cref="Check"/>).
/// </summary>
public sealed class LicencePolicy
{
    /// <summary>Longest licence text read, in characters. Real SPDX expressions are a few dozen characters; longer text is reported as unreadable.</summary>
    public const int MaxExpressionLength = 200;

    /// <summary>Deepest bracket nesting read. Real expressions use one or two levels; the cap keeps a crafted value from recursing without end.</summary>
    public const int MaxNesting = 8;

    /// <summary>
    /// npm's value for a package whose owner grants nobody a licence to use it (all rights reserved), written alone as <c>"license": "UNLICENSED"</c>.
    /// It is not the SPDX licence <c>Unlicense</c>, which puts code in the public domain.
    /// </summary>
    public const string Unlicensed = "UNLICENSED";

    private readonly HashSet<string> _allowed;
    private readonly HashSet<string> _denied;

    /// <summary>A policy with the given allowed list (empty: every licence that is not denied is allowed) and denied list.</summary>
    public LicencePolicy(IEnumerable<string> allowed, IEnumerable<string> denied)
    {
        _allowed = new HashSet<string>(allowed.Select(Canonical), StringComparer.OrdinalIgnoreCase);
        _denied = new HashSet<string>(denied.Select(Canonical), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True when the policy has an allowed list, so a licence that is not known cannot be shown to be allowed.</summary>
    public bool HasAllowedList => _allowed.Count > 0;

    /// <summary>True when the policy has any licence list at all.</summary>
    public bool IsEmpty => _allowed.Count == 0 && _denied.Count == 0;

    /// <summary>True when <paramref name="licence"/> is npm's <see cref="Unlicensed"/> on its own, letter case ignored.</summary>
    public static bool IsUnlicensed(string? licence) => string.Equals(licence?.Trim(), Unlicensed, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The verdict for <paramref name="licence"/>, the text a lockfile gives (null when it gives none). <see cref="Unlicensed"/> on its own is denied when the
    /// denied list names it and allowed when the allowed list names it; otherwise it is allowed only when the policy has no licence list at all, and not
    /// allowed when it has either list, because it grants no right to use the package. Inside an expression it is unreadable, as npm writes it only alone.
    /// </summary>
    public LicenceVerdict Check(string? licence)
    {
        if (string.IsNullOrWhiteSpace(licence))
            return LicenceVerdict.Unknown;
        if (licence.Length > MaxExpressionLength)
            return LicenceVerdict.Unreadable;
        if (IsUnlicensed(licence))
        {
            if (_denied.Contains(Unlicensed))
                return LicenceVerdict.Denied;
            return _allowed.Contains(Unlicensed) || IsEmpty ? LicenceVerdict.Allowed : LicenceVerdict.NotAllowed;
        }
        var tokens = Tokenise(licence);
        if (tokens == null || tokens.Any(IsUnlicensed))
            return LicenceVerdict.Unreadable;
        var position = 0;
        var verdict = ParseOr(tokens, ref position, 0);
        return verdict == null || position != tokens.Count ? LicenceVerdict.Unreadable : verdict.Value;
    }

    private static List<string>? Tokenise(string text)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            if (c is '(' or ')')
            {
                tokens.Add(c.ToString());
                i++;
                continue;
            }
            var start = i;
            while (i < text.Length && IsIdentifierChar(text[i]))
                i++;
            if (i == start)
                return null;
            tokens.Add(text[start..i]);
        }
        return tokens;
    }

    // SPDX identifiers use letters, digits, '.', '-' and '+'; LicenseRef- and DocumentRef- references add ':'.
    private static bool IsIdentifierChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or ':';

    private static bool IsOperator(string token, string op) => string.Equals(token, op, StringComparison.OrdinalIgnoreCase);

    private LicenceVerdict? ParseOr(List<string> tokens, ref int position, int depth)
    {
        var left = ParseAnd(tokens, ref position, depth);
        while (left != null && position < tokens.Count && IsOperator(tokens[position], "OR"))
        {
            position++;
            var right = ParseAnd(tokens, ref position, depth);
            if (right == null)
                return null;
            left = Best(left.Value, right.Value);
        }
        return left;
    }

    private LicenceVerdict? ParseAnd(List<string> tokens, ref int position, int depth)
    {
        var left = ParseTerm(tokens, ref position, depth);
        while (left != null && position < tokens.Count && IsOperator(tokens[position], "AND"))
        {
            position++;
            var right = ParseTerm(tokens, ref position, depth);
            if (right == null)
                return null;
            left = Worst(left.Value, right.Value);
        }
        return left;
    }

    // One term: a bracketed expression, or a licence identifier with an optional "WITH exception". Null when the tokens do not make one.
    private LicenceVerdict? ParseTerm(List<string> tokens, ref int position, int depth)
    {
        if (position >= tokens.Count)
            return null;
        var token = tokens[position];
        if (token == "(")
            return ParseGroup(tokens, ref position, depth);
        if (IsBracketOrOperator(token))
            return null;
        position++;
        return SkipException(tokens, ref position) ? Leaf(token) : null;
    }

    // A bracketed expression that starts at position, which holds "(". Null when it nests deeper than MaxNesting or is not closed.
    private LicenceVerdict? ParseGroup(List<string> tokens, ref int position, int depth)
    {
        if (depth >= MaxNesting)
            return null;
        position++;
        var inner = ParseOr(tokens, ref position, depth + 1);
        if (inner == null || position >= tokens.Count || tokens[position] != ")")
            return null;
        position++;
        return inner;
    }

    // Steps over "WITH exception" after an identifier, when it is there. False when WITH is not followed by an exception name. The exception
    // adds rights, so the licence is checked as the identifier before WITH.
    private static bool SkipException(List<string> tokens, ref int position)
    {
        if (position >= tokens.Count || !IsOperator(tokens[position], "WITH"))
            return true;
        position++;
        if (position >= tokens.Count || IsBracketOrOperator(tokens[position]))
            return false;
        position++;
        return true;
    }

    // True for a bracket or one of the operators OR, AND and WITH, none of which can be a licence or exception name.
    private static bool IsBracketOrOperator(string token) =>
        token is "(" or ")" || IsOperator(token, "OR") || IsOperator(token, "AND") || IsOperator(token, "WITH");

    // GNU licence identifiers that SPDX has deprecated. Many packages still give them, so each is read as its current form:
    // the bare name as "-only" and the name with "+" as "-or-later".
    private static readonly HashSet<string> DeprecatedGnuIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "GPL-1.0", "GPL-2.0", "GPL-3.0", "LGPL-2.0", "LGPL-2.1", "LGPL-3.0", "AGPL-1.0", "AGPL-3.0", "GFDL-1.1", "GFDL-1.2", "GFDL-1.3",
    };

    /// <summary>
    /// The current SPDX form of <paramref name="id"/>: a deprecated GNU identifier such as <c>GPL-3.0</c> becomes <c>GPL-3.0-only</c>, and
    /// <c>GPL-3.0+</c> becomes <c>GPL-3.0-or-later</c>. Any other identifier is returned as given.
    /// </summary>
    public static string Canonical(string id)
    {
        var trimmed = id.Trim();
        if (trimmed.EndsWith('+') && DeprecatedGnuIds.Contains(trimmed[..^1]))
            return trimmed[..^1] + "-or-later";
        return DeprecatedGnuIds.Contains(trimmed) ? trimmed + "-only" : trimmed;
    }

    private LicenceVerdict Leaf(string id)
    {
        id = Canonical(id);
        if (_denied.Contains(id))
            return LicenceVerdict.Denied;
        if (_allowed.Count > 0 && !_allowed.Contains(id))
            return LicenceVerdict.NotAllowed;
        return LicenceVerdict.Allowed;
    }

    private static int Rank(LicenceVerdict v) => v switch
    {
        LicenceVerdict.Allowed => 0,
        LicenceVerdict.NotAllowed => 1,
        _ => 2,
    };

    private static LicenceVerdict Best(LicenceVerdict a, LicenceVerdict b) => Rank(a) <= Rank(b) ? a : b;

    private static LicenceVerdict Worst(LicenceVerdict a, LicenceVerdict b) => Rank(a) >= Rank(b) ? a : b;
}
