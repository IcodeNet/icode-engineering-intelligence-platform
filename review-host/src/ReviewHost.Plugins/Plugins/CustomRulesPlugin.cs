// House rules written in policy (customRules). delegates to CustomRulesSkill.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class CustomRulesPlugin : IReviewPlugin
{
    private readonly CustomRulesSkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
