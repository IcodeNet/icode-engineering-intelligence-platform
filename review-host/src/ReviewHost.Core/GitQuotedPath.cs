using System.Text;

namespace ReviewHost.Core;

/// <summary>Paths that git writes in C-quoted form in diff headers and file lists.</summary>
public static class GitQuotedPath
{
    /// <summary>
    /// A path as git writes it in a header: a path in double quotes is C-quoted, with <c>\"</c>, <c>\\</c>, <c>\t</c>, <c>\n</c> and the other C escapes and
    /// three-digit octal escapes for the bytes of a UTF-8 name. Such a path is unquoted; any other text is returned as it is. Bytes that are not valid UTF-8 become
    /// the replacement character.
    /// </summary>
    public static string Unquote(string text)
    {
        if (text.Length < 2 || text[0] != '"' || text[^1] != '"')
            return text;
        var bytes = new List<byte>(text.Length);
        for (var i = 1; i < text.Length - 1; i++)
        {
            var c = text[i];
            if (c != '\\' || i + 1 >= text.Length - 1)
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
                continue;
            }
            i += ReadEscape(text, i + 1, bytes);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    // Appends the byte of the escape that starts at text[start] (after the backslash) and returns the characters it used.
    private static int ReadEscape(string text, int start, List<byte> bytes)
    {
        if (start + 2 < text.Length - 1 && IsOctal(text[start]) && IsOctal(text[start + 1]) && IsOctal(text[start + 2]))
        {
            bytes.Add((byte)(((text[start] - '0') * 64 + (text[start + 1] - '0') * 8 + (text[start + 2] - '0')) & 0xFF));
            return 3;
        }
        var c = text[start];
        var b = c switch
        {
            'a' => (byte)7,
            'b' => (byte)8,
            't' => (byte)9,
            'n' => (byte)10,
            'v' => (byte)11,
            'f' => (byte)12,
            'r' => (byte)13,
            _ => (byte)0
        };
        if (b != 0)
            bytes.Add(b);
        else
            bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
        return 1;
    }

    private static bool IsOctal(char c) => c is >= '0' and <= '7';

    /// <summary>The index of the closing quote of the C-quoted text that starts at <paramref name="start"/>, or -1.</summary>
    public static int QuotedEnd(string text, int start)
    {
        for (var i = start + 1; i < text.Length; i++)
        {
            if (text[i] == '\\')
                i++;
            else if (text[i] == '"')
                return i;
        }
        return -1;
    }
}
