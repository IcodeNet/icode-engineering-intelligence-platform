# Choose your model provider

EIP sends the redacted diff of a pull request to one model endpoint and reads advisory findings from the reply. Five providers are built into the Review Host: `azure-openai`, `openai`, `openai-compatible`, `anthropic` and `ollama`. This page helps you pick one. The reference for each is [AI providers](../ai-providers.md).

[Wiki home](Home.md) | Next: [Gateway safety](Gateway-safety.md)

AI findings are advisory whichever provider you pick: they never gate a merge. EIP makes no claim that one provider or model reviews better than another, because no live scorecard is published yet (see [The scorecard](#the-scorecard)). Choose on where the data goes, what it costs, whether it can stay local and what your organisation allows.

## Start here

| If you need | Start with |
|-------------|-----------|
| The diff to go only to a service in your own Azure subscription | `azure-openai` ([Azure AI setup](../azure-ai-setup.md)) |
| A hosted service with a single key and no server to run | `openai` or `anthropic`, called directly |
| Claude through a service that another cloud hosts | `anthropic` with `ai.baseUrl` and `ai.allowedHosts` |
| A server or gateway that your organisation already runs | `openai-compatible` (read [Gateway safety](Gateway-safety.md) first) |
| The diff never to leave a machine you control | `ollama` on a self-hosted runner |
| One approved list of providers and models across many repositories | Any provider, with `allowedProviders` and `allowedModels` in the [organisation policy](Organisation-policy.md) |

## Where does the redacted diff go?

Every provider receives the same request: the system prompt, the pull request title and body, linked work-item text when enabled, and the diff, each after redaction and truncation. Redaction replaces the matches of `secretScan.patterns`, email addresses and IPv4 addresses with `[REDACTED:<id>]`. It cannot find a secret that no pattern matches, and it does not remove source code, names or comments. The full list is in [Adoption 4](Adoption-4-AI-assisted.md#what-is-sent-to-the-model).

What differs is the destination, and who sets the terms for it:

| Provider | The redacted diff goes to | Retention, logging, training terms and region are set by |
|----------|---------------------------|----------------------------------------------------------|
| `azure-openai` | The Azure OpenAI or Azure AI Foundry resource named by `AZURE_AI_ENDPOINT` (or `ai.baseUrl`) | Your Azure resource and its configuration |
| `openai` | `api.openai.com`, always | OpenAI |
| `openai-compatible` | The host in `ai.baseUrl`, which must be in `ai.allowedHosts` | Whoever runs that server; with a gateway, the gateway and every provider behind it |
| `anthropic` | `api.anthropic.com`, or the host in `ai.baseUrl` for a hosted Claude | Anthropic, or the service that hosts the model |
| `ollama` | The Ollama server named by `ai.baseUrl`; `http://localhost:11434` without it | You: with a server on the runner, the diff stays on that machine |

Confirm those terms with your data owner before you enable a provider. Three settings decide whether the diff can go somewhere you did not intend:

- **Policy source.** The policy is read from the base commit by default (`policy-source: base`), so a pull request cannot change the endpoint, the allow-list or the key it is judged with. With `policy-source: head`, a pull request can set `ai.baseUrl` and `ai.allowedHosts` together. Keep `base` for any repository that has AI review on.
- **Allow-lists.** `ai.allowedHosts`, `ai.allowedProviders` and `ai.allowedModels` are checked before any request is built, so a provider that the policy does not allow never receives a key or a diff. See [Governance](../ai-providers.md#governance).
- **Fallback.** `ai.fallback` sends the same redacted diff to a second provider when the first fails with a timeout, HTTP 429, an HTTP 5xx status or a network failure. List only providers that your data owner has approved. Each provider reads only its own key. See [Fallback](../ai-providers.md#fallback).

The Review Host logs no prompt, reply or key, and the `Ai` block of `run-summary.json` never holds an endpoint, a key, a prompt or pull request content.

## Control cost

- **Estimate and record.** Set `ai.costPerMillionInputTokens` and `ai.costPerMillionOutputTokens` from the price list of the model you configure. With both set, each run records `Ai.EstimatedCost`.
- **Cut large diffs.** `ai.costBudgetPerRun` cuts a diff to fit an input budget and records `Ai.Truncated`.
- **Stop a run.** `ai.maxCostPerRun` is a hard stop in the currency of `ai.costCurrency`: a call whose estimate would take the run over the cap is not made. It needs both rates.
- **Limit it at the provider too.** EIP's cap does not count the retries that the client library makes inside one call, and a provider can bill each attempt. Set a spending limit with the provider or the gateway as well.
- **A local model costs nothing per call.** The run summary records a cost only if you set rates.

See [Cost control](../ai-providers.md#cost-control) and [Cost cap](../ai-providers.md#cost-cap). To read what your runs spend, see [What to measure](Adoption-4-AI-assisted.md#what-to-measure).

## Keep it local or offline

`provider: ollama` sends the diff to an Ollama server through its OpenAI-compatible endpoint. With the server on the runner, the diff does not leave that machine.

- Plain `http` is accepted for `ollama` only for a loopback host, with `ai.allowPrivateNetwork: true`. Every other host must use `https` and be listed in `ai.allowedHosts`.
- No key is read or sent, and no other provider's key can reach an Ollama server, also when Ollama is a fallback entry.
- The reusable workflow runs on `ubuntu-latest` unless you set its `runs-on` input, for example `'["self-hosted","linux","x64"]'`, so the review job reaches a server on your runner (Linux runners only). See [Ollama](../ai-providers.md#ollama-local-models).
- Use an ephemeral self-hosted runner that is dedicated to trusted repositories, and avoid self-hosted runners for public repositories (see [Self-hosted runners](../cross-repo-consumption.md#self-hosted-runners)).
- A model has a context window, and a large diff can exceed it. Raise the window on the server for the diffs you review.

No speed or review-quality figures are published for local models, and EIP recommends no model: measure the models you consider on your own diffs and hardware.

A server inside your own network that speaks the OpenAI format (`openai-compatible`) also keeps the diff on that network; it needs `https`, and a host that is a private address needs `ai.allowPrivateNetwork: true`.

## Govern providers across repositories

Set the governance keys in a policy that a pull request cannot edit: the base commit, or the organisation policy.

- `allowedProviders`, `allowedModels` and `allowedHosts` restrict where a diff may go. An empty list restricts nothing; to allow no provider, set `ai.enabled: false`.
- `maxCostPerRun` caps a run.
- The organisation policy preset `lockPresets: [security]` locks `ai.allowedProviders`, `ai.allowedModels`, `ai.allowedHosts` and `ai.maxCostPerRun` against repository changes. See [Organisation policy](Organisation-policy.md).
- A governance key that cannot be read skips the review (`governance-invalid`) rather than allowing everything.

A refusal makes no call, adds one Info `EIP-Config` finding that names the policy key, and records `Ai.Status: skipped` with the reason. It never fails a run. The reason codes are in [Troubleshooting](Troubleshooting.md#ai-review-reason-codes).

## Compare the providers

### Credentials and endpoint

| `ai.provider` | Key variable | Workflow secret | `ai.baseUrl` |
|---------------|--------------|-----------------|--------------|
| `azure-openai` | `AZURE_AI_KEY`, with `AZURE_AI_ENDPOINT`; `AZURE_AI_DEPLOYMENT` is optional | `azure-ai-key`, `azure-ai-endpoint`, `azure-ai-deployment` | Optional; replaces `AZURE_AI_ENDPOINT`; `/openai/v1/` is appended |
| `openai` | `OPENAI_API_KEY` | `openai-api-key` | Refused: the host is always `api.openai.com` |
| `openai-compatible` | `EIP_AI_API_KEY` (optional; the placeholder `unused` is sent without it) | `ai-api-key` | Required; `https`; the host must be in `ai.allowedHosts` |
| `anthropic` | `ANTHROPIC_API_KEY` | `anthropic-api-key` | Optional, for a hosted Claude; `https`; the host must be in `ai.allowedHosts` |
| `ollama` | None | None | Optional; `http://localhost:11434` without it; plain `http` only for a loopback host with `allowPrivateNetwork: true` |

`ai.model` is required for `anthropic` and `ollama`. For `azure-openai` it is the deployment name.

### Reply format, allow-lists and tests

| `ai.provider` | Default reply format | Allow-list needs | Tested offline | Scored live |
|---------------|----------------------|------------------|----------------|-------------|
| `azure-openai` | `json-object` | None; a non-empty `allowedHosts` must list the endpoint host | Provider tests and the redaction canary test | Yes, with `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY` as secrets of the `ai-eval` environment |
| `openai` | `json-object` | None; a non-empty `allowedHosts` must list `api.openai.com` | Provider tests and the canary test | Yes |
| `openai-compatible` | `json-object` | `allowedHosts` is required | Provider tests and the canary test | Yes, through a reviewed entry in `eval/ai/live-endpoints.json` |
| `anthropic` | `json-object` stays the policy default, but `anthropic` sends no format for it (or for `none`), so the reply is JSON by prompt only; set `json-schema` to send the findings schema (recommended) | A non-empty `allowedHosts` must list `api.anthropic.com`; a hosted Claude needs its host listed | Provider tests, environment tests and the canary test | Yes |
| `ollama` | `json-object` | A host that is not a loopback host needs `https` and an `allowedHosts` entry | Provider tests, environment tests and the canary test | No: a live run never allows a private network |

"Tested offline" means the unit tests in `review-host/src/ReviewHost.Tests` run in EIP's CI without a network or a key; "scored live" means the live evaluation workflow can run the labelled cases against it on your keys. See [AI evaluation](../ai-evaluation.md). A passing offline test says the Review Host builds the right request and reads a reply correctly. It does not say how useful the findings are.

Whether a server accepts `json-schema` varies by server, version and model, so `json-object` is the default. Try `json-schema` once you have confirmed that your server and model honour it (see [Reply format](../ai-providers.md#reply-format)).

## Quick start

Each block is the smallest policy for the provider. Pass the secret under `secrets:` in the caller workflow, or set the variable in your own job, then open a pull request and read `Ai.Status` and `Ai.Reason` in `run-summary.json`. The policy file is `.github/eip/policy.yml`; a repository `ai` section replaces the whole base `ai` section, so keep the keys you need in it ([Policy cookbook](Policy-cookbook.md#how-the-overlay-works)).

### Azure OpenAI

```yaml
ai:
  enabled: true
  provider: azure-openai
  model: <deployment-name>
```

Secrets: `azure-ai-endpoint` and `azure-ai-key`. Reference: [Azure OpenAI](../ai-providers.md#azure-openai); provisioning: [Azure AI setup](../azure-ai-setup.md).

### OpenAI

```yaml
ai:
  enabled: true
  provider: openai
  model: <model>
```

Secret: `openai-api-key`. Reference: [OpenAI](../ai-providers.md#openai).

### Anthropic

```yaml
ai:
  enabled: true
  provider: anthropic
  model: <model>
  responseFormat: json-schema
```

Secret: `anthropic-api-key`. Reference: [Anthropic](../ai-providers.md#anthropic).

### OpenAI-compatible server or gateway

```yaml
ai:
  enabled: true
  provider: openai-compatible
  model: <model-name-the-server-expects>
  baseUrl: https://models.acme-co.example/v1
  allowedHosts: [models.acme-co.example]
```

Secret: `ai-api-key`, when the server needs a key. Reference: [OpenAI-compatible servers](../ai-providers.md#openai-compatible-servers) and [Endpoint allow-list](../ai-providers.md#endpoint-allow-list). If the server is a gateway, read [Gateway safety](Gateway-safety.md).

### Ollama on your own runner

```yaml
ai:
  enabled: true
  provider: ollama
  model: <model-you-pulled>
  allowPrivateNetwork: true
  timeoutSeconds: 300
```

No secret. Reference: [Ollama](../ai-providers.md#ollama-local-models).

## The scorecard

EIP has a labelled set of 15 synthetic pull requests, a matcher and a scorecard that reports, per provider and model, what the model found, what it missed, what it invented, whether it followed instructions hidden in the diff, whether its reply was valid and what the call cost. The offline part runs in EIP's CI on every pull request. A redaction canary test checks that no seeded secret reaches the request of any of the five providers.

No live scorecard is published yet. The recorded replies in the repository are synthetic and say nothing about any model. Until a live scorecard exists, this documentation names no provider or model as better than another, and you should run the live evaluation on your own keys before you rely on the findings: [AI evaluation](../ai-evaluation.md#run-it-live) explains how, under a budget you set.

## If it does not work

Read `Ai.Status` and `Ai.Reason` in `run-summary.json` and the `EIP-Config` findings in the report, then follow [Troubleshooting](Troubleshooting.md#ai-review-reason-codes). Common questions: [FAQ](FAQ.md#which-model-provider-should-i-use).
