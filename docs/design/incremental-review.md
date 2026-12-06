# Incremental review (design note)

> **Status: plan. Not implemented.** Nothing on this page exists in EIP. No workflow input, script, policy key, comment block or artefact field named here is built, and the policy validator reports the keys below as unknown. The page describes how the capability would fit the existing architecture, so that the maintainer can decide on it before any code is written.

When a new commit is pushed to a pull request, the sticky comment shows, next to the full review, what changed since the last commit EIP reviewed: the commits and files since then, the findings that are new, fixed or still open since that review and, optionally, an AI review of the delta alone. The full review of the current head stays the source of truth for the gate. The "since last review" view is display only.

## Where it fits

| Existing part | What incremental review takes from it |
|---------------|---------------------------------------|
| The sticky comment upsert in `eip-pr-review.yml` | The one comment per pull request, found by the `<!-- REVIEW_HOST_REPORT -->` marker and replaced in full on every run |
| `build-pr-comment.sh` and `eip_comment_budget.py` | The comment layout and the 60,000-character budget under the GitHub limit of 65,536 |
| [Review details](../wiki/Policy-cookbook.md#review-details) | The base and head commits of the run, the caps on file lists and the sanitising of untrusted file names |
| Fingerprint v2 (`FingerprintHelper.PopulateFingerprintsV2`) | A line-independent finding identity: rule, file, normalised message and occurrence, with no line number |
| The baseline (`baseline.json`, `fetch-baseline.sh`, `gate.newFindingsOnly`) | The pattern for reading an earlier run's artefact outside the checkout, with size caps, a single-member check and a same-workflow check, and failing open to "no baseline" |
| The `/eip` command lookup (`fetch_findings` in `eip-baseline-command.py`, [EIP commands](../eip-commands.md)) | Listing the runs of a head commit through the Actions REST API, keeping only runs of this repository's own branches, and reading one member of an artefact with a cap |
| `run-summary.json` and `dashboard-record.json` ([Artefact schemas](../artefact-schemas.md), [Dashboard record](../dashboard-record.md)) | `BaseSha`, `HeadSha`, the effective-policy SHA-256, the run id and the per-finding fingerprints |
| [Fork pull requests](../wiki/Fork-pull-requests.md) | The `workflow_run` publisher, which takes the pull request and run from the trusted event and posts `report.md` escaped |

## Finding the last reviewed commit

The last reviewed commit is the head SHA of the newest earlier review run of this pull request that completed and uploaded its artefacts. A run that was cancelled (the caller template sets `cancel-in-progress: true`) or that uploaded nothing is skipped, and the search goes on to the run before it.

**The comment marker is a hint.** Each run would add a second hidden marker to the sticky comment, `<!-- eip-last-reviewed head=<40-hex> run=<digits> -->`. The review job writes it from `github.event.pull_request.head.sha` and `github.run_id`; the fork publisher writes it from the `workflow_run` event, never from the artefacts. Because the comment is replaced on every run, the marker names the run that posted it. It saves a search, but anyone with write access can edit the comment, so the run id it names is only a candidate and is checked exactly as a searched run is.

**The Actions API decides.** A candidate run is accepted only when the REST API (`GET /repos/<org>/<repo>/actions/runs/<id>`) reports that:

- its `workflow_id` equals the current run's, as `fetch-baseline.sh` checks for the baseline;
- its `event` is `pull_request`;
- its `head_repository` is the current pull request's head repository and its `head_branch` the pull request's head branch;
- its `status` is `completed` and it was created before the current run;
- its `head_sha` differs from the current head (a re-run of the same commit compares with the run before it).

The `pull_requests` field of a run is empty for a fork, so the pull request is matched by head repository and branch, and then by the `PullRequestNumber` in the run's `run-summary.json`, which must agree. The `/eip` command lookup matches on the head SHA and on runs of this repository's own branches; this lookup adds the workflow, the event and the branch, as the AI autofix design also asks.

Without a marker, the search lists the runs of the current workflow (`GET /repos/<org>/<repo>/actions/workflows/<workflow_id>/runs?event=pull_request&branch=<head-branch>`), newest first, and takes the first that passes the checks above. It reads at most one page of 100 runs.

**Force-pushes and rebases.** The comparison uses the REST compare endpoint (`GET /repos/<org>/<repo>/compare/<last>...<head>`), which needs no local history and works with a shallow checkout. Its `status` decides the view:

| `status` | Meaning | View |
|----------|---------|------|
| `ahead` | The last reviewed commit is an ancestor of the head | Full "since last review" block |
| `identical` | No new commit, for example a re-run or a change of base branch | The block says there are no new commits and still compares findings, because a policy or base change can change them |
| `diverged`, `behind`, or a 404 | The branch was rewritten (force-push or rebase), or the old commit is gone | Full review only, with one line: the last reviewed commit is not in the branch history |

A merge of the base branch into the pull request branch is `ahead`, but its commits are not the author's work. The file list keeps only files that the pull request changes against its base (`git diff --name-only <base> <head>`, as the workflow computes today), and the block notes "includes a merge from the base branch" when a commit since the last review has more than one parent.

## Diffing findings by fingerprint v2

The current run's findings are compared with the previous run's `findings.json` by `fingerprintV2`, active findings only:

- **New since last review:** in the current run, not in the previous one.
- **Fixed since last review:** in the previous run, not active in the current one. When the current run has the finding but suppressed or dismissed, the row says so, because that fact comes from the current, trusted run.
- **Still open:** in both.

AI findings and `EIP-Config` findings are left out, exactly as `BaselineStore.IsBaselined` leaves them out of the baseline. An AI finding's message varies between calls, so its fingerprint churns and would show as fixed and new at once. AI findings appear in the AI section of the full review as they do today.

**How this differs from the baseline.** Both use fingerprint v2, but they answer different questions:

| | Baseline | Since last review |
|---|----------|-------------------|
| Compares with | The newest baseline from the default branch | The previous review run of this pull request |
| Question | Did this pull request introduce the finding? | What did the latest push change? |
| Result | `Status` `new` or `existing` on each finding, `Baseline` in `run-summary.json` | A comment block and a `SinceLastReview` record |
| Effect on the gate | `gate.newFindingsOnly` gates on new findings only | None |

A finding can be `new` against the baseline and "still open" since the last review: the pull request introduced it two pushes ago and has not fixed it yet.

## Layout

A collapsed block placed after the header and run link, before the findings table, so it is the first thing a returning reviewer sees:

```text
<details>
<summary><strong>Since last review (abc1234 → def5678): 2 new, 1 fixed, 5 still open</strong></summary>
  Commits since (3) · Files changed since (4) · New (2) · Fixed (1) · Still open (5)
</details>
```

- **Contents.** Commits as short ids in code spans with their subject lines; files changed since as code spans; one small table per finding group with severity, rule, file and finding id.
- **Untrusted text.** Commit subjects and file names come from the pull request. They are cleaned as Review details cleans file names: invisible, format and control characters removed, white space folded, redacted with the `secretScan` and built-in PII patterns, written as one line in a code span, cut to 80 characters for a subject and 200 for a file. A fixed finding's rule and file come from the previous artefact and get the same treatment; the rule must also match the pattern of a rule id.
- **Size budget.** At most 20 commits, 50 files and 25 rows per finding group, each list with a `- … and N more` line. The whole block stays under 6,000 characters. It counts against the existing 60,000-character comment budget, which does not grow: when the comment is still too long, `eip_comment_budget.py` cuts the Findings list first, as today, and then replaces this block with one line that points to the run summary.
- **Fork pull requests.** The review job of a fork pull request has a read-only token and no secrets, so it cannot read earlier runs' artefacts, and the block says "Since last review is not available for fork pull requests". The summary line uses the bold form that the fork publisher keeps, so the note keeps its layout.

## Trust

Earlier artefacts and the comment marker are untrusted input. For a `pull_request` event the caller workflow file comes from the pull request itself, so an earlier commit of the same pull request can have uploaded a forged `findings.json` or `run-summary.json` under the right name.

- **Never the gate.** The previous run is read after the gate is decided and only by the code that builds the block and the record. It never sets a finding's `Status`, never feeds `gate.newFindingsOnly`, never suppresses or dismisses a finding and never changes the risk tier. The full review of the current head decides, and the full findings table is always present.
- **What a forgery can do.** It can invent "fixed" rows, or label a current finding "still open" instead of "new" in the block. It cannot hide a current finding, change the check, or put live markup into the comment, because every value is validated and escaped.
- **Validation.** The artefacts are read as `fetch-baseline.sh` reads the baseline: downloaded to a path outside the checkout, at most 10 MB compressed, exactly one expected member that is not a symbolic link, at most 5 MB uncompressed, and a schema of major version 1. Then: the `HeadSha` in `run-summary.json` equals the run's `head_sha` from the API, the repository and pull request number match, every fingerprint is 32 lowercase hexadecimal characters, and at most 5,000 findings are read. Unknown fields are ignored.
- **Signals.** When a commit since the last review touches `.github/workflows/`, `.github/eip/` or the policy file, the block says that the earlier results may not come from the trusted workflow, as the [caller workflow change notice](../wiki/Adoption-2-Enforce.md#the-caller-workflow-change-notice) does for the current run. When the effective-policy SHA-256 differs between the two runs, the block says the policy changed, so some differences come from the policy rather than the code.
- **Missing or refused.** No earlier run, an expired artefact (the default `artifact-retention-days` is 14), an API error, a missing token or a failed check each give one line in the block with a reason code and a notice in the log. The run continues and the gate is unaffected.

## Cost: AI review of the delta

An optional mode, `ai.incremental.enabled`, sends the AI only the hunks of the files the pull request changes that differ between the last reviewed commit and the head, after the same redaction as the full prompt and under the same governance (`ai.allowedProviders`, `ai.allowedModels`, `ai.maxCostPerRun`; [AI providers](../ai-providers.md#governance)).

- **Saving.** Input tokens scale with the delta, not the pull request. A one-line fix on a large pull request costs a small fraction of a full AI review; the system prompt and reviewer notes are a fixed overhead.
- **Loss of context.** The model does not see the rest of the change, so it misses issues that span an old hunk and a new one. The host validator keeps checking every AI finding against the delta's lines.
- **Earlier AI findings.** They are not carried forward from the previous artefact, because that would copy untrusted text into the comment. The AI section says it covers the delta only and links to the previous run.
- **Fallback.** A rewritten branch, no last reviewed commit, or a delta larger than half of the pull request's diff runs the full AI review instead.
- **Gate.** AI is advisory, so the mode cannot change the gate.

## Settings

```yaml
report:
  sinceLastReview:
    enabled: true       # default true once built
ai:
  incremental:
    enabled: false      # off by default; sends only the delta to the AI
```

Both keys follow the existing layering: read from the base-commit policy by default, `report` replaces the whole base section, and an organisation can lock either key. A value that is not a boolean is an Info `EIP-Config` finding and the default applies. Reading earlier artefacts needs a token with Actions read access; the review job does not request `actions: read`, so the block reuses the optional `baseline-token` secret, and without it the block shows the "not available" line.

## Records

`run-summary.json` would gain a `SinceLastReview` object:

| Field | Meaning |
|-------|---------|
| `Status` | `compared`, `no-new-commits`, `rewritten`, `no-previous-run`, `unavailable` (token, API or expiry), `refused` (validation), `fork` or `disabled` |
| `Reason` | A reason code for every status other than `compared` |
| `PreviousRunId`, `PreviousHeadSha` | The accepted previous run |
| `Source` | `marker` or `search`: how the run was found |
| `CommitsSince`, `FilesSince` | Counts from the compare endpoint |
| `NewFindings`, `FixedFindings`, `StillOpenFindings` | Counts of active deterministic findings |
| `FixedFingerprints` | At most 100, as `Baseline.ResolvedFingerprints` |
| `PolicyChanged`, `CallerWorkflowChanged` | The trust signals above |

The `Ai` audit would gain `Mode` (`full` or `incremental`) and `DeltaBaseSha`. `dashboard-record.json` would gain `sinceLastReview` with `status`, `previousHeadSha`, `commitsSince`, `new`, `fixed` and `stillOpen`, and `ai.mode`. Each addition raises the minor version of the schema and of the matching file in `schemas/`, with tests and an entry in `review-host/VERIFICATION.md`.

## Steps

1. **Comment block from artefacts.** A `fetch-previous-review.sh` script beside `fetch-baseline.sh` finds and validates the previous run and downloads its `<artifact-prefix>-findings` and `<artifact-prefix>-run-summary` artefacts outside the checkout; the host reads them from `EIP_PREVIOUS_REVIEW_DIR`, writes the block into `report.md` and fills the records; the comment step adds the marker. Tests cover each compare status, each refusal and a forged artefact.
2. **AI delta mode.** `ai.incremental.enabled`, the delta prompt, the fallback rules and the `Ai` audit fields.
3. **Evaluation.** Pairs of synthetic commits added to `eval/ai`, scored for recall and cost in delta mode against a full review of the same head ([AI evaluation](../ai-evaluation.md)), before any change to the default of `ai.incremental.enabled`.

## Open questions

| Question | Recommended default |
|----------|---------------------|
| Which source is primary, the marker or the run search? | The Actions API always decides; the marker only names a candidate run to check first |
| Which token reads earlier artefacts? | Reuse `baseline-token`; no new secret, and the block says "not available" without it |
| Should the fork publisher build the block for fork pull requests? | No; it stays a minimal text publisher, and fork pull requests get the one-line note |
| After a force-push or rebase, compare findings anyway, since fingerprint v2 has no line numbers? | Not in the first step: full review only; revisit once the block is in use |
| Which earlier run counts: the last that completed, or the last that posted a comment? | The newest completed run with artefacts, whatever its gate result; cancelled runs are skipped |
| Include AI findings in the new, fixed and still-open groups? | No; their fingerprints churn between calls |
| When does delta mode fall back to a full AI review? | A rewritten branch, no previous run, or a delta over half of the pull request's diff |
| Merge queue runs? | No block; a merge queue run has no earlier review of the same pull request to compare with |
