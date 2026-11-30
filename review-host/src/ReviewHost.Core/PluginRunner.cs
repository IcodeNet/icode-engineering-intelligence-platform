// Parallel plugin execution; failure isolation; plugin timeouts; PluginFailure finding.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Runs all plugins in parallel with per-plugin timeout. Isolates failures: exceptions or timeouts
/// produce a single PluginFailure finding (Major) and do not crash the host (PRD §6.3).
/// </summary>
public static class PluginRunner
{
    /// <summary>Rule id for plugin failure findings.</summary>
    public const string PluginFailureRule = "PluginFailure";

    /// <summary>
    /// Runs each plugin in parallel. Each plugin gets a timeout; on exception or timeout
    /// a single PluginFailure finding (Major) is added and execution continues.
    /// </summary>
    /// <param name="plugins">Plugins to run (may be empty).</param>
    /// <param name="context">Review context (repo root, changed files, diff).</param>
    /// <param name="pluginTimeout">Max time per plugin; no timeout if null or zero.</param>
    /// <returns>Aggregated findings from all plugins plus any PluginFailure entries.</returns>
    public static IReadOnlyList<Finding> Run(
        IReadOnlyList<IReviewPlugin> plugins,
        ReviewContext context,
        TimeSpan? pluginTimeout)
    {
        var (findings, _) = RunWithOutcomes(plugins, context, pluginTimeout);
        return findings;
    }

    /// <summary>
    /// Runs plugins and returns both findings and per-plugin outcome metadata.
    /// </summary>
    public static (IReadOnlyList<Finding> Findings, IReadOnlyList<PluginOutcome> Outcomes) RunWithOutcomes(
        IReadOnlyList<IReviewPlugin> plugins,
        ReviewContext context,
        TimeSpan? pluginTimeout)
    {
        if (plugins == null || plugins.Count == 0)
            return (Array.Empty<Finding>(), Array.Empty<PluginOutcome>());

        var timeout = pluginTimeout ?? TimeSpan.FromSeconds(30);
        if (timeout <= TimeSpan.Zero)
            timeout = TimeSpan.FromSeconds(30);

        var tasks = plugins.Select(plugin => RunOneWithOutcomeAsync(plugin, context, timeout)).ToArray();
        var results = Task.WhenAll(tasks).GetAwaiter().GetResult();

        var findings = new List<Finding>();
        var outcomes = new List<PluginOutcome>();
        foreach (var (pluginFindings, outcome) in results)
        {
            if (pluginFindings != null)
            {
                foreach (var f in pluginFindings)
                    findings.Add(f with { SourcePlugin = outcome.Name });
            }
            outcomes.Add(outcome);
        }
        return (findings, outcomes);
    }

    private static async Task<(IReadOnlyList<Finding>? Findings, PluginOutcome Outcome)> RunOneWithOutcomeAsync(
        IReviewPlugin plugin,
        ReviewContext context,
        TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var result = await Task.Run(
                () =>
                {
                    cts.Token.ThrowIfCancellationRequested();
                    return plugin.Run(context);
                },
                cts.Token).ConfigureAwait(false);
            sw.Stop();
            var outcome = new PluginOutcome
            {
                Name = plugin.Name, Status = "success",
                FindingCount = result?.Count ?? 0, DurationMs = sw.ElapsedMilliseconds
            };
            return (result, outcome);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            var failure = new[] { CreatePluginFailure(plugin.Name, "Plugin timed out.") };
            var outcome = new PluginOutcome
            {
                Name = plugin.Name, Status = "timeout",
                FindingCount = 1, DurationMs = sw.ElapsedMilliseconds
            };
            return (failure, outcome);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var message = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
            var failure = new[] { CreatePluginFailure(plugin.Name, message) };
            var outcome = new PluginOutcome
            {
                Name = plugin.Name, Status = "failure",
                FindingCount = 1, DurationMs = sw.ElapsedMilliseconds
            };
            return (failure, outcome);
        }
    }

    private static Finding CreatePluginFailure(string pluginName, string message)
    {
        return new Finding
        {
            Id = $"{PluginFailureRule}-{pluginName}",
            Severity = Severity.Major,
            Rule = PluginFailureRule,
            Message = message,
            File = "",
            Category = "Host",
            Line = null,
            Suggestion = "Check plugin implementation and logs.",
            Confidence = 1.0,
            SourcePlugin = pluginName
        };
    }
}

/// <summary>Per-plugin execution outcome metadata.</summary>
public sealed record PluginOutcome
{
    public required string Name { get; init; }
    public required string Status { get; init; }  // "success", "failure", "timeout"
    public int FindingCount { get; init; }
    public long DurationMs { get; init; }
}
