using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// The names a Python module lists in <c>__all__</c>, its public interface for <c>from module import *</c>. Only a literal list or tuple of strings
/// at module level is read (<c>__all__ = [...]</c>, <c>__all__: list[str] = (...)</c>, and <c>__all__ += [...]</c> or <c>.extend([...])</c> after it);
/// a value built any other way (a comprehension, a call, a name) cannot be read without running the module, so the file has no list.
/// </summary>
internal static class PythonAllNames
{
    // A module-level assignment to __all__, or an addition to it, up to its opening bracket.
    private static readonly Regex Start = new(
        @"^__all__[ \t]*(?:(?::[^=\n]*)?=|\+=|\.extend\()[ \t]*([\[(])",
        RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(1));

    // One string literal with no prefix and no escape: 'name' or "name".
    private static readonly Regex Literal = new(
        @"'([^'\\\n]*)'|""([^""\\\n]*)""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // A comment to the end of its line.
    private static readonly Regex Comment = new(@"#[^\n]*", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The names of the file's <c>__all__</c>, read safely from the checkout; null when it has none, or none that can be read as literals.</summary>
    public static HashSet<string>? Read(string repoRoot, string relativePath)
    {
        var file = SafeFileReader.ReadText(repoRoot, relativePath);
        return file.Status == SafeReadStatus.Ok ? Parse(file.Text) : null;
    }

    /// <summary>The names of <c>__all__</c> in Python source text; null when there is no <c>__all__</c>, or one is not a literal list or tuple of strings.</summary>
    public static HashSet<string>? Parse(string source)
    {
        HashSet<string>? names = null;
        foreach (Match start in Start.Matches(source))
        {
            var close = start.Groups[1].Value == "[" ? ']' : ')';
            var end = source.IndexOf(close, start.Index + start.Length);
            if (end < 0)
                return null;
            var body = Comment.Replace(source[(start.Index + start.Length)..end], "");
            var rest = Literal.Replace(body, "").Replace(",", "");
            if (!string.IsNullOrWhiteSpace(rest))
                return null;
            names ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (Match literal in Literal.Matches(body))
                names.Add(literal.Groups[1].Success ? literal.Groups[1].Value : literal.Groups[2].Value);
        }
        return names;
    }
}
