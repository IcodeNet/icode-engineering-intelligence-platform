# Adoption 4: AI-assisted

Add advisory AI review in your own Azure subscription. AI findings appear beside the deterministic ones and never gate a merge.

[Wiki home](Home.md) | Previous: [Adoption 3: Organisation](Adoption-3-Organisation.md)

## Entry criteria

- The deterministic gate is trusted ([Adoption 2](Adoption-2-Enforce.md) exit criteria).
- An Azure OpenAI or Azure AI Foundry deployment exists in your subscription. See [azure-ai-setup.md](../azure-ai-setup.md).
- The data owner has agreed what is sent (next section).

## What is sent to the model

| Content | Handling |
|---------|----------|
| The unified diff | Redacted first: every `secretScan.patterns` regex, email addresses and IPv4 addresses become `[REDACTED:<id>]`. Truncated to fit `ai.costBudgetPerRun`. |
| Pull request title | Sent as written, truncated to 500 characters |
| Pull request body | Sent as written, truncated to 4096 characters |
| Linked work-item titles, parents, related items and recent comments | Sent as written, when full work-item context is on |
| The PR intent block as a whole | Capped at 8192 characters |

Redaction uses the effective `secretScan.patterns`. A repository `secretScan` section without patterns removes the secret patterns from redaction; keep the full list (see [Policy cookbook](Policy-cookbook.md#secret-scan)).

Without `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY` the plugin makes no call. A failed call returns no findings and does not fail the run.

## Policy to switch on

```yaml
ai:
  enabled: true
  deployment: gpt-4o
  maxTokens: 4096
  costBudgetPerRun: 0.10
  promptVersion: v1
  systemPromptOverrides:
    apps/web: "Review React code for accessibility, state handling and unsafe HTML. Report only findings you are confident about."
    apps/api: "Review .NET code for input validation, authorisation checks and resource leaks. Report only findings you are confident about."
```

- `costBudgetPerRun` caps the estimated input cost per run. A larger diff is cut to fit.
- `systemPromptOverrides` maps a path prefix to a prompt. The longest matching prefix among the changed files wins. `ai.systemPrompt` sets one prompt for the whole repository.
- The `AZURE_AI_DEPLOYMENT` secret, when set, takes precedence over `ai.deployment`.

Pass `azure-ai-endpoint` and `azure-ai-key` (and optionally `azure-ai-deployment`) under `secrets:` in the caller workflow.

To use Azure Boards context, put `AB#<id>` in the pull request title or body and add:

```yaml
businessContext:
  enabled: true
  workItemLinkCheckEnabled: true
  workItemRequireRef: false
  fetchFullContext: true
  azureDevOpsOrg: acme-co
  azureDevOpsProject: acme-orders
```

`fetchFullContext` and `workItemRequireRef` are opt-in. The credential comes from `EIP_AZURE_DEVOPS_PAT` or `az login`, never from the policy.

AI stays advisory whatever the policy says. `plugins.AICodeReview.advisoryOnly: false` is ignored and reported as a configuration finding.

## What to measure

| Question | Source |
|----------|--------|
| Tokens used per pull request | The run log line `AICodeReview: tokens used` |
| Whether the budget truncates diffs | The run log line `diff truncated` |
| Share of AI findings acted on | Your own count: findings in `findings.json` whose `Id` starts with `AICodeReview-`, against the ones reviewers fixed or dismissed. See [tracking-dismiss-accept-rate.md](../tracking-dismiss-accept-rate.md) |
| Whether the AI step worked | `PluginOutcomes` entry named `AICodeReview` in `run-summary.json` |

Cost is not recorded in the artefacts. Read it from your Azure cost reports for the deployment.

There is no evaluation set for AI review in this repository. Judge usefulness by your own measure and re-check it whenever you change `promptVersion` or a system prompt.

## Exit criteria

- Cost stays within the budget you set.
- Reviewers find the AI findings useful by the team's own measure.
- Each prompt change is reviewed and its effect on accepted findings is checked.
