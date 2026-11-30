# Playbook: GitHub workflows, Power Automate and Teams

## Why this exists

Part of the iCode Engineering Intelligence Platform (EIP) Reporting module. This document explains how to use GitHub workflows and Power Automate Teams webhooks together so delivery, quality, and incident signals reach the right people proactively, in near real time.
It is also an onboarding reference for creating new workflow-driven notifications across the scenarios covered in this playbook.
Scope: this playbook is for engineering teams that use GitHub, Azure DevOps, Azure OpenAI and Microsoft Teams. Replace every `<placeholder>` with your own value.

The reference setup already demonstrates the core pattern:

- A GitHub Actions job composes a daily report (`daily-delivery-digest/daily-delivery-digest.yml`)
- It enriches PR data with Azure DevOps work items
- It adds AI summaries for product managers via Azure OpenAI
- It posts a Teams Adaptive Card to a Power Automate "When a Teams webhook request is received" workflow

That pattern is reusable for any engineering signal that should be visible quickly.

## Concept in one line

Treat GitHub Actions as the data assembler and Power Automate as the distribution and automation router for Teams and downstream actions.

## 30-minute quickstart (first success path)

Use this path if you are new to GitHub Actions, Power Automate, and Teams workflows.

Important: keep one stable baseline flow named `Send webhook alerts to a channel` (the name used throughout this playbook; rename it if you like). Never edit it for experiments. Create a new flow for experiments or new integrations.

1. Open the flows page in Power Automate: `https://make.powerautomate.com/environments/<your-environment-id>/flows`, then create a new flow (or duplicate your baseline flow) with trigger `When a Teams webhook request is received`.
2. In that Power Automate flow, add action `Initialize variable (Body)` (where from: flow canvas -> `+ New step`).
3. In that Power Automate flow, add action `Post card in a chat or channel` (where from: flow canvas -> `+ New step` -> Teams connector).
4. Copy webhook URL from the trigger card (where from: trigger action menu -> `Copy webhook link`).
5. Open repository secrets/variables in GitHub and add required config (where from: `https://github.com/<org>/<repo>/settings/secrets/actions`, see config block below).
6. Trigger workflow manually from: `https://github.com/<org>/<repo>/actions/workflows/daily-delivery-digest.yml` using `Run workflow` (`workflow_dispatch`).
7. Confirm Teams card appears in the target Teams conversation/channel configured in that flow.

Expected first-success output: one rendered Teams Adaptive Card from the GitHub workflow run.

## How the pieces work together

1. **Signal source**: a tool such as GitHub, Azure DevOps, an error tracker, an APM tool or an incident tool emits an event or can be queried on a schedule.
2. **Orchestration**: GitHub Actions workflow runs on a trigger (`schedule`, `workflow_dispatch`, or event-based triggers).
3. **Enrichment**: Workflow calls APIs (Azure DevOps, OpenAI, etc.) to add ownership, business context, and risk signals.
4. **Card composition**: Workflow builds a Teams-compatible Adaptive Card payload.
5. **Delivery**: Workflow posts to `TEAMS_WEBHOOK_URL` (Power Automate workflow trigger URL).
6. **Automation fan-out**: Power Automate can post to channels/chats, route by severity, store audit trails, or trigger follow-up flows.

## How the reference GitHub workflow is linked to Power Automate

### Direct links

- GitHub Actions workflow: `https://github.com/<org>/<repo>/actions/workflows/daily-delivery-digest.yml`
- Power Automate flows (environment): `https://make.powerautomate.com/environments/<your-environment-id>/flows`

### Copy-ready minimum config (GitHub)

Required repository secrets:

```text
TEAMS_WEBHOOK_URL=<Power Automate HTTP trigger URL>
AZURE_DEVOPS_PAT=<ADO PAT with Work Items: Read>
AZURE_OPENAI_API_KEY=<Azure OpenAI key>
AZURE_OPENAI_ENDPOINT=https://<resource>.openai.azure.com/openai/v1
AZURE_OPENAI_DEPLOYMENT=<deployment-name>
```

Repository variables (`AZURE_DEVOPS_ORG` and `AZURE_DEVOPS_PROJECT` are needed for work-item enrichment; the rest are optional):

```text
AZURE_DEVOPS_ORG=<your-ado-organisation>
AZURE_DEVOPS_PROJECT=<your-ado-project>
AZURE_DEVOPS_WORKITEM_BASE=https://dev.azure.com/<org>/<project>/_workitems/edit
REPORT_LOGO_URL=<public PNG/JPG URL for the card header; no logo if unset>
REPORT_BASE_BRANCH=<branch to report on; defaults to the repo default branch>
REPORT_LOCALE=<date format locale, for example en-GB or en-US; defaults to en-GB>
```

### Linkage contract (the exact join point)

- In GitHub Actions, `TEAMS_WEBHOOK_URL` is read from repository secrets.
- That secret value is the Power Automate trigger URL copied from the flow "Send webhook alerts to a channel".
- The GitHub job sends an HTTP `POST` JSON payload to that URL.
- Power Automate receives the payload in `When a Teams webhook request is received`, then runs the remaining actions (`Initialize variable (Body)` and `Post card in a chat or channel`).

From an operations perspective, you can treat this as a strict producer/consumer contract:

- **Producer endpoint config** lives in GitHub workflow secrets.
- **Consumer endpoint lifecycle** lives in Power Automate flow configuration.
- **Rendered output** is visible in Teams as the "Daily delivery digest" card in the target Teams conversation.

If this URL ever changes in Power Automate and you do not update `TEAMS_WEBHOOK_URL`, delivery breaks immediately because the handoff endpoint no longer matches.

### Components in the reference topology

- **Producer**: GitHub Actions workflow (`Daily delivery digest`).
- **Enrichment services**: GitHub REST API, Azure DevOps Work Item API, Azure OpenAI Chat Completions.
- **Transport boundary**: HTTPS webhook call to `TEAMS_WEBHOOK_URL`.
- **Consumer/orchestrator**: Power Automate cloud flow with Teams webhook trigger.
- **Presentation**: Teams Adaptive Card posted into the target channel.

### Diagrams and screenshots

This module ships no images. Add your own topology diagram, runtime sequence diagram and onboarding screenshots (the Power Automate flow list, the flow canvas, the webhook flow details and the rendered Teams card) under `assets/workflow-screenshots/`, so the playbook renders consistently for your team.

This sequence view is useful for onboarding because it makes the execution order explicit:

1. trigger in GitHub Actions
2. enrichment across GitHub/Azure DevOps/Azure OpenAI
3. webhook post to Power Automate
4. final card render in Teams

### Runtime navigation path (for support and debugging)

1. Open the workflow run in GitHub Actions and confirm the report job completed:
   - `https://github.com/<org>/<repo>/actions/workflows/daily-delivery-digest.yml`
2. Open the Power Automate flow list and check the target flow run history:
   - `https://make.powerautomate.com/environments/<your-environment-id>/flows`
3. Confirm the final card render in Teams (the target conversation/channel configured in "Send webhook alerts to a channel").

### Definition of Done (recreate flow)

- GitHub workflow run completes successfully with no `setFailed(...)`.
- Power Automate flow run is recorded for the same time window.
- Teams card renders in the expected conversation/channel.
- Card includes core sections (`At a glance` and per-PR details) when PR data exists.
- If you add owner mentions to your own cards, they appear as configured.
- If ADO/OpenAI is unavailable, fallback messaging appears and delivery still succeeds.

## Why this is powerful

- **Proactive, not pull-based**: people do not need to check multiple tools manually.
- **Context-rich alerts**: one message can include PR details, work items, impact, and owner.
- **Low-friction adoption**: Teams is already where stakeholders communicate.
- **Composable architecture**: new data sources are added without replacing the pattern.

## Recommended architecture guardrails

- Keep secrets only in GitHub Secrets or Key Vault-backed process.
- Keep Power Automate webhook URL in a secret (`TEAMS_WEBHOOK_URL`), never hard-coded.
- Add retry + timeout handling for all API calls (GitHub, ADO, OpenAI, webhook post).
- Add payload size fallback (the reference workflow does this) to avoid Teams post failures.
- Track run outcomes and post "degraded mode" notes when enrichment fails.
- Include explicit UTC timestamps and a "window covered" line in each card.
- Include explicit owner mentions in actionable cards (for example `@oncall`, `@service-owner`, `@feature-owner`) and state response SLA in the card text.

## Integration ideas worth considering (opinionated)

Below are practical patterns for GitHub, Azure DevOps and your monitoring tools. The tools named in them (for example Sentry for error tracking, Application Insights for APM and incident.io for incident management) are examples; any tool with an API or webhook fits the same pattern.

### 1) Production release PM impact report

- **Trigger**: successful deployment to the production environment.
- **Inputs**: PRs/work items included in the production release, release notes, Sentry/App Insights early signals, feature flag changes.
- **Automation**:
  - generate a PM-focused Teams card sectioned as "User impact", "Risk", "Validation status", and "Owners";
  - include links to shipped PRs, Azure DevOps work items, and rollback/runbook paths;
  - tag release owner + on-call and request acknowledgement in-thread.
- **Owner response tag**: mention `@release-owner` + `@oncall` with a clear response expectation (for example within 30 minutes for `Amber`/`Red`).
- **Outcome**: stakeholders get a clear "what reached production and what to watch" message, not just a technical deploy success signal.

### 2) Sentry new-issue triage flow

- **Trigger**: new Sentry issue, issue regression, or issue frequency threshold crossed.
- **Inputs**: error title, project/environment, release, stack trace fingerprint, first/last seen, affected users.
- **Automation**:
  - post a Teams Adaptive Card with severity + ownership context;
  - create or update an Azure DevOps bug (deduplicate by fingerprint);
  - link the bug, Sentry issue, and related PR.
- **Owner response tag**: mention the owning team/on-call group directly in the Teams card and include "please acknowledge in-thread".
- **Outcome**: critical issues get triaged with ownership immediately instead of being discovered late.

### 3) CI failure smart routing

- **Trigger**: failed GitHub workflows on PR or main (for example lint/test/e2e/mutation checks).
- **Inputs**: workflow name, failed job, failing test summary, commit SHA, PR number, author.
- **Automation**:
  - route a Teams card to the most relevant channel using repo ownership rules (path/team mapping);
  - include direct links to rerun, logs, and failing step output;
  - optionally create a follow-up Azure DevOps task when failures remain unresolved beyond a threshold.
- **Owner response tag**: mention PR author + code owner group in the failure message and request a response before next merge window.
- **Outcome**: faster mean time to resolution and less manual coordination during broken-build periods.

### 4) Post-deploy release-health gate (Sentry + App Insights)

- **Trigger**: successful deployment workflow completion for target environments (staging/production).
- **Inputs**: deployment version, environment, release window, Sentry issue trend, App Insights error/latency indicators.
- **Automation**:
  - run a short health observation window after deployment;
  - compute a simple status (`Green`, `Amber`, `Red`) based on agreed thresholds;
  - post a Teams card with health verdict, top regressions, and rollback/mitigation links.
- **Owner response tag**: for `Amber`/`Red`, mention release owner + on-call group and require acknowledgement in-thread.
- **Outcome**: deployment success is measured by runtime health, not only pipeline completion.

### 5) App Insights error spikes -> Teams triage card

- **Trigger**: scheduled workflow every 15 minutes or Azure Monitor alert webhook.
- **Data**: top exceptions by count, affected endpoint, and environment.
- **Enrichment**: link last deployment commit/PR and relevant ADO work item owner.
- **Outcome**: immediate triage in Teams with a "Create incident" button.

### 6) App Insights performance regressions -> release confidence card

- **Trigger**: compare current 1h latency/p95 vs previous baseline.
- **Data**: endpoints with highest regression, region/environment.
- **Enrichment**: map to recent merged PRs touching related files.
- **Outcome**: PM + engineering get early warning before user complaints.

### 7) incident.io lifecycle sync -> shared timeline updates

- **Trigger**: incident created / severity changed / resolved.
- **Data**: severity, commander, affected services, ETA, status summary.
- **Enrichment**: link GitHub PRs, ADO bugs/tasks, postmortem document.
- **Outcome**: one Teams thread becomes the canonical timeline for stakeholders.

### 8) incident.io post-incident follow-through -> ownership tracker

- **Trigger**: incident resolved.
- **Data**: action items and owners from incident.io.
- **Enrichment**: auto-create ADO tasks with due dates and component tags.
- **Outcome**: fewer missed follow-ups after incidents.

### 9) Azure DevOps sprint risk radar -> daily "at risk" card

- **Trigger**: daily schedule.
- **Data**: active work items with stale updates, blocked state, no assignee.
- **Enrichment**: include linked PR status and latest commit age.
- **Outcome**: delivery blockers surfaced before stand-up.

### 10) Azure DevOps release readiness board -> PM digest

- **Trigger**: every morning and pre-release window.
- **Data**: feature status by area path/iteration, unresolved dependencies.
- **Enrichment**: AI summary: "What is ready, risky, or unknown."
- **Outcome**: faster go/no-go preparation with one message.

### 11) GitHub merge quality digest -> richer daily report (extension of current flow)

- **Trigger**: daily schedule (already in place).
- **Data**: merged PRs into the base branch, size and touched paths.
- **Enrichment**: ADO parent initiative + PM-facing impact/risk/testing notes.
- **Outcome**: technical output translated into business-relevant language.

### 12) GitHub failing workflow gate -> targeted owner ping

- **Trigger**: `workflow_run` failure on key pipelines.
- **Data**: failed job, failing tests, branch, commit author.
- **Enrichment**: map author -> team channel and post direct actionable card.
- **Outcome**: shorter mean time to fix CI breaks.

### 13) Deployment change announcements -> environment-aware notifications

- **Trigger**: deployment workflow success/failure.
- **Data**: env, version, commit range, rollback command/link.
- **Enrichment**: recent App Insights health snapshot after deploy.
- **Outcome**: release visibility and quick rollback confidence.

### 14) Security/compliance checks -> exception queue card

- **Trigger**: daily/weekly.
- **Data**: open critical vulnerabilities, expiring certs/secrets, policy drifts.
- **Enrichment**: owner, due date, mitigation status from ADO.
- **Outcome**: governance stays visible without manual spreadsheet updates.

## Suggested first rollout (quick wins)

1. Keep the current daily PR report as the baseline.
2. Add a CI failure notifier (high value, low effort).
3. Add App Insights error spike notifier for staging + production.
4. Add incident lifecycle sync to a dedicated Teams channel.
5. Add weekly release readiness digest for PM/engineering leads.

## Practical implementation model

- **Step 1: Event contract**
  - Define minimum card schema fields used across all flows:
    - `title`, `source`, `severity`, `owner`, `ownerMentions`, `impact`, `actions`, `links`, `timestampUtc`, `responseSla`
- **Step 2: Shared helper**
  - Reuse a common payload builder in GitHub Actions (or shared script) for consistent cards.
- **Step 3: Routing in Power Automate**
  - Route by severity/team:
    - Sev1/Sev2 -> incident channel + leadership tag + owner mention
    - Delivery updates -> stakeholder channel
    - Team-specific failures -> team channel + code-owner mention
- **Step 4: Feedback loop**
  - Include an "Acknowledge" or "Create follow-up" action, and treat the owner mention as required responder.
- **Step 5: Reliability**
  - Add dead-letter logging (for failed webhook posts) and a fallback notification.

## Starter templates (copy/adapt)

### Minimal GitHub workflow skeleton

```yaml
name: Teams notification (example)

on:
  workflow_dispatch:

jobs:
  notify:
    runs-on: ubuntu-latest
    env:
      TEAMS_WEBHOOK_URL: ${{ secrets.TEAMS_WEBHOOK_URL }}
    steps:
      - name: Post minimal adaptive card
        uses: actions/github-script@f28e40c7f34bde8b3046d885e986cb6290c5673b # v7.1.0
        with:
          script: |
            const payload = {
              type: 'message',
              attachments: [{
                contentType: 'application/vnd.microsoft.card.adaptive',
                content: {
                  $schema: 'http://adaptivecards.io/schemas/adaptive-card.json',
                  type: 'AdaptiveCard',
                  version: '1.5',
                  body: [{ type: 'TextBlock', text: 'Workflow test card', weight: 'Bolder' }]
                }
              }]
            };
            const res = await fetch(process.env.TEAMS_WEBHOOK_URL, {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify(payload)
            });
            if (!res.ok) core.setFailed(`Webhook failed: ${res.status}`);
```

### Notification Hub JSON example

```json
{
  "type": "release_update",
  "title": "Production release summary",
  "severity": "amber",
  "owner": "<team-name>",
  "ownerMentions": ["@release-owner", "@oncall"],
  "summary": "2 features released to production; monitor key user journey latency.",
  "links": [
    "https://github.com/<org>/<repo>/actions/workflows/daily-delivery-digest.yml"
  ],
  "timestampUtc": "<ISO-8601 UTC timestamp>",
  "responseSla": "Acknowledge in-thread within 30 minutes for amber/red."
}
```

### Power Automate routing logic (by `type`)

```text
IF type == "release_update"      -> post to stakeholder channel template
IF type == "incident_alert"      -> post to incident channel + leadership mentions
IF type == "delivery_risk"       -> post to team delivery channel + owner mentions
IF type == "quality_signal"      -> post to engineering quality channel
ELSE                             -> post to default triage channel
```

### Minimal Teams card payload shape

```json
{
  "type": "message",
  "attachments": [
    {
      "contentType": "application/vnd.microsoft.card.adaptive",
      "content": {
        "$schema": "http://adaptivecards.io/schemas/adaptive-card.json",
        "type": "AdaptiveCard",
        "version": "1.5",
        "body": [
          { "type": "TextBlock", "text": "Notification title", "weight": "Bolder" },
          { "type": "TextBlock", "text": "Summary text", "wrap": true }
        ]
      }
    }
  ]
}
```

## Governance and operating model

- Assign one owner for each flow (engineering manager or tech lead).
- Version-control workflow scripts and card templates in the repository that runs them.
- Treat `Send webhook alerts to a channel` as protected baseline flow; do not edit it for new experiments.
- For new scenarios, create a separate flow (or duplicated copy) and use a dedicated webhook URL/secret.
- Maintain a runbook for each flow:
  - trigger
  - dependencies/secrets
  - expected payload
  - failure modes
  - escalation path
- Review usefulness monthly: remove noisy cards, improve low-signal messages.

## Notes on the reference daily report flow

The reference workflow is already aligned to good practice:

- multi-source enrichment (GitHub + ADO + OpenAI)
- PM-friendly concise "At a glance" section
- payload-size safeguards for Teams limits
- graceful degradation when ADO/OpenAI secrets are missing

Natural next enhancements:

- per-feature trend section (for example merges by feature area over 7 days)
- unresolved risk checklist for high-change PRs
- "needs verification" tag for PRs with unknown testing notes
- optional per-channel variants (stakeholder vs engineering detail depth)

## Future extension: single notification hub

Longer term, you can define one shared JSON contract (Notification Hub) that every producer sends, regardless of source (for example GitHub, Azure DevOps, an error tracker, an APM tool or an incident tool).

Instead of each producer building custom Teams formatting and routing logic, each producer only sends the same payload shape and sets `type`.
Power Automate then becomes the single router that decides channel, owner mentions, severity handling, and card template.

Typical `type` values:

- `release_update`
- `incident_alert`
- `delivery_risk`
- `quality_signal`

Minimum hub payload you can standardise:

- `type`
- `title`
- `severity`
- `owner`
- `ownerMentions`
- `summary`
- `links`
- `timestampUtc`
- `responseSla`

How it works in practice:

1. producer sends Notification Hub payload to one webhook endpoint;
2. Power Automate switch/condition branches on `type`;
3. each branch applies channel + template + mention rules;
4. Teams receives a consistent, actionable card with clear owner response expectations.

This gives one integration model to maintain, while still supporting many scenarios and new sources over time.