# Azure AI Setup for EIP

This guide covers provisioning Azure AI resources for the EIP AI code review plugin. The `AICodeReviewPlugin` calls Azure AI Foundry (or Azure OpenAI) to perform semantic code review on PR diffs and return structured findings. Secrets are redacted from the diff before sending to the model.

---

## Prerequisites

- An Azure subscription (pay-as-you-go or enterprise)
- Azure CLI installed (`az --version`) or access to the Azure Portal
- Permissions to create resources in your subscription

---

## Option A: Azure AI Foundry (Recommended)

Azure AI Foundry is the newer unified platform for AI models. It supports structured JSON output, which EIP uses to get findings in the exact `Finding` schema.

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

EIP requires a model that supports **structured output** (JSON schema response format). Recommended: **GPT-4o** or **GPT-4.1**.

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

If you already have an Azure OpenAI resource, EIP works with it identically -- the `Azure.AI.OpenAI` SDK supports both.

Follow the same steps as Option A but use **Azure OpenAI** as the resource type. The endpoint and key format are the same.

---

## Configuration

### Local development

Set environment variables before running the Review Host:

```bash
export AZURE_AI_ENDPOINT="https://acme-eip-ai.openai.azure.com/"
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
  deployment: gpt-4o        # model deployment name
  maxTokens: 4096           # max completion tokens
  costBudgetPerRun: 0.10    # USD cost cap per PR review run
  promptVersion: v1          # prompt template version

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
| `AZURE_AI_DEPLOYMENT` | `ai.deployment` | No (defaults to `gpt-4o`) |

### Disabling AI

To run EIP without AI (deterministic plugins only):

- **Option 1:** Don't set `AZURE_AI_ENDPOINT` / `AZURE_AI_KEY` -- the plugin returns empty
- **Option 2:** Set `ai.enabled: false` in policy.yml
- **Option 3:** Set `plugins.AICodeReview.enabled: false` in policy.yml

---

## Cost management

EIP sends only the PR diff (after secret redaction) to the AI model. Typical costs:

| PR size | Approx. tokens | Estimated cost (GPT-4o) |
|---------|----------------|------------------------|
| Small (< 100 lines) | ~2,000 | < $0.01 |
| Medium (100-500 lines) | ~5,000 | ~$0.02-0.05 |
| Large (500-1500 lines) | ~15,000 | ~$0.05-0.15 |
| Very large (1500+ lines) | Truncated to budget | <= `costBudgetPerRun` |

The `costBudgetPerRun` policy setting caps the estimated cost per run. When the diff would exceed the budget, the plugin truncates the diff and notes it in the findings.

Token usage is logged in the console output and included in `pluginOutcomes` in `findings.json`.

---

## Security

- **Secret redaction:** Before sending any diff to Azure, EIP redacts all patterns matched by `secretScan.patterns` (AWS keys, GitHub PATs, private keys, etc.) and common PII (emails, IP addresses). Redacted content is replaced with `[REDACTED:<pattern-id>]`.
- **API key storage:** Store API keys in GitHub Actions secrets or environment variables. Never commit them to policy.yml or code.
- **Network:** Calls go to your Azure endpoint over HTTPS. No data is sent to third-party services.
- **Data residency:** Data stays in your Azure region. Choose a region that meets your compliance requirements.

---

## Troubleshooting

| Issue | Solution |
|-------|----------|
| Plugin returns empty findings | Check that `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY` are set; check console output for warnings |
| `PluginFailure` finding for AICodeReview | Check endpoint URL format (must include trailing `/`); check API key is valid; check model deployment name |
| High cost | Reduce `maxTokens`; reduce `costBudgetPerRun`; large PRs are truncated automatically |
| Timeout | Default plugin timeout is 30s (`gate.pluginTimeoutSeconds`); increase for large diffs; Azure AI Foundry typically responds in 5-15s |
| "Model not found" error | Verify `AZURE_AI_DEPLOYMENT` matches the deployment name in Azure portal (not the model name) |

---

## Next steps

- [Add EIP to your repo](add-eip-to-your-repo.md) -- onboard any GitHub repo
- [Architecture overview](architecture.md) -- full system topology diagrams
- [EIP value proposition](eip-value-proposition.md) -- what EIP delivers for your team
