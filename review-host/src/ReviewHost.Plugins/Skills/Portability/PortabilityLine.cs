// Splits one source line into its code and its string literals for the portability check, so an API name inside a string or a comment is not read
// as a call, and a drive letter in a comment is not read as a path.

using System.Collections.Generic;
using System.Text;

namespace ReviewHost.Skills.Portability;

/// <summary>
/// One line read for the portability check. <see cref="Code"/> is the line without its comments, with the text inside each string literal replaced
/// by spaces; <see cref="Text"/> is the line without its comments, strings kept; <see cref="Literals"/> holds the text of each string literal,
/// without its quotes. A comment is a trailing <c>//</c> comment (<c>#</c> in Python) or a <c>/* ... */</c> block comment (not in Python), which
/// gives one space in <see cref="Code"/> and <see cref="Text"/>. A block comment can run on to later lines: <see cref="EndsInBlockComment"/> says
/// that it is still open at the end of the line, and the next line is read with <c>inBlockComment</c> set. A string that runs on to the next line
/// is not followed.
/// </summary>
internal sealed class PortabilityLine
{
    public string Code { get; }
    public string Text { get; }
    public IReadOnlyList<string> Literals { get; }
    public bool EndsInBlockComment { get; }

    private PortabilityLine(string code, string text, IReadOnlyList<string> literals, bool endsInBlockComment)
    {
        Code = code;
        Text = text;
        Literals = literals;
        EndsInBlockComment = endsInBlockComment;
    }

    /// <summary>Reads <paramref name="line"/> as code of <paramref name="language"/>, inside a block comment from an earlier line when <paramref name="inBlockComment"/>.</summary>
    public static PortabilityLine Read(string line, PortabilityLanguage language, bool inBlockComment = false)
    {
        var reader = new Reader(line, language, inBlockComment);
        reader.Run();
        return new PortabilityLine(reader.Code.ToString(), reader.Text.ToString(), reader.Literals, reader.InComment);
    }

    private sealed class Reader(string line, PortabilityLanguage language, bool inComment)
    {
        private readonly string _marker = PortabilityPatterns.CommentMarker(language);
        private readonly bool _blocks = language != PortabilityLanguage.Python;
        private int _i;

        public StringBuilder Code { get; } = new();
        public StringBuilder Text { get; } = new();
        public List<string> Literals { get; } = [];
        public bool InComment { get; private set; } = inComment;

        public void Run()
        {
            if (InComment)
                SkipComment();
            while (_i < line.Length)
            {
                if (At(_marker))
                    return;
                if (_blocks && At("/*"))
                {
                    _i += 2;
                    SkipComment();
                }
                else if (IsQuote(line[_i]))
                    ReadString();
                else
                    Append(line[_i++]);
            }
        }

        private bool At(string token) => string.CompareOrdinal(line, _i, token, 0, token.Length) == 0;

        private void Append(char c)
        {
            Code.Append(c);
            Text.Append(c);
        }

        // Moves past the end of a block comment, which counts as one space, or to the end of the line when the comment stays open.
        private void SkipComment()
        {
            var end = line.IndexOf("*/", _i, System.StringComparison.Ordinal);
            InComment = end < 0;
            _i = InComment ? line.Length : end + 2;
            if (!InComment)
                Append(' ');
        }

        private static bool IsQuote(char c) => c is '"' or '\'' or '`';

        // A C# verbatim string (@"..." or $@"..."), where a backslash is text and "" is a quote.
        private bool Verbatim() =>
            language == PortabilityLanguage.CSharp && line[_i] == '"' && _i > 0 && (line[_i - 1] == '@' || (_i > 1 && line[_i - 2] == '@' && line[_i - 1] == '$'));

        private void ReadString()
        {
            var open = _i;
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
            Text.Append(line, open, _i - open);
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
