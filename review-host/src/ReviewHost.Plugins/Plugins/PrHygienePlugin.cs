// PR hygiene. Delegates to PrHygieneSkill. Every rule is off unless the prHygiene policy section turns it on.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class PrHygienePlugin : IReviewPlugin
{
    private readonly PrHygieneSkill _skill;

    /// <summary>A plugin whose skill reads the repository's own pull request template itself when the policy asks for it.</summary>
    public PrHygienePlugin() => _skill = new PrHygieneSkill();

    /// <summary>A plugin whose skill judges the description by <paramref name="template"/>, the template the host worked out once for the run.</summary>
    public PrHygienePlugin(EffectivePullRequestTemplate? template) => _skill = PrHygieneSkill.WithResolvedTemplate(template);

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
