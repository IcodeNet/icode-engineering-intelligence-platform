# AI providers

EIP sends the redacted diff of a pull request to one model endpoint and reads advisory findings from the reply. The endpoint is chosen with `ai.provider`. This page covers the four providers the Review Host builds, the endpoint allow-list, how the reply is constrained and checked, and what leaves your network.

AI review is advisory. AI findings never gate a merge, whichever provider serves them.

## Providers

| `ai.provider` | Endpoint | Key variable | `ai.baseUrl` |
|---------------|----------|--------------|--------------|
| `azure-openai` (default) | `https://<resource>.openai.azure.com/openai/v1/` from `AZURE_AI_ENDPOINT` | `AZURE_AI_KEY` (required) | Optional; replaces `AZURE_AI_ENDPOINT` |
| `openai` | `https://api.openai.com/v1/` | `OPENAI_API_KEY` (required) | Not used: a value is refused (use `openai-compatible` for another host) |
| `openai-compatible` | Your server, at `ai.baseUrl` | `EIP_AI_API_KEY` (optional) | Required; needs its host in `ai.allowedHosts` |
| `anthropic` | `https://api.anthropic.com` (the Messages API) | `ANTHROPIC_API_KEY` (required) | Optional, for a hosted Claude; with it, its host must be in `ai.allowedHosts` |

The first three use the OpenAI chat completions API through the same client. `anthropic` uses the official Anthropic client (see [Anthropic](#anthropic)). `AZURE_AI_DEPLOYMENT` overrides `ai.model` for `azure-openai`; the other providers take the model from `ai.model`.

`openai-compatible` covers any server that serves `POST <baseUrl>/chat/completions` in the OpenAI format: a self-hosted inference server such as vLLM, a local model server that exposes an OpenAI endpoint, or a gateway that routes to other providers (see [Gateways](#gateways)). When `EIP_AI_API_KEY` is not set, the client sends the placeholder bearer value `unused`, which a server that needs no key ignores.

The Review Host reads the key variables from its process environment. Keep them in your CI secret store and never in the policy.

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
| `provider` | `azure-openai`, `openai`, `openai-compatible` or `anthropic`. Any other value skips AI review with an Info `EIP-Config` finding. |
| `model` | The model or deployment name sent in the request. Required for `anthropic`: the value that applies when the policy sets none is not a Claude model, so AI review is skipped with an Info `EIP-Config` finding. |
| `baseUrl` | The endpoint. It must pass the endpoint guard and the allow-list (below). A path is kept as written and a trailing slash is added; a query and a fragment are dropped. |
| `allowedHosts` | Exact host names (no scheme, port or path) that `baseUrl` may name. Compared without regard to case. A wildcard, a scheme or a port in an entry matches nothing. |
| `allowPrivateNetwork` | `true` lets `baseUrl` name a loopback or private-network address. Link-local addresses stay refused. |
| `responseFormat` | How the reply is constrained (see [Reply format](#reply-format)). An unknown value is `json-object` and adds an Info `EIP-Config` finding. |

The policy is read from the base commit by default (`policy-source: base`), so a pull request cannot change the endpoint, the allow-list or the key it is judged with.

`ai.allowedHosts` sits in the same policy file as `ai.baseUrl`, so it protects only when the policy comes from the base commit. With `policy-source: head`, a pull request can set `ai.provider`, `ai.baseUrl` and `ai.allowedHosts` together, and the API key and the redacted diff go to the host that the pull request names. Use `policy-source: base` for any repository that has AI review on. A gating run does not fall back to the head policy (the `head-fallback` rule in [VERIFICATION.md](../review-host/VERIFICATION.md)); only an advisory run can.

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

**Tokens.** `Ai.InputTokens` is the whole input: uncached, cache-write and cache-read tokens. `Ai.CachedInputTokens` is the cache-read part, and is null when the provider reports none. The estimated cost prices every input token at the input rate, so it does not apply a cache discount, so it overstates the cost when the cache is used.

**Workflow secrets.** The key reaches the Review Host through the `anthropic-api-key` secret of the reusable workflow, or through `ANTHROPIC_API_KEY` in your own job (the paragraph on the reusable workflow above lists every mapped secret). Without it the provider is skipped.

**Data handling.** The request carries the same redacted content as for every provider. Retention, logging, training terms and region are those of the service you call: the Anthropic API for a direct call, the hosting service for a hosted Claude. Confirm them with the data owner before you enable the provider.

## Endpoint allow-list

`ai.baseUrl` is the one place where the policy can name a host that receives the API key and the redacted diff, so it is checked twice before any request is built:

1. The endpoint guard requires an absolute `https` URL with no user information. It refuses `localhost`, single-label names, names under `.localhost`, `.local`, `.internal` and `.localdomain`, and loopback, private, carrier-grade NAT, unspecified and multicast addresses, unless `ai.allowPrivateNetwork` is `true`. It refuses link-local addresses, including the cloud metadata address `169.254.169.254`, with every setting. An IPv6 address that carries an IPv4 address is checked as that IPv4 address.
2. The host must be one of `ai.allowedHosts`. `openai-compatible` needs the list; with an empty list the endpoint is refused. `openai` always uses `api.openai.com` and refuses an `ai.baseUrl`, so a key meant for OpenAI cannot be pointed at another host by a policy edit; when `ai.allowedHosts` is not empty it must list `api.openai.com` too. For `azure-openai`, a non-empty list is checked against `ai.baseUrl` in the same way; `AZURE_AI_ENDPOINT` is a value you set and is not checked against the list.

A refused endpoint makes no call. The run adds one Info `EIP-Config` finding that names the policy key and the reason, never the URL, and `Ai.Status` is `skipped`.

Redirects are never followed. A `3xx` answer is an HTTP error status like any other, recorded as `http-30x`, so a server cannot send the key and the diff on to another host.

Limits of the check:

- The guard reads the URL as written and does not resolve names. A public name that resolves to a private address is not caught; keep the allow-list to names you control.
- The guard requires `https`. A local server that speaks plain `http` needs a TLS-terminating reverse proxy in front of it.

To set it up:

1. Decide which host serves the model and put exactly that name in `ai.allowedHosts`.
2. Set `ai.provider: openai-compatible` and `ai.baseUrl` to the full endpoint, including `/v1` if the server expects it.
3. Set `ai.model` to the model name the server expects.
4. If the server needs a key, make it available as `EIP_AI_API_KEY` in the environment of the Review Host process.

The reusable workflow maps the optional secrets `azure-ai-endpoint`, `azure-ai-key` and `azure-ai-deployment` to the `AZURE_*` variables, `openai-api-key` to `OPENAI_API_KEY`, `ai-api-key` to `EIP_AI_API_KEY` and `anthropic-api-key` to `ANTHROPIC_API_KEY`. They reach the Review Host step only, never the baseline publishing job, and GitHub does not pass secrets to workflows triggered by pull requests from forks. Without `openai-api-key`, `openai` is skipped; without `anthropic-api-key`, `anthropic` is skipped; without `ai-api-key`, `openai-compatible` runs without a key. When the host runs outside the reusable workflow, for example on your own runner, set the variables in your own job.
5. Open a pull request and read `Ai.Status`, `Ai.Reason` and the `EIP-Config` findings in the run.

## Gateways

A gateway is a service that accepts the OpenAI format and routes the call to one or more providers. EIP reaches a gateway through `openai-compatible`. EIP never installs, bundles or starts a gateway; you run it, and it becomes another party that sees every prompt.

LiteLLM, a widely used open-source gateway, had two supply-chain incidents in 2026. In March, PyPI versions 1.82.7 and 1.82.8 were compromised. On 21 October, version 1.107.0 was compromised on PyPI and in the Docker images. If you run a gateway:

- Pin the container image by digest (`image@sha256:...`), never by `latest` or another moving tag, and update the digest only after you have read the vendor's release notes and incident notices.
- Restrict the gateway's outbound network access to the providers it needs.
- Keep the upstream provider keys in a secret store, not only in the gateway's database.
- Give EIP a gateway key of its own with a spending limit and a model allow-list, not an upstream provider key.
- Rotate every key the gateway holds after any incident that affects it.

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

## Failures and the audit block

A failed call returns no findings and never fails the run. `Ai.Status` is `failed` and `Ai.Reason` is one of:

| Reason | Cause |
|--------|-------|
| `http-<status>`, for example `http-429` | The provider answered an HTTP error status. The client retries a `429`, a `5xx` or a network error up to twice before it gives up, inside `ai.timeoutSeconds`. A call retried after a `5xx` or a dropped connection can be billed by the provider more than once. |
| `timeout` | The AI step did not finish within `ai.timeoutSeconds`. One deadline covers the first call, a format repeat and the repair call; the repair call gets only the time that is left. |
| `reply-not-json` | The reply, and the one repeat, were not JSON. |
| `output-truncated` | The reply stopped at the token limit and could not be read. |
| `provider-error` | Another error, such as a network failure. |

The `Ai` block of `run-summary.json` also records `CachedInputTokens` (the part of `InputTokens` read from a provider cache; null when none is reported), `Attempts` (requests made, counting a format fallback and the repeat), `ResponseFormat`, `ResponseFormatFallback`, `FinishReason`, `OutputTruncated` and `Validation` (`Malformed`, `FileNotInDiff`, `LineNotInDiff`, `SeverityCapped`, `TextShortened`). The block never holds the endpoint, the key, a prompt or any pull request content.

## Data handling

Every provider receives the same request: the system prompt, the pull request title and body, linked work-item text when enabled, and the diff, each after redaction and truncation (see [Adoption 4](wiki/Adoption-4-AI-assisted.md#what-is-sent-to-the-model)). Redaction replaces the matches of `secretScan.patterns`, email addresses and IPv4 addresses with `[REDACTED:<id>]`. It cannot find a secret that no pattern matches, and it does not remove source code, names or comments.

The endpoint you configure decides what happens next: its retention, logging, training terms and region are set by whoever runs it. With a gateway, the gateway and every provider behind it see the same content. Before you enable a provider, confirm those terms with the data owner. For a server inside your own network, the redacted diff stays on that network.

No prompt, reply or key is logged by the Review Host; the console prints the model name, token counts, the exception type of a failed call and the validator's counts.
