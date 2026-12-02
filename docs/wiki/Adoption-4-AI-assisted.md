# Adoption 4: AI-assisted

Add advisory AI review with the model provider you choose: Azure OpenAI, OpenAI, Anthropic, any OpenAI-compatible server, or an Ollama server on your own runner. AI findings appear beside the deterministic ones and never gate a merge.

[Wiki home](Home.md) | Previous: [Adoption 3: Organisation](Adoption-3-Organisation.md)

## Entry criteria

- The deterministic gate is trusted ([Adoption 2](Adoption-2-Enforce.md) exit criteria).
- A model endpoint exists: an Azure OpenAI or Azure AI Foundry deployment ([azure-ai-setup.md](../azure-ai-setup.md)), an OpenAI account, or an OpenAI-compatible server you run ([ai-providers.md](../ai-providers.md)).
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

The reusable workflow maps the `azure-ai-*` secrets to the `AZURE_*` variables, `openai-api-key` to `OPENAI_API_KEY` and `ai-api-key` to `EIP_AI_API_KEY` and `anthropic-api-key` to `ANTHROPIC_API_KEY`, for the Review Host step only. Without its credentials the plugin makes no call: `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY` for `azure-openai` (with `ai.baseUrl` set, `AZURE_AI_KEY` is enough), `OPENAI_API_KEY` for `openai`, `ANTHROPIC_API_KEY` and an explicit `ai.model` for `anthropic`. `openai-compatible` needs `ai.baseUrl` and its host in `ai.allowedHosts`; `EIP_AI_API_KEY` is optional. A failed call returns no findings and does not fail the run. A pattern that times out, or a run that uses up its ten-second redaction time budget, replaces the whole text with `[REDACTED:timeout]`; when that is the diff, the plugin makes no call and `Ai.Status` is `skipped` with `Ai.Reason` of `diff-redaction-timed-out`.

Where the data goes:

- The policy comes from the base commit by default (`policy-source: base`). With `policy-source: head` a pull request can set `ai.baseUrl` to any public `https` host, and the key and the redacted diff go there. Keep `base` for any repository that has AI review on.
- `AZURE_AI_ENDPOINT` is a value you set; EIP does not guard it beyond requiring an absolute `http` or `https` URL.
- For `openai-compatible`, the redacted diff and the key go to the host in `ai.baseUrl`, and that host must be in `ai.allowedHosts`. `ai.allowedHosts` is in the same policy as `ai.baseUrl`: with `policy-source: head` a pull request can set both, so the list protects only with `policy-source: base`. A gating run does not fall back to the head policy. `openai` always uses `api.openai.com` and refuses an `ai.baseUrl`. The endpoint's owner decides retention and training terms; with a gateway, every provider behind it sees the same content. See [ai-providers.md](../ai-providers.md#data-handling).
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

- `provider` selects the model client: `azure-openai` (the default), `openai`, `openai-compatible`, `anthropic` (needs `ANTHROPIC_API_KEY` and an explicit `model`) or `ollama` (a local model; no key, an explicit `model`, and `allowPrivateNetwork: true` for the default `http://localhost:11434`); an unknown value skips AI review and adds an Info `EIP-Config` finding. The `azure-openai` client calls the Azure OpenAI v1 API at `https://<resource>.openai.azure.com/openai/v1/`. By default every provider except `anthropic` asks for a JSON object (JSON object mode), so the model must support `response_format` of type `json_object`; `responseFormat` below changes that. `anthropic` has no JSON object mode: it sends no format for `json-object` or `none` and uses the findings schema for `json-schema`. The providers, the allow-list and the data they receive are described in [ai-providers.md](../ai-providers.md).
- `responseFormat` is `json-object` (the default), `json-schema` (the findings schema; one repeat in `json-object` mode when the server answers HTTP 400 and names the response format) or `none` (the prompt only). The host checks every finding against the diff whichever you choose: a finding for a file outside the diff or a line outside the changed hunks is dropped, and severity is capped at `Major`.
- `allowedHosts` lists the exact host names `baseUrl` may name. `openai-compatible` needs it. `ollama` needs it for any host that is not a loopback host; plain `http` is accepted for `ollama` only for a loopback host with `allowPrivateNetwork: true`, and the diff then stays on the runner. Raise the context window of the Ollama server for large diffs. See [ai-providers.md](../ai-providers.md#ollama-local-models).
- `allowedProviders` and `allowedModels` list the providers and models that may serve the review (a model entry is an exact name or a prefix ending in `*`, for example `gpt-4o*`). A provider or model that is not listed makes no call: the run adds an Info `EIP-Config` finding and `Ai.Status` is `skipped` with the reason `provider-not-allowed` or `model-not-allowed` (`host-not-allowed` for `allowedHosts`). A missing key and an empty list `[]` restrict nothing; `[]` is not a lock-down, so use `ai.enabled: false` to allow nothing. A governance key that cannot be read (not a list, a list of only blank entries, or a cap that is not a number of at least 0) skips the review with the reason `governance-invalid`. Set them in the policy that is read from the base commit; with `policy-source: head` a pull request can edit them.
- `fallback` is an ordered list of up to three `provider` and `model` entries (and an optional `baseUrl`) that run only when the provider before them fails with a timeout, HTTP 429, an HTTP 5xx status or a network failure; any other error ends the run. Each entry passes the same lists, reads only its own key variable (an `azure-openai` entry uses its own model and ignores `AZURE_AI_DEPLOYMENT`) and shares the one `timeoutSeconds` deadline, in which each later entry holds back a reserve, so raise `timeoutSeconds` when you add a fallback. A fallback sends the diff to another provider, so list only providers your data owner has approved. `Ai.Chain` in `run-summary.json` records each provider and its outcome.
- `maxCostPerRun` is a hard stop: with both cost rates set, a call whose estimate (prompt at the input rate, plus `maxTokens` at the output rate) would take the run over it is not made (`Ai.Reason` of `cost-cap`). Retries inside a provider library are not counted. See [ai-providers.md](../ai-providers.md#governance).
- `model` is the model or deployment name. `deployment` is an alias; `model` wins when both are set.
- `timeoutSeconds` (1 to 600, default 60) cancels the AI step when it runs too long, one deadline for every call of the run (each fallback provider, a format repeat and the repair call), and records the AI call as `failed`. The host raises the plugin timeout to this value plus 5 seconds when `gate.pluginTimeoutSeconds` is lower.
- `baseUrl` optionally replaces the endpoint from `AZURE_AI_ENDPOINT`, and is required for `openai-compatible`. It must use `https` and must not name a loopback, link-local or private address; `allowPrivateNetwork: true` allows loopback and private-network hosts, never link-local ones such as `169.254.169.254`. A refused value skips AI review and adds an Info `EIP-Config` finding. See [azure-ai-setup.md](../azure-ai-setup.md#endpoint-and-timeout).
- `costBudgetPerRun` caps the estimated input cost per run. A larger diff is cut to fit.
- `minConfidence` (0 to 1, default 0) drops AI findings whose confidence is lower. The host applies it and counts the drops in `run-summary.json`. A finding without a confidence counts as 0 for this threshold, so with `minConfidence` above 0 the host drops it; the finding itself keeps a null confidence.
- `costPerMillionInputTokens` and `costPerMillionOutputTokens` have no default. Set them from the price list of the model you configure (the values above are examples). With both set, the run records `EstimatedCost`; with neither or only one, it records null. The budget check uses the input rate, or a planning rate of 2.50 per million tokens when none is set. The input rate therefore also drives diff truncation, and a rate of 0 makes the estimated input cost 0, which disables truncation.
- `systemPromptOverrides` maps a path prefix to a prompt. The longest matching prefix among the changed files wins. `ai.systemPrompt` sets one prompt for the whole repository. Both are policy text, sent as written and not redacted, so they must not hold secrets. The policy comes from the base branch by default, so a pull request cannot change them.
- The `AZURE_AI_DEPLOYMENT` secret, when set, takes precedence over `ai.model`.

Pass `azure-ai-endpoint` and `azure-ai-key` (and optionally `azure-ai-deployment`) under `secrets:` in the caller workflow for `azure-openai`, `openai-api-key` for `openai`, or `ai-api-key` for `openai-compatible`, or `anthropic-api-key` for `anthropic`.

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
| Tokens used per pull request | `Ai.InputTokens` and `Ai.OutputTokens` in `run-summary.json`; `Ai.CachedInputTokens` is the part of the input a provider read from its cache (null when not reported) |
| Estimated cost per pull request | `Ai.EstimatedCost` and `Ai.Currency` (null unless both rates are set) |
| Whether the budget truncates diffs | `Ai.Truncated` |
| What was redacted | `Ai.Redactions` (`Diff`, `PrTitle`, `PrBody`, `WorkItems`, `Timeouts`) |
| Which provider and model served a run | `Ai.Provider` and `Ai.Model` |
| How many requests a review took, and which reply format was used | `Ai.Attempts`, `Ai.ResponseFormat`, `Ai.ResponseFormatFallback`, `Ai.FinishReason` and `Ai.OutputTruncated` |
| How many findings the host dropped or changed because the model got the file, the line or the severity wrong | `Ai.Validation` (`Malformed`, `FileNotInDiff`, `LineNotInDiff`, `SeverityCapped`, `TextShortened`) |
| Which prompt produced a run | `Ai.PromptVersion` and `Ai.PromptSha256`; the hash changes when a repository prompt override changes |
| How many AI findings the threshold removes | `Ai.FindingsReturned`, `Ai.FindingsKept` and `Ai.FindingsBelowMinConfidence` |
| Share of AI findings acted on | Your own count: findings in `findings.json` whose `Id` starts with `AICodeReview-`, against the ones reviewers fixed or dismissed. See [tracking-dismiss-accept-rate.md](../tracking-dismiss-accept-rate.md) |
| Whether the AI step worked | `Ai.Status` (`disabled`, `skipped`, `completed` or `failed`), `Ai.Reason` when a call was skipped or failed for a known cause (for example `http-429`, `timeout`, `reply-not-json`), and the `PluginOutcomes` entry named `AICodeReview` in `run-summary.json` |

The `Ai` block never holds the endpoint, the key, a prompt or any pull request content. With `ai.enabled: false` it is `{ "Enabled": false, "Status": "disabled" }`. The field list is in [azure-ai-setup.md](../azure-ai-setup.md#audit-trail). Azure cost reports remain the record of what you are billed.

The repository holds a labelled synthetic evaluation set for AI review that runs offline in CI and can run live against your providers with your keys (see [AI evaluation](../ai-evaluation.md)). No live scorecard is published yet, so judge usefulness by your own measure and re-check it whenever you change a system prompt or see `Ai.PromptSha256` change.

## Exit criteria

- Cost stays within the budget you set.
- Reviewers find the AI findings useful by the team's own measure.
- Each prompt change is reviewed and its effect on accepted findings is checked.
