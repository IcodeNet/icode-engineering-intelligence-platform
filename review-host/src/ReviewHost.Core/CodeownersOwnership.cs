using System.Text;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>Who owns the changed files by a CODEOWNERS file: GitHub logins and teams (<c>org/team</c>), without the leading <c>@</c>.</summary>
public sealed record CodeownersOwners(IReadOnlySet<string> Logins, IReadOnlyList<string> Teams)
{
    /// <summary>No owner at all. Also the result for a file that cannot be read with certainty.</summary>
    public static CodeownersOwners None { get; } = new(new HashSet<string>(StringComparer.OrdinalIgnoreCase), []);
}

/// <summary>
/// Reads CODEOWNERS the way GitHub does, to decide who may override a check. This is an authority decision, so it is stricter than the reviewer suggestion in
/// <see cref="CodeownersParser"/> and never grants ownership that GitHub would not. The rules, from GitHub's documentation: the last rule that matches a file wins; a rule with
/// no owner is kept and clears the ownership of what it matches; a pattern without a slash (except at its end) matches at any depth; a directory name matches everything below it;
/// <c>*</c> and <c>?</c> stay inside one folder level and <c>**</c> crosses folders; matching is case-sensitive; a <c>#</c> that starts a word begins a comment. A pattern that GitHub does
/// not support (<c>!</c>, <c>[ ]</c>, a backslash other than <c>\#</c>) or an owner that is neither <c>@user</c>, <c>@org/team</c> nor an email makes the whole file unreadable
/// here, and then nobody counts as a code owner: failing closed is the safe answer for a permission.
/// </summary>
public static partial class CodeownersOwnership
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    private const int MaxTextLength = 3 * 1024 * 1024;
    private const int MaxRules = 5000;
    private const int MaxFiles = 5000;

    private sealed record Rule(Regex Pattern, IReadOnlyList<string> Owners);

    /// <summary>The owners of <paramref name="changedFiles"/>: for each file the owners of the last matching rule, all files together.</summary>
    public static CodeownersOwners OwnersOf(string? text, IReadOnlyList<string> changedFiles)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxTextLength || changedFiles.Count == 0 || changedFiles.Count > MaxFiles)
            return CodeownersOwners.None;
        var rules = Parse(text);
        if (rules == null)
            return CodeownersOwners.None;

        var logins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var teams = new List<string>();
        try
        {
            foreach (var file in changedFiles)
            {
                var path = file.Replace('\\', '/').TrimStart('/');
                if (path.Length == 0)
                    continue;
                IReadOnlyList<string>? owners = null;
                foreach (var rule in rules)
                {
                    if (rule.Pattern.IsMatch(path))
                        owners = rule.Owners;
                }
                foreach (var owner in owners ?? Array.Empty<string>())
                {
                    if (owner.Contains('/'))
                    {
                        if (!teams.Contains(owner, StringComparer.OrdinalIgnoreCase))
                            teams.Add(owner);
                    }
                    else
                    {
                        logins.Add(owner);
                    }
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return CodeownersOwners.None;
        }
        return new CodeownersOwners(logins, teams);
    }

    private static List<Rule>? Parse(string text)
    {
        var rules = new List<Rule>();
        foreach (var raw in text.Split('\n'))
        {
            var line = StripComment(raw.TrimEnd('\r')).Trim();
            if (line.Length == 0)
                continue;
            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var owners = new List<string>();
            for (var i = 1; i < tokens.Length; i++)
            {
                var token = tokens[i];
                if (token.StartsWith('@') && token.Length > 1)
                {
                    var name = token[1..];
                    if (!IsOwnerName(name))
                        return null;
                    owners.Add(name);
                }
                else if (!IsEmail(token))
                {
                    return null;
                }
            }
            var regex = Translate(tokens[0]);
            if (regex == null || rules.Count >= MaxRules)
                return null;
            rules.Add(new Rule(regex, owners));
        }
        return rules;
    }

    /// <summary>The line without a comment: a <c>#</c> at the start of the line or after white space begins one (an escaped <c>\#</c> at the start of a pattern does not).</summary>
    private static string StripComment(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] != '#')
                continue;
            if (i > 0 && line[i - 1] == '\\' && (i == 1 || char.IsWhiteSpace(line[i - 2])))
                continue;
            if (i == 0 || char.IsWhiteSpace(line[i - 1]))
                return line[..i];
        }
        return line;
    }

    private static bool IsOwnerName(string name) =>
        Regex.IsMatch(name, @"^[A-Za-z0-9][A-Za-z0-9_-]{0,38}(/[A-Za-z0-9_-]{1,100})?\z", RegexOptions.CultureInvariant, MatchTimeout);

    // An email owner is valid for GitHub but is not a login this step can compare, so it owns nothing here; it still makes the rule a rule with an owner.
    private static bool IsEmail(string token) =>
        Regex.IsMatch(token, @"^[^@\s]+@[^@\s]+\.[^@\s]+\z", RegexOptions.CultureInvariant, MatchTimeout);

    private static Regex? Translate(string pattern)
    {
        if (pattern.StartsWith(@"\#", StringComparison.Ordinal))
            pattern = pattern[1..];
        if (pattern.Length == 0 || pattern.StartsWith('!') || pattern.Contains('[') || pattern.Contains(']') || pattern.Contains('\\') || pattern.Contains("***"))
            return null;

        var anchored = pattern.StartsWith('/');
        var body = pattern.TrimStart('/');
        var directoryOnly = body.EndsWith('/');
        body = body.TrimEnd('/');
        if (body.Length == 0)
            return null;
        if (body.Contains('/'))
            anchored = true;

        var segments = body.Split('/');
        var sb = new StringBuilder(anchored ? "^" : "^(?:.*/)?");
        for (var s = 0; s < segments.Length; s++)
        {
            var segment = segments[s];
            var last = s == segments.Length - 1;
            if (segment == "**")
            {
                // A leading or middle `**` is any number of folders (or none); a trailing one is everything below.
                sb.Append(last ? ".*" : "(?:[^/]+/)*");
                continue;
            }
            if (segment.Contains("**"))
                return null;
            foreach (var ch in segment)
                sb.Append(ch switch { '*' => "[^/]*", '?' => "[^/]", _ => Regex.Escape(ch.ToString()) });
            if (!last)
                sb.Append('/');
        }

        var lastSegment = segments[^1];
        if (lastSegment == "**")
        {
            // `dir/**` is everything below dir: the slash after dir is already written, and `.*` follows it.
            sb.Append(@"\z");
        }
        else if (directoryOnly)
        {
            sb.Append(@"/.*\z");
        }
        else if (lastSegment == "*")
        {
            // GitHub: `docs/*` is the files directly in docs, not the folders below it.
            sb.Append(@"\z");
        }
        else
        {
            // A name, or a name with a wildcard such as `gen*`, also matches a folder of that name and everything in it, as in gitignore.
            sb.Append(@"(?:/.*)?\z");
        }

        try
        {
            return new Regex(sb.ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline, MatchTimeout);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
