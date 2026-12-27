// Reads the package lists of the lockfiles the dependency review understands: npm package-lock.json (lockfileVersion 2 or 3), NuGet
// packages.lock.json, pip requirements*.txt, poetry.lock and uv.lock. Offline and deterministic: only the text of the file is read.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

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

    /// <summary>
    /// Longest requirement read when its continued lines are joined, options included, before the options are cut off. It also caps the text
    /// gathered from a Poetry or uv <c>source</c> inline table that runs over several lines: a table longer than this is not read for an
    /// <c>editable</c> or <c>virtual</c> key, so its package is checked like any other. The limit counts characters, not bytes: 262,144 characters,
    /// about 256 KiB of plain ASCII text.
    /// </summary>
    public const int MaxJoinedLength = 256 * 1024;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    // Where the options of a requirement line start: whitespace and then "--", as in "acme==1.0 --hash=sha256:...".
    private static readonly Regex OptionStart = new(@"\s--", RegexOptions.CultureInvariant, RegexTimeout);

    // A requirement: a name (PEP 508), optional extras in brackets, then the rest (version specifier, markers, options).
    private static readonly Regex Requirement = new(@"^([A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?)\s*(\[[^\]]*\])?\s*(.*)$", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex PipSeparators = new("[-_.]+", RegexOptions.CultureInvariant, RegexTimeout);

    // A TOML table header, [name] or [[name]], with bare or quoted dotted keys and an optional trailing comment.
    private static readonly Regex TomlHeader = new(@"^(\[\[|\[)\s*((?:[A-Za-z0-9_-]+|""[^""]*""|'[^']*')(?:\s*\.\s*(?:[A-Za-z0-9_-]+|""[^""]*""|'[^']*'))*)\s*(\]\]|\])\s*(?:#.*)?$", RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>
    /// The kind of lockfile at <paramref name="path"/> (repository-relative), or null when the file is not one the review reads. A name that is not valid
    /// UTF-8 is classified in the form it reads as text (<see cref="GitQuotedPath.DisplayForm"/>), so <c>"bad\377/package-lock.json"</c> is still a
    /// lockfile; the review then refuses to open it and says why (<see cref="SafeReadStatus.NameNotUtf8"/>).
    /// </summary>
    public static LockfileKind? KindOf(string path)
    {
        var name = GitQuotedPath.DisplayForm(path).Replace('\\', '/');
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
            if (NpmPackageName(entry) is not { } name)
                continue;
            if (result.Count >= MaxPackagesPerLockfile)
                return new LockfileRead(result, Truncated: true);
            var licences = NpmLicences(entry.Value);
            result.Add(new LockedPackage(name, VersionOf(entry.Value, "version"), JoinLicences(licences), LineOf(lines, entry.Name)) { Licences = licences });
        }
        return new LockfileRead(result);
    }

    // The package name of an npm packages entry: the part of its key after the last "node_modules/". Null for the root entry, a workspace
    // folder, a link ("link": true), an entry that is not an object, or an empty name.
    private static string? NpmPackageName(JsonProperty entry)
    {
        var marker = entry.Name.LastIndexOf("node_modules/", StringComparison.Ordinal);
        if (marker < 0 || entry.Value.ValueKind != JsonValueKind.Object)
            return null;
        if (entry.Value.TryGetProperty("link", out var link) && link.ValueKind == JsonValueKind.True)
            return null;
        var name = entry.Name[(marker + "node_modules/".Length)..];
        return name.Length == 0 ? null : name;
    }

    // The text of a version property of a JSON object, or "unknown" when it is missing, not text or empty.
    private static string VersionOf(JsonElement entry, string property)
    {
        var version = entry.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        return version.Length == 0 ? "unknown" : version;
    }

    // The line of a key that KeyLines found, or null when it found none.
    private static int? LineOf(Dictionary<string, int> lines, string key) => lines.TryGetValue(key, out var line) ? line : null;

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
        var entries = frameworks.EnumerateObject()
            .Where(framework => framework.Value.ValueKind == JsonValueKind.Object)
            .SelectMany(framework => framework.Value.EnumerateObject());
        foreach (var package in entries)
        {
            if (!IsNuGetPackage(package.Value))
                continue;
            if (result.Count >= MaxPackagesPerLockfile)
                return new LockfileRead(result, Truncated: true);
            result.Add(new LockedPackage(package.Name, VersionOf(package.Value, "resolved"), null, LineOf(lines, package.Name)));
        }
        return new LockfileRead(result);
    }

    // True for a NuGet lockfile entry that is a package: an object whose "type" is not "Project" (another project of the same solution).
    private static bool IsNuGetPackage(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object
        && !(entry.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            && string.Equals(type.GetString(), "Project", StringComparison.OrdinalIgnoreCase));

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
            // The options after the requirement (such as the dozens of --hash values pip-compile writes, which may wrap) name no package, so
            // they are cut off before the length is checked. A requirement too long to join is skipped and counted the same way.
            var line = JoinContinuedLines(lines, ref i) is { } joined ? WithoutOptions(joined) : null;
            if (line == null || line.Length > MaxLineLength)
            {
                skipped++;
                continue;
            }
            if (RequirementOf(line, start) is not { } package)
                continue;
            if (result.Count >= MaxPackagesPerLockfile)
                return new LockfileRead(result, Truncated: true);
            result.Add(package);
        }
        return new LockfileRead(result, LongLinesSkipped: skipped);
    }

    /// <summary>
    /// The requirement that starts on line <paramref name="i"/>, with its continued lines joined; on return <paramref name="i"/> is at its last line.
    /// pip carries a line that ends in a backslash on to the next line by removing the backslash, with no space added, but never carries a
    /// full-line comment, so a comment cannot hide the next requirement. Null when the joined text is longer than <see cref="MaxJoinedLength"/>.
    /// </summary>
    private static string? JoinContinuedLines(string[] lines, ref int i)
    {
        var line = lines[i].TrimEnd('\r');
        if (!ContinuesOnNextLine(line))
            return line;
        // Joined in a StringBuilder so a long run of short continuation lines costs linear time. Text past MaxJoinedLength is not kept, but its
        // lines are still read as part of this requirement, so they cannot start requirements of their own.
        var joined = new StringBuilder(line, 0, line.Length - 1, Math.Min(line.Length + 256, MaxJoinedLength));
        var tooLong = false;
        var physical = line;
        while (ContinuesOnNextLine(physical) && i + 1 < lines.Length)
        {
            physical = lines[++i].TrimEnd('\r');
            var piece = ContinuationPiece(physical);
            tooLong = tooLong || joined.Length + piece.Length > MaxJoinedLength;
            if (!tooLong)
                joined.Append(piece);
        }
        return tooLong ? null : joined.ToString();
    }

    // True when a requirements line ends in a backslash and is not a full-line comment, so pip carries it on to the next line.
    private static bool ContinuesOnNextLine(string physical) => physical.EndsWith('\\') && !physical.TrimStart().StartsWith('#');

    // The text a continuation line adds: without its trailing backslash when it carries on again, and with a space before a comment line,
    // as pip puts one there so the comment cannot run into the version.
    private static string ContinuationPiece(string physical)
    {
        if (physical.TrimStart().StartsWith('#'))
            return " " + physical;
        return ContinuesOnNextLine(physical) ? physical[..^1] : physical;
    }

    // A requirement line without its options: the text before the first white space followed by "--".
    private static string WithoutOptions(string line)
    {
        var options = OptionStart.Match(line);
        return options.Success ? line[..options.Index] : line;
    }

    // The registry package a requirement line (options already cut off) names, or null for a comment, a blank line, an option line, a URL, a
    // local path, an archive file, a direct reference (name @ url) or text that is not a requirement.
    private static LockedPackage? RequirementOf(string line, int start)
    {
        var hash = line.IndexOf('#');
        if (hash == 0 || (hash > 0 && char.IsWhiteSpace(line[hash - 1])))
            line = line[..hash];
        line = line.Trim();
        if (!MayNameRegistryPackage(line))
            return null;
        var match = Requirement.Match(line);
        if (!match.Success)
            return null;
        var rest = SpecifierOf(match.Groups[3].Value);
        if (rest.StartsWith('@'))
            return null; // name @ url: a direct reference, not a registry package
        return new LockedPackage(match.Groups[1].Value, PipVersion(rest), null, start);
    }

    // False for a blank line, an option line ("-r", "-e" and the like), a local path, a URL or an archive file, which name no registry package.
    private static bool MayNameRegistryPackage(string line) =>
        line.Length > 0 && line[0] != '-' && line[0] != '.' && line[0] != '/' && !line.Contains("://", StringComparison.Ordinal) && !IsFileRequirement(line);

    // The version specifier of a requirement: the text after the name and extras, without an environment marker (";") or options.
    private static string SpecifierOf(string rest)
    {
        var marker = rest.IndexOf(';');
        if (marker >= 0)
            rest = rest[..marker];
        var option = rest.IndexOf(" --", StringComparison.Ordinal);
        if (option >= 0)
            rest = rest[..option];
        return rest.Trim();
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
        var reader = new TomlPackageReader();
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            if (reader.ReadLine(raw.Trim(), number) is { } stopped)
                return stopped;
        }
        return reader.Finish();
    }

    /// <summary>
    /// Reads the <c>[[package]]</c> tables of a Poetry or uv lockfile line by line, for <see cref="ReadTomlPackages"/>. It keeps the package being
    /// read and whether a multi-line string or array value is open, so a line inside such a value is never read as a header or a key.
    /// </summary>
    private sealed class TomlPackageReader
    {
        private readonly List<LockedPackage> _result = [];
        private string? _name, _version;
        private int? _line;
        private bool _inPackage;
        private bool _local;
        private string? _problem;
        private int _packageStart;
        private bool _beforeFirstHeader = true; // true until the first table header: a key here is a key of the whole file
        private int _skipped;
        private string? _openString; // the closing delimiter (""" or ''') of a multi-line string being read
        private int _arrayDepth;     // how many brackets (and braces) of a multi-line array value are still open
        private int _valueStart;     // the line that opened the multi-line string or array that is still open
        private StringBuilder? _sourceText; // the text so far of a source inline table that runs over several lines
        private bool _sourceCut;            // true when a line of that table was left out, as the text would pass MaxJoinedLength

        // Reads one trimmed line. Null to read on; otherwise the read stops with the result given (a failure, or the packages read up to the cap).
        public LockfileRead? ReadLine(string trimmed, int number)
        {
            var wasOpen = ValueOpen;
            var stopped = ReadOneLine(trimmed, number);
            if (!wasOpen && ValueOpen)
                _valueStart = number;
            if (wasOpen)
                FollowSource(trimmed);
            return stopped;
        }

        // A source inline table written over several lines (TOML 1.1) is gathered line by line, up to MaxJoinedLength, and its top-level keys
        // are read once it closes, so an editable or virtual key on a later line still marks the project itself. Once a line is left out to keep
        // within the cap, the text is incomplete: a key on a later line may belong to a nested table whose opening line was left out, so the
        // table is not read and the package is checked like any other, which is the safe side.
        private void FollowSource(string trimmed)
        {
            if (_sourceText == null)
                return;
            if (_sourceCut || _sourceText.Length + trimmed.Length >= MaxJoinedLength)
                _sourceCut = true;
            else
                _sourceText.Append('\n').Append(trimmed);
            if (ValueOpen)
                return;
            _local = !_sourceCut && IsLocalSource(_sourceText.ToString());
            _sourceText = null;
        }

        // True when a source inline table has an editable or virtual key of its own: the project itself, not a package.
        private static bool IsLocalSource(string value) => InlineTableKeys(value).Any(k => k is "editable" or "virtual");

        // True while a multi-line string or array is open, so the next line is part of its value.
        private bool ValueOpen => _openString != null || _arrayDepth > 0;

        private LockfileRead? ReadOneLine(string trimmed, int number)
        {
            if (trimmed.Length > MaxLineLength)
                return ReadLongLine(trimmed, number);
            if (InsideMultiLineValue(trimmed))
                return null;
            // Any other line that starts with "[" is a table header, such as [[package]], [ package.dependencies ] or ["package"."extras"].
            if (trimmed.StartsWith('['))
                return ReadHeader(trimmed, number);
            // A comment line holds no key and opens nothing, whatever it says.
            if (trimmed.StartsWith('#'))
                return null;
            TrackMultiLineValue(trimmed);
            if (_inPackage)
                return ReadPackageKey(trimmed, number);
            return _beforeFirstHeader ? ReadRootKey(trimmed, number) : null;
        }

        // The result after the last line: the packages read, or the reason the read failed. A multi-line string or array still open at the end
        // of the file is not valid TOML and may hold tables that were never read, so it fails the read.
        public LockfileRead Finish()
        {
            if (ValueOpen)
                return LockfileRead.Failed($"line {_valueStart} starts a multi-line string or array that is not closed by the end of the file, so the file cannot be read");
            return Flush() ? new LockfileRead(_result, LongLinesSkipped: _skipped) : Stopped();
        }

        // True for a line inside a multi-line string or array, which is a value, never a header; the open string or array is tracked. A """
        // or ''' string inside an array is followed too, so the array goes on after the line that closes the string. The rest of the line that
        // closes a string is read on as part of the same value, such as an inline table whose next key opens another string or an array.
        private bool InsideMultiLineValue(string trimmed)
        {
            if (_openString != null)
            {
                var end = MultiLineStringEnd(trimmed, 0, _openString);
                if (end >= 0)
                {
                    _openString = null;
                    _arrayDepth = ScanArrayText(trimmed, end, _arrayDepth, out _openString);
                }
                return true;
            }
            if (_arrayDepth == 0)
                return false;
            _arrayDepth = ScanArrayText(trimmed, 0, _arrayDepth, out _openString);
            return true;
        }

        // A line too long to read is skipped and counted, and never read as a key, but it can still open or close a multi-line string or
        // array, so the state is kept up to date from it the same way as from a line that is read. Outside a multi-line value, a long line
        // that starts with "[" would be a table header; skipping it would add the keys of the next table to the table before, so it fails
        // the read, as a short header that is not well-formed does. Every step is a single pass over the line.
        private LockfileRead? ReadLongLine(string trimmed, int number)
        {
            if (!InsideMultiLineValue(trimmed))
            {
                if (trimmed.StartsWith('['))
                    return LockfileRead.Failed($"line {number} is a table header longer than {MaxLineLength.ToString("N0", CultureInfo.InvariantCulture)} characters, so it cannot be read");
                if (!trimmed.StartsWith('#') && TrackLongKeyLine(trimmed, number) is { } stopped)
                    return stopped;
            }
            _skipped++;
            return null;
        }

        // A long key line still opens or closes a multi-line value, and before the first table header one that gives packages fails the read
        // as a short one does, so a long comment after package = [...] cannot hide the packages in it.
        private LockfileRead? TrackLongKeyLine(string trimmed, int number)
        {
            TrackMultiLineValue(trimmed);
            return _beforeFirstHeader ? ReadRootKey(trimmed, number) : null;
        }

        // A table header. One that is not well-formed fails the read, so the packages after it are not lost unnoticed.
        private LockfileRead? ReadHeader(string trimmed, int number)
        {
            var header = TomlHeader.Match(trimmed);
            if (!header.Success || header.Groups[1].Value.Length != header.Groups[3].Value.Length || header.Groups[2].Value.Contains('\\'))
                return LockfileRead.Failed($"line {number} is not a well-formed table header");
            if (!Flush())
                return Stopped();
            _inPackage = header.Groups[1].Value == "[[" && TomlKey(header.Groups[2].Value) == "package";
            _packageStart = number;
            _beforeFirstHeader = false;
            return null;
        }

        // Notes a key whose value opens a multi-line string or array, so the lines that follow are read as part of the value. The value is
        // scanned whole, so a """ or ''' string in it, also inside an inline table, is stepped over and no bracket inside it opens an array.
        private void TrackMultiLineValue(string trimmed)
        {
            var assign = KeyEnd(trimmed);
            if (assign <= 0)
                return;
            _arrayDepth = ScanArrayText(trimmed, assign + 1, 0, out _openString);
        }

        // A key of the whole file, written before the first table header. Packages are read only from [[package]] tables, so a key whose first
        // part is package, such as package = [{ name = "acme-a" }], which TOML reads as the same list, fails the read instead of being missed.
        // So does an escaped key, which could spell the same word. A quoted key such as "package.note" is another key, and is read on.
        private static LockfileRead? ReadRootKey(string trimmed, int number)
        {
            var equals = KeyEnd(trimmed);
            if (equals <= 0)
                return null;
            var rawKey = trimmed[..equals].Trim();
            if (rawKey.Contains('\\'))
                return LockfileRead.Failed($"line {number} has an escaped key, which is not read");
            return FirstKeyPart(rawKey) == "package"
                ? LockfileRead.Failed($"line {number} gives packages outside a [[package]] table, which are not read")
                : null;
        }

        // A key of the package table being read: its name, version and source. An escaped key, name or version fails the read.
        private LockfileRead? ReadPackageKey(string trimmed, int number)
        {
            var equals = KeyEnd(trimmed);
            if (equals <= 0)
                return null;
            var rawKey = trimmed[..equals].Trim();
            if (rawKey.Contains('\\'))
                return LockfileRead.Failed($"line {number} has an escaped key, which is not read");
            var key = TomlKey(rawKey);
            var value = trimmed[(equals + 1)..].Trim();
            if (key is "name" or "version" && value.Length > 0 && value[0] == '"' && value.Contains('\\'))
                return LockfileRead.Failed($"line {number} has an escaped {key}, which is not read");
            switch (key)
            {
                case "name" when _name == null: // the first name of a package table is kept, so a later key cannot rename it
                    _name = TomlString(value);
                    _line = number;
                    break;
                case "version":
                    _version = TomlString(value);
                    break;
                case "source":
                    _local = IsLocalSource(value);
                    _sourceText = ValueOpen ? new StringBuilder(value) : null;
                    _sourceCut = false;
                    break;
            }
            return null;
        }

        // Adds the package being read. False when the package cap is reached, or (with the problem set) when a [[package]] table gave no name.
        private bool Flush()
        {
            if (_inPackage && string.IsNullOrEmpty(_name))
            {
                _problem = $"the package table on line {_packageStart} has no name that can be read";
                return false;
            }
            if (_inPackage && !_local)
            {
                if (_result.Count >= MaxPackagesPerLockfile)
                    return false;
                _result.Add(new LockedPackage(_name!, string.IsNullOrEmpty(_version) ? "unknown" : _version, null, _line));
            }
            _name = _version = null;
            _line = null;
            _local = false;
            _sourceText = null;
            _sourceCut = false;
            return true;
        }

        // The result when Flush stops the read: a failure when a package table gave no name, otherwise the packages read up to the cap.
        private LockfileRead Stopped() => _problem == null ? new LockfileRead(_result, Truncated: true) : LockfileRead.Failed(_problem);
    }

    // The first part of a dotted key, with its quotes removed: "package" for package, package.name and "package".name, but "package.note"
    // for the quoted key "package.note", whose dot is part of the key.
    private static string FirstKeyPart(string key)
    {
        if (key.Length > 0 && key[0] is '"' or '\'')
            return key[1..SkipQuoted(key, 0)];
        var dot = key.IndexOf('.');
        return (dot < 0 ? key : key[..dot]).Trim();
    }

    // The index of the "=" that ends the key of a key line, or -1 when there is none. A quoted part of the key is stepped over, so an "=" inside
    // it, as in "name=x" = "y", does not end the key. A quoted part that is not closed gives -1.
    private static int KeyEnd(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] is '"' or '\'')
                i = SkipQuoted(line, i);
            else if (line[i] == '=')
                return i;
        }
        return -1;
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

    // The index of the first character at or after start that is not white space, a comma or a comment (a "#" up to the end of its line, as
    // an inline table written over several lines can hold).
    private static int SkipSeparators(string text, int start)
    {
        var i = start;
        while (i < text.Length)
        {
            if (text[i] == '#')
                i = LineEnd(text, i);
            else if (char.IsWhiteSpace(text[i]) || text[i] == ',')
                i++;
            else
                break;
        }
        return i;
    }

    // The index of the line break at or after start, or text.Length when the text has none.
    private static int LineEnd(string text, int start)
    {
        var end = text.IndexOf('\n', start);
        return end < 0 ? text.Length : end;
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
    // text up to "," or "}". A "#" outside quotes starts a comment, which runs to the end of its line, so no bracket inside it counts.
    private static int SkipInlineValue(string text, int start)
    {
        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '"' or '\'')
                i = SkipString(text, i);
            else if (c == '#')
                i = LineEnd(text, i);
            else if (depth == 0 && EndsInlineValue(c))
                return i;
            else
                depth += BracketStep(c);
        }
        return text.Length;
    }

    // The index of the last character of the string that opens at open: a multi-line string (MultiLineStringEnd) or a one-line string
    // (SkipQuoted), or text.Length when it is not closed.
    private static int SkipString(string text, int open)
    {
        if (MultiLineDelimiterAt(text, open) is not { } delimiter)
            return SkipQuoted(text, open);
        var end = MultiLineStringEnd(text, open + delimiter.Length, delimiter);
        return end < 0 ? text.Length : end - 1;
    }

    // True for a character that ends a value written outside brackets: the "," before the next key, or the "}" or "]" that closes the table.
    private static bool EndsInlineValue(char c) => c is ',' or '}' or ']';

    // 1 for a bracket that opens a nested table or array, -1 for one that closes it, 0 for any other character.
    private static int BracketStep(char c) => c switch
    {
        '{' or '[' => 1,
        '}' or ']' => -1,
        _ => 0,
    };

    /// <summary>
    /// Reads a TOML array value from <paramref name="start"/> and gives the bracket depth after it (at least 0), starting from
    /// <paramref name="depth"/>: the open brackets and braces minus the closed ones, with quoted strings and a trailing comment (a <c>#</c>
    /// outside quotes) left out. Braces count too, so an inline table written over several lines, as TOML 1.1 allows, is one value and no key
    /// inside it is read as a key of the package. A basic string (<c>"..."</c>) steps over each backslash escape; a literal string
    /// (<c>'...'</c>) has none. A quote that is never closed counts as a plain character, and so does every later quote of the same kind, as
    /// none of them can be closed either. A multi-line string (<c>"""</c> or <c>'''</c>) is stepped over whole, whether an array is open or not, so no bracket or <c>#</c> inside it counts;
    /// <paramref name="open"/> is its delimiter when it runs past the end of the text, so the lines after it are read as the string. Each
    /// character is looked at a fixed number of times, so a very long line costs linear time.
    /// </summary>
    private static int ScanArrayText(string text, int start, int depth, out string? open)
    {
        open = null;
        var doubleCanClose = true;
        var singleCanClose = true;
        for (var i = start; i < text.Length && text[i] != '#'; i++)
        {
            var c = text[i];
            if (c is '"' or '\'' && (SkipMultiLineString(text, ref i, ref open) || SkipClosedQuote(text, ref i, ref doubleCanClose, ref singleCanClose)))
                continue;
            depth += BracketStep(c);
        }
        return Math.Max(0, depth);
    }

    // Steps i over a """ or ''' string that opens at i, and returns true: to its last character, or to the end of the text with open set to the
    // delimiter when the string is not closed on this line. False for any other quote. It is stepped over whole wherever it is, as pairing its
    // quotes one by one could read a bracket inside it, as in x = ''''[ ''''', as one that opens an array.
    private static bool SkipMultiLineString(string text, ref int i, ref string? open)
    {
        if (MultiLineDelimiterAt(text, i) is not { } delimiter)
            return false;
        var end = MultiLineStringEnd(text, i + delimiter.Length, delimiter);
        if (end < 0)
        {
            open = delimiter;
            i = text.Length;
            return true;
        }
        i = end - 1;
        return true;
    }

    // The multi-line string delimiter (""" or ''') that starts at index i of text, or null.
    private static string? MultiLineDelimiterAt(string text, int i)
    {
        foreach (var delimiter in MultiLineDelimiters)
        {
            if (text.AsSpan(i).StartsWith(delimiter, StringComparison.Ordinal))
                return delimiter;
        }
        return null;
    }

    private static readonly string[] MultiLineDelimiters = ["\"\"\"", "'''"];

    // Steps i to the closing quote of the string that opens at i, and returns true, when it is closed. A quote that is never closed returns false
    // and marks its kind as unclosable, so each later quote of that kind is a plain character and the rest of the line is not scanned again.
    private static bool SkipClosedQuote(string value, ref int i, ref bool doubleCanClose, ref bool singleCanClose)
    {
        var isDouble = value[i] == '"';
        if (isDouble ? !doubleCanClose : !singleCanClose)
            return false;
        var close = SkipQuoted(value, i);
        if (close < value.Length)
        {
            i = close;
            return true;
        }
        if (isDouble)
            doubleCanClose = false;
        else
            singleCanClose = false;
        return false;
    }

    // The index just past the closing delimiter of a multi-line string, searched for from start, or -1 when the text holds none. In a basic
    // string (""") a quote after an odd number of backslashes is escaped and closes nothing; a literal string (''') has no escapes. Up to two
    // quotes of the same kind straight after the delimiter are still part of the string, as TOML reads them, so the end is after them.
    private static int MultiLineStringEnd(string text, int start, string delimiter)
    {
        for (var at = text.IndexOf(delimiter, start, StringComparison.Ordinal); at >= 0; at = text.IndexOf(delimiter, at + 1, StringComparison.Ordinal))
        {
            if (delimiter[0] == '"' && BackslashesBefore(text, at) % 2 == 1)
                continue;
            var end = at + delimiter.Length;
            for (var extra = 0; extra < 2 && end < text.Length && text[end] == delimiter[0]; extra++)
                end++;
            return end;
        }
        return -1;
    }

    // How many backslashes come straight before index at of text.
    private static int BackslashesBefore(string text, int at)
    {
        var count = 0;
        for (var k = at - 1; k >= 0 && text[k] == '\\'; k--)
            count++;
        return count;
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
