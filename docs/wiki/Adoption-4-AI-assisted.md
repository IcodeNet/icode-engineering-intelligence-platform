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
| Pull request title | Redacted the same way, then truncated to 500 characters |
| Pull request body | Redacted the same way, then truncated to 4096 characters |
| Linked work-item titles, types, states, parents, related items, and recent comments with their authors | Redacted the same way, when full work-item context is on |
| The PR intent block as a whole | Capped at 8192 characters, after redaction |

Redaction uses the effective `secretScan.patterns`. A repository `secretScan` section without patterns removes the secret patterns from redaction; keep the full list (see [Policy cookbook](Policy-cookbook.md#secret-scan)).

Without `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY` the plugin makes no call; with `ai.baseUrl` set, `AZURE_AI_KEY` is enough. A failed call returns no findings and does not fail the run. A pattern that times out, or a run that uses up its ten-second redaction time budget, replaces the whole text with `[REDACTED:timeout]`; when that is the diff, the plugin makes no call and `Ai.Status` is `skipped` with `Ai.Reason` of `diff-redaction-timed-out`.

Where the data goes:

- The policy comes from the base commit by default (`policy-source: base`). With `policy-source: head` a pull request can set `ai.baseUrl` to any public `https` host, and the key and the redacted diff go there. Keep `base` for any repository that has AI review on.
- `AZURE_AI_ENDPOINT` is a value you set; EIP does not guard it beyond requiring an absolute `http` or `https` URL.
- The endpoint guard on `ai.baseUrl` does not resolve names, so a public name that resolves to a private address is not caught. EIP appends `/openai/v1/` to a `baseUrl`.

## Policy to switch on

```yaml
ai:
  enabled: true
  provider: azure-openai
  model: gpt-4o
  timeoutSeconds: 60
  maxTokens: 4096
  costBudgetPerRun: 0.10
  promptVersion: v1
  minConfidence: 0.7
  costPerMillionInputTokens: 2.50
  costPerMillionOutputTokens: 10.00
  costCurrency: USD
  systemPromptOverrides:
    apps/web: "Review React code for accessibility, state handling and unsafe HTML. Report only findings you are confident about."
    apps/api: "Review .NET code for input validation, authorisation checks and resource leaks. Report only findings you are confident about."
```

- `provider` selects the model client. `azure-openai` is the default and the only supported provider; an unknown value skips AI review and adds an Info `EIP-Config` finding. The client calls the Azure OpenAI v1 API at `https://<resource>.openai.azure.com/openai/v1/` and asks for a JSON object (JSON object mode, not a JSON schema), so the deployment must support `response_format` of type `json_object`.
- `model` is the model or deployment name. `deployment` is an alias; `model` wins when both are set.
- `timeoutSeconds` (1 to 600, default 60) cancels one provider call that runs too long and records the AI call as `failed`. The host raises the plugin timeout to this value plus 5 seconds when `gate.pluginTimeoutSeconds` is lower.
- `baseUrl` optionally replaces the endpoint from `AZURE_AI_ENDPOINT`. It must use `https` and must not name a loopback, link-local or private address; `allowPrivateNetwork: true` allows loopback and private-network hosts, never link-local ones such as `169.254.169.254`. A refused value skips AI review and adds an Info `EIP-Config` finding. See [azure-ai-setup.md](../azure-ai-setup.md#endpoint-and-timeout).
- `costBudgetPerRun` caps the estimated input cost per run. A larger diff is cut to fit.
- `minConfidence` (0 to 1, default 0) drops AI findings whose confidence is lower. The host applies it and counts the drops in `run-summary.json`. A finding without a confidence counts as 0 for this threshold, so with `minConfidence` above 0 the host drops it; the finding itself keeps a null confidence.
- `costPerMillionInputTokens` and `costPerMillionOutputTokens` have no default. Set them from the price list of the model you configure (the values above are examples). With both set, the run records `EstimatedCost`; with neither or only one, it records null. The budget check uses the input rate, or a planning rate of 2.50 per million tokens when none is set. The input rate therefore also drives diff truncation, and a rate of 0 makes the estimated input cost 0, which disables truncation.
- `systemPromptOverrides` maps a path prefix to a prompt. The longest matching prefix among the changed files wins. `ai.systemPrompt` sets one prompt for the whole repository. Both are policy text, sent as written and not redacted, so they must not hold secrets. The policy comes from the base branch by default, so a pull request cannot change them.
- The `AZURE_AI_DEPLOYMENT` secret, when set, takes precedence over `ai.model`.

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
| Tokens used per pull request | `Ai.InputTokens` and `Ai.OutputTokens` in `run-summary.json` |
| Estimated cost per pull request | `Ai.EstimatedCost` and `Ai.Currency` (null unless both rates are set) |
| Whether the budget truncates diffs | `Ai.Truncated` |
| What was redacted | `Ai.Redactions` (`Diff`, `PrTitle`, `PrBody`, `WorkItems`, `Timeouts`) |
| Which provider and model served a run | `Ai.Provider` and `Ai.Model` |
| Which prompt produced a run | `Ai.PromptVersion` and `Ai.PromptSha256`; the hash changes when a repository prompt override changes |
| How many AI findings the threshold removes | `Ai.FindingsReturned`, `Ai.FindingsKept` and `Ai.FindingsBelowMinConfidence` |
| Share of AI findings acted on | Your own count: findings in `findings.json` whose `Id` starts with `AICodeReview-`, against the ones reviewers fixed or dismissed. See [tracking-dismiss-accept-rate.md](../tracking-dismiss-accept-rate.md) |
| Whether the AI step worked | `Ai.Status` (`disabled`, `skipped`, `completed` or `failed`), `Ai.Reason` when a call was skipped for a known cause, and the `PluginOutcomes` entry named `AICodeReview` in `run-summary.json` |

The `Ai` block never holds the endpoint, the key, a prompt or any pull request content. With `ai.enabled: false` it is `{ "Enabled": false, "Status": "disabled" }`. The field list is in [azure-ai-setup.md](../azure-ai-setup.md#audit-trail). Azure cost reports remain the record of what you are billed.

There is no evaluation set for AI review in this repository. Judge usefulness by your own measure and re-check it whenever you change a system prompt or see `Ai.PromptSha256` change.

## Exit criteria

- Cost stays within the budget you set.
- Reviewers find the AI findings useful by the team's own measure.
- Each prompt change is reviewed and its effect on accepted findings is checked.
