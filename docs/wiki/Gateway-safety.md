# Gateway safety

A gateway is a service that accepts the OpenAI format and routes the call to one or more model providers. EIP reaches a gateway through `ai.provider: openai-compatible`, with the same client, endpoint guard and reply handling as any other OpenAI-compatible server. This page is for teams that run a gateway or a self-hosted inference server themselves: LiteLLM, another OpenAI-compatible gateway, or vLLM.

[Wiki home](Home.md) | Previous: [Choose your model provider](Choose-your-model-provider.md)

EIP never installs, bundles, pins or starts a gateway. You run it, and it becomes another party that sees every prompt and holds the keys of the providers behind it. If you do not need one, call a provider directly (see [Choose your model provider](Choose-your-model-provider.md)).

## What EIP does before the gateway

- **Redaction happens in EIP.** The Review Host redacts the diff, the pull request title and body and linked work-item text before it builds the request, so a gateway receives redacted text only. Redaction replaces the matches of `secretScan.patterns`, email addresses and IPv4 addresses with `[REDACTED:<id>]`. It cannot find a secret that no pattern matches, and it does not remove source code, names or comments, so the gateway still sees your code. A redaction canary test checks the request of the `openai-compatible` provider, among the others, for seeded secrets ([AI evaluation](../ai-evaluation.md#the-redaction-canary-test)).
- **Only an allow-listed host receives the key and the diff.** `ai.baseUrl` must name an `https` host that is listed exactly in `ai.allowedHosts`. An empty list refuses the endpoint. See [Endpoint allow-list](../ai-providers.md#endpoint-allow-list).
- **Redirects are never followed.** A `3xx` answer is an HTTP error status (`http-30x`), so a server cannot send the key and the diff on to another host.
- **The policy comes from the base commit by default** (`policy-source: base`), so a pull request cannot point the key at a different gateway. With `policy-source: head`, a pull request can set `ai.baseUrl` and `ai.allowedHosts` together.
- **Nothing sensitive is written down by EIP.** The Review Host logs no prompt, reply or key, and the audit block never holds an endpoint.

What EIP cannot do: it cannot see what the gateway does with the request afterwards, which providers it forwards to, what it logs, or how long it keeps it.

## The 2026 LiteLLM incidents

LiteLLM is a widely used open-source gateway. Two supply-chain incidents affected it in 2026:

- **March 2026:** PyPI versions 1.82.7 and 1.82.8 were compromised.
- **21 October 2026:** version 1.107.0 was compromised on PyPI and in the Docker images.

EIP does not depend on LiteLLM, and this repository does not use it. The lesson applies to any gateway that you install from a package index or an image registry: the moving part you pull in becomes part of the path that carries your keys and your code. Read the vendor's own incident notices before you choose a version; this page does not restate their details.

## Run a gateway safely

### Pin by digest

- Pin the container image by digest (`image@sha256:<digest>`), never by `latest` or another moving tag.
- Change the digest only on purpose: read the vendor's release notes and incident notices, then update the pinned value in a reviewed change.
- For a package install, pin the exact version and verify hashes with your package manager's hash-checking mode instead of an open range.
- Treat a version that a vendor withdraws as an incident: stop it, then rotate the keys it held.

### Isolate the network

- Allow the gateway outbound connections only to the providers it routes to. A compromised gateway that cannot reach the internet cannot send what it reads elsewhere.
- Allow inbound connections only from the runners that call it, and put TLS in front of it: the endpoint guard requires `https` for `openai-compatible`.
- Do not expose the gateway or its admin interface to the public internet.
- Give the gateway its own database and secret store credentials, apart from anything else you run.
- The endpoint guard refuses single-label names, names under `.local`, `.internal` and `.localdomain`, and loopback and private addresses, unless `ai.allowPrivateNetwork` is `true`. It does not resolve names, so keep `ai.allowedHosts` to names you control. Link-local addresses, including `169.254.169.254`, are refused with every setting.

### Keep the keys apart

- Keep the upstream provider keys in a secret store, not only in the gateway's own database.
- Give EIP a key of its own for the gateway, with a spending limit and a model allow-list if the gateway supports them, and never an upstream provider key. Store it as the `ai-api-key` secret (`EIP_AI_API_KEY`).
- Rotate every key the gateway holds after any incident that affects it, and rotate the EIP key when a runner or the secret may have been exposed.
- Set a provider-side spending limit as well. EIP's `maxCostPerRun` is a guard on EIP's own calls and does not count the retries that the client makes inside one call.

### Decide what the gateway logs

- A gateway can write requests and replies to its logs or database. Those hold the redacted diff, so treat them as source code: restrict access, set a retention period and turn prompt and reply logging off unless you need it.
- Confirm the gateway's logging, retention and routing settings in its own documentation. EIP cannot check them.
- With a gateway, the gateway and every provider behind it see the same content. List only providers that your data owner has approved, and restrict the models with `ai.allowedModels`.

### Limit what EIP may send

```yaml
ai:
  enabled: true
  provider: openai-compatible
  model: <model-name-the-gateway-expects>
  baseUrl: https://models.acme-co.example/v1
  allowedHosts: [models.acme-co.example]
  allowedProviders: [openai-compatible]
  maxCostPerRun: 0.50
  costPerMillionInputTokens: 2.50
  costPerMillionOutputTokens: 10.00
  responseFormat: json-object
```

Keep this policy in the base commit, protect it with `CODEOWNERS`, and in an organisation lock the governance keys with `lockPresets: [security]` ([Organisation policy](Organisation-policy.md)).

The gateway normalises the request shape, not the model. Whether a model honours a response schema depends on the model that the gateway routes to, so start with `responseFormat: json-object`.

## Other OpenAI-compatible gateways and vLLM

The same rules apply to any server that serves `POST <baseUrl>/chat/completions` in the OpenAI format:

- **Another gateway.** Pin it by digest or exact version, isolate its network, give EIP a scoped key and find out what it logs.
- **vLLM or another inference server in your network.** There is no third-party provider behind it, so the diff goes only to the machines you run. The same checks apply: `https` in front of it (a server that speaks plain `http` needs a TLS-terminating reverse proxy), a key if the server supports one, no public exposure, and a pinned image or version. Whether a model honours a response schema depends on the model and the server version.
- **A server on the runner itself.** Use `provider: ollama` for an Ollama server; it accepts plain `http` for a loopback host and sends no key ([Ollama](../ai-providers.md#ollama-local-models)).

## Check that it works as intended

1. Open a pull request and read `Ai.Status`, `Ai.Provider` and `Ai.Reason` in `run-summary.json`. `Ai.Provider` is `openai-compatible`; an endpoint never appears there.
2. A refused endpoint adds an Info `EIP-Config` finding that names the policy key and the reason, never the URL. See [Troubleshooting](Troubleshooting.md#ai-review-reason-codes).
3. Look at the gateway's own log for the request. It should hold redacted text (`[REDACTED:<id>]`) and no seeded secret.
