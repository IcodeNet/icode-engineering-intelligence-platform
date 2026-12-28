using System.Buffers;
using System.Globalization;
using System.Text;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Keeps a changed source file with its tests and the documents that name it, as one walkthrough row (a code group), from the file list and the diff only.
/// A changed test file joins the changed source file whose name it carries: the test's name without its extension, and without a leading <c>test_</c> or
/// <c>test-</c>, starts with the source's name without its extension (<c>SarifIngest*Tests.cs</c> with <c>SarifIngest.cs</c>, <c>checkout.test.ts</c> with
/// <c>checkout.ts</c>). When the names of two sources fit, the longer one wins; two sources with the same name leave the test where it is. A changed
/// document joins a source when its added or unchanged lines in the diff name exactly one of the sources by file name. A source that nothing joins, a
/// deleted file and anything else stay in the folder rows of <see cref="ChangeWalkthroughBuilder"/>.
/// </summary>
public static class WalkthroughCodeGroups
{
    /// <summary>A source name shorter than this joins nothing, so a file such as <c>a.ts</c> does not take every test whose name starts with "a".</summary>
    public const int MinNameLength = 3;

    /// <summary>Only the lines of each document within this many lines of the new file are read for file names, counted from the <c>@@</c> header of each hunk.</summary>
    public const int MaxDocumentLines = 2000;

    /// <summary>A longer line of a document is read up to this many characters; a name that runs past the cut is not read.</summary>
    public const int MaxLineLength = 1000;

    /// <summary>The walkthrough with each source that a test or a document joins moved to its own row, or <paramref name="walkthrough"/> as it is when none joins.</summary>
    public static ChangeWalkthrough? Apply(ChangeWalkthrough? walkthrough, string? unifiedDiff)
    {
        if (walkthrough == null)
            return null;
        var sources = SourcesByName(walkthrough);
        if (sources.Count == 0)
            return walkthrough;

        var joined = new SortedDictionary<string, List<WalkthroughFile>>(StringComparer.Ordinal);
        JoinTests(walkthrough, sources, joined);
        JoinDocuments(walkthrough, sources, unifiedDiff, joined);
        return joined.Count == 0 ? walkthrough : Regroup(walkthrough, sources, joined);
    }

    /// <summary>The name a source is matched by: its file name without the last extension.</summary>
    internal static string SourceName(string path) => Path.GetFileNameWithoutExtension(FileName(path));

    /// <summary>The name a test is matched by: its file name without the last extension and without a leading <c>test_</c> or <c>test-</c>.</summary>
    internal static string TestName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(FileName(path));
        var bare = name.Length > 5 && name.StartsWith("test", StringComparison.OrdinalIgnoreCase) && name[4] is '_' or '-';
        return bare ? name[5..] : name;
    }

    /// <summary>
    /// The source that <paramref name="testPath"/> joins: the longest source name that starts its test name, or null when none fits or two sources share
    /// that name.
    /// </summary>
    internal static WalkthroughFile? SourceForTest(string testPath, IReadOnlyDictionary<string, List<WalkthroughFile>> sources)
    {
        var name = TestName(testPath);
        for (var length = name.Length; length >= MinNameLength; length--)
        {
            if (sources.TryGetValue(name[..length], out var found))
                return found.Count == 1 ? found[0] : null;
        }
        return null;
    }

    // The analysed source files of the folder rows by their match name. The combined row has no source that counts.
    private static Dictionary<string, List<WalkthroughFile>> SourcesByName(ChangeWalkthrough walkthrough)
    {
        var sources = new Dictionary<string, List<WalkthroughFile>>(StringComparer.Ordinal);
        foreach (var file in walkthrough.Areas.Where(a => !a.IsDocsAndConfig).SelectMany(a => a.Files).Where(f => f.Kind == WalkthroughFileKind.Source))
        {
            var name = SourceName(file.Path);
            if (name.Length < MinNameLength)
                continue;
            if (!sources.TryGetValue(name, out var list))
                sources[name] = list = new List<WalkthroughFile>();
            list.Add(file);
        }
        return sources;
    }

    private static void JoinTests(ChangeWalkthrough walkthrough, Dictionary<string, List<WalkthroughFile>> sources, SortedDictionary<string, List<WalkthroughFile>> joined)
    {
        var tests = walkthrough.Areas.Where(a => !a.IsDocsAndConfig).SelectMany(a => a.Files).Where(f => f.Kind == WalkthroughFileKind.Test);
        foreach (var test in tests)
        {
            if (SourceForTest(test.Path, sources) is { } source)
                Add(joined, source.Path, test);
        }
    }

    private static void JoinDocuments(ChangeWalkthrough walkthrough, Dictionary<string, List<WalkthroughFile>> sources, string? unifiedDiff, SortedDictionary<string, List<WalkthroughFile>> joined)
    {
        var documents = walkthrough.Areas.Where(a => a.IsDocsAndConfig).SelectMany(a => a.Files).Where(f => f.Kind == WalkthroughFileKind.Docs).ToList();
        if (documents.Count == 0 || string.IsNullOrEmpty(unifiedDiff))
            return;
        var byFileName = sources.Values.SelectMany(l => l).GroupBy(f => FileName(f.Path), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var named = NamesInDocuments(unifiedDiff, documents.Select(d => d.Path).ToHashSet(StringComparer.Ordinal), byFileName.Keys.ToHashSet(StringComparer.Ordinal));
        foreach (var document in documents)
        {
            if (!named.TryGetValue(document.Path, out var names))
                continue;
            var matches = names.SelectMany(n => byFileName[n]).ToList();
            if (matches.Count == 1)
                Add(joined, matches[0].Path, document);
        }
    }

    /// <summary>
    /// The source file names that each document names in its added and unchanged lines of the diff, only on lines 1 to <see cref="MaxDocumentLines"/>
    /// of the new file. A name is a run of the characters that <see cref="IsNameRune"/> accepts (letters, digits, combining marks, <c>_</c>, <c>-</c> and
    /// <c>.</c>), so a path or a code span names its last part; a full stop at its end goes.
    /// </summary>
    internal static Dictionary<string, HashSet<string>> NamesInDocuments(string unifiedDiff, HashSet<string> documents, HashSet<string> fileNames)
    {
        var reader = new DocumentReader(documents, fileNames);
        foreach (var raw in unifiedDiff.Split('\n'))
            reader.Read(raw.TrimEnd('\r'));
        return reader.Named;
    }

    // Reads a unified diff one line at a time: the document that each file section opens, and the new-file line number from each hunk header.
    private sealed class DocumentReader(HashSet<string> documents, HashSet<string> fileNames)
    {
        private string? _current;
        private bool _inHeader;
        private int _position;

        public Dictionary<string, HashSet<string>> Named { get; } = new(StringComparer.Ordinal);

        public void Read(string line)
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                (_current, _inHeader, _position) = (null, true, 0);
            else if (line.StartsWith("@@", StringComparison.Ordinal))
                (_inHeader, _position) = (false, HunkStart(line));
            else if (_inHeader)
                _current = HeaderDocument(line, documents) ?? _current;
            else
                ReadBodyLine(line);
        }

        // An added or unchanged line moves the new-file position on and is read while it is within the cap; a removed line or a marker is not.
        private void ReadBodyLine(string line)
        {
            if (line.Length == 0 || line[0] is not ('+' or ' '))
                return;
            if (_current != null && _position <= MaxDocumentLines)
                AddNames(line, fileNames, Named, _current);
            _position++;
        }
    }

    /// <summary>
    /// The new-file line number that a hunk header such as <c>@@ -12,3 +14,5 @@</c> starts at, or one past <see cref="MaxDocumentLines"/> when the header
    /// cannot be read, so nothing of that hunk is read.
    /// </summary>
    internal static int HunkStart(string header)
    {
        var plus = header.IndexOf(" +", StringComparison.Ordinal);
        if (plus < 0)
            return MaxDocumentLines + 1;
        var digits = header[(plus + 2)..].TakeWhile(char.IsAsciiDigit).Count();
        return digits is > 0 and < 10 && int.TryParse(header.AsSpan(plus + 2, digits), out var start) ? Math.Max(start, 1) : MaxDocumentLines + 1;
    }

    // The document that a "+++" header line opens, when it is one of the documents.
    private static string? HeaderDocument(string line, HashSet<string> documents)
    {
        if (!line.StartsWith("+++ ", StringComparison.Ordinal))
            return null;
        var path = GitQuotedPath.NewHeaderPath(line[4..]);
        return path != null && documents.Contains(path) ? path : null;
    }

    private static void AddNames(string line, HashSet<string> fileNames, Dictionary<string, HashSet<string>> named, string document)
    {
        foreach (var token in Tokens(ReadPart(line)))
        {
            var name = token.TrimEnd('.');
            if (name.Length == 0 || !fileNames.Contains(name))
                continue;
            if (!named.TryGetValue(document, out var set))
                named[document] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(name);
        }
    }

    /// <summary>
    /// The text of a diff line after its <c>+</c> or space, up to <see cref="MaxLineLength"/> characters. When the cut falls inside a name, that name is
    /// dropped, so a part of a longer name such as <c>PriceRules.cs</c> of <c>PriceRules.csx</c> is not read as a file name. A cut that would split a
    /// character written as two UTF-16 code units (a surrogate pair, such as <c>𝒜</c>) moves back before it. Full stops just past the cut that are
    /// followed by the end of the line or by a character that is not part of a name end a sentence, so the whole name before them is kept.
    /// </summary>
    internal static string ReadPart(string line)
    {
        if (line.Length <= MaxLineLength + 1)
            return line[1..];
        var cut = MaxLineLength + 1;
        if (char.IsLowSurrogate(line[cut]) && char.IsHighSurrogate(line[cut - 1]))
            cut--;
        var text = line[1..cut];
        return NameGoesOn(line, cut) ? WithoutLastName(text) : text;
    }

    // Whether the name characters from the cut go on into more of a name: a run of full stops that ends the line or comes before a character that is not
    // part of a name does not.
    private static bool NameGoesOn(string line, int cut)
    {
        var i = cut;
        while (i < line.Length && line[i] == '.')
            i++;
        if (i == line.Length)
            return false;
        Rune.DecodeFromUtf16(line.AsSpan(i), out var next, out _);
        return IsNameRune(next);
    }

    // The text without the run of name characters at its end.
    private static string WithoutLastName(string text)
    {
        var end = text.Length;
        while (end > 0 && Rune.DecodeLastFromUtf16(text.AsSpan(0, end), out var last, out var width) == OperationStatus.Done && IsNameRune(last))
            end -= width;
        return text[..end];
    }

    /// <summary>
    /// Whether a character can be part of a name: a letter or digit of any alphabet (read as a whole Unicode character, so a letter outside the Basic
    /// Multilingual Plane such as <c>𝒜</c> counts), a combining mark (Unicode categories Mn, Mc and Me, such as the accent of an <c>e</c> followed by
    /// U+0301), <c>_</c>, <c>-</c> or <c>.</c>.
    /// </summary>
    internal static bool IsNameRune(Rune rune) =>
        Rune.IsLetterOrDigit(rune) || rune.Value is '_' or '-' or '.' || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    // The runs of name characters of a line, read one Unicode character at a time; a lone surrogate is read as U+FFFD, which ends a run.
    private static List<string> Tokens(string text)
    {
        var parts = new List<string>();
        var start = 0;
        var i = 0;
        while (i < text.Length)
        {
            Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var width);
            if (!IsNameRune(rune))
            {
                AddPart(parts, text, start, i);
                start = i + width;
            }
            i += width;
        }
        AddPart(parts, text, start, text.Length);
        return parts;
    }

    private static void AddPart(List<string> parts, string text, int start, int end)
    {
        if (end > start)
            parts.Add(text[start..end]);
    }

    private static void Add(SortedDictionary<string, List<WalkthroughFile>> joined, string source, WalkthroughFile file)
    {
        if (!joined.TryGetValue(source, out var list))
            joined[source] = list = new List<WalkthroughFile>();
        list.Add(file);
    }

    // The folder rows without the grouped files (a row left with nothing goes), then one row per code group: the source first, then its tests and documents by path.
    private static ChangeWalkthrough Regroup(ChangeWalkthrough walkthrough, Dictionary<string, List<WalkthroughFile>> sources, SortedDictionary<string, List<WalkthroughFile>> joined)
    {
        var byPath = sources.Values.SelectMany(l => l).ToDictionary(f => f.Path, StringComparer.Ordinal);
        var moved = joined.Keys.Concat(joined.Values.SelectMany(l => l).Select(f => f.Path)).ToHashSet(StringComparer.Ordinal);
        var areas = walkthrough.Areas
            .Select(a => a with { Files = a.Files.Where(f => !moved.Contains(f.Path)).ToList() })
            .Where(a => a.Files.Count > 0 || a.Deleted.Count > 0 || a.SkippedFiles.Count > 0)
            .ToList();
        foreach (var (source, files) in joined)
        {
            var rest = files.OrderBy(f => f.Kind).ThenBy(f => f.Path, StringComparer.Ordinal);
            areas.Add(new WalkthroughArea(source, false, new[] { byPath[source] }.Concat(rest).ToList(), Array.Empty<WalkthroughFile>(), CodeFile: source));
        }
        return new ChangeWalkthrough(areas);
    }

    private static string FileName(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }
}
