# AI providers

EIP sends the redacted diff of a pull request to one model endpoint (or, with a fallback chain, to the next one when the first fails) and reads advisory findings from the reply. The endpoint is chosen with `ai.provider`. This page covers the five providers the Review Host builds, the endpoint allow-list, how the reply is constrained and checked, and what leaves your network.

AI review is advisory. AI findings never gate a merge, whichever provider serves them.

This page is the reference: for each provider it gives the setup, the key variable, the workflow secret, the policy keys and the limits. To decide which provider to use, start with [Choose your model provider](wiki/Choose-your-model-provider.md). For Azure provisioning steps, see [Azure AI setup](azure-ai-setup.md). To run a gateway yourself, read [Gateway safety](wiki/Gateway-safety.md) first.

## Providers

| `ai.provider` | Endpoint | Key variable | `ai.baseUrl` |
|---------------|----------|--------------|--------------|
| `azure-openai` (default) | `https://<resource>.openai.azure.com/openai/v1/` from `AZURE_AI_ENDPOINT` | `AZURE_AI_KEY` (required) | Optional; replaces `AZURE_AI_ENDPOINT` |
| `openai` | `https://api.openai.com/v1/` | `OPENAI_API_KEY` (required) | Not used: a value is refused (use `openai-compatible` for another host) |
| `openai-compatible` | Your server, at `ai.baseUrl` | `EIP_AI_API_KEY` (optional) | Required; needs its host in `ai.allowedHosts` |
| `anthropic` | `https://api.anthropic.com` (the Messages API) | `ANTHROPIC_API_KEY` (required) | Optional, for a hosted Claude; with it, its host must be in `ai.allowedHosts` |
| `ollama` | `<baseUrl>/v1/` of an Ollama server; `http://localhost:11434/v1/` without `ai.baseUrl` | None: no key is read or sent | Optional, the address of the server; plain `http` only for a loopback host with `ai.allowPrivateNetwork: true` (see [Ollama](#ollama-local-models)) |

The first three and `ollama` use the OpenAI chat completions API through the same client. `anthropic` uses the official Anthropic client (see [Anthropic](#anthropic)). `AZURE_AI_DEPLOYMENT` overrides `ai.model` for `azure-openai`; the other providers take the model from `ai.model`.

`openai-compatible` covers any server that serves `POST <baseUrl>/chat/completions` in the OpenAI format: a self-hosted inference server such as vLLM, a local model server that exposes an OpenAI endpoint, or a gateway that routes to other providers (see [Gateways](#gateways)). When `EIP_AI_API_KEY` is not set, the client sends the placeholder bearer value `unused`, which a server that needs no key ignores.

The Review Host reads the key variables from its process environment. Keep them in your CI secret store and never in the policy.

## Workflow secrets

The reusable workflow maps these optional secrets to environment variables of the Review Host step. They never reach the baseline publishing job, and GitHub does not pass secrets to workflows triggered by pull requests from forks.

| Provider | Workflow secret | Environment variable | Without it |
|----------|-----------------|----------------------|------------|
| `azure-openai` | `azure-ai-endpoint`, `azure-ai-key`, `azure-ai-deployment` (optional) | `AZURE_AI_ENDPOINT`, `AZURE_AI_KEY`, `AZURE_AI_DEPLOYMENT` | The provider is skipped (with `ai.baseUrl` set, `AZURE_AI_KEY` is enough) |
| `openai` | `openai-api-key` | `OPENAI_API_KEY` | The provider is skipped |
| `openai-compatible` | `ai-api-key` (optional) | `EIP_AI_API_KEY` | The server is called without a key |
| `anthropic` | `anthropic-api-key` | `ANTHROPIC_API_KEY` | The provider is skipped |
| `ollama` | None | None | Not applicable: no key is read |

When the host runs outside the reusable workflow, for example on your own runner, set the variables in your own job. The secrets are listed with the other optional secrets in [cross-repo-consumption.md](cross-repo-consumption.md#9-optional-secrets-ai-and-persistence).

## Policy

```yaml
ai:
  enabled: true
  provider: openai-compatible
  model: acme-review-model           # the model name the server expects
  baseUrl: https://models.acme-co.example/v1
  allowedHosts:
    - models.acme-co.example         # exact host names; required for openai-compatible
  responseFormat: json-object        # json-object (default) | json-schema | none
  timeoutSeconds: 60
  maxTokens: 4096
  minConfidence: 0.7
```

| Key | Meaning |
|-----|---------|
| `enabled` | `true` turns AI review on. The default policy sets it to `false`. |
| `provider` | `azure-openai`, `openai`, `openai-compatible`, `anthropic` or `ollama`. Any other value skips AI review with an Info `EIP-Config` finding. |
| `model` | The model or deployment name sent in the request. Required for `anthropic` and `ollama`: the value that applies when the policy sets none is not a model of either, so AI review is skipped with an Info `EIP-Config` finding. |
| `baseUrl` | The endpoint. It must pass the endpoint guard and the allow-list (below). A path is kept as written and a trailing slash is added; a query and a fragment are dropped. |
| `allowedHosts` | Exact host names (no scheme, port or path) that `baseUrl` may name. Compared without regard to case. A wildcard, a scheme or a port in an entry matches nothing. |
| `allowPrivateNetwork` | `true` lets `baseUrl` name a loopback or private-network address. Link-local addresses stay refused. |
| `responseFormat` | How the reply is constrained (see [Reply format](#reply-format)). An unknown value is `json-object` and adds an Info `EIP-Config` finding. |
| `allowedProviders`, `allowedModels` | Which providers and models may serve the review (see [Governance](#governance)). |
| `fallback` | Providers tried in order when the one before them fails with a timeout, HTTP 429, an HTTP 5xx status or a network failure (see [Governance](#governance)). |
| `maxCostPerRun` | The most one run may cost (see [Governance](#governance)). |
| `timeoutSeconds` | The deadline of the whole AI step (1 to 600, default 60; see [Timeouts and retries](#timeouts-and-retries)). |
| `maxTokens` | The most output tokens one reply may use. |
| `costBudgetPerRun`, `costPerMillionInputTokens`, `costPerMillionOutputTokens`, `costCurrency` | Diff truncation and the estimated cost (see [Cost control](#cost-control)). |
| `minConfidence` | Findings below this confidence (0 to 1, default 0) are dropped by the host and counted. |

The policy is read from the base commit by default (`policy-source: base`), so a pull request cannot change the endpoint, the allow-list or the key it is judged with.

`ai.allowedHosts` sits in the same policy file as `ai.baseUrl`, so it protects only when the policy comes from the base commit. With `policy-source: head`, a pull request can set `ai.provider`, `ai.baseUrl` and `ai.allowedHosts` together, and the API key and the redacted diff go to the host that the pull request names. Use `policy-source: base` for any repository that has AI review on. When the base commit has no policy file, an advisory run falls back to the head policy and reports `policy-source-used` as `head-fallback`, so the pull request then sets the AI section; a gating run fails instead (see [Cross-repo consumption](cross-repo-consumption.md)).

## Azure OpenAI

`provider: azure-openai` (the default) calls the Azure OpenAI v1 API at `https://<resource>.openai.azure.com/openai/v1/` through the OpenAI client. Provision the resource and the deployment as described in [Azure AI setup](azure-ai-setup.md).

```yaml
ai:
  enabled: true
  provider: azure-openai
  model: gpt-4o                      # the deployment name; AZURE_AI_DEPLOYMENT overrides it
  timeoutSeconds: 60
```

- **Credentials.** `AZURE_AI_ENDPOINT` (the resource root) and `AZURE_AI_KEY`, from the secrets `azure-ai-endpoint` and `azure-ai-key`. `AZURE_AI_DEPLOYMENT`, from `azure-ai-deployment`, takes precedence over `ai.model`.
- **Endpoint.** EIP appends `/openai/v1/` to the endpoint unless it already ends with it (a path that ends with `/openai` gets `/v1`), and sends no `api-version`. `ai.baseUrl`, when set, replaces `AZURE_AI_ENDPOINT` (the key still comes from `AZURE_AI_KEY`, and `AZURE_AI_ENDPOINT` is then not needed), gets the same suffix and goes through the endpoint guard. It cannot name a gateway with another path layout; use `openai-compatible` for that.
- **Reply format.** JSON object mode by default; the findings schema with `responseFormat: json-schema`.
- **Limits.** `AZURE_AI_ENDPOINT` is a value you set as a secret or a variable. EIP checks that it is an absolute `http` or `https` URL, so plain `http` is accepted, and, with a non-empty `allowedHosts`, that its host is listed; the address rules of the endpoint guard apply to `ai.baseUrl` only. Use `policy-source: base` ([Where to set these keys](#where-to-set-these-keys)): with `head`, a pull request can set `ai.baseUrl` to any public `https` host and send `AZURE_AI_KEY` and the redacted diff there.
- **Default model.** When the policy sets no model, `ai.model` is `gpt-4o`, the default of the policy reader and not a recommendation.

## OpenAI

`provider: openai` calls `https://api.openai.com/v1/` with `OPENAI_API_KEY`.

```yaml
ai:
  enabled: true
  provider: openai
  model: example-model               # an OpenAI model name; ai.model supplies it
```

- **Credentials.** `OPENAI_API_KEY`, from the secret `openai-api-key`. Without it the provider is skipped.
- **Endpoint.** Fixed to `api.openai.com`. An `ai.baseUrl` is refused, so a policy edit cannot point an OpenAI key at another host. When `allowedHosts` is not empty it must list `api.openai.com`.
- **Reply format.** JSON object mode by default; `json-schema` is a request that the model may not support (see [Reply format](#reply-format)).

## OpenAI-compatible servers

`provider: openai-compatible` calls `POST <baseUrl>/chat/completions` on a server that you name: a self-hosted inference server such as vLLM, or a gateway (see [Gateways](#gateways)).

```yaml
ai:
  enabled: true
  provider: openai-compatible
  model: acme-review-model
  baseUrl: https://models.acme-co.example/v1
  allowedHosts: [models.acme-co.example]
```

- **Credentials.** `EIP_AI_API_KEY`, from the secret `ai-api-key`, is optional. Without it the client sends the placeholder bearer value `unused`.
- **Endpoint.** `ai.baseUrl` and a matching `ai.allowedHosts` entry are both required; see [Endpoint allow-list](#endpoint-allow-list).
- **Limits.** The key and the redacted diff go to the host you name. Whether a server accepts `json-schema` depends on the server, its version and the model.

## Anthropic

`provider: anthropic` calls the Anthropic Messages API through the official `Anthropic` NuGet package (13.16.0), adapted to the same Microsoft.Extensions.AI interface as the other providers. Everything else is shared: redaction, the finding validator, the single deadline, the repair call and the audit block.

```yaml
ai:
  enabled: true
  provider: anthropic
  model: claude-sonnet-example       # a Claude model name; required
  responseFormat: json-schema        # recommended for anthropic
  timeoutSeconds: 60
  maxTokens: 4096
```

**Direct API.** With no `baseUrl` the client calls `https://api.anthropic.com` and sends `ANTHROPIC_API_KEY` there only. The default host is fixed in the Review Host. When `allowedHosts` is not empty it must list `api.anthropic.com`.

**Hosted Claude.** A Claude that another service hosts, such as Claude on Azure AI Foundry, is reached with `baseUrl` (for example `https://<resource>.services.ai.azure.com/anthropic`) and the same rules as `openai-compatible`: https, no loopback, link-local or private address unless `allowPrivateNetwork` is true, and the exact host in `allowedHosts`. The client appends `/v1/messages` to the path. The key in `ANTHROPIC_API_KEY` is the one that service accepts. The Review Host sends it as the client's standard credential header and supports no other credential type for this provider.

**Key handling.** The Review Host passes the base URL and the key to the client itself. A key passed that way takes precedence over `ANTHROPIC_AUTH_TOKEN`, and a base URL passed that way over `ANTHROPIC_BASE_URL`; tests that set both variables check on the wire that the request goes to the configured host with the configured key only. The client also adds the headers named in `ANTHROPIC_CUSTOM_HEADERS` to every request, so the Review Host removes any header the client does not set itself before the request leaves the process. Redirects are never followed, so the key and the diff go only to the host the policy names. Do not set `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_BASE_URL` or `ANTHROPIC_CUSTOM_HEADERS` on the runner. A failed request is retried up to twice, and the provider can bill each attempt.

**Reply format.** `json-schema` sends the findings schema as `output_config.format`; the schema uses only keywords that Anthropic structured outputs accepts (every object closed, every property required, no numeric or length limits). Claude has no JSON object mode, so `json-object` and `none` both send no format and rely on the prompt; the audit records `none` for either. If the service answers HTTP 400 and names `output_config`, the call is repeated once without the format and `Ai.ResponseFormatFallback` is `true`.

**Tokens.** `Ai.InputTokens` is the whole input: uncached, cache-write and cache-read tokens. `Ai.CachedInputTokens` is the cache-read part, and is null when the provider reports none. The estimated cost prices every input token at the input rate, so it does not apply a cache discount and overstates the cost when the cache is used.

**Workflow secrets.** The key reaches the Review Host through the `anthropic-api-key` secret of the reusable workflow, or through `ANTHROPIC_API_KEY` in your own job (the paragraph on the reusable workflow above lists every mapped secret). Without it the provider is skipped.

**Data handling.** The request carries the same redacted content as for every provider. Retention, logging, training terms and region are those of the service you call: the Anthropic API for a direct call, the hosting service for a hosted Claude. Confirm them with the data owner before you enable the provider.

## Ollama (local models)

`provider: ollama` sends the redacted diff to an [Ollama](https://ollama.com) server through its OpenAI-compatible endpoint (`<baseUrl>/v1/chat/completions`). It uses the same OpenAI client and the same reply handling as `openai-compatible`; no extra package is needed. The model runs where you run Ollama, so with a server on the runner the diff never leaves that machine.

```yaml
ai:
  enabled: true
  provider: ollama
  model: example-model:7b          # a model you pulled with `ollama pull`; required
  allowPrivateNetwork: true        # needed for the default http://localhost:11434
  # baseUrl: http://localhost:11434   # optional; the address of the server, without /v1
  timeoutSeconds: 300
  responseFormat: json-object      # json-object (default) | json-schema | none
```

**No key.** The provider reads no key variable. The OpenAI client needs a credential object, so the Review Host gives it a placeholder and removes the `Authorization` header, and every other header that is not an ordinary request header, before the request leaves the process. No bearer value of any kind is sent, and the key of another provider (`OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `EIP_AI_API_KEY`, the `AZURE_AI_*` variables) can never reach an Ollama server, also when Ollama is a fallback entry. A server that sits behind a gateway that wants a key is an `openai-compatible` server, not `ollama`.

**Where plain `http` is allowed.** Ollama listens on plain `http` and has no TLS of its own. The Review Host accepts an `http` URL for this provider only when both hold:

- `ai.allowPrivateNetwork` is `true`, and
- the host is a loopback host: `localhost`, an address in `127.0.0.0/8`, or `::1`.

Every other `http` URL is refused (an `http` URL for a private address, a link-local address or a public name included). A host that is not a loopback host must use `https` and pass the rules of the [endpoint allow-list](#endpoint-allow-list): its exact name must be in `ai.allowedHosts` (an empty list refuses it), and a private address also needs `ai.allowPrivateNetwork: true`. Link-local addresses, including `169.254.169.254`, are refused with every setting. A loopback host needs no entry in `ai.allowedHosts`, but a non-empty list is applied to it, and without `ai.baseUrl` the default host `localhost` is the one it checks. The guard reads the URL as written and does not resolve names, so `localhost` is taken at its word; use an address (`127.0.0.1`) when the runner's name resolution is not under your control.

`ai.baseUrl` is the address of the server: `/v1/` is appended unless the path already ends in `/v1`. A query and a fragment are dropped, and redirects are never followed.

**Governance and fallback.** `ollama` is a provider like the others. `allowedProviders` must list it, `allowedModels` must match the model name (names such as `example-model:7b` match exactly or by a prefix such as `example-model*`), and a fallback entry `{ provider: ollama, model: ... }` passes the same lists and the same address rules (`allowPrivateNetwork` is the policy's, so it must be `true` for the default server). A hosted provider with a local model as its fallback is a possible shape: the chain moves to the local model on a timeout, HTTP 429, an HTTP 5xx status or a network failure of the hosted one, and the diff goes to the local server only then. List `localhost` in `allowedHosts` when the list is not empty.

**Reply format.** The default is `json-object`, which Ollama serves through `response_format`. `json-schema` is sent as a structured-output request; whether a model honours a schema depends on the model and the Ollama version. A server that answers HTTP 400 and names the response format gets one repeat in `json-object` mode, as for every provider. A model that returns text around the JSON is read as for any other provider, and a reply that is not JSON gets one repair call. `none` sends no format.

**Context length.** Ollama sizes the context window of a model itself, and a pull request diff can be larger than the default window. When the prompt does not fit, the server may drop part of it or the call may fail, and the findings can degrade without an error from the Review Host. Raise the window on the server (the `OLLAMA_CONTEXT_LENGTH` environment variable of the Ollama service, or `num_ctx` in a model file) to a size that holds the largest diff you review, and keep in mind that a larger window needs more memory. The Review Host sends the diff cut to `ai.costBudgetPerRun` (priced at `ai.costPerMillionInputTokens`, or at a planning rate when none is set), so lower that budget to cut a large diff before it is sent; an input rate of 0 disables the cut. Cost for a local model is zero: leave the cost rates out unless you want a figure in the run summary.

**Where to run it.** The model server and the Review Host must be on the same machine (or on a network that you control and reach over `https`):

1. On the machine of a [self-hosted runner](https://docs.github.com/actions/hosting-your-own-runners), install Ollama and start it so that it listens on the loopback address (the default).
2. Pull the model you want with `ollama pull <model>`. Choose one that fits the memory of the machine: the weights and the context window both have to fit, and a model that does not fit is slow or fails.
3. Call the reusable workflow `eip-pr-review.yml` with `runs-on: '["self-hosted","linux","x64"]'` (a single label or a JSON array of labels as a string; see [Self-hosted runners](cross-repo-consumption.md#self-hosted-runners)), so the review job runs on that machine and reaches Ollama on the loopback address. Linux runners only; with `eip-version` the runner must also be x64, and without it the runner builds the Review Host from `eip-ref` and needs .NET 10 (installed by `actions/setup-dotnet`). Alternatively, in your own job with `runs-on: [self-hosted, <your-label>]`, check out the repository, build the Review Host and run it as described in [review-host/README.md](../review-host/README.md) with `EIP_POLICY_PATH` pointing at a policy with the keys above.
4. Keep the policy on the base commit (`policy-source: base`), and use an ephemeral runner that is dedicated to trusted repositories: GitHub advises against self-hosted runners for public repositories, because a pull request from a fork can run code on the runner, and a persistent runner keeps state between jobs (see the security notes in [Self-hosted runners](cross-repo-consumption.md#self-hosted-runners)).

A GitHub-hosted runner can run Ollama too, but it has no GPU and limited memory, so only small models fit and inference runs on the CPU. This page gives no speed or review-quality figures for local models, and recommends no model: measure the models you consider on your own diffs and hardware before you rely on the findings. Findings stay advisory and are validated like those of every other provider.

## Governance

Four keys let an organisation decide where a diff may go and what a run may cost. They are checked before any request is built, so a provider that the policy does not allow never receives a key or a diff. A refusal makes no call, adds one Info `EIP-Config` finding that names the policy key (never the value), and records `Ai.Status: skipped` with a reason. AI review never gates a merge, so a refusal never fails a run.

```yaml
ai:
  enabled: true
  provider: azure-openai
  model: gpt-4o
  allowedProviders: [azure-openai, anthropic]
  allowedModels: ["gpt-4o*", claude-example-model]
  allowedHosts: [acme-eip-ai.openai.azure.com, api.anthropic.com]
  fallback:
    - provider: anthropic
      model: claude-example-model
  maxCostPerRun: 0.50
  costPerMillionInputTokens: 2.50
  costPerMillionOutputTokens: 10.00
```

| Key | Meaning | `Ai.Reason` when it refuses |
|-----|---------|-----------------------------|
| `allowedProviders` | Provider labels that may serve the review. Compared without regard to case. | `provider-not-allowed` |
| `allowedModels` | Model names that may serve the review. An entry is an exact name, or a name ending in one `*` that matches every model with that prefix (`gpt-4o*` matches `gpt-4o` and `gpt-4o-mini`; `*` alone matches every model). Compared without regard to case. A `*` anywhere else matches nothing. For `azure-openai` the model is the deployment name that is sent, so `AZURE_AI_DEPLOYMENT` counts when it is set. | `model-not-allowed` |
| `allowedHosts` | The host rules of [Endpoint allow-list](#endpoint-allow-list). A host outside the list gets the same refusal and audit record as the other two lists. | `host-not-allowed` |
| `maxCostPerRun` | See [Cost cap](#cost-cap). | `cost-cap`, `cost-rates-missing` |

A missing key, a key set to null and an empty list `[]` restrict nothing. An empty list is not a lock-down: to allow no provider at all, set `ai.enabled: false`.

A governance key that cannot be read fails closed. These values make the run skip the AI review, with `Ai.Status: skipped`, `Ai.Reason: governance-invalid` and an Info `EIP-Config` finding that names the key and never its value (for example `ai.allowedProviders: expected a list of names; AI review skipped.`):

- `allowedProviders`, `allowedModels` or `allowedHosts` that is not a list (text, a number, a map), a list whose entries are all blank, or a list with an entry that is itself a list or a map.
- `maxCostPerRun` that is not a number, or is negative.

No client is built and no key is read. The policy validator reports the same keys with the words `AI review skipped`.

With a non-empty `allowedHosts`, the list names the host of every provider in use, including the default hosts `api.openai.com` and `api.anthropic.com`. For `azure-openai` without `ai.baseUrl`, the host of `AZURE_AI_ENDPOINT` must be in the list; a host outside it gives `host-not-allowed`.

### Fallback

`ai.fallback` is an ordered list of up to three entries. Each has a `provider` and a `model` (both required) and an optional `baseUrl`, with the rules of `ai.baseUrl`.

- **When it moves on.** The next entry runs only when the provider before it fails with a timeout, HTTP `429`, an HTTP `5xx` status, or a network failure (an `HttpRequestException`, an `IOException` or a `SocketException`, also as the inner exception of another, or a provider error without an HTTP status). It does not move on after any other exception (a defect in the host or a parse error says nothing about the provider; the run records `provider-error` and ends), after any other HTTP status (a `400`, a rejected key with `401` or `403`, a `404`: another provider would not cure these), after a reply that is not JSON, after a reply cut off at the output limit, or after findings that the validator drops. Only the first call of each provider moves the chain on; a failed repair call ends the run.
- **Same checks.** Every entry passes `allowedProviders`, `allowedModels`, `allowedHosts` and the endpoint guard. A refused entry is never built or called, adds an Info `EIP-Config` finding, and shows its reason in `Ai.Chain`. The next listed entry is still tried.
- **Own keys.** Each provider reads only its own key variable (`OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `EIP_AI_API_KEY`, the `AZURE_AI_*` variables). The key of the provider that failed is never sent to the next one. An entry whose variable is not set is not used and shows `not-configured`. An `azure-openai` entry uses its own `model` as the deployment name and ignores `AZURE_AI_DEPLOYMENT`, which applies to the policy provider only.
- **One deadline.** `ai.timeoutSeconds` is the deadline of the whole AI step, not of each provider. The provider that is called now gets the time that is left less a reserve for each later entry that can still run (10 seconds, or a fifth of `ai.timeoutSeconds` when that is less), and never less than an equal share of the time that is left. With a 60-second timeout and two usable fallback entries, the first provider gets 40 seconds. An entry that the lists refuse, or whose key is not set, holds no reserve. The last provider gets everything that remains, and a run without `ai.fallback` gives the provider the whole deadline. Raise `ai.timeoutSeconds` when you add a fallback, so that the first provider keeps the time it needs. An entry is not called when no time is left; it shows `deadline`. The plugin timeout is raised to `ai.timeoutSeconds` plus five seconds when that is more than `gate.pluginTimeoutSeconds`, so the runner never reports a timeout while a chain is still within its deadline.
- **Where the diff goes.** A fallback sends the same redacted diff to another provider. List only providers that your data owner has approved, and keep `allowedProviders` and `allowedHosts` as narrow as the chain.

### Cost cap

`ai.maxCostPerRun` is a hard stop in the currency of `ai.costCurrency`. It needs both `ai.costPerMillionInputTokens` and `ai.costPerMillionOutputTokens`; without both, no call is made and `Ai.Reason` is `cost-rates-missing`. One rate pair prices every provider of the chain, so set it to the dearest provider's rates.

- **Before a call.** The estimate is the prompt, at four characters to the token, at the input rate, plus `ai.maxTokens` at the output rate. A call whose estimate would take the run over the cap is not made (`cost-cap`, `Ai.Status: skipped` before the first call, `failed` when an earlier call has already run).
- **After a call.** The reported tokens are priced at the rates and added to the spend; a count that the provider does not report is replaced by its estimate. A call that times out counts at its estimate, because the provider may still bill it; an HTTP error status or a network failure counts nothing. The chain does not move on, and the repair call is not made, when the next call would take the spend over the cap.
- **Not counted.** The client library retries a `429`, a `5xx` or a network error up to twice inside one call, and the provider can bill each attempt. Those retries are not counted before they happen, so the real bill can exceed the cap. Treat the cap as a guard on EIP's own calls and set a limit with the provider as well.
- A negative value, or a value that is not a number, skips the AI review with `governance-invalid` (see above); it never means no cap.

### Where to set these keys

Set the governance keys in the policy that is read from the base commit (`policy-source: base`, the default). A pull request then cannot widen what it is judged with. With `policy-source: head`, a pull request can edit the policy it is reviewed under, so it can empty `allowedProviders`, add a host to `allowedHosts` or remove `maxCostPerRun`; the lists then limit only mistakes, not a pull request that sets out to widen them. A repository policy section also replaces the whole `ai` section of the built-in default policy, so the keys must be in the section the run reads. Use `policy-source: base` for every repository that has AI review on, and protect the policy file and the caller workflow with `CODEOWNERS` (see [Add EIP to your repo](add-eip-to-your-repo.md)).

## Endpoint allow-list

`ai.baseUrl` is the one place where the policy can name a host that receives the API key and the redacted diff, so it is checked twice before any request is built:

1. The endpoint guard requires an absolute `https` URL with no user information. It refuses `localhost`, single-label names, names under `.localhost`, `.local`, `.internal` and `.localdomain`, and loopback, private, carrier-grade NAT, unspecified and multicast addresses, unless `ai.allowPrivateNetwork` is `true`. It refuses link-local addresses, including the cloud metadata address `169.254.169.254`, with every setting. An IPv6 address that carries an IPv4 address is checked as that IPv4 address.
2. The host must be one of `ai.allowedHosts`. `openai-compatible` needs the list; with an empty list the endpoint is refused. `openai` always uses `api.openai.com` and refuses an `ai.baseUrl`, so a key meant for OpenAI cannot be pointed at another host by a policy edit; when `ai.allowedHosts` is not empty it must list `api.openai.com` too. For `azure-openai`, a non-empty list is checked against the host of `ai.baseUrl`, or without it against the host of `AZURE_AI_ENDPOINT`. The guard rules below apply to `ai.baseUrl` only; `AZURE_AI_ENDPOINT` is a value you set, and EIP checks only that it is an absolute `http` or `https` URL.

A refused endpoint makes no call. The run adds one Info `EIP-Config` finding that names the policy key and the reason, never the URL, and `Ai.Status` is `skipped`.

Redirects are never followed. A `3xx` answer is an HTTP error status like any other, recorded as `http-30x`, so a server cannot send the key and the diff on to another host.

What the guard reads, in detail:

- An IPv6 address that carries an IPv4 address is checked as that IPv4 address (IPv4-mapped `::ffff:a.b.c.d`, IPv4-translated `::ffff:0:a.b.c.d`, NAT64 `64:ff9b::/96` and 6to4 `2002::/16`), so `[64:ff9b::7f00:1]` is the loopback address. The IPv4-compatible form `::a.b.c.d`, Teredo (`2001::/32`) and the local-use NAT64 prefix (`64:ff9b:1::/48`) are refused with every setting.
- A host that ends in a number is read as an IPv4 address in its legacy forms (decimal, octal with a leading `0`, hexadecimal with `0x`, one to four parts), so `0x7f.1` and `2130706433` are the loopback address. A numeric host that cannot be read that way is refused. A trailing dot on a host is ignored, and a punycode name (`xn--...`) is an ordinary public name.
- The private ranges are `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, the carrier-grade NAT range `100.64.0.0/10` and the unique-local IPv6 range.

Limits of the check:

- The guard reads the URL as written and does not resolve names. A public name that resolves to a private address is not caught; keep the allow-list to names you control.
- The guard requires `https`. The one exception is `provider: ollama`, which accepts plain `http` for a loopback host together with `ai.allowPrivateNetwork: true` (see [Ollama](#ollama-local-models)). Any other server that speaks plain `http` needs a TLS-terminating reverse proxy in front of it.

To set it up:

1. Decide which host serves the model and put exactly that name in `ai.allowedHosts`.
2. Set `ai.provider: openai-compatible` and `ai.baseUrl` to the full endpoint, including `/v1` if the server expects it.
3. Set `ai.model` to the model name the server expects.
4. If the server needs a key, make it available as `EIP_AI_API_KEY` in the environment of the Review Host process.

5. Open a pull request and read `Ai.Status`, `Ai.Reason` and the `EIP-Config` findings in the run.

## Gateways

A gateway is a service that accepts the OpenAI format and routes the call to one or more providers. EIP reaches a gateway through `openai-compatible`. EIP never installs, bundles or starts a gateway; you run it, and it becomes another party that sees every prompt. The redaction runs in the Review Host before the request leaves it, so a gateway receives redacted text only, and its own logs can still hold that text.

[Gateway safety](wiki/Gateway-safety.md) covers how to run one: pin it by digest, isolate its network, keep the keys apart, and what the two supply-chain incidents of 2026 mean for you.

Which models honour a response schema depends on the model the gateway routes to, so start with `responseFormat: json-object`.

## Reply format

`ai.responseFormat` decides what is sent with the request:

| Value | Request | Use it when |
|-------|---------|-------------|
| `json-object` (default) | `response_format` of type `json_object`; the prompt names the shape | The server supports JSON mode |
| `json-schema` | `response_format` of type `json_schema` with the findings schema (every property required, no length or numeric limits) | The server and model support structured output |
| `none` | No `response_format`; only the prompt asks for JSON | The server rejects `response_format` |

With `json-schema`, a server that answers HTTP 400 gets the call once more in `json-object` mode. The audit records the change in `Ai.ResponseFormat` and `Ai.ResponseFormatFallback`. The repeat happens only when the error body names `response_format` or `json_schema`; another `400`, such as a context-length error, is recorded as `http-400` without a second request. A `400` for `json-object` or `none` is not repeated. The body is read for that check only and is never stored or logged. The cost budget does not count the repeat or the repair call up front; their usage is added to the audit afterwards. Whether a server accepts `json-schema` varies by server, version and model, so the default is `json-object`.

The reply is untrusted text. The host reads it entry by entry and keeps only what passes the finding validator:

- A finding needs a `file` and a `message`; an entry without them is dropped as unreadable.
- The file must be one the diff changes, and a `line` must lie inside a changed hunk of that file (context lines of the hunk included). A finding without a line is a file-level finding and stays. A finding for another file or line is dropped. A path with an `a/` or `b/` prefix is read as the path without it. A file that was only renamed has no changed line, so a finding on its new path stays only when it has no line.
- Severity is capped at `Major`. A model cannot raise a `Blocker`.
- A message or suggestion over 1000 characters, or a category over 40, is cut. A rule id outside letters, digits and `. _ : -` is replaced by `AI-General`. Confidence is limited to 0 to 1.
- Properties the model adds are ignored.

When the reply is not valid JSON, EIP sends the same prompts once more with a short instruction to return valid JSON only. It never sends a third request for that reason. If the second reply is not JSON either, the run records `Ai.Status: failed` with the reason `reply-not-json` and no findings.

When the provider stops the reply at the output token limit (`finish_reason: length`), the text may end inside the JSON. EIP reads it if it is complete JSON and otherwise skips it with the reason `output-truncated`, without a repeat call. Raise `ai.maxTokens` if this happens.

## Cost control

Three settings limit what a run spends. Set a limit with the provider as well, because the first two are guards on EIP's own calls.

| Setting | What it does |
|---------|--------------|
| `ai.costBudgetPerRun` | Caps the estimated input cost of one request. A larger diff is cut to fit and the audit records `Truncated`. The estimate uses `ai.costPerMillionInputTokens`, or a planning rate of 2.50 per million input tokens when the policy sets none. A rate of 0 makes the estimated input cost 0, which disables the cut. |
| `ai.maxCostPerRun` | A hard stop for the whole run, with the rules under [Cost cap](#cost-cap). Needs both rates. |
| `ai.maxTokens` | Caps the output tokens of one reply. |

The two rates have no default: set them from the price list of the model you configure, in `ai.costCurrency` (default `USD`). With both set, the audit records `EstimatedCost`; otherwise it is null. Token counts are recorded either way.

## Timeouts and retries

`ai.timeoutSeconds` (1 to 600, default 60) is one deadline for the whole AI step: the first call, each fallback provider, a format repeat and the repair call. The call is cancelled when the time passes and the run records `failed` with the reason `timeout`. A value outside 1 to 600 is limited to that range (zero or less is 60) and reported as one Info `EIP-Config` finding. The host raises the plugin timeout to `ai.timeoutSeconds` plus 5 seconds when that is longer than `gate.pluginTimeoutSeconds` (default 30).

The OpenAI client has its own network timeout, which EIP sets to `ai.timeoutSeconds` plus 5 seconds so that the client never ends a call before EIP does. The client retries a call at most twice after a transient failure such as a `429` or `5xx` response or a network error. Every attempt and every wait falls inside `ai.timeoutSeconds`. A call that is retried after a `5xx` response or a dropped connection can be billed more than once.

## Turning AI off

- Set `ai.enabled: false`. The audit records `{ "Enabled": false, "Status": "disabled" }`.
- Or set `plugins.AICodeReview.enabled: false`.
- A provider whose key variable is not set makes no call (`ollama` reads no key).

## Failures and the audit block

A failed call returns no findings and never fails the run. `Ai.Status` is `failed` and `Ai.Reason` is one of:

| Reason | Cause |
|--------|-------|
| `http-<status>`, for example `http-429` | The provider answered an HTTP error status. The client retries a `429`, a `5xx` or a network error up to twice before it gives up, inside `ai.timeoutSeconds`. A call retried after a `5xx` or a dropped connection can be billed by the provider more than once. |
| `timeout` | The AI step did not finish within `ai.timeoutSeconds`. One deadline covers every call of the run: each provider of a fallback chain, a format repeat and the repair call; the repair call gets only the time that is left. |
| `reply-not-json` | The reply, and the one repeat, were not JSON. |
| `output-truncated` | The reply stopped at the token limit and could not be read. |
| `provider-error` | Another error, such as a network failure or an exception that is not an HTTP status. |
| `cost-cap` | The next call would take the run over `ai.maxCostPerRun`. With no call made yet, `Ai.Status` is `skipped`. |

A diff that cannot be redacted within the time limit is `skipped` with `diff-redaction-timed-out` and no call is made.

A call that the policy does not allow, or that it cannot price, is `skipped` and makes no request: `Ai.Reason` is `provider-not-allowed`, `model-not-allowed`, `host-not-allowed`, `governance-invalid`, `cost-cap` or `cost-rates-missing`.

With `ai.fallback` set, `Ai.Chain` lists the providers the run went through, in order: `Provider`, `Model` and `Outcome`. `Outcome` is `completed` for the provider whose reply was read, otherwise the reason that ended it or kept it from being called (`timeout`, `http-503`, `provider-error`, `provider-not-allowed`, `model-not-allowed`, `host-not-allowed`, `not-configured`, `cost-cap`, `deadline`). `Ai.Provider` and `Ai.Model` name the provider that served the run, or the last one tried, and `Ai.Attempts` counts the requests of every provider. `Chain` is null without `ai.fallback`, and never holds an endpoint, a host or a key.

### Fields of the `Ai` block

Every `run-summary.json` (schema 1.2 or later) carries an `Ai` block, so each run's AI use can be checked without reading logs. The block never holds the endpoint, the key, a prompt or any pull request content. When `ai.enabled` is false it is `{ "Enabled": false, "Status": "disabled" }` and every other property is null.

```json
{
  "Ai": {
    "Enabled": true,
    "Status": "completed",
    "Reason": null,
    "Provider": "azure-openai",
    "Model": "gpt-4o",
    "PromptVersion": "review-v1",
    "InputTokens": 12000,
    "OutputTokens": 3000,
    "EstimatedCost": 0.06,
    "Currency": "USD",
    "Truncated": false,
    "Redactions": { "Diff": 1, "PrTitle": 0, "PrBody": 2, "WorkItems": 0, "Timeouts": 0, "PathNotes": 0 },
    "FindingsReturned": 6,
    "FindingsKept": 4,
    "MinConfidence": 0.7,
    "FindingsBelowMinConfidence": 2
  }
}
```

| Field | Meaning |
|-------|---------|
| `Enabled` | The value of `ai.enabled` in the effective policy |
| `Status` | `disabled` (policy off), `skipped` (policy on, no call made), `completed` or `failed` (see the reasons above) |
| `Reason` | A code from the tables above; null when the run completed |
| `Provider`, `Model` | The provider label and the model or deployment name that served the call; never an endpoint |
| `PromptVersion`, `PromptSha256` | The version of the built-in prompt templates, and the SHA-256 of the system prompt and the user-message templates (not of pull request content). A repository `systemPrompt` or `systemPromptOverrides` entry changes the hash. A run whose prompt carries `ai.pathNotes` records `review-v1-notes.2`, and its hash also covers those notes. A run refused by governance before any prompt is built records `review-v1` and the hash without notes (see [AI reviewer notes per path](wiki/Policy-cookbook.md#ai-reviewer-notes-per-path)) |
| `InputTokens`, `OutputTokens`, `CachedInputTokens` | From the response usage; null when no response arrived or the provider reports none. `CachedInputTokens` is the part of `InputTokens` read from a provider cache |
| `EstimatedCost`, `Currency` | Tokens times the policy rates, divided by one million. Null unless both rates are set and the response reported usage |
| `Truncated` | True when the diff or the pull request context was cut to fit a limit |
| `Redactions` | Replacements made before truncation, by source (`Diff`, `PrTitle`, `PrBody`, `WorkItems`, and `PathNotes` since schema 1.7 for `ai.pathNotes` and the file names listed with them). `Timeouts` counts texts replaced whole by `[REDACTED:timeout]` |
| `FindingsReturned`, `FindingsKept`, `MinConfidence`, `FindingsBelowMinConfidence` | AI findings before and after `ai.minConfidence`, the threshold and the number it dropped. A finding without a confidence counts as 0 for this threshold and keeps a null confidence in the output |
| `Attempts` | Requests made, counting a format fallback and the repeat after a reply that was not JSON. Null when no call was made |
| `ResponseFormat`, `ResponseFormatFallback` | The response format of the last request and whether a `json-schema` request was repeated in `json-object` mode |
| `FinishReason`, `OutputTruncated` | The finish reason of the last reply and whether it stopped at the output token limit |
| `Validation` | What the host dropped (`Malformed`, `FileNotInDiff`, `LineNotInDiff`) or changed (`SeverityCapped`, `TextShortened`) before `FindingsReturned` was counted. See [Reply format](#reply-format) |
| `Chain` | The providers of a fallback chain, as described above |

## Measured quality

EIP has a labelled synthetic evaluation set for AI review, with a matcher, a scorecard and a redaction canary test that covers every provider in the table above. The set runs offline in CI. A live run scores a provider and model on your keys under a budget. One recorded run holds a live scorecard, for one model ([Live results](ai-evaluation.md#live-results)); it is not a comparison, so this page makes no claim that one provider or model reviews better than another. See [AI evaluation](ai-evaluation.md).

## Data handling

Every provider receives the same request: the system prompt, the pull request title and body, linked work-item text when enabled, and the diff, each after redaction and truncation (see [Adoption 4](wiki/Adoption-4-AI-assisted.md#what-is-sent-to-the-model)). Redaction replaces the matches of `secretScan.patterns`, email addresses and IPv4 addresses with `[REDACTED:<id>]`. It cannot find a secret that no pattern matches, and it does not remove source code, names or comments.

The endpoint you configure decides what happens next: its retention, logging, training terms and region are set by whoever runs it. With a gateway, the gateway and every provider behind it see the same content. Before you enable a provider, confirm those terms with the data owner. For a server inside your own network, the redacted diff stays on that network.

A pattern that exceeds its two-second match timeout, or a run that exceeds its ten-second redaction time budget (shared by every text of the run), replaces the whole text it was applied to with `[REDACTED:timeout]`, so nothing of that text is sent. When the diff itself is replaced this way, no call is made and the run records `Status: skipped` with `Reason: diff-redaction-timed-out`.

No prompt, reply or key is logged by the Review Host; the console prints the model name, token counts, the exception type of a failed call and the validator's counts.
