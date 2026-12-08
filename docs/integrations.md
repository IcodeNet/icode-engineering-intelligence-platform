# EIP integrations

Every EIP run writes structured artefacts (`findings.json`, `run-summary.json`, `results.sarif`, `report.md`). Integrations read those artefacts and turn findings into work a team already tracks. None of them sit in the critical merge path: if an integration fails, the review and the gate are unaffected. The issue and Azure Boards routes ship as an opt-in reusable workflow (next section) that keeps that promise by construction.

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

## Findings to issues and work items: the reusable workflow

`.github/workflows/eip-findings-to-workitems.yml` is an opt-in reusable workflow that runs [`findings-to-issues.sh`](#1-github-issues-with-findings-to-issuessh) or [`findings-to-boards.sh`](#2-azure-boards-work-items-with-the-azure-devops-cli) after the review. The caller runs it as a job with `needs:` on the review job, in the same workflow run: it downloads the `<artifact-prefix>-findings` artefact of that run, checks out the EIP scripts at `eip-ref`, and opens one issue or work item per new finding.

GitHub issues, with the review job and a job that calls the workflow (`<sha>` is the full commit SHA of the EIP release, used for the review call, for `eip-ref` and for this call):

```yaml
jobs:
  eip:
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<sha> # v<version>
    with:
      eip-ref: <sha>
      artifact-prefix: eip
    secrets: inherit

  findings-to-issues:
    needs: eip
    if: ${{ !cancelled() && vars.EIP_CREATE_ISSUES == 'true' }}
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-findings-to-workitems.yml@<sha> # v<version>
    permissions:
      contents: read
      issues: write
    with:
      eip-ref: <sha>
      target: issues
      artifact-prefix: eip
      min-severity: Major
```

Azure Boards, with a token that has the scope **Work Items: Read & write** (not the read-only token of the review):

```yaml
  findings-to-boards:
    needs: eip
    if: ${{ !cancelled() && vars.EIP_CREATE_WORK_ITEMS == 'true' }}
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-findings-to-workitems.yml@<sha> # v<version>
    permissions:
      contents: read
      issues: write
    with:
      eip-ref: <sha>
      target: boards
      azure-devops-org-url: https://dev.azure.com/acme-co
      azure-devops-project: acme-orders
      work-item-type: Bug
    secrets:
      azure-devops-pat: ${{ secrets.AZURE_DEVOPS_WORK_ITEMS_PAT }}
```

- **Opt in.** Nothing runs unless the caller adds the job. A repository variable in `if:` (as above) turns it on and off without a code change. `!cancelled()` lets the job run after a review job whose gate failed, so findings still reach the tracker.
- **Same run only.** The job reads the artefact of the run it belongs to; the workflow has no run id input and uses no token to read another run. To use findings from another run, download them yourself (`gh run download <run-id> --name eip-findings`) and run the script as below.
- **Never in the merge path.** Do not add this job to a ruleset or mark it as a required check: the review job and the EIP check are the gate, and they do not depend on this job. The jobs of the workflow continue on error, so a failure here (a tracker outage, a bad token) leaves the run and the gate as they are. A missing artefact is a warning, not a failure.
- **Skips.** A pull request from a fork (its token is read-only) and a merge queue run are skipped. Dependabot pull requests get a read-only token too: leave the job out for them with `github.actor != 'dependabot[bot]'` in the caller's `if:`.
- **Permissions.** The workflow needs `contents: read` (checkout of the scripts) and `issues: write` (the `issues` job only). The caller must grant `issues: write` on the calling job also for `target: boards`, because a called workflow cannot request more than its caller grants; the `boards` job itself holds `contents: read` only. The artefact download needs no `actions: read`: it reads the current run.
- **Token.** The `issues` job uses the workflow token (`github.token`) and holds no secret. The `azure-devops-pat` secret is read by the single step that runs `findings-to-boards.sh`; no other step sees it. Without it, a boards run that is not a dry run fails with a message.
- **De-duplication and serialisation.** The scripts de-duplicate by fingerprint. The workflow also runs one job per target and repository at a time, so two pushes in quick succession cannot both open the same issue. One run waits at a time: a queued run is replaced by a newer queued run, so with several pushes at once the findings of the replaced run reach the tracker with the next run of that repository, or the next push. `trusted-author` defaults to `github-actions[bot]`, so only markers in issues that the workflow token opened count.
- **Pinning.** `eip-ref` must be a full 40-character commit SHA. The workflow checks out only `tools/integrations` and `.github/scripts` of that commit, without credentials, and never checks out the pull request.
- **Failures stay visible.** The jobs continue on error, so a failed run still shows as green; a last step adds a warning annotation to the run when a step failed.
- **Organisation URL.** `azure-devops-org-url` must be the real host of your organisation (for example `https://dev.azure.com/acme-co`): the token is sent to that host.
- **Dry run.** `dry-run: true` prints what would be created and calls no tracker API (for boards, no credential is needed).

The inputs and the secret are listed in [Cross-repo consumption](cross-repo-consumption.md#14-findings-to-issues-and-work-items).

---

## 1. GitHub issues with `findings-to-issues.sh`

`tools/integrations/findings-to-issues.sh` opens one issue per finding that is new (`status` is `new`; an absent status counts as new), not suppressed and at or above `--min-severity` (`Info`, `Minor`, `Major` or `Blocker`, default `Major`). It reads `findings.json` with `jq` and talks to GitHub through `gh api`; it never evaluates finding text.

```bash
bash tools/integrations/findings-to-issues.sh --repo acme-co/acme-orders-web \
  --findings findings.json --min-severity Major --dry-run
```

- **De-duplication.** Each issue body ends with the marker `<!-- eip-fingerprint: <FingerprintV2> -->` (`Fingerprint` when a finding has no `FingerprintV2`) and carries the label `eip` (`--label`). Before the first create the script reads the open and closed issues with that label (`gh api repos/<repo>/issues?labels=eip&state=all`, 100 per page, at most `--max-pages` pages, default 10) and skips every finding whose marker it finds, so a second run, or the next push, creates nothing. A fingerprint that appears twice in the file is created once. A search that fails stops the run before any issue is created; a search that reaches the page cap warns that older issues were not checked and that a duplicate is possible (more than 1,000 labelled issues). `--trusted-author <login>` counts only markers in issues that this login created (for the token of a workflow, `github-actions[bot]`), so a marker in an issue opened by someone else cannot suppress a finding; the default counts any author. Apply the label by hand or by the script only, and give no issue template a preset `eip` label: a template applies its label to every issue it opens.
- **Cap.** At most `--max-issues` issues are created per run (default 20); the run warns how many more findings qualify. An author of a pull request in the same repository controls the findings, so such an author can cause up to `--max-issues` new issues per run; lower the cap or run the step only for trusted authors where that matters.
- **Escaping.** The text of a finding is untrusted. Control characters, line and paragraph separators and bidirectional controls become a space, and every `&` is escaped first, then `<`, `>`, `@`, `[`, `]` and `#` before a digit become character references. A reference written in a finding (`@&#111;name`) stays literal text, and no @-mention, markdown link or image, HTML tag or issue cross-reference is created. A title is escaped like a body (at most 250 characters), and a body stays under 60,000 characters: a longer message is cut with a note. The fingerprint, the only value written unescaped, must match `[A-Za-z0-9_-]{1,128}` or the finding is skipped with a warning.
- **Arguments.** `--repo` is required and must look like `owner/name`. `--pr-url` adds a pull request link to each body. `--dry-run` prints the issues that would be created and makes no `gh` call, so it does not look for existing issues.
- **Exit codes.** 0 done (including nothing to do), 1 a `gh` call failed, 2 a usage error or a findings file that is not a `findings.json`. A finding with a missing or unknown severity is counted and reported.
- **Token.** Least privilege is the `issues: write` permission of the repository: in a workflow set `permissions: issues: write` and `GH_TOKEN: ${{ github.token }}`. The script needs no other permission. A fork pull request gets a read-only token, so run it on pushes, on `workflow_run` or on pull requests from the same repository.

To call it from a workflow, use the [reusable workflow](#findings-to-issues-and-work-items-the-reusable-workflow). To run it yourself, with the artefact of a run (any run, including another one) and a checkout of this repository at a pinned commit:

```bash
gh run download <run-id> --repo acme-co/acme-orders-web --name eip-findings
GH_TOKEN="$(gh auth token)" bash tools/integrations/findings-to-issues.sh --repo acme-co/acme-orders-web \
  --findings findings.json --min-severity Major --trusted-author 'github-actions[bot]' \
  --pr-url https://github.com/acme-co/acme-orders-web/pull/<number>
```

Pass `--trusted-author 'github-actions[bot]'` whenever the issues are opened with the workflow token, so that a marker in an issue opened by someone else cannot suppress a finding.

Other useful `gh` calls:

- `gh pr comment <PR> --body-file report.md` to post the report somewhere other than the sticky comment.
- `gh pr edit <PR> --add-label eip-risk-high` to label by risk tier from `run-summary.json`.

---

## 2. Azure Boards work items with the Azure DevOps CLI

`tools/integrations/findings-to-boards.sh` is the boards entry point next to `findings-to-issues.sh`. It adds no logic: it runs `.github/scripts/create-ado-work-items.sh` of the same checkout with every argument unchanged, so everything below applies to both names. Use it from a checkout of this repository.

Requires the Azure CLI with the `azure-devops` extension (`az extension add --name azure-devops`) and a credential: `AZURE_DEVOPS_EXT_PAT` set from a secret (scope **Work Items: Read & write**), or `az login` with a federated identity.

`.github/scripts/create-ado-work-items.sh` in this repository opens one work item per finding that is new (`status` is `new`), not suppressed and at or above `--min-severity` (default `Major`). Each work item carries the tags `eip` and `eip-fp-<FingerprintV2>` (the fingerprint without a line number, so a finding that moves to another line keeps its tag; `Fingerprint` when a file has no `FingerprintV2`); a finding whose tag is already on a work item is skipped, so a second run creates nothing. A finding with a missing or unknown severity is counted and reported, and control characters in its text are replaced by a space. `az boards query` prints an empty string or `None` when nothing matches; the script treats both as no existing work item. It is an optional job after the EIP job (the reusable workflow above, or your own step): EIP's review workflows do not run it and need no permission for it. `--dry-run` prints what it would create and calls no `az` command (it does not look for existing work items).

To call it from a workflow, use the [reusable workflow](#findings-to-issues-and-work-items-the-reusable-workflow). To run it yourself, from a checkout of this repository:

```bash
az extension add --name azure-devops
export AZURE_DEVOPS_EXT_PAT=<token with Work Items: Read & write>
bash tools/integrations/findings-to-boards.sh --findings findings.json --min-severity Major \
  --org-url "https://dev.azure.com/acme-co" --project "acme-orders" --pr-url "<pull request URL>"
```


Use a different token from the read-only `azure-devops-pat` of the review: the review token needs only Work Items: Read. Run it with `--dry-run` first. Exit code 1 means an `az` command failed for at least one finding; 2 means a usage error or an unreadable findings file.

To link a work item back to the PR, add the PR URL to the description, or use `az boards work-item relation add` with a hyperlink relation. In the other direction, EIP already reads work items: put `AB#<id>` in the PR title or body and set `businessContext.fetchFullContext: true` in your policy (it is off in the base policy). The Review Host reads an Azure DevOps credential from `EIP_AZURE_DEVOPS_PAT` or `AZURE_DEVOPS_PAT`, or from `az login`. The reusable workflow maps its optional `azure-devops-pat` secret (scope Work Items: Read) to `EIP_AZURE_DEVOPS_PAT` on pull request runs; the action takes the variable from the `env:` of your step. Without a credential the host adds one Info `EIP-Config` note, skips the full context and runs the other checks. See [Azure DevOps token](cross-repo-consumption.md#9-optional-secrets-ai-and-persistence). Your `businessContext` section replaces the base section as a whole, so also set `enabled: true`.

GitHub issues are read too, for the [linked issue state](wiki/Policy-cookbook.md#linked-issue-state) check (`prHygiene.linkedIssue`): the Review Host reads each issue that a pull request closes (`Closes #123`) with one call to the GitHub REST API (`GET /repos/<org>/<repo>/issues/<number>`), at most 5 issues and 10 seconds per run, and checks that the issue exists, is open and carries the required label. Unlike the routes above, this read happens inside the review, before the checks run. It uses the run's own token, plus the optional `issues-token` secret for other private repositories ([Issues token](cross-repo-consumption.md#9-optional-secrets-ai-and-persistence)). When GitHub cannot answer, the check raises no finding and lists the issue under Analysis limits, so a GitHub outage never blocks a merge.

---

## 3. Follow-on GitHub Actions workflows

EIP ships reusable workflows that hook into each run:

- **`eip-pr-review.yml`**: the review itself; uploads all artefacts.
- **`eip-record-pr-outcome.yml`**: on PR close, combines the last run summary with the merge result into `eip-outcome.json` (deprecated: the [trend report](wiki/Trend-report.md#per-finding-outcomes) derives per-finding outcomes; see [tracking-dismiss-accept-rate.md](tracking-dismiss-accept-rate.md)).
- **`eip-trend-report.yml`**: scheduled trend report (below).
- **`eip-findings-to-workitems.yml`**: opt-in issues or Azure Boards work items from the findings of the same run (above).
- **`eip-delivery-metrics.yml`**: scheduled delivery metrics from pull requests and run summaries (see [Delivery metrics](wiki/Delivery-metrics.md)).
- **`eip-baseline-command.yml`**: opt-in `/eip dismiss` and `/eip accept` comments that record a decision on a finding in the baseline decisions file by pull request (see [Baseline decisions](baseline-decisions.md)), `/eip explain` comments that get a deterministic explanation of a finding, and `/eip override` and `/eip override-clear` comments that confirm a one-pull-request override of a pre-merge check, which the next review run applies (see [EIP commands](eip-commands.md)).
- **`eip-recheck-command.yml`**: opt-in `/eip recheck` comment that runs the review of the pull request's current head commit again, so an edited description counts without a new commit (see [EIP commands](eip-commands.md#run-the-review-again-with-eip-recheck)). It is a separate workflow because it needs `actions: write`.
- **`eip-check-runs.yml`**: opt-in workflow that makes one GitHub check run per pre-merge check (for example **EIP pre-merge: PR title**) from `run-summary.json` of the review job, so a ruleset can require a single check (see [One check run per pre-merge check](cross-repo-consumption.md#one-check-run-per-pre-merge-check-eip-check-runsyml)). It is a separate workflow because it needs `checks: write`, and it needs `report.checkRuns.enabled: true` in the policy as well.

A caller adds its own job after the EIP job with `needs:`. For issues and Azure Boards, call the [reusable workflow](#findings-to-issues-and-work-items-the-reusable-workflow); for anything else, download the artefacts of the run with `actions/download-artifact` and act on them.

Keep integration jobs opt-in (a repository variable such as `EIP_CREATE_ISSUES`), never make the review job depend on them and never require them in a ruleset.

---

## 4. Dashboards

- **Per run:** `run-summary.json` is small and stable; load it into any dashboard or spreadsheet.
- **Across runs:** set `AZURE_STORAGE_CONNECTION_STRING` and `persistence.enabled: true` to keep artefacts in Azure Blob Storage under `{repo}/{year-month}/{run-id}/`, then point Power BI, Grafana or a notebook at the container.

### Weekly trend report

The reusable `eip-trend-report.yml` workflow lists the repository's `<artifact-prefix>-run-summary` and `<artifact-prefix>-findings` artefacts from the last days (28 by default) through the Actions artefact REST API, aggregates them and writes a Markdown report to the job summary, plus an artefact holding the Markdown, a static HTML dashboard and a JSON file. The calling job needs `actions: read` and `contents: read`. The separate `eip-trend-issue.yml` workflow opens or updates one issue from the report artefact and needs `issues: write` and `actions: read`. See [Trend report](wiki/Trend-report.md) for the sections, inputs, permissions and safety rules.

---

## Reporting module

For scheduled reports that run in the target repository (a weekly repo health issue, and a daily delivery digest posted to Teams through Power Automate), see the [Reporting module](../reporting/README.md).

The weekly repo health issue comes from the reusable `eip-repo-health.yml` workflow. A repository adds the short caller [repo-health-template.yml](repo-health-template.yml), which grants `contents: read`, `pull-requests: read`, `actions: read` and `issues: write`; a read-only job reads pull requests, workflow runs and EIP review results through the REST API, and the workflow opens the issue with `gh`, creates its label when missing and closes last week's issue. See [Set up in two minutes](../reporting/repo-health/README.md#set-up-in-two-minutes).

---

## Optional extra: n8n

Teams that already run n8n can use it as a downstream consumer. A typical pattern: a small job after the EIP review posts `run-summary.json` to an n8n webhook, and the n8n workflow fans out to chat, ticketing or reporting tools. Keep it behind a flag (for example `vars.ENABLE_N8N == 'true'`), keep secrets in GitHub secrets, and treat the webhook as best-effort so it can never affect the review. Everything n8n does here can also be done with the `gh` and `az` routes above.
