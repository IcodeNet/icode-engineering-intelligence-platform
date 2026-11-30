// When certain paths change, require at least one test file change. delegates to TestExpectationSkill.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class TestExpectationPlugin : IReviewPlugin
{
    private readonly TestExpectationSkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
