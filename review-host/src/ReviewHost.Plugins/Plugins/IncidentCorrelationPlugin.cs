// Incident correlation. Delegates to IncidentCorrelationSkill. Advisory-only by default.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class IncidentCorrelationPlugin : IReviewPlugin
{
    private readonly IncidentCorrelationSkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
