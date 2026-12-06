using System.Text.RegularExpressions;
using ReviewHost.Core;
using ReviewHost.Plugins.Autofix;

namespace ReviewHost;

/// <summary>The parsed arguments of <c>ReviewHost --fix</c>. <see cref="Error"/> is set when the arguments are not valid; the other values are then not meaningful.</summary>
public sealed record FixCommandArguments
{
    /// <summary><c>--findings</c>: the <c>findings.json</c> of the head commit's review run.</summary>
    public string? FindingsPath { get; init; }

    /// <summary><c>--finding</c>, each once and in order; empty with <see cref="All"/>.</summary>
    public IReadOnlyList<string> FindingIds { get; init; } = Array.Empty<string>();

    /// <summary><c>--all</c>: every finding of the run.</summary>
    public bool All { get; init; }

    /// <summary><c>--checkout</c>; null reads <c>GITHUB_WORKSPACE</c>, else the current directory.</summary>
    public string? Checkout { get; init; }

    /// <summary><c>--output</c>; null reads <c>EIP_OUTPUT</c>, else <c>.eip/out</c> under the checkout.</summary>
    public string? Output { get; init; }

    /// <summary><c>--head-sha</c>: when given, it must equal the <c>headSha</c> of <c>findings.json</c>.</summary>
    public string? HeadSha { get; init; }

    /// <summary><c>--requested-by</c>: the login of the maintainer who asked, recorded in <c>fix-summary.json</c>.</summary>
    public string? RequestedBy { get; init; }

    public string? Error { get; init; }
}

/// <summary>
/// Parses the arguments of <c>ReviewHost --fix</c>. An option is written <c>--name value</c> or <c>--name=value</c>. Exactly one of <c>--all</c> and
/// <c>--finding</c> (one or more, each the fingerprintV2 of a finding) is required, and <c>--findings</c> is required.
/// </summary>
public static class FixCommandLine
{
    public const string Usage = """
Usage:
  ReviewHost --fix --findings <findings.json> --head-sha <sha> --output <dir> (--all | --finding <id> [--finding <id> ...]) [--checkout <dir>] [--requested-by <login>]

--fix  proposes AI fixes for findings of a review run and writes fix-proposals.json and fix-summary.json to the output folder.
       --head-sha must equal the headSha of findings.json and, when the checkout has a .git folder, the commit the checkout is at.
       --output (or EIP_OUTPUT) must be a folder outside the checkout with no symbolic link on its path.
       The policy comes from EIP_POLICY_PATH, an absolute path outside the checkout, with EIP_POLICY_SOURCE=base.
       The effective policy must set ai.enabled and ai.autofix.enabled to true and hold secret patterns; ai.autofix.maxFiles,
       maxChangedLines, lineWindow and ciFiles set the limits, each within its hard maximum.
       --finding takes the finding's fingerprintV2 from findings.json: an id of 32 lower-case hexadecimal characters that does not
       change when lines move. Only deterministic (rule-based) findings are eligible.
       The checkout is read as data; nothing in it is run. The model key comes from the environment.

Exit codes: 0 done (the files are written, also when every finding is rejected); 1 refused (no eligible finding, AI or autofix off, no
secret patterns, a policy not labelled base, a provider, model or host the policy does not allow, an unreadable findings.json, a moved head or an unsafe output
folder; the files are written unless the output folder is the problem); 2 invalid arguments.
""";

    private static readonly Regex Sha = new("^[0-9a-f]{40}([0-9a-f]{24})?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Login = new("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})(?:\\[bot\\])?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>True when <paramref name="args"/> holds <c>--fix</c>.</summary>
    public static bool IsFixCommand(IReadOnlyList<string> args) => args.Any(arg => arg == "--fix");

    public static FixCommandArguments Parse(IReadOnlyList<string> args)
    {
        if (!IsFixCommand(args))
            return Invalid("--fix is not given");

        string? findings = null, checkout = null, output = null, headSha = null, requestedBy = null;
        var all = false;
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            string? inlineValue = null;
            var equals = arg.IndexOf('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && equals > 2)
            {
                inlineValue = arg[(equals + 1)..];
                arg = arg[..equals];
            }

            if (arg != "--finding" && !seen.Add(arg))
                return Invalid($"{PolicyLoader.SanitiseForMessage(arg)} is given more than once");

            switch (arg)
            {
                case "--fix" or "--all":
                    if (inlineValue != null)
                        return Invalid($"{arg} takes no value");
                    all |= arg == "--all";
                    break;
                case "--findings" or "--finding" or "--checkout" or "--output" or "--head-sha" or "--requested-by":
                    var value = inlineValue;
                    if (value == null)
                    {
                        if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                            return Invalid($"{arg} needs a value");
                        value = args[++i];
                    }
                    if (string.IsNullOrWhiteSpace(value))
                        return Invalid($"{arg} needs a value");
                    value = value.Trim();
                    switch (arg)
                    {
                        case "--findings":
                            findings = value;
                            break;
                        case "--finding":
                            if (!FixFindingsFile.IsFindingId(value))
                                return Invalid($"--finding '{PolicyLoader.SanitiseForMessage(value)}' is not a finding id: the fingerprintV2 of findings.json, 32 lower-case hexadecimal characters");
                            if (!ids.Contains(value, StringComparer.Ordinal))
                                ids.Add(value);
                            seen.Add(arg);
                            break;
                        case "--checkout":
                            checkout = value;
                            break;
                        case "--output":
                            output = value;
                            break;
                        case "--head-sha":
                            if (!Sha.IsMatch(value))
                                return Invalid("--head-sha is not a full commit SHA in lower-case hexadecimal");
                            headSha = value;
                            break;
                        default:
                            if (!Login.IsMatch(value))
                                return Invalid("--requested-by is not a GitHub login");
                            requestedBy = value;
                            break;
                    }
                    break;
                default:
                    return Invalid($"unknown argument '{PolicyLoader.SanitiseForMessage(arg)}'");
            }
        }

        if (findings == null)
            return Invalid("--findings is required");
        if (headSha == null)
            return Invalid("--head-sha is required");
        if (all == (ids.Count > 0))
            return Invalid("give either --all or one or more --finding");

        return new FixCommandArguments { FindingsPath = findings, FindingIds = ids, All = all, Checkout = checkout, Output = output, HeadSha = headSha, RequestedBy = requestedBy };
    }

    private static FixCommandArguments Invalid(string error) => new() { Error = error };
}
