using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Plugins;

public sealed class PrRiskPlugin : IReviewPlugin
{
    private readonly PrRiskSkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);

    /// <summary>Available after Run(): the full aggregated dimension analysis result.</summary>
    public AggregatedRiskResult? LastAggregatedResult => _skill.LastAggregatedResult;
}
