# Reporting

The Reporting module of the iCode Engineering Intelligence Platform (EIP) holds scheduled reports that run in a target repository's GitHub Actions. They sit beside the PR review: they inform people, and they never block a pull request.

It has five parts.

| Part | Folder | What it does |
|------|--------|--------------|
| **Weekly repo health report** | [`repo-health/`](repo-health/) | A reusable workflow, `eip-repo-health.yml`, called from one small caller file. Each week it reads pull requests, workflow runs and EIP review results through the GitHub REST API, runs the bundled dependency-free `default_report.py` (or your own generator), opens a GitHub issue with a headline, the Delivery health and Repo hygiene scores with their 4-week averages, at most three recommended actions, the delivery flow, the blockages, quality and stability, and repeated issues and hotspots, ends with the file checks behind Repo hygiene in a folded section (one visible summary line; a check can be marked not applicable), uploads the week's numbers as JSON and closes last week's issue. |
| **Daily delivery digest** | [`daily-delivery-digest/`](daily-delivery-digest/) | A ready-to-copy workflow. Each day it lists the PRs merged in the last 24 hours, adds Azure DevOps work items and AI summaries for product managers, and posts a Teams Adaptive Card through Power Automate. |
| **Trend report** | [`trend/`](trend/) | A Python aggregator, Markdown and HTML renderers and an artefact fetcher, run by the reusable `eip-trend-report.yml` workflow. It reads the run summaries and findings of recent EIP runs and reports gate results by week, rules, files, risk tiers, suppressions and AI status. See [Trend report](../docs/wiki/Trend-report.md). |
| **Delivery metrics** | [`trend/delivery.py`](trend/delivery.py) | Pull request lead time, time to first review, size, merge rate, gate pass rate, suppression rate and findings per pull request from the GitHub REST API and the run summaries, run by the reusable `eip-delivery-metrics.yml` workflow. Adds deployment frequency and change failure rate from events you supply, and states which DORA keys it covers. See [Delivery metrics](../docs/wiki/Delivery-metrics.md). |
| **Playbook** | [`WORKFLOWS_POWER_AUTOMATE_TEAMS_PLAYBOOK.md`](WORKFLOWS_POWER_AUTOMATE_TEAMS_PLAYBOOK.md) | How to wire GitHub Actions to Power Automate and Teams, plus further notification patterns. |

Tests for the template renderer, the default report and the trend report are in [`tests/`](tests/).

## How it fits with the rest of EIP

The reports follow the same integration routes as the rest of the platform:

- **GitHub CLI (`gh`)**: the repo health report opens its issue with `gh`, then closes last week's open repo health issues (those the github-actions app opened with the same label) with a comment "Superseded by" and the new issue's link, unless `close-previous` is `false`. It also posts the detail files of your own generator (`report-command`) as comments; the built-in generator writes none.
- **Azure DevOps (REST API)**: the daily digest calls the Azure DevOps Work Items REST API directly (no CLI needed) to read work items linked from PRs with `AB#<id>`. To turn findings into work items with `az boards`, see [docs/integrations.md](../docs/integrations.md).
- **GitHub Actions**: both reports are scheduled workflows (with a manual "Run workflow" option), so they hook in beside the EIP review workflow.
- **Dashboards and chat**: the digest posts to Teams through Power Automate; EIP's `run-summary.json` and the weekly trend report can feed the same channels.

n8n is an optional extra for teams that already run it; nothing here needs it.

## Placeholders

Every value that identifies a company is a placeholder. Replace them with your own:

- `<org>`, `<repo>`, `<your-ado-organisation>`, `<your-ado-project>`, `<your-environment-id>`, `<resource>`, `<deployment-name>`, `<team-name>`.
- Package names use the dummy scope `@acme/...` (for example `@acme/report-tools`).
- Issue references use `<tracking-issue>`.

## Quick start

1. **Weekly repo health:** copy [`docs/repo-health-template.yml`](../docs/repo-health-template.yml) to `.github/workflows/repo-health.yml` in the target repository, pin the EIP commit SHA, commit and click **Run workflow**. See [repo-health/README.md](repo-health/README.md).
2. **Daily delivery digest:** copy `daily-delivery-digest/daily-delivery-digest.yml` to `.github/workflows/` in the target repository and set its secrets and variables. See [daily-delivery-digest/README.md](daily-delivery-digest/README.md).
3. **Teams wiring:** follow the 30-minute quick start in the [playbook](WORKFLOWS_POWER_AUTOMATE_TEAMS_PLAYBOOK.md).

## Running the tests

```bash
python3 -m pip install pyyaml
python3 -m unittest discover -s reporting/tests -v
```
