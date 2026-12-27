namespace ReviewHost.Core;

/// <summary>How SARIF ingest matches a scanner location to a changed file whose name is not valid UTF-8 (<see cref="GitQuotedPath.IsLossy"/>).</summary>
public static partial class SarifIngest
{
    // In a line set, every line counts: the location is the text form of a changed name that is not valid UTF-8.
    private const int AnyLine = int.MinValue;

    /// <summary>
    /// The added line numbers that a location stands for. A scanner writes a changed name that is not valid UTF-8 with U+FFFD in place of the bad bytes,
    /// the form it reads as text (<see cref="GitQuotedPath.DisplayForm"/>), while the diff keys it as git wrote it, so the location cannot be matched to
    /// its lines: every line counts then, so that the result is kept rather than dropped without a word.
    /// </summary>
    private static HashSet<int> LineSet(string file, AddedLines added)
    {
        if (added.Files.Any(f => GitQuotedPath.IsLossy(f) && string.Equals(GitQuotedPath.DisplayForm(f), file, StringComparison.OrdinalIgnoreCase)))
            return [AnyLine];
        var set = added.UnderNameOrSlashForm(file) is { } lines ? new HashSet<int>(lines.Select(l => l.Number)) : [];
        set.UnionWith(MarkedKeyLines(file, added));
        set.UnionWith(added.ByFile.Where(entry => IsReadBackFormOf(entry.Key, file)).SelectMany(entry => entry.Value.Select(l => l.Number)));
        return set;
    }

    /// <summary>
    /// The location that <see cref="NormalizeLocation"/> gives for the URI that EIP's own SARIF output writes for <paramref name="key"/>
    /// (<see cref="SarifWriter.ArtifactUri"/>): the URI decoded, with a backslash read as <c>/</c>.
    /// </summary>
    public static string ReadBackForm(string key) => Uri.UnescapeDataString(SarifWriter.ArtifactUri(key)).Replace('\\', '/');

    /// <summary>
    /// True when <paramref name="key"/> is a name that is not valid UTF-8 whose location, as EIP writes it, reads back as <paramref name="file"/> but would not
    /// be mapped to it by <see cref="PercentEncodedLossyKey"/>. That is a name that also holds a literal <c>%</c> and two hex digits, such as
    /// <c>"src/a%41\377.js"</c>: EIP writes <c>src/a%2541%FF.js</c>, decoding gives <c>src/a%41%FF.js</c>, and reading each <c>%XX</c> there as a byte gives
    /// <c>"src/aA\377.js"</c>, a different name.
    /// </summary>
    private static bool IsReadBackFormOf(string key, string file) =>
        GitQuotedPath.IsLossy(key)
        && string.Equals(ReadBackForm(key), file, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(PercentEncodedLossyKey(file), key, StringComparison.OrdinalIgnoreCase);

    /// <summary>The finding a gating source reports when its results were not fully read, for a cap applied after <see cref="Collect"/>.</summary>
    public static ReviewHost.Contracts.Finding IncompleteSourceFinding(IngestSource source, IReadOnlyList<string> problems) => IncompleteFinding(source, problems);

    /// <summary>
    /// Every changed name whose location, as EIP writes it, reads back as <paramref name="file"/> (<see cref="ReadBackForm"/>), each once.
    /// </summary>
    public static IReadOnlyList<string> NamesReadBackAs(IReadOnlyList<string> changedFiles, string file) =>
        string.IsNullOrEmpty(file)
            ? []
            : changedFiles.Where(f => string.Equals(ReadBackForm(f), file, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// The one changed name that is not valid UTF-8 whose location, as EIP writes it, reads back as <paramref name="file"/> and that
    /// <see cref="PercentEncodedLossyKey"/> does not give (<see cref="IsReadBackFormOf"/>), or null when there is none or more than one.
    /// </summary>
    public static string? LossyKeyReadBackAs(IReadOnlyList<string> changedFiles, string file)
    {
        var matches = changedFiles.Where(f => IsReadBackFormOf(f, file)).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>
    /// The added line numbers of every file keyed with a <c>/</c> in front (<see cref="GitQuotedPath.IsLookalike"/>) whose real name, read with a backslash
    /// as <c>/</c> as a location reads it, is <paramref name="file"/>: a location written for <c>/"\377"</c> as <c>%22%5C377%22</c> decodes to <c>"/377"</c>, which
    /// is also the slash form of the file with the byte 0xFF, so the lines of both count and a result on a line added only in the marked file is kept.
    /// </summary>
    private static IEnumerable<int> MarkedKeyLines(string file, AddedLines added) =>
        added.ByFile
            .Where(entry => GitQuotedPath.IsLookalike(entry.Key) && string.Equals(entry.Key[1..].Replace('\\', '/'), file, StringComparison.OrdinalIgnoreCase))
            .SelectMany(entry => entry.Value.Select(l => l.Number));

    /// <summary>
    /// <paramref name="changedFiles"/> with, after each name that is not valid UTF-8, the form it reads as text (<see cref="GitQuotedPath.DisplayForm"/>),
    /// so a scanner location that writes such a name with U+FFFD counts as a changed file, and the location that EIP's own SARIF output gives for it
    /// once decoded (<see cref="ReadBackForm"/>), so that location counts too when it also holds a literal <c>%</c> and two hex digits.
    /// </summary>
    public static IReadOnlyList<string> WithNamesAsText(IReadOnlyList<string> changedFiles) =>
        changedFiles.Any(GitQuotedPath.IsLossy)
            ? changedFiles.SelectMany(f => GitQuotedPath.IsLossy(f) ? LossyForms(f) : new[] { f }).ToList()
            : changedFiles;

    // A name that is not valid UTF-8, its text form, and the location EIP writes for it when PercentEncodedLossyKey would not map that location back.
    private static string[] LossyForms(string key)
    {
        var readBack = ReadBackForm(key);
        return IsReadBackFormOf(key, readBack) ? [key, GitQuotedPath.DisplayForm(key), readBack] : [key, GitQuotedPath.DisplayForm(key)];
    }

    /// <summary>
    /// The key a location gives when it percent-encodes raw bytes of a file name that are not valid UTF-8, such as <c>src/bad%FF.js</c>: decoding leaves
    /// such a <c>%XX</c> as it is, so the bytes are rebuilt (each <c>%XX</c> one byte, every other character its UTF-8 bytes) and written in git's quoted
    /// form (<see cref="GitQuotedPath.QuoteBytes"/>), the key the diff and the changed-file list give. Null when the text holds no <c>%XX</c> or its bytes
    /// are valid UTF-8, so a name that decodes cleanly, or one that holds a literal <c>%</c>, keeps its own reading.
    /// </summary>
    public static string? PercentEncodedLossyKey(string file)
    {
        if (file.IndexOf('%') < 0)
            return null;
        var bytes = new List<byte>(file.Length);
        var escaped = false;
        for (var i = 0; i < file.Length; i++)
        {
            if (IsEscape(file, i))
            {
                bytes.Add(Convert.ToByte(file.Substring(i + 1, 2), 16));
                escaped = true;
                i += 2;
            }
            else
                i += AppendUtf8(file, i, bytes) - 1;
        }
        return escaped && !System.Text.Unicode.Utf8.IsValid(bytes.ToArray()) ? GitQuotedPath.QuoteBytes(bytes.ToArray()) : null;
    }

    private static bool IsEscape(string text, int at) =>
        text[at] == '%' && at + 2 < text.Length && Uri.IsHexDigit(text[at + 1]) && Uri.IsHexDigit(text[at + 2]);

    // Appends the UTF-8 bytes of the character at the index, a surrogate pair as one character, and returns how many chars it used.
    private static int AppendUtf8(string text, int at, List<byte> bytes)
    {
        var length = char.IsSurrogatePair(text, at) ? 2 : 1;
        bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(text.Substring(at, length)));
        return length;
    }

    /// <summary>
    /// A location in the form the changed set holds it, when the location is not a changed file as written: for one that percent-encodes raw bytes of a
    /// changed name that is not valid UTF-8 (<see cref="PercentEncodedLossyKey"/>), the form that name reads as text (<see cref="GitQuotedPath.DisplayForm"/>),
    /// which is read as a location written with U+FFFD is; for the real name of a changed file keyed with a <c>/</c> in front
    /// (<see cref="GitQuotedPath.KeyOfValidName"/>), that key. Any other location as it is. Only a changed file is matched, so no other file comes in.
    /// </summary>
    private static string LocationAsChanged(string file, HashSet<string> changed)
    {
        if (changed.Contains(file))
            return file;
        if (changed.Contains("/" + file))
            return "/" + file;
        if (PercentEncodedLossyKey(file) is not { } key)
            return file;
        var shown = GitQuotedPath.DisplayForm(key);
        return changed.Contains(shown) ? shown : file;
    }
}
