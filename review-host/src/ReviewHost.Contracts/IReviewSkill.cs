// Portable behavior contract for review logic. Skills encapsulate what to check;
// plugins are the execution wrapper (timeout, isolation). Skills are unit-testable in isolation.

namespace ReviewHost.Contracts;

/// <summary>
/// Portable review skill: encapsulates evaluation logic that can run inside a plugin
/// or be tested independently. Part of the skills framework.
/// </summary>
public interface IReviewSkill
{
    string Name { get; }
    string Version { get; }
    bool IsApplicable(ReviewContext context);
    IReadOnlyList<Finding> Evaluate(ReviewContext context);
}
