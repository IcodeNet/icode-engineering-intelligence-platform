using ReviewHost.Core;

namespace ReviewHost;

/// <summary>Which policy command the arguments name.</summary>
public enum PolicyCommandKind
{
    /// <summary>Neither <c>--init-policy</c> nor <c>--explain-policy</c>: the arguments are for a review run.</summary>
    None,

    /// <summary><c>--init-policy</c>: write a starter policy.</summary>
    Init,

    /// <summary><c>--explain-policy</c>: print the effective policy and where each key came from.</summary>
    Explain,

    /// <summary><c>--render-templates &lt;dir&gt;</c>: write the pull request template and the issue forms of the effective policy into a directory.</summary>
    RenderTemplates
}

/// <summary>The parsed arguments of a policy command. <see cref="Error"/> is set when the arguments are not valid; the other values are then not meaningful.</summary>
public sealed record PolicyCommandArguments
{
    /// <summary>The command, or <see cref="PolicyCommandKind.None"/>.</summary>
    public PolicyCommandKind Kind { get; init; }

    /// <summary><c>--profile</c> of <c>--init-policy</c>. Default <see cref="PolicyProfile.Advisory"/>.</summary>
    public PolicyProfile Profile { get; init; } = PolicyProfile.Advisory;

    /// <summary><c>--output</c> of <c>--init-policy</c>; null selects <see cref="PolicyStarter.DefaultOutput"/>.</summary>
    public string? Output { get; init; }

    /// <summary><c>--stack</c> of <c>--init-policy</c>: the names of the stacks (see <see cref="TestExpectationStacks"/>), each once, in the order of the stack list. Empty when the option is not given.</summary>
    public IReadOnlyList<string> Stacks { get; init; } = Array.Empty<string>();

    /// <summary><c>--force</c> of <c>--init-policy</c>: overwrite an existing file.</summary>
    public bool Force { get; init; }

    /// <summary>The directory of <c>--render-templates</c>.</summary>
    public string? TemplatesDirectory { get; init; }

    /// <summary><c>--policy</c> of <c>--explain-policy</c> and <c>--render-templates</c>; null reads <c>EIP_POLICY_PATH</c>, else <see cref="PolicyStarter.DefaultOutput"/>.</summary>
    public string? PolicyPath { get; init; }

    /// <summary><c>--org-policy</c> of <c>--explain-policy</c> and <c>--render-templates</c>; null reads <c>EIP_ORG_POLICY_PATH</c>.</summary>
    public string? OrgPolicyPath { get; init; }

    /// <summary>Why the arguments are not valid, or null.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// Parses the arguments of <c>ReviewHost --init-policy</c>, <c>ReviewHost --explain-policy</c> and <c>ReviewHost --render-templates</c>. A review run takes no arguments,
/// so the arguments are a policy command only when one of the three command flags is present. An option is written <c>--name value</c> or <c>--name=value</c>.
/// </summary>
public static class PolicyCommandLine
{
    /// <summary>The usage text of both commands, printed after an argument error.</summary>
    public const string Usage = """
Usage:
  ReviewHost --init-policy [--profile advisory|enforce] [--stack <name>[,<name>...]] [--output <path>] [--force]
  ReviewHost --explain-policy [--policy <path>] [--org-policy <path>]
  ReviewHost --render-templates <dir> [--policy <path>] [--org-policy <path>]

--init-policy     writes a commented starter policy (default profile advisory, default output .github/eip/policy.yml).
                  The output must be a file inside the current directory. An existing file is kept unless --force is given.
                  --stack turns the test expectation on for the stacks dotnet, node, python, java and go. Give it more than once or
                  separate the names with commas for a repository with several stacks.
--explain-policy  prints the effective policy, the layer that set each key (base, org, repo or default), the locked keys,
                  the configuration notes and the AI review settings. It makes no network call and prints no secret.
--render-templates writes the pull request template and the issue forms that the templates section of the effective policy
                  describes into <dir>, at their paths in the repository (default .github/pull_request_template.md and
                  .github/ISSUE_TEMPLATE/bug.yml, feature.yml and chore.yml). The same policy always gives the same files.
                  It makes no network call. With templates.pullRequest.source: repo-file the pull request template is the
                  repository's own file and is not written.

Exit codes: 0 done; 1 refused (an existing file, an unsafe output path, a refused policy layer, a locked key set under lockViolation: block); 2 invalid arguments.
""";

    /// <summary>True when <paramref name="args"/> holds <c>--init-policy</c>, <c>--explain-policy</c> or <c>--render-templates</c> (also written <c>--render-templates=&lt;dir&gt;</c>).</summary>
    public static bool IsPolicyCommand(IReadOnlyList<string> args) =>
        args.Any(arg => arg == "--init-policy" || arg == "--explain-policy" || arg == "--render-templates" || arg.StartsWith("--render-templates=", StringComparison.Ordinal));

    /// <summary>Parses <paramref name="args"/>. Without a command flag the result is <see cref="PolicyCommandKind.None"/> and the other arguments are not looked at.</summary>
    public static PolicyCommandArguments Parse(IReadOnlyList<string> args)
    {
        if (!IsPolicyCommand(args))
            return new PolicyCommandArguments();

        var kind = PolicyCommandKind.None;
        var profile = PolicyProfile.Advisory;
        string? output = null, policy = null, orgPolicy = null, templatesDirectory = null;
        var force = false;
        var stackNames = new List<string>();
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

            if (arg != "--stack" && !seen.Add(arg))
                return Invalid($"{Show(arg)} is given more than once");

            switch (arg)
            {
                case "--init-policy" or "--explain-policy":
                    if (inlineValue != null)
                        return Invalid($"{arg} takes no value");
                    if (kind != PolicyCommandKind.None)
                        return Invalid(CombinedError);
                    kind = arg == "--init-policy" ? PolicyCommandKind.Init : PolicyCommandKind.Explain;
                    break;
                case "--force":
                    if (inlineValue != null)
                        return Invalid("--force takes no value");
                    force = true;
                    break;
                case "--render-templates":
                    if (kind != PolicyCommandKind.None)
                        return Invalid(CombinedError);
                    var directory = inlineValue;
                    if (directory == null)
                    {
                        if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                            return Invalid("--render-templates needs a directory");
                        directory = args[++i];
                    }
                    if (string.IsNullOrWhiteSpace(directory))
                        return Invalid("--render-templates needs a directory");
                    kind = PolicyCommandKind.RenderTemplates;
                    templatesDirectory = directory;
                    break;
                case "--profile" or "--output" or "--policy" or "--org-policy" or "--stack":
                    var value = inlineValue;
                    if (value == null)
                    {
                        if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                            return Invalid($"{arg} needs a value");
                        value = args[++i];
                    }
                    if (string.IsNullOrWhiteSpace(value))
                        return Invalid($"{arg} needs a value");
                    switch (arg)
                    {
                        case "--profile":
                            if (value.Trim().Equals("advisory", StringComparison.OrdinalIgnoreCase))
                                profile = PolicyProfile.Advisory;
                            else if (value.Trim().Equals("enforce", StringComparison.OrdinalIgnoreCase))
                                profile = PolicyProfile.Enforce;
                            else
                                return Invalid($"unknown profile '{PolicyLoader.SanitiseForMessage(value)}'; use advisory or enforce");
                            break;
                        case "--stack":
                            stackNames.AddRange(value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                            seen.Add(arg);
                            break;
                        case "--output":
                            output = value;
                            break;
                        case "--policy":
                            policy = value;
                            break;
                        default:
                            orgPolicy = value;
                            break;
                    }
                    break;
                default:
                    return Invalid($"unknown argument '{PolicyLoader.SanitiseForMessage(arg)}'");
            }
        }

        if (kind == PolicyCommandKind.Init && (policy != null || orgPolicy != null))
            return Invalid("--policy and --org-policy belong to --explain-policy and --render-templates");
        if (kind is PolicyCommandKind.Explain or PolicyCommandKind.RenderTemplates && (output != null || force || seen.Contains("--profile") || seen.Contains("--stack")))
            return Invalid("--profile, --stack, --output and --force belong to --init-policy");

        var stacks = TestExpectationStacks.Resolve(stackNames, out var unknownStacks);
        if (unknownStacks.Count > 0)
            return Invalid($"unknown stack '{PolicyLoader.SanitiseForMessage(unknownStacks[0])}'; use {TestExpectationStacks.NameList}");
        if (seen.Contains("--stack") && stacks.Count == 0)
            return Invalid($"--stack needs at least one of {TestExpectationStacks.NameList}");

        return new PolicyCommandArguments { Kind = kind, Profile = profile, Output = output, Stacks = stacks.Select(stack => stack.Name).ToList(), Force = force, PolicyPath = policy, OrgPolicyPath = orgPolicy, TemplatesDirectory = templatesDirectory };
    }

    private const string CombinedError = "--init-policy, --explain-policy and --render-templates cannot be combined";

    private static PolicyCommandArguments Invalid(string error) => new() { Kind = PolicyCommandKind.None, Error = error };

    private static string Show(string arg) => PolicyLoader.SanitiseForMessage(arg);
}
