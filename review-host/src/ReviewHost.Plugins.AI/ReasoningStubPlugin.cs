// Stub AI plugin for framework validation. Returns no findings; no LLM/API calls.

using System.Collections.Generic;
using ReviewHost.Contracts;

namespace ReviewHost.Plugins;

public sealed class ReasoningStubPlugin : IAIReviewPlugin
{
    public string Name => "ReasoningStub";

    public IReadOnlyList<Finding> Run(ReviewContext context) => new List<Finding>();
}
