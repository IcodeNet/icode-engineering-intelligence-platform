namespace ReviewHost;

/// <summary>Runs <c>ReviewHost --init-policy</c>, <c>ReviewHost --explain-policy</c>, <c>ReviewHost --render-templates</c> and <c>ReviewHost --dry-run-pr-hygiene</c>. None makes a network call or reads a credential value.</summary>
public static class PolicyCommands
{
    /// <summary>The command did what was asked.</summary>
    public const int ExitOk = 0;

    /// <summary>The command refused: an existing file, an unsafe output path, a refused policy layer, or a locked key set under <c>lockViolation: block</c>.</summary>
    public const int ExitRefused = 1;

    /// <summary>The arguments are not valid.</summary>
    public const int ExitUsage = 2;

    /// <summary><c>--dry-run-pr-hygiene</c> only: the dry run worked and at least one check fails, so a review run that gates would block the merge.</summary>
    public const int ExitWouldBlock = 3;

    /// <summary>
    /// Runs the command that <paramref name="args"/> names. <paramref name="currentDirectory"/> is the working directory and <paramref name="getVariable"/> reads the
    /// <c>EIP_*</c> settings (the environment in a real run). Results go to <paramref name="output"/>, problems to <paramref name="error"/>.
    /// </summary>
    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error, string currentDirectory, Func<string, string?> getVariable)
    {
        var parsed = PolicyCommandLine.Parse(args);
        if (parsed.Error != null)
        {
            error.WriteLine($"ReviewHost: {parsed.Error}");
            error.WriteLine(PolicyCommandLine.Usage);
            return ExitUsage;
        }

        switch (parsed.Kind)
        {
            case PolicyCommandKind.Init:
                var result = PolicyStarter.Write(currentDirectory, parsed.Profile, parsed.Output, parsed.Force, parsed.Stacks);
                if (!result.Written)
                {
                    error.WriteLine(result.Message);
                    return ExitRefused;
                }
                output.WriteLine(result.Message);
                output.WriteLine("Review the file and commit it. See what EIP reads with: ReviewHost --explain-policy");
                return ExitOk;
            case PolicyCommandKind.Explain:
                return PolicyExplainer.Run(parsed, output, error, currentDirectory, getVariable);
            case PolicyCommandKind.RenderTemplates:
                return TemplateRenderCommand.Run(parsed, output, error, currentDirectory, getVariable);
            case PolicyCommandKind.DryRunPrHygiene:
                return PrHygieneDryRunCommand.Run(parsed, output, error, currentDirectory);
            default:
                error.WriteLine("ReviewHost: no policy command given");
                error.WriteLine(PolicyCommandLine.Usage);
                return ExitUsage;
        }
    }
}
