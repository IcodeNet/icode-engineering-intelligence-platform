// Incident correlation (recent incident hotspots, recurrence). Advisory; stub until incident data source wired.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

public sealed class IncidentCorrelationSkill : IReviewSkill
{
    public string Name => "IncidentCorrelation";
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadIncidentFeedback(context.PolicyPath);
        if (!config.Enabled || string.IsNullOrWhiteSpace(config.IncidentDataPath))
            return [];
        // Stub: no incident data source wired; when added, correlate changed files with hotspots.
        return [];
    }
}
