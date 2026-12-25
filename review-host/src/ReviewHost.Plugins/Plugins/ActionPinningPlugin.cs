// GitHub Actions references in changed workflow and composite action files must name a full commit SHA. Delegates to ActionPinningSkill.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class ActionPinningPlugin : IReviewPlugin
{
    private readonly ActionPinningSkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
