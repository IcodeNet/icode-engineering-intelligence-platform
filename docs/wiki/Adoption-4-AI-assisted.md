# Adoption 4: AI-assisted

Add advisory AI review with the model provider you choose: Azure OpenAI, OpenAI, Anthropic, any OpenAI-compatible server, or an Ollama server on your own runner. AI findings appear beside the deterministic ones and never gate a merge. To pick a provider, read [Choose your model provider](Choose-your-model-provider.md).

[Wiki home](Home.md) | Previous: [Adoption 3: Organisation](Adoption-3-Organisation.md)

## Entry criteria

- The deterministic gate is trusted ([Adoption 2](Adoption-2-Enforce.md) exit criteria).
- You have chosen a provider ([Choose your model provider](Choose-your-model-provider.md)) and its endpoint exists: for example an Azure OpenAI or Azure AI Foundry deployment ([azure-ai-setup.md](../azure-ai-setup.md)), an account with a hosted provider, or a server you run ([ai-providers.md](../ai-providers.md)).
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

The reusable workflow maps each provider's secret to its environment variable for the Review Host step only; the table is in [Workflow secrets](../ai-providers.md#workflow-secrets). Without its credentials the plugin makes no call. A failed call returns no findings and does not fail the run. A pattern that times out, or a run that uses up its ten-second redaction time budget, replaces the whole text with `[REDACTED:timeout]`; when that is the diff, the plugin makes no call and `Ai.Status` is `skipped` with `Ai.Reason` of `diff-redaction-timed-out`.

Where the data goes:

- The policy comes from the base commit by default (`policy-source: base`). With `policy-source: head` a pull request can set `ai.baseUrl` and `ai.allowedHosts` together, and the key and the redacted diff go to a host the pull request names. Keep `base` for any repository that has AI review on.
- The endpoint's owner decides retention, logging and training terms; with a gateway, every provider behind it sees the same content. The destination of each provider is in [Where does the redacted diff go?](Choose-your-model-provider.md#where-does-the-redacted-diff-go), and the checks on the endpoint are in [Endpoint allow-list](../ai-providers.md#endpoint-allow-list).
- The endpoint guard does not resolve names, so a public name that resolves to a private address is not caught.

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

- `provider` selects the model client: `azure-openai` (the default), `openai`, `openai-compatible`, `anthropic` or `ollama`. An unknown value skips AI review and adds an Info `EIP-Config` finding. The per-provider requirements (key, model, base URL) are in [AI providers](../ai-providers.md#providers).
- `model` is the model or deployment name. `deployment` is an alias; `model` wins when both are set. `AZURE_AI_DEPLOYMENT`, when set, takes precedence for `azure-openai`.
- `responseFormat` is `json-object` (the default), `json-schema` or `none`. The host checks every finding against the diff whichever you choose: a finding for a file outside the diff or a line outside the changed hunks is dropped, and severity is capped at `Major`. See [Reply format](../ai-providers.md#reply-format).
- `baseUrl` and `allowedHosts` name the endpoint and the hosts it may use; `allowPrivateNetwork` allows loopback and private-network hosts, never link-local ones. See [Endpoint allow-list](../ai-providers.md#endpoint-allow-list).
- `allowedProviders`, `allowedModels`, `fallback` and `maxCostPerRun` govern where a diff may go and what a run may cost. A refusal makes no call and records the reason (`provider-not-allowed`, `model-not-allowed`, `host-not-allowed`, `governance-invalid`, `cost-cap`, `cost-rates-missing`). Set them in the policy that is read from the base commit. See [Governance](../ai-providers.md#governance) and [Troubleshooting](Troubleshooting.md#ai-review-reason-codes).
- `timeoutSeconds` (1 to 600, default 60) is one deadline for every call of the run, and records the AI call as `failed` when it passes. See [Timeouts and retries](../ai-providers.md#timeouts-and-retries).
- `costBudgetPerRun` caps the estimated input cost per run. A larger diff is cut to fit.
- `minConfidence` (0 to 1, default 0) drops AI findings whose confidence is lower. The host applies it and counts the drops in `run-summary.json`. A finding without a confidence counts as 0 for this threshold, so with `minConfidence` above 0 the host drops it; the finding itself keeps a null confidence.
- `costPerMillionInputTokens` and `costPerMillionOutputTokens` have no default. Set them from the price list of the model you configure (the values above are examples). With both set, the run records `EstimatedCost`; with neither or only one, it records null. The budget check uses the input rate, or a planning rate of 2.50 per million tokens when none is set. The input rate therefore also drives diff truncation, and a rate of 0 makes the estimated input cost 0, which disables truncation.
- `systemPromptOverrides` maps a path prefix to a prompt. The longest matching prefix among the changed files wins. `ai.systemPrompt` sets one prompt for the whole repository. Both are policy text, sent as written and not redacted, so they must not hold secrets. The policy comes from the base branch by default, so a pull request cannot change them.
- `pathNotes` adds reviewer guidance per path glob to the built-in prompt, only for the changed files a glob matches, in a delimited block and after redaction, and only when the policy is read from the base commit. See [AI reviewer notes per path](Policy-cookbook.md#ai-reviewer-notes-per-path).

Pass the secret of your provider under `secrets:` in the caller workflow (see [Workflow secrets](../ai-providers.md#workflow-secrets)).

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

`fetchFullContext` and `workItemRequireRef` are opt-in. The credential is never in the policy. The Review Host reads an Azure DevOps credential from `EIP_AZURE_DEVOPS_PAT` or `AZURE_DEVOPS_PAT`, or from `az login`, when it runs where one exists, such as a local run; the reusable workflow maps its optional `azure-devops-pat` secret (scope Work Items: Read) to `EIP_AZURE_DEVOPS_PAT` on pull request runs, and the action takes the variable from the `env:` of your step. Without a credential the host adds one Info `EIP-Config` note, skips the full context and runs the other checks.

AI stays advisory whatever the policy says. `plugins.AICodeReview.advisoryOnly: false` is ignored and reported as a configuration finding.

## What to measure

| Question | Source |
|----------|--------|
| Tokens used per pull request | `Ai.InputTokens` and `Ai.OutputTokens` in `run-summary.json`; `Ai.CachedInputTokens` is the part of the input a provider read from its cache (null when not reported) |
| Estimated cost per pull request | `Ai.EstimatedCost` and `Ai.Currency` (null unless both rates are set) |
| Whether the budget truncates diffs | `Ai.Truncated` |
| What was redacted | `Ai.Redactions` (`Diff`, `PrTitle`, `PrBody`, `WorkItems`, `PathNotes`, `Timeouts`) |
| Which provider and model served a run | `Ai.Provider` and `Ai.Model` |
| How many requests a review took, and which reply format was used | `Ai.Attempts`, `Ai.ResponseFormat`, `Ai.ResponseFormatFallback`, `Ai.FinishReason` and `Ai.OutputTruncated` |
| How many findings the host dropped or changed because the model got the file, the line or the severity wrong | `Ai.Validation` (`Malformed`, `FileNotInDiff`, `LineNotInDiff`, `SeverityCapped`, `TextShortened`) |
| Which prompt produced a run | `Ai.PromptVersion` and `Ai.PromptSha256`; the hash changes when a repository prompt override changes, and `review-v1-notes.2` marks a run whose prompt carries `ai.pathNotes` |
| How many AI findings the threshold removes | `Ai.FindingsReturned`, `Ai.FindingsKept` and `Ai.FindingsBelowMinConfidence` |
| Share of AI findings acted on | Your own count: findings in `findings.json` whose `Id` starts with `AICodeReview-`, against the ones reviewers fixed or dismissed. The [trend report](Trend-report.md#per-finding-outcomes) gives the fix rate per rule |
| Whether the AI step worked | `Ai.Status` (`disabled`, `skipped`, `completed` or `failed`), `Ai.Reason` when a call was skipped or failed for a known cause (for example `http-429`, `timeout`, `reply-not-json`), and the `PluginOutcomes` entry named `AICodeReview` in `run-summary.json` |

The `Ai` block never holds the endpoint, the key, a prompt or any pull request content. With `ai.enabled: false` it is `{ "Enabled": false, "Status": "disabled" }`. The field list is in [AI providers](../ai-providers.md#fields-of-the-ai-block). Azure cost reports remain the record of what you are billed.

The repository holds a labelled synthetic evaluation set for AI review that runs offline in CI and can run live against your providers with your keys (see [AI evaluation](../ai-evaluation.md)). One recorded run holds a live scorecard, for one model on synthetic cases ([Live results](../ai-evaluation.md#live-results)), so judge usefulness by your own measure and re-check it whenever you change a system prompt or see `Ai.PromptSha256` change.

## Exit criteria

- Cost stays within the budget you set.
- Reviewers find the AI findings useful by the team's own measure.
- Each prompt change is reviewed and its effect on accepted findings is checked.
