# Azure AI setup

This page covers what is specific to Azure: creating the resource and the model deployment and finding the endpoint and the key. The policy, the endpoint rules, governance, cost control, reply format, the audit block and failures are in [AI providers](ai-providers.md#azure-openai). To compare Azure with the other providers, read [Choose your model provider](wiki/Choose-your-model-provider.md).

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

### Endpoint and timeout

The endpoint rules are in [AI providers](ai-providers.md#azure-openai).

### Policy

The policy keys, the endpoint rules and the cost and governance settings are in [AI providers](ai-providers.md#azure-openai). The smallest policy is:

```yaml
ai:
  enabled: true
  provider: azure-openai
  model: <deployment-name>
```

Retention, logging and region are those of your Azure resource; confirm them with the data owner ([Data handling](ai-providers.md#data-handling)).

---

## Troubleshooting

| Issue | What to check |
|-------|---------------|
| No findings and no call | `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY` are set, `ai.provider` is `azure-openai`, and `ai.baseUrl` (if set) passes the guard. Read the `EIP-Config` findings and the `Ai.Reason`; see [Troubleshooting](wiki/Troubleshooting.md#ai-review-reason-codes) |
| `http-404` | The deployment name in `AZURE_AI_DEPLOYMENT` or `ai.model` does not match a deployment of the resource (it is the deployment name, not the model name) |
| `http-401` or `http-403` | The key is not valid for the resource |
| `timeout` | The step ran past `ai.timeoutSeconds`; raise it |

## Next steps

- [Quickstart](quickstart.md)
- [AI providers](ai-providers.md)
- [Why EIP for enterprises](why-eip.md)
