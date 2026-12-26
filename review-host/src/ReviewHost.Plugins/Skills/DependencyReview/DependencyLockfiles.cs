// Reads the package lists of the lockfiles the dependency review understands: npm package-lock.json (lockfileVersion 2 or 3), NuGet
// packages.lock.json, pip requirements*.txt, poetry.lock and uv.lock. Offline and deterministic: only the text of the file is read.

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReviewHost.Skills.DependencyReview;

/// <summary>The package ecosystem of a lockfile: the registry its names belong to.</summary>
public enum PackageEcosystem
{
    /// <summary>The npm registry (JavaScript and TypeScript).</summary>
    Npm,
    /// <summary>NuGet (.NET).</summary>
    NuGet,
    /// <summary>The Python Package Index (pip, Poetry and uv).</summary>
    Pip,
}

/// <summary>The lockfile formats the dependency review reads.</summary>
public enum LockfileKind
{
    /// <summary><c>package-lock.json</c> with a <c>packages</c> map (lockfileVersion 2 or 3).</summary>
    NpmPackageLock,
    /// <summary>NuGet's <c>packages.lock.json</c>.</summary>
    NuGetPackagesLock,
    /// <summary>A pip requirements file whose name starts with <c>requirements</c> and ends with <c>.txt</c>.</summary>
    PipRequirements,
    /// <summary>Poetry's <c>poetry.lock</c>.</summary>
    PoetryLock,
    /// <summary>uv's <c>uv.lock</c>.</summary>
    UvLock,
}

/// <summary>
/// One package entry of a lockfile: its name as written, its version, the licence the lockfile gives (null when it gives none) and its 1-based line,
/// when known. <see cref="Licence"/> is the licence as one text, for messages; <see cref="Licences"/> holds the parts that are each checked.
/// </summary>
public sealed record LockedPackage(string Name, string Version, string? Licence, int? Line)
{
    /// <summary>
    /// Each licence the entry gives, checked one by one against the policy, so the worst of them counts. One item (the whole expression) for a
    /// single <c>license</c> text, one per entry for npm's old list form, and none when the entry gives no licence.
    /// </summary>
    public IReadOnlyList<string> Licences { get; init; } = Licence == null ? [] : [Licence];
}

/// <summary>
/// The packages read from one lockfile, or the reason it could not be read. <see cref="Truncated"/> is true when the package cap was reached, and
/// <see cref="LongLinesSkipped"/> counts lines over <see cref="DependencyLockfiles.MaxLineLength"/> that were not read, so a caller can say so.
/// </summary>
public sealed record LockfileRead(IReadOnlyList<LockedPackage> Packages, string? Problem = null, bool Truncated = false, int LongLinesSkipped = 0)
{
    /// <summary>True when the file was read; <see cref="Problem"/> is then null.</summary>
    public bool Ok => Problem == null;

    internal static LockfileRead Failed(string problem) => new([], problem);
}

/// <summary>Finds the lockfile kind of a path and reads a lockfile's packages.</summary>
public static class DependencyLockfiles
{
    /// <summary>
    /// Most package entries read from one lockfile; the rest are not read and the read is marked <see cref="LockfileRead.Truncated"/>.
    /// The largest npm lockfiles of big monorepos hold a few tens of thousands of entries, so 100,000 reads every real file while
    /// bounding the work a crafted file can cause.
    /// </summary>
    public const int MaxPackagesPerLockfile = 100_000;

    /// <summary>
    /// Deepest JSON nesting read. npm and NuGet lockfiles nest four or five levels; 64 is the .NET default and stops a crafted file
    /// from nesting without end.
    /// </summary>
    public const int MaxJsonDepth = 64;

    /// <summary>
    /// Longest requirements or TOML line read, in characters. In a requirements file, <c>--hash</c> continuation lines are left out before the
    /// length is measured, so a pinned requirement with many hashes is still read. A longer line is skipped and counted in
    /// <see cref="LockfileRead.LongLinesSkipped"/>.
    /// </summary>
    public const int MaxLineLength = 4096;

    /// <summary>Longest requirement read when its continued lines are joined, options included, before the options are cut off.</summary>
    public const int MaxJoinedLength = 256 * 1024;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    // Where the options of a requirement line start: whitespace and then "--", as in "acme==1.0 --hash=sha256:...".
    private static readonly Regex OptionStart = new(@"\s--", RegexOptions.CultureInvariant, RegexTimeout);

    // A requirement: a name (PEP 508), optional extras in brackets, then the rest (version specifier, markers, options).
    private static readonly Regex Requirement = new(@"^([A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?)\s*(\[[^\]]*\])?\s*(.*)$", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex PipSeparators = new("[-_.]+", RegexOptions.CultureInvariant, RegexTimeout);

    // A TOML table header, [name] or [[name]], with bare or quoted dotted keys and an optional trailing comment.
    private static readonly Regex TomlHeader = new(@"^(\[\[|\[)\s*((?:[A-Za-z0-9_-]+|""[^""]*""|'[^']*')(?:\s*\.\s*(?:[A-Za-z0-9_-]+|""[^""]*""|'[^']*'))*)\s*(\]\]|\])\s*(?:#.*)?$", RegexOptions.CultureInvariant, RegexTimeout);

    // A quoted TOML string, removed before an inline table's keys are read so that text inside a value cannot look like a key.
    private static readonly Regex TomlQuoted = new(@"""(?:[^""\\]|\\.)*""|'[^']*'", RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>The kind of lockfile at <paramref name="path"/> (repository-relative), or null when the file is not one the review reads.</summary>
    public static LockfileKind? KindOf(string path)
    {
        var name = path.Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        if (slash >= 0)
            name = name[(slash + 1)..];
        if (name == "package-lock.json")
            return LockfileKind.NpmPackageLock;
        if (name == "packages.lock.json")
            return LockfileKind.NuGetPackagesLock;
        if (name == "poetry.lock")
            return LockfileKind.PoetryLock;
        if (name == "uv.lock")
            return LockfileKind.UvLock;
        if (name.StartsWith("requirements", StringComparison.Ordinal) && name.EndsWith(".txt", StringComparison.Ordinal))
            return LockfileKind.PipRequirements;
        return null;
    }

    /// <summary>The ecosystem whose packages a lockfile of <paramref name="kind"/> lists.</summary>
    public static PackageEcosystem EcosystemOf(LockfileKind kind) => kind switch
    {
        LockfileKind.NpmPackageLock => PackageEcosystem.Npm,
        LockfileKind.NuGetPackagesLock => PackageEcosystem.NuGet,
        _ => PackageEcosystem.Pip,
    };

    /// <summary>The name a person would use for a lockfile of <paramref name="kind"/>, for messages.</summary>
    public static string Describe(LockfileKind kind) => kind switch
    {
        LockfileKind.NpmPackageLock => "npm lockfile",
        LockfileKind.NuGetPackagesLock => "NuGet lockfile",
        LockfileKind.PipRequirements => "pip requirements file",
        LockfileKind.PoetryLock => "Poetry lockfile",
        _ => "uv lockfile",
    };

    /// <summary>
    /// The key two entries of the same package share: npm and NuGet names with letter case ignored (both registries treat names that way),
    /// pip names normalised as PEP 503 says (lower case, runs of <c>-</c>, <c>_</c> and <c>.</c> become one <c>-</c>).
    /// </summary>
    public static string NameKey(PackageEcosystem ecosystem, string name) => ecosystem switch
    {
        PackageEcosystem.Pip => PipSeparators.Replace(name.Trim(), "-").ToLowerInvariant(),
        _ => name.Trim().ToLowerInvariant(),
    };

    /// <summary>Reads the packages of a lockfile. Never throws for bad input: a file that cannot be read gives a <see cref="LockfileRead.Problem"/>.</summary>
    public static LockfileRead Read(LockfileKind kind, string text)
    {
        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text[1..];
        try
        {
            return kind switch
            {
                LockfileKind.NpmPackageLock => ReadNpm(text),
                LockfileKind.NuGetPackagesLock => ReadNuGet(text),
                LockfileKind.PipRequirements => ReadRequirements(text),
                _ => ReadTomlPackages(text),
            };
        }
        catch (JsonException)
        {
            return LockfileRead.Failed("it is not well-formed JSON");
        }
        catch (RegexMatchTimeoutException)
        {
            return LockfileRead.Failed("a line took too long to read");
        }
    }

    private static JsonDocument ParseJson(string text) =>
        JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = MaxJsonDepth, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = false });

    /// <summary>
    /// npm: every entry of the <c>packages</c> map whose key holds <c>node_modules/</c> (the name is the part after the last one, so a nested copy
    /// counts under its own name). The root entry (<c>""</c>), workspace folders and links (<c>"link": true</c>) are the project's own code, not packages.
    /// The licence is read as <see cref="NpmLicence"/> says.
    /// </summary>
    private static LockfileRead ReadNpm(string text)
    {
        using var doc = ParseJson(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return LockfileRead.Failed("it is not a JSON object");
        if (!doc.RootElement.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Object)
            return LockfileRead.Failed("it has no packages map (lockfileVersion 1 files are not read; npm 7 and later write version 2 or 3)");
        var lines = KeyLines(text, key => key.Contains("node_modules/", StringComparison.Ordinal));
        var result = new List<LockedPackage>();
        foreach (var entry in packages.EnumerateObject())
        {
            var marker = entry.Name.LastIndexOf("node_modules/", StringComparison.Ordinal);
            if (marker < 0 || entry.Value.ValueKind != JsonValueKind.Object)
                continue;
            if (entry.Value.TryGetProperty("link", out var link) && link.ValueKind == JsonValueKind.True)
                continue;
            var name = entry.Name[(marker + "node_modules/".Length)..];
            if (name.Length == 0)
                continue;
            if (result.Count >= MaxPackagesPerLockfile)
                return new LockfileRead(result, Truncated: true);
            var version = entry.Value.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var licences = NpmLicences(entry.Value);
            result.Add(new LockedPackage(name, version.Length == 0 ? "unknown" : version, JoinLicences(licences), lines.TryGetValue(entry.Name, out var line) ? line : null) { Licences = licences });
        }
        return new LockfileRead(result);
    }

    /// <summary>
    /// The licences of an npm entry: <c>license</c> when it gives one, otherwise the old <c>licenses</c> property. Each may be text, an old-style object
    /// whose <c>type</c> is the licence, or a list of either. Each item of a list is kept apart, so each is checked on its own and the worst verdict
    /// counts: a list of more than one licence is read as all of them applying, and a denied licence in it is never hidden by an allowed one, nor by
    /// an item that cannot be read (such as <c>UNLICENSED</c> or <c>SEE LICENSE IN LICENSE.md</c>). Items that are neither text nor an object with a
    /// <c>type</c>, and blank text, are left out, so a blank <c>license</c> falls back to <c>licenses</c>.
    /// </summary>
    internal static IReadOnlyList<string> NpmLicences(JsonElement entry)
    {
        foreach (var property in new[] { "license", "licenses" })
        {
            if (entry.TryGetProperty(property, out var value) && LicenceValues(value) is { Count: > 0 } licences)
                return licences;
        }
        return [];
    }

    /// <summary>
    /// The licence of an npm entry as one text, for messages: the single licence, or the items of a list joined with <c>AND</c> (each in brackets),
    /// as all of them apply. Null when the entry gives none. The check reads the items one by one (<see cref="NpmLicences"/>), not this text.
    /// </summary>
    internal static string? NpmLicence(JsonElement entry) => JoinLicences(NpmLicences(entry));

    private static string? JoinLicences(IReadOnlyList<string> licences) => licences.Count switch
    {
        0 => null,
        1 => licences[0],
        _ => string.Join(" AND ", licences.Select(p => $"({p})")),
    };

    private static List<string> LicenceValues(JsonElement value)
    {
        var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(LicenceText) : [LicenceText(value)];
        return items.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
    }

    // The licence text of a string, or of the "type" of an old-style object, trimmed; null when there is none or it is blank.
    private static string? LicenceText(JsonElement value)
    {
        string? text = null;
        if (value.ValueKind == JsonValueKind.String)
            text = value.GetString();
        else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
            text = type.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>
    /// NuGet: every package under each target framework of the <c>dependencies</c> map, with its <c>resolved</c> version. Entries of
    /// <c>"type": "Project"</c> are other projects of the same solution, not packages. NuGet lockfiles carry no licence.
    /// </summary>
    private static LockfileRead ReadNuGet(string text)
    {
        using var doc = ParseJson(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return LockfileRead.Failed("it is not a JSON object");
        if (!doc.RootElement.TryGetProperty("dependencies", out var frameworks) || frameworks.ValueKind != JsonValueKind.Object)
            return LockfileRead.Failed("it has no dependencies map");
        var lines = KeyLines(text, _ => true);
        var result = new List<LockedPackage>();
        foreach (var framework in frameworks.EnumerateObject())
        {
            if (framework.Value.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var package in framework.Value.EnumerateObject())
            {
                if (package.Value.ValueKind != JsonValueKind.Object)
                    continue;
                if (package.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                    && string.Equals(type.GetString(), "Project", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (result.Count >= MaxPackagesPerLockfile)
                    return new LockfileRead(result, Truncated: true);
                var version = package.Value.TryGetProperty("resolved", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
                result.Add(new LockedPackage(package.Name, version.Length == 0 ? "unknown" : version, null, lines.TryGetValue(package.Name, out var line) ? line : null));
            }
        }
        return new LockfileRead(result);
    }

    /// <summary>The first line of each JSON key that opens an object (<c>"key": {</c>), for the keys <paramref name="wanted"/> accepts. Lines are found by text, not by the parser.</summary>
    private static Dictionary<string, int> KeyLines(string text, Func<string, bool> wanted)
    {
        var lines = new Dictionary<string, int>(StringComparer.Ordinal);
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.AsSpan().TrimStart();
            if (line.Length < 2 || line[0] != '"')
                continue;
            var close = line[1..].IndexOf('"');
            if (close < 0)
                continue;
            var rest = line[(close + 2)..].TrimStart();
            if (rest.Length < 2 || rest[0] != ':' || rest[1..].TrimStart() is not ['{', ..])
                continue;
            var key = line.Slice(1, close).ToString();
            if (wanted(key))
                lines.TryAdd(key, number);
        }
        return lines;
    }

    /// <summary>
    /// pip requirements: one requirement per line (a line ending in <c>\</c> carries on to the next). Comments, blank lines and option lines
    /// (<c>-r</c>, <c>-c</c>, <c>-e</c>, <c>--hash</c> and the like) are skipped, and so are URLs, local paths and archive files (see
    /// <see cref="IsFileRequirement"/>), which are not registry packages. The files that <c>-r</c> and <c>-c</c> name are not followed.
    /// <c>name==1.2.3</c> gives version <c>1.2.3</c>; any other specifier is kept as written (for example <c>&gt;=2.0</c>), and none gives <c>unpinned</c>.
    /// Requirements files carry no licence.
    /// </summary>
    private static LockfileRead ReadRequirements(string text)
    {
        var result = new List<LockedPackage>();
        var skipped = 0;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var start = i + 1;
            var line = lines[i].TrimEnd('\r');
            // pip carries a line that ends in a backslash on to the next line by removing the backslash, with no space added, but never
            // carries a full-line comment, so a comment cannot hide the next requirement. The options after the requirement (such as the
            // dozens of --hash values pip-compile writes, which may wrap) name no package, so they are cut off before the length is checked.
            var physical = line;
            if (physical.EndsWith('\\') && !physical.TrimStart().StartsWith('#'))
            {
                // Joined in a StringBuilder so a long run of short continuation lines costs linear time. Text past MaxJoinedLength is not
                // kept, but its lines are still read as part of this requirement, so they cannot start requirements of their own.
                var joined = new StringBuilder(line, 0, line.Length - 1, Math.Min(line.Length + 256, MaxJoinedLength));
                var tooLong = false;
                while (physical.EndsWith('\\') && !physical.TrimStart().StartsWith('#') && i + 1 < lines.Length)
                {
                    physical = lines[++i].TrimEnd('\r');
                    var ends = physical.EndsWith('\\') && !physical.TrimStart().StartsWith('#');
                    // pip puts a space before a comment line that ends a continuation, so the comment cannot run into the version.
                    var piece = physical.TrimStart().StartsWith('#') ? " " + physical : ends ? physical[..^1] : physical;
                    if (!tooLong && joined.Length + piece.Length <= MaxJoinedLength)
                        joined.Append(piece);
                    else
                        tooLong = true;
                }
                line = tooLong ? new string(' ', MaxLineLength + 1) : joined.ToString(); // a too-long requirement is counted as skipped below
            }
            var options = OptionStart.Match(line);
            if (options.Success)
                line = line[..options.Index];
            if (line.Length > MaxLineLength)
            {
                skipped++;
                continue;
            }
            var hash = line.IndexOf('#');
            if (hash == 0 || (hash > 0 && char.IsWhiteSpace(line[hash - 1])))
                line = line[..hash];
            line = line.Trim();
            if (line.Length == 0 || line[0] == '-' || line[0] == '.' || line[0] == '/' || line.Contains("://", StringComparison.Ordinal) || IsFileRequirement(line))
                continue;
            var match = Requirement.Match(line);
            if (!match.Success)
                continue;
            var rest = match.Groups[3].Value;
            var marker = rest.IndexOf(';');
            if (marker >= 0)
                rest = rest[..marker];
            var option = rest.IndexOf(" --", StringComparison.Ordinal);
            if (option >= 0)
                rest = rest[..option];
            rest = rest.Trim();
            if (rest.StartsWith('@'))
                continue; // name @ url: a direct reference, not a registry package
            if (result.Count >= MaxPackagesPerLockfile)
                return new LockfileRead(result, Truncated: true);
            result.Add(new LockedPackage(match.Groups[1].Value, PipVersion(rest), null, start));
        }
        return new LockfileRead(result, LongLinesSkipped: skipped);
    }

    // The archive endings that make pip read a requirement as a file to install, not a package name (the same list as pip's).
    private static readonly string[] ArchiveEndings =
        [".whl", ".zip", ".tar.gz", ".tgz", ".tar", ".tar.bz2", ".tbz", ".tar.xz", ".txz", ".tlz", ".tar.lz", ".tar.lzma"];

    /// <summary>
    /// True when a requirement line names a file, not a registry package. Its first word ends at white space or <c>;</c> outside square brackets, so
    /// <c>acme_http-1.0-py3-none-any.whl[socks, http2]</c> is one word. Without a trailing <c>[extras]</c> part (as pip removes it), the word is a file
    /// when it holds a <c>/</c> or a <c>\</c> (a path, such as <c>wheels/acme.whl</c> or <c>C:\wheels\acme.whl</c>), starts with a drive letter and a
    /// colon (<c>C:acme.whl</c>), or ends with an archive ending such as <c>.whl</c> or <c>.tar.gz</c> (a bare file name, such as
    /// <c>acme_http-1.0-py3-none-any.whl</c>) and nothing after it, before a <c>;</c> marker, holds a version comparison character (<c>=</c>,
    /// <c>&lt;</c>, <c>&gt;</c>, <c>!</c> or <c>~</c>). pip reads <c>acme.zip ==1.0</c> as the package <c>acme.zip</c> version 1.0, so that line is a
    /// package. The outcome is the same as pip's, though the rule is not pip's own: pip has no drive-letter test, and it reads a word with <c>/</c> or
    /// <c>\</c> as a path only when it names a folder or an archive, and rejects the line otherwise. Either way no registry package is installed, so
    /// none is listed.
    /// </summary>
    internal static bool IsFileRequirement(string line)
    {
        var end = FirstWordEnd(line);
        var word = WithoutExtras(line[..end]);
        if (word.Contains('/') || word.Contains('\\'))
            return true;
        if (word.Length >= 2 && char.IsAsciiLetter(word[0]) && word[1] == ':')
            return true;
        return ArchiveEndings.Any(ending => word.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) && !HasVersionSpecifier(line[end..]);
    }

    // The index where the first word of a requirement line ends: the first white space or ";" outside square brackets, or the line's length.
    private static int FirstWordEnd(string line)
    {
        var depth = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '[')
                depth++;
            else if (c == ']' && depth > 0)
                depth--;
            else if (depth == 0 && (char.IsWhiteSpace(c) || c == ';'))
                return i;
        }
        return line.Length;
    }

    // True when the text after a requirement's first word, up to an environment marker (";"), holds a version comparison character.
    private static bool HasVersionSpecifier(string rest)
    {
        var marker = rest.IndexOf(';');
        return (marker < 0 ? rest : rest[..marker]).IndexOfAny(['=', '<', '>', '!', '~']) >= 0;
    }

    // The word without a trailing extras part such as "[extra]" or "[a,b]": a "[" after at least one character, then at least one character
    // that is not "]", then the closing "]" at the end, as pip strips it. Any other word is returned as it is.
    private static string WithoutExtras(string word)
    {
        if (!word.EndsWith(']'))
            return word;
        var open = word.LastIndexOf('[');
        if (open <= 0 || open >= word.Length - 2 || word.IndexOf(']', open) != word.Length - 1)
            return word;
        return word[..open];
    }

    private static string PipVersion(string specifier)
    {
        var compact = specifier.Replace(" ", "", StringComparison.Ordinal);
        if (compact.Length == 0)
            return "unpinned";
        if (compact.StartsWith("===", StringComparison.Ordinal) && !compact.Contains(','))
            return compact[3..];
        if (compact.StartsWith("==", StringComparison.Ordinal) && !compact.Contains(',') && !compact.Contains('*'))
            return compact[2..];
        return compact;
    }

    /// <summary>
    /// Poetry and uv: every <c>[[package]]</c> table, with the <c>name</c> and <c>version</c> keys written before its first sub-table. A package
    /// whose <c>source</c> inline table has an <c>editable</c> or <c>virtual</c> key (a key of the table itself, see <see cref="InlineTableKeys"/>) is the project itself (uv writes one), not a package. Neither format carries a licence.
    /// </summary>
    private static LockfileRead ReadTomlPackages(string text)
    {
        var result = new List<LockedPackage>();
        string? name = null, version = null;
        int? line = null;
        var inPackage = false;
        var local = false;

        string? problem = null;
        var packageStart = 0;

        // Adds the package being read. False when the package cap is reached, or (with problem set) when a [[package]] table gave no name.
        bool Flush()
        {
            if (inPackage && string.IsNullOrEmpty(name))
            {
                problem = $"the package table on line {packageStart} has no name that can be read";
                return false;
            }
            if (inPackage && !local && !string.IsNullOrEmpty(name))
            {
                if (result.Count >= MaxPackagesPerLockfile)
                    return false;
                result.Add(new LockedPackage(name, string.IsNullOrEmpty(version) ? "unknown" : version, null, line));
            }
            name = version = null;
            line = null;
            local = false;
            return true;
        }

        var number = 0;
        var skipped = 0;
        string? openString = null; // the closing delimiter (""" or ''') of a multi-line string being read
        var arrayDepth = 0;        // how many brackets of a multi-line array value are still open
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var trimmed = raw.Trim();
            if (trimmed.Length > MaxLineLength)
            {
                skipped++;
                continue;
            }
            // Lines inside a multi-line string or array are values, never headers.
            if (openString != null)
            {
                if (HasClosingDelimiter(trimmed, openString))
                    openString = null;
                continue;
            }
            if (arrayDepth > 0)
            {
                arrayDepth = Math.Max(0, arrayDepth + BracketDelta(trimmed));
                continue;
            }
            // Any other line that starts with "[" is a table header, such as [[package]], [ package.dependencies ] or ["package"."extras"].
            // A header that is not well-formed fails the read, so the packages after it are not lost unnoticed.
            if (trimmed.StartsWith('['))
            {
                var header = TomlHeader.Match(trimmed);
                if (!header.Success || header.Groups[1].Value.Length != header.Groups[3].Value.Length || header.Groups[2].Value.Contains('\\'))
                    return LockfileRead.Failed($"line {number} is not a well-formed table header");
                if (!Flush())
                    return problem == null ? new LockfileRead(result, Truncated: true) : LockfileRead.Failed(problem);
                inPackage = header.Groups[1].Value == "[[" && TomlKey(header.Groups[2].Value) == "package";
                packageStart = number;
                continue;
            }
            // A comment line holds no key and opens nothing, whatever it says.
            if (trimmed.StartsWith('#'))
                continue;
            var assign = trimmed.IndexOf('=');
            if (assign > 0)
            {
                var assigned = trimmed[(assign + 1)..].Trim();
                foreach (var delimiter in new[] { "\"\"\"", "'''" })
                {
                    if (assigned.StartsWith(delimiter, StringComparison.Ordinal) && !HasClosingDelimiter(assigned[3..], delimiter))
                        openString = delimiter;
                }
                if (openString == null)
                    arrayDepth = Math.Max(0, BracketDelta(assigned));
            }
            if (!inPackage)
                continue;
            var equals = trimmed.IndexOf('=');
            if (equals <= 0)
                continue;
            var rawKey = trimmed[..equals].Trim();
            if (rawKey.Contains('\\'))
                return LockfileRead.Failed($"line {number} has an escaped key, which is not read");
            var key = TomlKey(rawKey);
            var value = trimmed[(equals + 1)..].Trim();
            if (key is "name" or "version" && value.Length > 0 && value[0] == '"' && value.Contains('\\'))
                return LockfileRead.Failed($"line {number} has an escaped {key}, which is not read");
            switch (key)
            {
                case "name" when name == null: // the first name of a package table is kept, so a later key cannot rename it
                    name = TomlString(value);
                    line = number;
                    break;
                case "version":
                    version = TomlString(value);
                    break;
                case "source":
                    local = InlineTableKeys(value).Any(k => k is "editable" or "virtual");
                    break;
            }
        }
        if (!Flush())
            return problem == null ? new LockfileRead(result, Truncated: true) : LockfileRead.Failed(problem);
        return new LockfileRead(result, LongLinesSkipped: skipped);
    }

    /// <summary>
    /// The top-level keys of a one-line TOML inline table such as <c>{ registry = "https://example.invalid/simple" }</c>, bare or quoted, with the
    /// quotes removed. Values are stepped over whole (quoted strings, nested tables and arrays), so a word inside a value, such as <c>editable</c> in a
    /// registry URL, or a key of a nested table, is never a key here. Text that is not an inline table gives no keys.
    /// </summary>
    internal static List<string> InlineTableKeys(string value)
    {
        var keys = new List<string>();
        var text = value.Trim();
        if (text.Length == 0 || text[0] != '{')
            return keys;
        var i = SkipSeparators(text, 1);
        while (i < text.Length && text[i] != '}')
        {
            var key = ReadInlineKey(text, ref i);
            if (key == null)
                return keys;
            keys.Add(key);
            i = SkipSeparators(text, SkipInlineValue(text, i + 1));
        }
        return keys;
    }

    // The index of the first character at or after start that is not white space or a comma.
    private static int SkipSeparators(string text, int start)
    {
        var i = start;
        while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == ','))
            i++;
        return i;
    }

    // One inline table key that starts at i, up to its "=": bare parts and quoted parts, with the quotes and white space removed. On return i is
    // at the "=". Null when the text ends first, or a quoted part is not closed.
    private static string? ReadInlineKey(string text, ref int i)
    {
        var key = new StringBuilder();
        while (i < text.Length && text[i] != '=')
        {
            if (text[i] is '"' or '\'')
            {
                var close = SkipQuoted(text, i);
                if (close >= text.Length)
                    return null;
                key.Append(text, i + 1, close - i - 1);
                i = close + 1;
                continue;
            }
            if (!char.IsWhiteSpace(text[i]))
                key.Append(text[i]);
            i++;
        }
        return i < text.Length ? key.ToString() : null;
    }

    // The index of the quote that closes the TOML string opening at open, or text.Length when it is not closed. A basic string ("...") steps
    // over each backslash escape, so an escaped quote does not close it; a literal string ('...') has no escapes.
    private static int SkipQuoted(string text, int open)
    {
        var quote = text[open];
        var i = open + 1;
        while (i < text.Length && text[i] != quote)
            i += text[i] == '\\' && quote == '"' ? 2 : 1;
        return Math.Min(i, text.Length);
    }

    // The index just past one TOML value that starts at or after start: a quoted string, a bracketed table or array (nesting followed), or bare
    // text up to "," or "}". A "#" outside brackets starts a comment, which runs to the end of the text.
    private static int SkipInlineValue(string text, int start)
    {
        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '"' or '\'')
                i = SkipQuoted(text, i);
            else if (depth == 0 && EndsInlineValue(c))
                return c == '#' ? text.Length : i;
            else
                depth += BracketStep(c);
        }
        return text.Length;
    }

    // True for a character that ends a value written outside brackets: the "," before the next key, the "}" or "]" that closes the table, or a "#".
    private static bool EndsInlineValue(char c) => c is ',' or '}' or ']' or '#';

    // 1 for a bracket that opens a nested table or array, -1 for one that closes it, 0 for any other character.
    private static int BracketStep(char c) => c switch
    {
        '{' or '[' => 1,
        '}' or ']' => -1,
        _ => 0,
    };

    // The open brackets minus the closed ones in a TOML value, with quoted strings and a trailing comment left out.
    private static int BracketDelta(string value)
    {
        var bare = WithoutComment(TomlQuoted.Replace(value, "\"\""));
        return bare.Count(c => c == '[') - bare.Count(c => c == ']');
    }

    // True when text holds the closing delimiter of a multi-line string. In a basic string (""") a quote after an odd number of backslashes is
    // escaped and closes nothing; a literal string (''') has no escapes.
    private static bool HasClosingDelimiter(string text, string delimiter)
    {
        for (var at = text.IndexOf(delimiter, StringComparison.Ordinal); at >= 0; at = text.IndexOf(delimiter, at + 1, StringComparison.Ordinal))
        {
            if (delimiter[0] == '\'')
                return true;
            var backslashes = 0;
            for (var k = at - 1; k >= 0 && text[k] == '\\'; k--)
                backslashes++;
            if (backslashes % 2 == 0)
                return true;
        }
        return false;
    }

    // A TOML value whose quoted strings are already removed, without its trailing comment.
    private static string WithoutComment(string bare)
    {
        var hash = bare.IndexOf('#');
        return hash >= 0 ? bare[..hash] : bare;
    }

    // A dotted TOML key with the quotes and the spaces around the dots removed, so ["package"] and [ package ] both give "package".
    private static string TomlKey(string key) =>
        string.Join('.', key.Split('.').Select(part => part.Trim().Trim('"', '\'')));

    // A basic TOML string ("..." or '...'); escapes are not expanded, as package names and versions hold none.
    private static string? TomlString(string value)
    {
        if (value.Length < 2 || (value[0] != '"' && value[0] != '\''))
            return null;
        var close = value.IndexOf(value[0], 1);
        return close < 0 ? null : value[1..close];
    }
}
