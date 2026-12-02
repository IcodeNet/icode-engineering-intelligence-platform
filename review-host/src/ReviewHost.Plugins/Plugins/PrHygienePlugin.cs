// PR hygiene. Delegates to PrHygieneSkill. Every rule is off unless the prHygiene policy section turns it on.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class PrHygienePlugin : IReviewPlugin
{
    private readonly PrHygieneSkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
