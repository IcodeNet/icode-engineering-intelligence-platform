# Azure AI setup

This page covers what is specific to Azure: creating the resource and the model deployment, finding the endpoint and the key, and the Azure endpoint rules. Everything that is the same for every provider (policy keys, governance, cost control, reply format, the audit block, failures) is in [AI providers](ai-providers.md). To compare Azure with the other providers, read [Choose your model provider](wiki/Choose-your-model-provider.md).

With `ai.provider: azure-openai` (the default), the Review Host calls the Azure OpenAI v1 API at `https://<resource>.openai.azure.com/openai/v1/` through the OpenAI client. The deployment name is sent as the model. EIP asks for a JSON object (JSON object mode) and reads the findings from it; with `ai.responseFormat: json-schema` it sends the findings schema instead.

---

## Prerequisites

- An Azure subscription
- Azure CLI installed (`az --version`) or access to the Azure Portal
- Permission to create resources in the subscription

---

## Create the resource

An Azure AI Foundry resource and an Azure OpenAI resource both serve the Azure OpenAI v1 API that the client calls, so the endpoint and key work the same way for either.

**Portal:**

1. Go to [portal.azure.com](https://portal.azure.com).
2. Search for **Azure AI Foundry** (or **Azure OpenAI**) and click **Create**.
3. Choose the subscription, a resource group (for example `rg-acme-eip`), a region that offers the model you want to deploy, a name (for example `acme-eip-ai`) and the Standard S0 pricing tier.
4. Click **Review + Create**, then **Create**.

**CLI:**

```bash
az cognitiveservices account create \
  --name acme-eip-ai \
  --resource-group rg-acme-eip \
  --kind OpenAI \
  --sku S0 \
  --location westeurope
```

The region decides where the resource runs. Choose one that meets your compliance requirements; see [Choose your model provider](wiki/Choose-your-model-provider.md#where-does-the-redacted-diff-go).

## Deploy a model

EIP needs a deployment that supports JSON object mode (`response_format` of type `json_object`). The system prompt names the shape of the findings, and the host drops what it cannot read.

**Portal:** open the resource, go to **Model deployments**, choose **Deploy model**, pick a model, set a deployment name (this is the value of `ai.model`) and a tokens-per-minute quota, then **Deploy**.

**CLI:**

```bash
az cognitiveservices account deployment create \
  --name acme-eip-ai \
  --resource-group rg-acme-eip \
  --deployment-name example-deployment \
  --model-name <model> \
  --model-version <version> \
  --model-format OpenAI \
  --sku-capacity 10 \
  --sku-name Standard
```

Use the model and version that your region offers. EIP names no recommended model: measure the models you consider on your own diffs (see [AI evaluation](ai-evaluation.md)).

## Get the endpoint and key

**Portal:** open the resource and go to **Keys and Endpoint**. Copy the endpoint (for example `https://acme-eip-ai.openai.azure.com/`) and a key.

**CLI:**

```bash
az cognitiveservices account show \
  --name acme-eip-ai \
  --resource-group rg-acme-eip \
  --query properties.endpoint -o tsv

az cognitiveservices account keys list \
  --name acme-eip-ai \
  --resource-group rg-acme-eip \
  --query key1 -o tsv
```

---

## Configuration

### Local run

```bash
export AZURE_AI_ENDPOINT="https://acme-eip-ai.openai.azure.com/"   # the resource root; EIP adds /openai/v1/
export AZURE_AI_KEY="<key>"
export AZURE_AI_DEPLOYMENT="<deployment-name>"                      # optional; overrides ai.model
```

Then run the Review Host as described in [review-host/README.md](../review-host/README.md). Without the endpoint and the key the plugin makes no call.

### GitHub Actions

Pass the credentials under `secrets:` in the caller workflow, as `azure-ai-endpoint`, `azure-ai-key` and optionally `azure-ai-deployment`. The reusable workflow maps them to the three variables above for the Review Host step only. See [Workflow secrets](ai-providers.md#workflow-secrets).

### Policy

```yaml
ai:
  enabled: true
  provider: azure-openai    # the default
  model: <deployment-name>  # the deployment name; AZURE_AI_DEPLOYMENT overrides it
  timeoutSeconds: 60
  maxTokens: 4096
  minConfidence: 0.7
```

The other keys (cost control, governance, fallback, reply format) are described in [AI providers](ai-providers.md#policy). When the policy sets no model, `ai.model` is `gpt-4o`, which is the default of the policy reader and not a recommendation.

### Endpoint and timeout

The client calls `https://<resource>.openai.azure.com/openai/v1/`. `AZURE_AI_ENDPOINT` is the resource root; EIP appends `/openai/v1/` unless the endpoint already ends with it. No `api-version` is sent.

`ai.baseUrl`, when set, replaces the endpoint from `AZURE_AI_ENDPOINT` (the key still comes from `AZURE_AI_KEY`, and `AZURE_AI_ENDPOINT` is then not needed). EIP appends `/openai/v1/` to it in the same way (a path that already ends with `/openai/v1` is kept, and one that ends with `/openai` gets `/v1`), so it cannot name a gateway with another path layout; use `openai-compatible` for that. The endpoint guard checks `ai.baseUrl` with the rules of [Endpoint allow-list](ai-providers.md#endpoint-allow-list).

`AZURE_AI_ENDPOINT` is a value you set as a secret or a variable. EIP checks only that it is an absolute `http` or `https` URL, so plain `http` is accepted; with a non-empty `ai.allowedHosts`, its host must be listed.

With `policy-source: head` (or the advisory `head-fallback`) the policy comes from the pull request, so a pull request can set `ai.baseUrl` to any public `https` host and send `AZURE_AI_KEY` and the redacted diff there. The default `policy-source: base` reads the policy from the base commit. Use `base` for any repository that has AI review on.

The deadline, retries and the plugin timeout are described in [Timeouts and retries](ai-providers.md#timeouts-and-retries).

---

## Cost

Set `ai.costPerMillionInputTokens` and `ai.costPerMillionOutputTokens` from your own Azure price list. With both set, the run records an estimated cost; `ai.costBudgetPerRun` and `ai.maxCostPerRun` limit what a run sends and spends (see [Cost control](ai-providers.md#cost-control)). Azure cost reports remain the record of what you are billed.

## Security

- Before anything is sent, EIP redacts the diff, the pull request title and body and linked work-item text. See [What is sent to the model](wiki/Adoption-4-AI-assisted.md#what-is-sent-to-the-model).
- The console log, the artefacts and the audit block never contain the endpoint, the key or an exception message from the service; a failed call logs only the exception type.
- Store the key in GitHub Actions secrets or environment variables, never in `policy.yml` or code.
- Calls go to the endpoint you configure. Retention, logging and region are those of your Azure resource; confirm them with the data owner.

## Troubleshooting

| Issue | What to check |
|-------|---------------|
| No findings and no call | `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY` are set, `ai.provider` is `azure-openai`, and `ai.baseUrl` (if set) passes the guard. Read the `EIP-Config` findings and the `Ai.Reason`; see [Troubleshooting](wiki/Troubleshooting.md#ai-review-reason-codes) |
| `http-404` | The deployment name in `AZURE_AI_DEPLOYMENT` or `ai.model` does not match a deployment of the resource (it is the deployment name, not the model name) |
| `http-401` or `http-403` | The key is not valid for the resource |
| `timeout` | The step ran past `ai.timeoutSeconds`; raise it |

## Next steps

- [Add EIP to your repo](add-eip-to-your-repo.md)
- [AI providers](ai-providers.md)
- [EIP value proposition](eip-value-proposition.md)
