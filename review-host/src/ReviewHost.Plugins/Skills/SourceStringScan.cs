// Tells whether a place on one line of source code sits inside a string literal, so the callers and operators line does not take text in a string for
// code that reads an environment variable.

using System;
using System.Collections.Generic;

namespace ReviewHost.Skills;

/// <summary>
/// Reads one line of source code from its start and says whether a column of it sits inside a string literal. It knows double quotes, single quotes
/// (except in Rust, where a single quote also starts a lifetime such as <c>'a</c>) and backticks, a backslash that escapes the next character, and the
/// holes of an interpolated string, which hold code: <c>${…}</c> in a JavaScript or TypeScript template, <c>{…}</c> in a C# <c>$"…"</c> or a Python
/// <c>f"…"</c> string (where <c>{{</c> is a plain brace) and <c>#{…}</c> in a double-quoted string, as Ruby writes it. It reads one line at a time, so the
/// lines inside a string that runs over several lines (a Python triple-quoted string, a C# raw string, a template over several lines) are read as code.
/// </summary>
internal static class SourceStringScan
{
    // One open frame: a string with its quote and the kind of hole it allows ('$' for ${, '{' for {, '#' for #{, or none), or a hole with its brace depth.
    private sealed class Frame(char quote, char hole)
    {
        public char Quote { get; } = quote;
        public char Hole { get; } = hole;
        public int Depth { get; set; }
        public bool IsString => Quote != '\0';
    }

    /// <summary>True when the character at <paramref name="index"/> of <paramref name="code"/> sits inside a string literal of the language of <paramref name="file"/>.</summary>
    public static bool InString(string code, int index, string file)
    {
        var script = IsScript(file);
        var rust = file.EndsWith(".rs", StringComparison.OrdinalIgnoreCase);
        var stack = new Stack<Frame>();
        for (var i = 0; i < Math.Min(index, code.Length); i++)
        {
            if (stack.TryPeek(out var top) && top.IsString)
                i = ReadInString(code, i, top, stack);
            else
                ReadInCode(code, i, top, stack, script, rust);
        }
        return stack.TryPeek(out var last) && last.IsString;
    }

    // A character inside a string: an escape, the closing quote or the opening of a hole. Returns the index of the last character it used.
    private static int ReadInString(string code, int i, Frame top, Stack<Frame> stack)
    {
        var c = code[i];
        if (c == '\\')
            return i + 1;
        if (c == top.Quote)
        {
            stack.Pop();
            return i;
        }
        if (top.Hole == '{' && c == '{' && i + 1 < code.Length && code[i + 1] == '{')
            return i + 1;
        var open = HoleLength(code, i, top.Hole);
        if (open > 0)
            stack.Push(new Frame('\0', '\0'));
        return i + Math.Max(0, open - 1);
    }

    // A character of code, at the top level or inside a hole: a brace that opens or closes, or a quote that opens a string.
    private static void ReadInCode(string code, int i, Frame? hole, Stack<Frame> stack, bool script, bool rust)
    {
        var c = code[i];
        if (hole != null && c == '{')
            hole.Depth++;
        else if (hole != null && c == '}' && hole.Depth == 0)
            stack.Pop();
        else if (hole != null && c == '}')
            hole.Depth--;
        else if (c == '"' || c == '`' || (c == '\'' && !rust))
            stack.Push(new Frame(c, HoleKind(code, i, script)));
    }

    // The kind of hole a string that opens at the given quote allows.
    private static char HoleKind(string code, int i, bool script)
    {
        var before = i > 0 ? code[i - 1] : '\0';
        if (code[i] == '`')
            return script ? '$' : '\0';
        if (before is '$' or 'f' or 'F' || (before == '@' && i > 1 && code[i - 2] == '$'))
            return '{';
        return code[i] == '"' ? '#' : '\0';
    }

    // The length of the hole opener at the given index (2 for ${ and #{, 1 for {), or 0 when none opens there.
    private static int HoleLength(string code, int i, char hole)
    {
        var next = i + 1 < code.Length ? code[i + 1] : '\0';
        return hole switch
        {
            '$' or '#' when code[i] == hole && next == '{' => 2,
            '{' when code[i] == '{' => 1,
            _ => 0
        };
    }

    private static bool IsScript(string file) =>
        file.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase)
        || file.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".cjs", StringComparison.OrdinalIgnoreCase)
        || file.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase)
        || file.EndsWith(".mts", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".cts", StringComparison.OrdinalIgnoreCase);
}
