// Splits one source line into its code and its string literals for the portability check, so an API name inside a string or a comment is not read
// as a call, and a drive letter in a comment is not read as a path.

using System.Collections.Generic;
using System.Text;

namespace ReviewHost.Skills.Portability;

/// <summary>
/// One line read for the portability check. <see cref="Code"/> is the line up to its trailing comment with the text inside each string literal
/// replaced by spaces; <see cref="Text"/> is the line up to its trailing comment, strings kept; <see cref="Literals"/> holds the text of each string
/// literal, without its quotes. A string or comment that runs on to the next line is not followed.
/// </summary>
internal sealed class PortabilityLine
{
    public string Code { get; }
    public string Text { get; }
    public IReadOnlyList<string> Literals { get; }

    private PortabilityLine(string code, string text, IReadOnlyList<string> literals)
    {
        Code = code;
        Text = text;
        Literals = literals;
    }

    /// <summary>Reads <paramref name="line"/> as code of <paramref name="language"/>.</summary>
    public static PortabilityLine Read(string line, PortabilityLanguage language)
    {
        var reader = new Reader(line, language);
        reader.Run();
        return new PortabilityLine(reader.Code.ToString(), line[..reader.End], reader.Literals);
    }

    private sealed class Reader(string line, PortabilityLanguage language)
    {
        private readonly string _marker = PortabilityPatterns.CommentMarker(language);
        private int _i;

        public StringBuilder Code { get; } = new();
        public List<string> Literals { get; } = [];
        public int End { get; private set; } = line.Length;

        public void Run()
        {
            while (_i < line.Length)
            {
                if (string.CompareOrdinal(line, _i, _marker, 0, _marker.Length) == 0)
                {
                    End = _i;
                    return;
                }
                if (IsQuote(line[_i]))
                    ReadString();
                else
                    Code.Append(line[_i++]);
            }
        }

        private static bool IsQuote(char c) => c is '"' or '\'' or '`';

        // A C# verbatim string (@"..." or $@"..."), where a backslash is text and "" is a quote.
        private bool Verbatim() =>
            language == PortabilityLanguage.CSharp && line[_i] == '"' && _i > 0 && (line[_i - 1] == '@' || (_i > 1 && line[_i - 2] == '@' && line[_i - 1] == '$'));

        private void ReadString()
        {
            var quote = line[_i];
            var verbatim = Verbatim();
            Code.Append(quote);
            var start = ++_i;
            var text = new StringBuilder();
            while (_i < line.Length && !AtClose(quote, verbatim, text))
                _i++;
            Literals.Add(text.ToString());
            Code.Append(' ', _i - start);
            if (_i < line.Length)
                Code.Append(line[_i++]);
        }

        // True at the closing quote. Moves past an escape (a backslash and its character, or "" in a verbatim string) and keeps the text.
        private bool AtClose(char quote, bool verbatim, StringBuilder text)
        {
            var c = line[_i];
            if (verbatim && c == '"' && _i + 1 < line.Length && line[_i + 1] == '"')
                return Escape(text, '"');
            if (!verbatim && c == '\\' && _i + 1 < line.Length)
                return Escape(text, line[_i + 1], c);
            if (c == quote)
                return true;
            text.Append(c);
            return false;
        }

        private bool Escape(StringBuilder text, char second, char? first = null)
        {
            if (first is { } f)
                text.Append(f);
            text.Append(second);
            _i++;
            return false;
        }
    }
}
