# EIP integrations

Every EIP run writes structured artefacts (`findings.json`, `run-summary.json`, `results.sarif`, `report.md`). Integrations read those artefacts and turn findings into work a team already tracks. None of them sit in the critical merge path: if an integration fails, the review and the gate are unaffected.

The main routes are:

1. **GitHub CLI (`gh`)**: findings become GitHub issues, labels or comments.
2. **Azure DevOps CLI (`az boards`, `az devops`)**: findings become Azure Boards work items linked to the PR.
3. **GitHub Actions**: follow-on workflows hook into each run.
4. **Dashboards**: the run summary (and optional Blob persistence) feeds reporting.

**n8n is an optional extra** for teams that already run it (see the end of this page).

---

## Artefact contract

| Artefact | Use it for |
|----------|-----------|
| `findings.json` | Run metadata plus a `findings` array. Each finding has `Id`, `severity`, `Rule`, `Message`, `File`, `Line`, `Category`, `Suggestion`, `Confidence`, `Fingerprint`, `fingerprintV2`, `status` (`new` or `existing`), `RuleDocUrl`, `IsSuppressed`, `sourcePlugin` (the producing plugin, or `null`), `advisoryOnly`, and, only when present, `fix` (a patch) and the top-level `suggestions` flag. |
| `run-summary.json` | Small digest: repository, PR number, gate result, counts by severity and rule, duration, trend block (`RiskTier`, `RiskScore`, `TopRecurringRules`, `TopFilesByFindings`). |
| `results.sarif` | Code Scanning and any SARIF consumer. |
| `report.md` | Human-readable summary (the sticky comment body). |

The JSON artefacts have published JSON Schemas and a versioning policy: see [Artefact schemas](artefact-schemas.md). Match the major part of `schemaVersion` and ignore properties you do not know.

In the reusable workflow, artefacts are uploaded with the `artifact-prefix` input (for example `eip-findings`, `eip-run-summary`). Download them in a later job or workflow with `actions/download-artifact` or `gh run download`.

Use the finding **fingerprint** as the de-duplication key so the same finding does not open a second issue or work item on the next push. A `SecretScan` finding in a modified file is fingerprinted with its line in the file at the pull request head; a de-duplication key you stored for such a finding before that change, in an issue, a work item, persistence or blob data, does not match, so expect one new item per such finding once. Findings in new files and every other rule keep their fingerprints.

---

## 1. GitHub issues with the GitHub CLI

Open one issue per new, active finding at or above a chosen severity. The `jq` filter drops suppressed findings and findings whose `status` is `existing`, and the fingerprint check skips a finding that already has an issue. Run this in a job after the EIP review job, with `issues: write` permission and `GH_TOKEN: ${{ github.token }}`.

```bash
#!/usr/bin/env bash
set -euo pipefail
REPO="${GITHUB_REPOSITORY}"          # e.g. acme-co/acme-orders-web
PR="${PR_NUMBER}"
MIN_SEVERITY="${MIN_SEVERITY:-Major}" # Info | Minor | Major | Blocker

jq -c --arg min "$MIN_SEVERITY" '
  def rank: {"Info":0,"Minor":1,"Major":2,"Blocker":3}[.];
  .findings[]
  | select((.IsSuppressed // false) | not)
  | select((.status // "new") == "new")
  | select((.severity | rank) >= ($min | rank))' findings.json |
while read -r f; do
  fp=$(jq -r '.Fingerprint' <<<"$f")
  # Skip if an issue already carries this fingerprint.
  if gh issue list -R "$REPO" --state all --search "eip-fp:$fp in:body" --json number -q '.[0].number' | grep -q .; then
    continue
  fi
  title="EIP: $(jq -r '.Rule' <<<"$f") in $(jq -r '.File // "PR"' <<<"$f")"
  body=$(jq -r --arg pr "$PR" '"\(.Message)\n\nSuggestion: \(.Suggestion // "n/a")\nFile: \(.File // "-") line \(.Line // "-")\nPR: #\($pr)\n\neip-fp:\(.Fingerprint)"' <<<"$f")
  gh issue create -R "$REPO" --title "$title" --body "$body" --label eip
done
```

Other useful `gh` calls:

- `gh pr comment <PR> --body-file report.md` to post the report somewhere other than the sticky comment.
- `gh pr edit <PR> --add-label eip-risk-high` to label by risk tier from `run-summary.json`.

---

## 2. Azure Boards work items with the Azure DevOps CLI

Requires the Azure CLI with the `azure-devops` extension (`az extension add --name azure-devops`) and a credential: `AZURE_DEVOPS_EXT_PAT` set from a secret (scope **Work Items: Read & write**), or `az login` with a federated identity.

`.github/scripts/create-ado-work-items.sh` in this repository opens one work item per finding that is new (`status` is `new`), not suppressed and at or above `--min-severity` (default `Major`). Each work item carries the tags `eip` and `eip-fp-<FingerprintV2>` (the fingerprint without a line number, so a finding that moves to another line keeps its tag; `Fingerprint` when a file has no `FingerprintV2`); a finding whose tag is already on a work item is skipped, so a second run creates nothing. A finding with a missing or unknown severity is counted and reported, and control characters in its text are replaced by a space. `az boards query` prints an empty string or `None` when nothing matches; the script treats both as no existing work item. It is an optional step of your own workflow, after the EIP job: EIP's workflows do not run it and need no permission for it. `--dry-run` prints what it would create and calls no `az` command (it does not look for existing work items).

```yaml
  work-items:
    needs: eip
    if: ${{ github.event_name == 'pull_request' && github.event.pull_request.head.repo.fork == false }}
    runs-on: ubuntu-latest
    permissions:
      contents: read
    steps:
      - uses: actions/download-artifact@d3f86a106a0bac45b974a628896c90dbdf5c8093 # v4.3.0
        with:
          name: eip-findings            # artefact-prefix of the EIP call
      - name: Open work items for new findings
        env:
          AZURE_DEVOPS_EXT_PAT: ${{ secrets.AZURE_DEVOPS_WORK_ITEMS_PAT }}
        run: |
          az extension add --name azure-devops
          curl -fsSL "https://raw.githubusercontent.com/IcodeNet/icode-engineering-intelligence-platform/<eip-ref>/.github/scripts/create-ado-work-items.sh" -o create-ado-work-items.sh
          bash create-ado-work-items.sh --findings findings.json --min-severity Major \
            --org-url "https://dev.azure.com/<your-org>" --project "<your-project>" \
            --pr-url "${{ github.server_url }}/${{ github.repository }}/pull/${{ github.event.pull_request.number }}"
```

Pin `<eip-ref>` to the same full commit SHA as the workflow call (and compare the script's hash with the one in that commit), and use a different token from the read-only `azure-devops-pat` of the review: the review token needs only Work Items: Read. Run it locally with `--dry-run` first. Exit code 1 means an `az` command failed for at least one finding; 2 means a usage error or an unreadable findings file.

To link a work item back to the PR, add the PR URL to the description, or use `az boards work-item relation add` with a hyperlink relation. In the other direction, EIP already reads work items: put `AB#<id>` in the PR title or body and set `businessContext.fetchFullContext: true` in your policy (it is off in the base policy). The Review Host reads an Azure DevOps credential from `EIP_AZURE_DEVOPS_PAT` or `AZURE_DEVOPS_PAT`, or from `az login`. The reusable workflow maps its optional `azure-devops-pat` secret (scope Work Items: Read) to `EIP_AZURE_DEVOPS_PAT` on pull request runs; the action takes the variable from the `env:` of your step. Without a credential the host adds one Info `EIP-Config` note, skips the full context and runs the other checks. See [Azure DevOps token](cross-repo-consumption.md#9-optional-secrets-ai-and-persistence). Your `businessContext` section replaces the base section as a whole, so also set `enabled: true`.

---

## 3. Follow-on GitHub Actions workflows

EIP ships reusable workflows that hook into each run:

- **`eip-pr-review.yml`**: the review itself; uploads all artefacts.
- **`eip-record-pr-outcome.yml`**: on PR close, combines the last run summary with the merge result into `eip-outcome.json` (see [tracking-dismiss-accept-rate.md](tracking-dismiss-accept-rate.md)).
- **`eip-trend-report.yml`**: scheduled trend report (below).
- **`eip-delivery-metrics.yml`**: scheduled delivery metrics from pull requests and run summaries (see [Delivery metrics](wiki/Delivery-metrics.md)).

A caller can add its own job after the EIP job:

```yaml
jobs:
  eip:
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<ref>
    with:
      eip-ref: <ref>
      artifact-prefix: eip
    secrets: inherit

  findings-to-issues:
    needs: eip
    if: ${{ always() && vars.EIP_CREATE_ISSUES == 'true' }}
    runs-on: ubuntu-latest
    permissions:
      issues: write
    steps:
      - uses: actions/download-artifact@v4
        with:
          name: eip-findings
      - name: Create issues for new findings
        env:
          GH_TOKEN: ${{ github.token }}
          PR_NUMBER: ${{ github.event.pull_request.number }}
        run: bash ./scripts/findings-to-issues.sh   # the script from section 1
```

Keep integration jobs opt-in (a repository variable such as `EIP_CREATE_ISSUES`) and never make the review job depend on them.

---

## 4. Dashboards

- **Per run:** `run-summary.json` is small and stable; load it into any dashboard or spreadsheet.
- **Across runs:** set `AZURE_STORAGE_CONNECTION_STRING` and `persistence.enabled: true` to keep artefacts in Azure Blob Storage under `{repo}/{year-month}/{run-id}/`, then point Power BI, Grafana or a notebook at the container.

### Weekly trend report

The reusable `eip-trend-report.yml` workflow lists the repository's `<artifact-prefix>-run-summary` and `<artifact-prefix>-findings` artefacts from the last days (28 by default) through the Actions artefact REST API, aggregates them and writes a Markdown report to the job summary, plus an artefact holding the Markdown, a static HTML dashboard and a JSON file. The calling job needs `actions: read` and `contents: read`. The separate `eip-trend-issue.yml` workflow opens or updates one issue from the report artefact and needs `issues: write` and `actions: read`. See [Trend report](wiki/Trend-report.md) for the sections, inputs, permissions and safety rules.

---

## Reporting module

For scheduled reports that run in the target repository (a weekly repo health issue, and a daily delivery digest posted to Teams through Power Automate), see the [Reporting module](../reporting/README.md).

---

## Optional extra: n8n

Teams that already run n8n can use it as a downstream consumer. A typical pattern: a small job after the EIP review posts `run-summary.json` to an n8n webhook, and the n8n workflow fans out to chat, ticketing or reporting tools. Keep it behind a flag (for example `vars.ENABLE_N8N == 'true'`), keep secrets in GitHub secrets, and treat the webhook as best-effort so it can never affect the review. Everything n8n does here can also be done with the `gh` and `az` routes above.
