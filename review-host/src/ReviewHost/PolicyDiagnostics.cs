using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost;

/// <summary>
/// The configuration notes that the effective policy raises before any check runs. The review run and <c>--explain-policy</c> both read them from here,
/// so the notes that are explained are the notes that a run reports. None of them reads a credential value or makes a network call.
/// </summary>
public static class PolicyDiagnostics
{
    /// <summary>Boolean values that are not booleans, then unknown sections and keys and values of the wrong type. A missing file gives none.</summary>
    public static IReadOnlyList<string> StructureWarnings(string effectivePolicyPath)
    {
        var warnings = new List<string>();
        warnings.AddRange(PolicyLoader.GetBooleanWarnings(effectivePolicyPath));
        warnings.AddRange(PolicyValidator.Validate(effectivePolicyPath));
        return warnings;
    }

    /// <summary>
    /// Notes on the optional features: a <c>testExpectation.stacks</c> name that no stack has; values of the <c>dependencyReview</c>, <c>aiInventory</c> and <c>portability</c> sections that cannot be used; <c>incidentFeedback</c> without data; values of the <c>templates</c> section
    /// that cannot be used, a refused path among them; AI settings that are corrected; and an AI review that cannot run as configured (an unusable provider, a refused
    /// model or host, an unreadable governance key, a missing credential variable; the notes name the variable and never its value). A missing file gives none.
    /// </summary>
    public static IReadOnlyList<string> FeatureWarnings(string effectivePolicyPath)
    {
        var warnings = new List<string>();
        if (string.IsNullOrEmpty(effectivePolicyPath) || !File.Exists(effectivePolicyPath))
            return warnings;

        var testExpectation = PolicyLoader.LoadTestExpectation(effectivePolicyPath);
        foreach (var unknown in testExpectation.UnknownStacks)
            warnings.Add($"testExpectation.stacks: unknown stack '{PolicyLoader.SanitiseForMessage(unknown)}' is ignored; the stacks are {TestExpectationStacks.NameList}.");
        warnings.AddRange(PolicyLoader.LoadChangedLineCoverage(effectivePolicyPath).Warnings);
        warnings.AddRange(PolicyLoader.LoadDependencyReview(effectivePolicyPath).Warnings);
        warnings.AddRange(PolicyLoader.LoadAiInventory(effectivePolicyPath).Warnings);
        warnings.AddRange(PolicyLoader.LoadPortability(effectivePolicyPath).Warnings);
        var incidentFeedback = PolicyLoader.LoadIncidentFeedback(effectivePolicyPath);
        if (incidentFeedback.Enabled && string.IsNullOrWhiteSpace(incidentFeedback.IncidentDataPath))
            warnings.Add("incidentFeedback enabled but incidentDataPath is empty; incident correlation will produce no findings.");
        warnings.AddRange(PolicyLoader.LoadTemplates(effectivePolicyPath).Warnings);
        warnings.AddRange(PolicyLoader.GetAIConfigWarnings(effectivePolicyPath));
        var aiConfig = PolicyLoader.LoadAIConfig(effectivePolicyPath);
        if (aiConfig.Enabled)
            warnings.AddRange(AiClientFactory.GetConfigWarnings(aiConfig));
        return warnings;
    }
}
