# Daily delivery digest

A ready-to-copy GitHub Actions workflow, part of the EIP Reporting module: `daily-delivery-digest.yml`.

> **Data handling.** The digest sends pull request and work-item text to Azure OpenAI only. This call is made by the workflow's own script, outside the Review Host's provider layer and its governance, so `allowedProviders`, `allowedModels`, `allowedHosts` and the other AI policy settings do not apply to it. The text that leaves GitHub and Azure DevOps is listed under [Data sent to Azure OpenAI](#data-sent-to-azure-openai).

Each day it:

1. lists the PRs merged into the base branch in the last 24 hours;
2. adds the Azure DevOps work items they link to (`AB#<id>` in the PR title or body), with their parent items;
3. asks Azure OpenAI for a short summary of each PR, written for product managers (impact, risk, testing notes);
4. posts a Teams Adaptive Card through a Power Automate "When a Teams webhook request is received" flow.

If Azure DevOps or Azure OpenAI is not configured, the card is still sent, with a note that the enrichment was skipped.

## Data sent to Azure OpenAI

When Azure OpenAI is configured, the workflow sends, for each merged PR: its title, up to 6,000 characters of its body, its diff stats and a sample of changed file paths, and the linked work item's title, type, state, area, iteration, tags, parent title and up to 3,500 characters of its description. This content leaves GitHub and Azure DevOps and goes to your Azure OpenAI resource, so check that this is allowed for the repository before you add the Azure OpenAI secrets. The AI text in the card is shaped by what PR authors write, so the card labels it "AI-assisted"; treat it as a summary, not as a verified statement.

## Set up

1. Copy `daily-delivery-digest.yml` to `.github/workflows/` in the target repository.
2. Create the Power Automate flow and copy its webhook URL (see the [playbook](../WORKFLOWS_POWER_AUTOMATE_TEAMS_PLAYBOOK.md) quick start).
3. Add the repository **secrets**:

   | Secret | Purpose |
   |--------|---------|
   | `TEAMS_WEBHOOK_URL` | Power Automate trigger URL |
   | `AZURE_DEVOPS_PAT` | Azure DevOps personal access token with Work Items: Read |
   | `AZURE_OPENAI_API_KEY` | Azure OpenAI key |
   | `AZURE_OPENAI_ENDPOINT` | `https://<resource>.openai.azure.com/openai/v1` or `https://<resource>.openai.azure.com` |
   | `AZURE_OPENAI_DEPLOYMENT` | Deployment name, for example `<deployment-name>` |

4. Add the repository **variables**:

   | Variable | Required | Purpose |
   |----------|----------|---------|
   | `AZURE_DEVOPS_ORG` | for work-item details | Your Azure DevOps organisation, `<your-ado-organisation>` |
   | `AZURE_DEVOPS_PROJECT` | for work-item details | Your Azure DevOps project, `<your-ado-project>` |
   | `AZURE_DEVOPS_WORKITEM_BASE` | no | Link base; default `https://dev.azure.com/<org>/<project>/_workitems/edit`. Links alone need only this. |
   | `REPORT_LOGO_URL` | no | PNG or JPG shown in the card header |
   | `REPORT_BASE_BRANCH` | no | Branch to report on; default is the repository's default branch |
   | `REPORT_LOCALE` | no | Date format locale; default `en-GB` (for example `en-US`) |

5. Run it once by hand: **Actions** → **Daily delivery digest** → **Run workflow**.

It runs daily at 20:17 UTC. Edit the `cron` line to change that.

## Known limits

- Work items link only from `AB#<id>` in a PR title or body (Azure Boards syntax).
- The Azure DevOps calls assume `dev.azure.com` (cloud), not Azure DevOps Server.
- Teams cards have a payload size limit; the workflow trims long sections and falls back to a shorter card when needed.
