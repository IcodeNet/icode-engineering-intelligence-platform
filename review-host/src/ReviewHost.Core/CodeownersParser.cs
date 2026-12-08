using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Parses CODEOWNERS and matches changed files to suggest reviewers (PRD §15.1.4).
/// GitHub: later rules take precedence; patterns follow gitignore-style.
/// </summary>
public static class CodeownersParser
{
    private static readonly string[] CodeownersLocations = [".github/CODEOWNERS", "CODEOWNERS", "docs/CODEOWNERS"];

    /// <summary>
    /// Find CODEOWNERS file in repo root (first existing wins).
    /// </summary>
    public static string? FindCodeownersFile(string repoRoot)
    {
        foreach (var rel in CodeownersLocations)
        {
            if (SafeFileReader.Check(repoRoot, rel, out var path) == SafeReadStatus.Ok)
                return path;
        }
        return null;
    }

    /// <summary>
    /// Parse CODEOWNERS and return suggested reviewers for the given changed files.
    /// Each changed file is matched against rules (last matching rule wins); owners are collected uniquely.
    /// </summary>
    public static RoutingResult GetSuggestedReviewers(string repoRoot, IReadOnlyList<string> changedFiles)
    {
        var codeownersPath = FindCodeownersFile(repoRoot);
        if (codeownersPath == null || changedFiles.Count == 0)
            return new RoutingResult();

        var rules = ParseCodeownersFile(codeownersPath, repoRoot);
        if (rules.Count == 0)
            return new RoutingResult();

        var suggested = new HashSet<SuggestedReviewer>(ByValueEquality());

        foreach (var file in changedFiles)
        {
            var relativePath = file.Replace('\\', '/').TrimStart('/');

            List<SuggestedReviewer>? lastMatch = null;
            foreach (var (pattern, owners) in rules)
            {
                if (Matches(pattern, relativePath))
                    lastMatch = owners;
            }
            if (lastMatch != null)
            {
                foreach (var owner in lastMatch)
                    suggested.Add(owner);
            }
        }

        return new RoutingResult { SuggestedReviewers = suggested.ToList() };
    }

    private static List<(string pattern, List<SuggestedReviewer> owners)> ParseCodeownersFile(string path, string repoRoot)
    {
        var lines = SafeFileReader.ReadLines(repoRoot, Path.GetRelativePath(repoRoot, path)).Lines.Select(l => l.Text).ToArray();
        return ParseCodeownersLines(lines);
    }

    /// <summary>
    /// The owners of <paramref name="changedFiles"/> by the CODEOWNERS text <paramref name="codeownersText"/>: for each file the owners of the last rule that matches it, all
    /// files together, without repeats. The one-pull-request override reads the text of CODEOWNERS at the base commit and passes it here, so the pull request cannot change who owns a file.
    /// </summary>
    public static IReadOnlyList<SuggestedReviewer> OwnersOfFiles(string codeownersText, IReadOnlyList<string> changedFiles)
    {
        var rules = ParseCodeownersLines(codeownersText.Split('\n').Select(l => l.TrimEnd('\r')).ToArray());
        var owners = new HashSet<SuggestedReviewer>(ByValueEquality());
        if (rules.Count == 0)
            return [];
        foreach (var file in changedFiles)
        {
            var relativePath = file.Replace('\\', '/').TrimStart('/');
            List<SuggestedReviewer>? lastMatch = null;
            foreach (var (pattern, ruleOwners) in rules)
            {
                // A folder rule (`src/`) owns everything under it; the matcher alone reads it as a name with an empty last part.
                var effective = pattern.EndsWith('/') ? pattern.TrimStart('/') + "**" : pattern.TrimStart('/');
                if (Matches(effective, relativePath))
                    lastMatch = ruleOwners;
            }
            if (lastMatch != null)
            {
                foreach (var owner in lastMatch)
                    owners.Add(owner);
            }
        }
        return owners.ToList();
    }

    private static List<(string pattern, List<SuggestedReviewer> owners)> ParseCodeownersLines(IReadOnlyList<string> lines)
    {
        var rules = new List<(string pattern, List<SuggestedReviewer> owners)>();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            var firstAt = trimmed.IndexOf('@');
            if (firstAt < 0)
                continue;

            var pattern = trimmed[..firstAt].TrimEnd();
            var ownerPart = trimmed[firstAt..];
            var owners = new List<SuggestedReviewer>();
            foreach (var token in ownerPart.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!token.StartsWith('@'))
                    continue;
                var value = token[1..];
                if (value.Contains('/'))
                    owners.Add(new SuggestedReviewer { Team = token });
                else
                    owners.Add(new SuggestedReviewer { Login = value });
            }

            if (pattern.Length > 0 && owners.Count > 0)
                rules.Add((pattern, owners));
        }

        return rules;
    }

    /// <summary>
    /// Simple gitignore-style match: * and ** supported; pattern is path relative to repo root.
    /// </summary>
    private static bool Matches(string pattern, string relativePath)
    {
        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(relativePath))
            return false;

        var segs = pattern.Split('/');
        var pathSegs = relativePath.Split('/');

        int pi = 0, si = 0;
        while (si < segs.Length && pi < pathSegs.Length)
        {
            var seg = segs[si];
            if (seg == "**")
            {
                si++;
                if (si >= segs.Length) return true;
                while (pi < pathSegs.Length)
                {
                    if (MatchesFrom(segs, si, pathSegs, pi)) return true;
                    pi++;
                }
                return false;
            }
            if (!MatchesSegment(seg, pathSegs[pi]))
                return false;
            si++;
            pi++;
        }

        if (si < segs.Length && segs[si] == "**" && si + 1 >= segs.Length)
            return true;
        return si >= segs.Length && pi >= pathSegs.Length;
    }

    private static bool MatchesFrom(string[] segs, int si, string[] pathSegs, int pi)
    {
        while (si < segs.Length && pi < pathSegs.Length)
        {
            var seg = segs[si];
            if (seg == "**")
            {
                si++;
                if (si >= segs.Length) return true;
                for (var p = pi; p <= pathSegs.Length; p++)
                {
                    if (p < pathSegs.Length && MatchesFrom(segs, si, pathSegs, p))
                        return true;
                }
                return false;
            }
            if (!MatchesSegment(seg, pathSegs[pi]))
                return false;
            si++;
            pi++;
        }
        return si >= segs.Length && pi >= pathSegs.Length;
    }

    private static bool MatchesSegment(string patternSeg, string pathSeg)
    {
        if (patternSeg == "*")
            return true;
        if (patternSeg.Contains('*'))
        {
            var regex = "^" + Regex.Escape(patternSeg).Replace("\\*", ".*") + "$";
            return Regex.IsMatch(pathSeg, regex);
        }
        return string.Equals(patternSeg, pathSeg, StringComparison.OrdinalIgnoreCase);
    }

    private static IEqualityComparer<SuggestedReviewer> ByValueEquality()
    {
        return new SuggestedReviewerComparer();
    }

    private sealed class SuggestedReviewerComparer : IEqualityComparer<SuggestedReviewer>
    {
        public bool Equals(SuggestedReviewer? x, SuggestedReviewer? y)
        {
            if (x == null && y == null) return true;
            if (x == null || y == null) return false;
            return string.Equals(x.Login, y.Login, StringComparison.Ordinal) &&
                   string.Equals(x.Team, y.Team, StringComparison.Ordinal);
        }

        public int GetHashCode(SuggestedReviewer obj)
        {
            return HashCode.Combine(obj.Login ?? "", obj.Team ?? "");
        }
    }
}
