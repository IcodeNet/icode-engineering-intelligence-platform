# Azure AI Setup for EIP

This guide covers provisioning Azure AI resources for the EIP AI code review plugin. The `AICodeReviewPlugin` calls Azure AI Foundry (or Azure OpenAI) to perform semantic code review on PR diffs and return structured findings. Secrets are redacted from the diff before sending to the model.

The plugin reaches the model through a provider-neutral client built from `ai.provider` (`azure-openai` is the default; `openai` and `openai-compatible` are described in [ai-providers.md](ai-providers.md)). The `azure-openai` client uses the Azure OpenAI v1 API at `https://<resource>.openai.azure.com/openai/v1/` through the OpenAI .NET SDK; the deployment name is sent as the model. EIP asks for a JSON object (JSON object mode, no JSON schema) and reads the findings from it.

---

## Prerequisites

- An Azure subscription (pay-as-you-go or enterprise)
- Azure CLI installed (`az --version`) or access to the Azure Portal
- Permissions to create resources in your subscription

---

## Option A: Azure AI Foundry (Recommended)

Azure AI Foundry is the newer unified platform for AI models. It supports JSON object mode, which EIP uses to get findings as one JSON object that the host maps to the `Finding` shape.

### 1. Create an Azure AI Foundry resource

**Portal:**

1. Go to [portal.azure.com](https://portal.azure.com)
2. Search for **"Azure AI Foundry"** (or **"Azure AI services"**)
3. Click **Create**
4. Fill in:
   - **Subscription:** your subscription
   - **Resource group:** create new or use existing (e.g. `rg-acme-eip`)
   - **Region:** choose a region that supports GPT-4o (e.g. East US, West Europe, Sweden Central)
   - **Name:** e.g. `acme-eip-ai`
   - **Pricing tier:** Standard S0
5. Click **Review + Create**, then **Create**

**CLI:**

```bash
az cognitiveservices account create \
  --name acme-eip-ai \
  --resource-group rg-acme-eip \
  --kind OpenAI \
  --sku S0 \
  --location westeu
```

### 2. Deploy a model

EIP requires a model whose deployment supports **JSON object mode** (`response_format` of type `json_object`). EIP does not send a JSON schema: the system prompt names the shape of the findings, and the plugin reads the reply tolerantly and drops what it cannot read. Recommended: **GPT-4o** or **GPT-4.1**.

**Portal:**

1. Open your Azure AI Foundry resource
2. Go to **Model deployments** (or **Azure AI Foundry portal**)
3. Click **Deploy model** > **Deploy base model**
4. Select **gpt-4o** (or gpt-4.1 if available)
5. Set deployment name: `gpt-4o` (this is used in EIP config)
6. Set tokens-per-minute quota as needed (default is fine for testing)
7. Click **Deploy**

**CLI:**

```bash
az cognitiveservices account deployment create \
  --name acme-eip-ai \
  --resource-group rg-acme-eip \
  --deployment-name gpt-4o \
  --model-name gpt-4o \
  --model-version "2024-08-06" \
  --model-format OpenAI \
  --sku-capacity 10 \
  --sku-name Standard
```

### 3. Get endpoint and key

**Portal:**

1. Open your Azure AI Foundry resource
2. Go to **Keys and Endpoint**
3. Copy:
   - **Endpoint:** e.g. `https://acme-eip-ai.openai.azure.com/`
   - **Key 1:** e.g. `abc123...`

**CLI:**

```bash
# Endpoint
az cognitiveservices account show \
  --name acme-eip-ai \
  --resource-group rg-acme-eip \
  --query properties.endpoint -o tsv

# Key
az cognitiveservices account keys list \
  --name acme-eip-ai \
  --resource-group rg-acme-eip \
  --query key1 -o tsv
```

---

## Option B: Azure OpenAI (Alternative)

If you already have an Azure OpenAI resource, EIP works with it identically -- both resource types serve the Azure OpenAI v1 API that the client calls.

Follow the same steps as Option A but use **Azure OpenAI** as the resource type. The endpoint and key format are the same.

---

## Configuration

### Local development

Set environment variables before running the Review Host:

```bash
export AZURE_AI_ENDPOINT="https://acme-eip-ai.openai.azure.com/"   # the resource root; EIP adds /openai/v1/
export AZURE_AI_KEY="your-api-key-here"
export AZURE_AI_DEPLOYMENT="gpt-4o"  # optional, defaults to gpt-4o
```

On Windows (cmd):

```cmd
set AZURE_AI_ENDPOINT=https://acme-eip-ai.openai.azure.com/
set AZURE_AI_KEY=your-api-key-here
set AZURE_AI_DEPLOYMENT=gpt-4o
```

Then run:

```bash
cd review-host/src/ReviewHost
dotnet run
```

The AI plugin will detect the credentials and call Azure. Without them, the plugin returns an empty findings list (no crash).

### GitHub Actions

Add secrets to the **EIP repo** (or consuming repo if needed):

1. Go to your repo **Settings** > **Secrets and variables** > **Actions**
2. Add repository secrets:
   - `AZURE_AI_ENDPOINT` = your endpoint URL
   - `AZURE_AI_KEY` = your API key

The reusable workflow passes these as environment variables to the Review Host.

### Policy configuration

The AI plugin is configured via the `ai:` section in `policy.yml`:

```yaml
ai:
  enabled: true
  provider: azure-openai    # the default; openai and openai-compatible are in ai-providers.md; an unknown value skips AI review with an EIP-Config note
  model: gpt-4o             # model deployment name; deployment is an alias, and model wins when both are set
  timeoutSeconds: 60        # one provider call is cancelled after this long (1 to 600, default 60)
  maxTokens: 4096           # max completion tokens
  # baseUrl: https://gateway.acme-co.example/azure   # optional endpoint override, checked by the endpoint guard (below)
  # allowPrivateNetwork: false                       # true lets baseUrl name a loopback or private-network host
  costBudgetPerRun: 0.10    # cost cap per PR review run
  promptVersion: v1          # prompt template version
  minConfidence: 0.7        # drop AI findings below this confidence (0 to 1; default 0 keeps all)
  costPerMillionInputTokens: 2.50    # your price list; with the output rate it gives estimatedCost
  costPerMillionOutputTokens: 10.00
  costCurrency: USD         # label for the rates and the estimated cost (default USD)

plugins:
  AICodeReview:
    enabled: true
    advisoryOnly: true       # AI findings never gate merges; false is ignored with a warning
```

Environment variables override policy values:

| Env var | Overrides | Required |
|---------|-----------|----------|
| `AZURE_AI_ENDPOINT` | `ai.endpoint` | Yes (no default) |
| `AZURE_AI_KEY` | `ai.apiKey` | Yes (no default) |
| `AZURE_AI_DEPLOYMENT` | `ai.model` (`ai.deployment`) | No (defaults to `gpt-4o`) |

### Endpoint and timeout

The client calls `https://<resource>.openai.azure.com/openai/v1/`. `AZURE_AI_ENDPOINT` is the resource root; EIP appends `/openai/v1/` unless the endpoint already ends with it. No `api-version` is sent.

`ai.baseUrl`, when set, replaces the endpoint from `AZURE_AI_ENDPOINT` (the key still comes from `AZURE_AI_KEY`, and `AZURE_AI_ENDPOINT` is then not needed). EIP appends `/openai/v1/` to it in the same way as to the endpoint (a path that already ends with `/openai/v1` is kept, and one that ends with `/openai` gets `/v1`), so it cannot name a gateway with another path layout. The endpoint guard accepts it only when:

- the URL is absolute, uses `https` and carries no user information;
- the host is not `localhost`, a name ending in `.localhost`, `.local`, `.internal` or `.localdomain`, a single-label name, or a loopback, private (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`), carrier-grade NAT (`100.64.0.0/10`), unspecified, multicast or unique-local address, unless `ai.allowPrivateNetwork: true`;
- the host is not a link-local address such as the cloud metadata address `169.254.169.254`, which `ai.allowPrivateNetwork` does not allow;
- an IPv6 address that carries an IPv4 address is checked as that IPv4 address (IPv4-mapped `::ffff:a.b.c.d`, IPv4-translated `::ffff:0:a.b.c.d`, NAT64 `64:ff9b::/96` and 6to4 `2002::/16`), so `[64:ff9b::7f00:1]` is the loopback address; the IPv4-compatible form `::a.b.c.d`, Teredo (`2001::/32`) and the local-use NAT64 prefix (`64:ff9b:1::/48`) are refused with every setting;
- a host that ends in a number is read as an IPv4 address in its legacy forms (decimal, octal with a leading `0`, hexadecimal with `0x`, one to four parts), so `0x7f.1` and `2130706433` are the loopback address, and a numeric host that cannot be read that way is refused. A trailing dot on a host is ignored, and a punycode name (`xn--...`) is an ordinary public name.

What the guard does not cover:

- The guard reads the URL as written and does not resolve names. A public name that resolves to a private address is not caught.
- It applies to `ai.baseUrl` only. `AZURE_AI_ENDPOINT` is set by you, as a secret or a variable, and is not guarded: EIP checks only that it is an absolute `http` or `https` URL, so plain `http` is accepted.
- With `policy-source: head` (or the advisory `head-fallback`) the policy comes from the pull request, so a pull request can set `ai.baseUrl` to any public `https` host and send `AZURE_AI_KEY` and the redacted diff there; the guard blocks only private and link-local ranges. The default `policy-source: base` reads the policy from the pull request base commit, so a pull request cannot change where its own diff is sent. Use `base` for any repository that has AI review on, and especially for gating runs.

A refused `ai.baseUrl` skips AI review and adds one Info `EIP-Config` finding that names the reason and never the URL.

`ai.timeoutSeconds` bounds the AI step (1 to 600, default 60): one deadline covers the first call, a format repeat and the repair call. The call is cancelled when the time passes, the run records `Status: "failed"` with the provider and model, and the host raises the plugin timeout to `ai.timeoutSeconds` plus 5 seconds when that is longer than `gate.pluginTimeoutSeconds`. A value outside 1 to 600 is limited to that range (zero or less is 60) and reported as one Info `EIP-Config` finding.

The OpenAI SDK has its own network timeout, which EIP sets to `ai.timeoutSeconds` plus 5 seconds so that the SDK never ends a call before EIP does. The SDK retries a call at most twice, after a transient failure such as a 429 or 5xx response or a network error. Every attempt and every wait between attempts falls inside `ai.timeoutSeconds`, because EIP cancels the whole call when that time passes. A call that is retried after a `5xx` response or a dropped connection can be billed by the provider more than once, so each attempt can add to the cost that `ai.costBudgetPerRun` limits per request.

The two rates are examples, not a price list: set them from your own Azure price list. With no rates, the run records no estimated cost. See [Audit trail](#audit-trail).

### Disabling AI

To run EIP without AI (deterministic plugins only):

- **Option 1:** Don't set `AZURE_AI_ENDPOINT` / `AZURE_AI_KEY` -- the plugin returns empty
- **Option 2:** Set `ai.enabled: false` in policy.yml
- **Option 3:** Set `plugins.AICodeReview.enabled: false` in policy.yml

---

## Cost management

EIP sends the PR diff, the pull request title and body, and linked work-item text (all after secret redaction) to the AI model. Typical costs:

| PR size | Approx. tokens | Estimated cost (GPT-4o) |
|---------|----------------|------------------------|
| Small (< 100 lines) | ~2,000 | < $0.01 |
| Medium (100-500 lines) | ~5,000 | ~$0.02-0.05 |
| Large (500-1500 lines) | ~15,000 | ~$0.05-0.15 |
| Very large (1500+ lines) | Truncated to budget | <= `costBudgetPerRun` |

The `costBudgetPerRun` policy setting caps the estimated input cost per run. The estimate uses `ai.costPerMillionInputTokens`; when the policy sets no input rate, the budget check uses a planning rate of 2.50 per million input tokens, which is never written as a cost. The input rate therefore also drives diff truncation, and a rate of 0 makes the estimated input cost 0, which disables truncation. When the diff would exceed the budget, the plugin truncates the diff and sets `Truncated` in the audit block.

Token usage is logged in the console output and recorded in the `Ai` block of `run-summary.json`. The estimated cost is recorded only when both rates are set.

---

## Audit trail

Every `run-summary.json` (schema 1.2 or later) carries an `Ai` block, so each run's AI use can be checked without reading logs. The block never holds the endpoint, the key, a prompt or any PR content.

```json
{
  "Ai": {
    "Enabled": true,
    "Status": "completed",
    "Reason": null,
    "Provider": "azure-openai",
    "Model": "gpt-4o",
    "PromptVersion": "review-v1",
    "PromptSha256": "3f5c0d2a9b7e41c8a6d0e2f4b1a39c5d7e8f9a0b1c2d3e4f5a6b7c8d9e0f1a2b",
    "InputTokens": 12000,
    "OutputTokens": 3000,
    "EstimatedCost": 0.06,
    "Currency": "USD",
    "Truncated": false,
    "Redactions": { "Diff": 1, "PrTitle": 0, "PrBody": 2, "WorkItems": 0, "Timeouts": 0 },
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
| `Status` | `disabled` (policy off), `skipped` (policy on but no call made: no credentials, no diff, an unsupported `ai.provider`, a refused `ai.baseUrl`, a diff that could not be redacted in time, or the plugin is off), `completed`, or `failed` (the call threw, the reply could not be read, or the plugin timed out or threw) |
| `Reason` | A short code: `diff-redaction-timed-out` when the plugin skipped the call after it had set it up; for a failed call `http-<status>`, `timeout`, `reply-not-json`, `output-truncated` or `provider-error`. Null otherwise |
| `Provider` | A short label from the client factory for the provider that served the call (`azure-openai` for the Azure client). Never an endpoint URL |
| `Model` | The model or deployment name from the configuration (`ai.model` or `AZURE_AI_DEPLOYMENT`). The endpoint and key are never recorded |
| `PromptVersion` | The version of the built-in prompt templates |
| `PromptSha256` | SHA-256 of the system prompt and the user-message templates, not of the PR content. A repository `systemPrompt` or `systemPromptOverrides` entry changes it |
| `InputTokens`, `OutputTokens` | From the response usage; null when no response arrived |
| `EstimatedCost`, `Currency` | Tokens times the policy rates (`ai.costPerMillionInputTokens` and `ai.costPerMillionOutputTokens`, set for the configured model), divided by one million. Null unless both rates are set and the response reported usage |
| `Truncated` | True when the diff or the PR context was cut to fit a limit |
| `Redactions` | Replacements made before truncation, by source: `Diff`, `PrTitle`, `PrBody`, `WorkItems`. `Timeouts` counts texts replaced whole by `[REDACTED:timeout]` because a redaction pattern timed out (two seconds per pattern) or the run's redaction time budget (ten seconds) was used up, so nothing of that text reaches the model. Such a text adds nothing to the other counts |
| `FindingsReturned`, `FindingsKept` | AI findings before and after `ai.minConfidence` |
| `MinConfidence`, `FindingsBelowMinConfidence` | The threshold that applied and the number of findings it dropped |
| `Attempts` | Requests made to the model: 1, plus one for a `json-schema` request that was repeated in `json-object` mode and one for the repeat after a reply that was not JSON. Null when no call was made |
| `ResponseFormat`, `ResponseFormatFallback` | The response format of the last request (`json-schema`, `json-object` or `none`) and whether a `json-schema` request was repeated in `json-object` mode |
| `FinishReason`, `OutputTruncated` | The finish reason the provider reported for the last reply, and whether the reply stopped at the output token limit |
| `Validation` | What the host dropped (`Malformed`, `FileNotInDiff`, `LineNotInDiff`) or changed (`SeverityCapped`, `TextShortened`) before `FindingsReturned` was counted. See [ai-providers.md](ai-providers.md#reply-format) |

When `ai.enabled` is false the block is `{ "Enabled": false, "Status": "disabled" }` and every other property is null. A run where the AI plugin made no call has `Status: "skipped"` and no token, cost, prompt or redaction values.

### Confidence threshold

Redaction and `ai.minConfidence` run in the host, independent of the model client, and the block uses provider-neutral names. The host applies `ai.minConfidence`. An AI finding with a confidence below the value is dropped from `findings.json`, the report and the SARIF file, and is counted in `FindingsBelowMinConfidence`. A finding without a confidence counts as 0 for this threshold and is dropped when `minConfidence` is above 0; it keeps a null confidence in the output. A value outside 0 to 1 is limited to that range and reported as a configuration note.

---

## Security

- **Secret redaction:** Before sending anything to Azure, EIP redacts all patterns matched by `secretScan.patterns` (AWS keys, GitHub PATs, private keys, etc.) and common PII (emails, IP addresses). This covers the diff, the pull request title and body, and linked work-item text, and runs before any text is truncated. Redacted content is replaced with `[REDACTED:<pattern-id>]`, and the number of replacements per source is recorded in the audit block. A pattern that exceeds its two-second match timeout, or a run that exceeds its ten-second redaction time budget (shared by every text of the run), replaces the whole text it was applied to with `[REDACTED:timeout]`, so nothing of that text is sent. When the diff itself is replaced this way, EIP makes no model call and records `Status: "skipped"` with `Reason: "diff-redaction-timed-out"`.
- **No endpoint or key in output:** The console log, the artefacts and the audit block never contain the endpoint, the key or an exception message from the service; a failed call logs only the exception type.
- **API key storage:** Store API keys in GitHub Actions secrets or environment variables. Never commit them to policy.yml or code.
- **Network:** Calls go to your Azure endpoint over HTTPS. No data is sent to third-party services. An `ai.baseUrl` override must pass the endpoint guard (https, no loopback, link-local or private address unless `ai.allowPrivateNetwork` is true).
- **Data residency:** Data stays in your Azure region. Choose a region that meets your compliance requirements.

---

## Troubleshooting

| Issue | Solution |
|-------|----------|
| Plugin returns empty findings | Check that `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY` are set, that `ai.provider` is `azure-openai` and that `ai.baseUrl` (if set) passes the endpoint guard; check console output and the `EIP-Config` findings |
| `PluginFailure` finding for AICodeReview | Check the endpoint is the resource root (`https://<resource>.openai.azure.com/`); check API key is valid; check model deployment name |
| High cost | Reduce `maxTokens`; reduce `costBudgetPerRun`; large PRs are truncated automatically |
| Timeout | The AI step is cancelled after `ai.timeoutSeconds` (default 60) and recorded as `failed`; the plugin timeout is the larger of `gate.pluginTimeoutSeconds` (default 30) and `ai.timeoutSeconds` plus 5; Azure AI Foundry typically responds in 5-15s |
| "Model not found" error | Verify `AZURE_AI_DEPLOYMENT` matches the deployment name in Azure portal (not the model name) |

---

## Next steps

- [Add EIP to your repo](add-eip-to-your-repo.md) -- onboard any GitHub repo
- [Architecture overview](architecture.md) -- full system topology diagrams
- [EIP value proposition](eip-value-proposition.md) -- what EIP delivers for your team
