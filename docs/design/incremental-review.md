# Incremental review (design note)

> **Status: plan. Not implemented.** Nothing on this page exists in EIP. No workflow input, script, policy key, comment block or artefact field named here is built, and the policy validator reports the keys below as unknown. The page describes how the capability would fit the existing architecture, so that the maintainer can decide on it before any code is written.

When a new commit is pushed to a pull request, the sticky comment shows, next to the full review, what changed since the last commit EIP reviewed: the commits and files since then, the findings that are new, fixed or still open since that review and, optionally, an AI review of the delta alone. The full review of the current head stays the source of truth for the gate. The "since last review" view is display only.

## Where it fits

| Existing part | What incremental review takes from it |
|---------------|---------------------------------------|
| The sticky comment upsert in `eip-pr-review.yml` | The one comment per pull request, found by the `<!-- REVIEW_HOST_REPORT -->` marker and replaced in full on every run |
| `build-pr-comment.sh` and `eip_comment_budget.py` | The comment layout and the 60,000-character budget under the GitHub limit of 65,536 |
| [Review details](../wiki/Policy-cookbook.md#review-details) | The base and head commits of the run, capped file lists and the sanitising of untrusted file names |
| Fingerprint v2 (`FingerprintHelper.PopulateFingerprintsV2`) | A line-independent finding identity: rule, file, normalised message and occurrence |
| The baseline (`fetch-baseline.sh`, `gate.newFindingsOnly`) | Reading an earlier run's artefact outside the checkout with size caps and a same-workflow check, and failing open |
| The `/eip` commands (`eip-baseline-command.py`) | Reads one artefact member with a cap; see the [trust boundary](../baseline-decisions.md#trust-boundary). Its run-matching helper `is_review_run` and its workflow blob check would be reused rather than written again |
| `run-summary.json` and `dashboard-record.json` ([Artefact schemas](../artefact-schemas.md), [Dashboard record](../dashboard-record.md)) | `BaseSha`, `HeadSha`, the effective-policy SHA-256, the run id and per-finding fingerprints |

## Finding the last reviewed commit

The last reviewed commit is the head SHA of the newest earlier review run of this pull request that completed and uploaded its artefacts. A cancelled run (the caller template sets `cancel-in-progress: true`) or a run that uploaded nothing is skipped, and the search goes on to the run before it.

**The comment marker is a hint.** Each run adds a second hidden marker to the sticky comment, `<!-- eip-last-reviewed head=<40-hex> run=<digits> -->`, written from `github.event.pull_request.head.sha` and `github.run_id`. Anyone with write access can edit the comment, so the run it names is only the first candidate, checked exactly as a searched run is. Without a marker, the search lists the runs of the current workflow for the pull request's head branch, newest first, one page of 100.

**The Actions API decides.** A candidate run counts only when the REST API reports a completed `pull_request` run of the same workflow as the current run, from a branch of this repository, created before the current run, on another head SHA, and with this pull request in its `pull_requests` list. The fetch step also compares the caller workflow file's blob on the earlier run's head commit with the default branch's copy: a mismatch adds a warning line to the block and, in AI delta mode, forces a full AI review (see [Trust](#trust)).

**The binding is best effort.** The runs API reports a run's pull requests as they are when read, and never names the merge commit a run used, so nothing binds a run to one pull request. The `PullRequestNumber` in the earlier `run-summary.json` comes from the untrusted artefact and is a consistency check only. Two routes remain for a collaborator who can push a branch with an edited caller workflow, as described for the `/eip` commands under [Who can run a command](../baseline-decisions.md#who-can-run-a-command):

- **Retarget.** A pull request into an edited base runs its review and is then retargeted to the default branch without a new push.
- **Second pull request.** A second pull request from the same head branch into an edited base runs on the same head commit, and the runs API can list that run against this pull request too.

A push ruleset that restricts `.github/workflows/**` closes both routes and is the recommended control, with `CODEOWNERS` on the same path.

**Force-pushes and rebases.** The REST compare endpoint (`GET /repos/<org>/<repo>/compare/<last>...<head>`) needs no local history, so it works with a shallow checkout. Its `status` decides the view:

| `status` | Meaning | View |
|----------|---------|------|
| `ahead` | The last reviewed commit is an ancestor of the head | The full block |
| `identical` | No new commit, for example a re-run or a change of base | "No new commits", and findings are still compared, because a policy or base change can change them |
| `diverged`, `behind` or 404 | The branch was rewritten, or the old commit is gone | Full review only, with one line: the last reviewed commit is not in the branch history |

After a merge of the base branch into the pull request, the file list keeps only files that the pull request changes against its base, and the block notes "includes a merge from the base branch".

## Diffing findings by fingerprint v2

The current run's active findings are compared with the earlier `findings.json` by `fingerprintV2`:

- **New since last review:** in the current run, not in the earlier one.
- **Fixed since last review:** in the earlier run, not active in the current one. When the current run has it suppressed or dismissed, the row says so, because that fact comes from the current, trusted run.
- **Still open:** in both.

AI and `EIP-Config` findings are left out, as `BaselineStore.IsBaselined` leaves them out of the baseline: an AI finding's message varies between calls, so its fingerprint churns.

**How this differs from the baseline.**

| | Baseline | Since last review |
|---|----------|-------------------|
| Compares with | The newest baseline from the default branch | The previous review run of this pull request |
| Question | Did this pull request introduce the finding? | What did the latest push change? |
| Result | `Status` `new` or `existing` on each finding | A comment block and a `SinceLastReview` record |
| Effect on the gate | `gate.newFindingsOnly` gates on new findings only | None |

A finding can be `new` against the baseline and "still open" since the last review: the pull request introduced it two pushes ago and has not fixed it yet.

## Layout

A collapsed block after the header and run link, before the findings table:

```text
<details>
<summary><strong>Since last review (abc1234 → def5678): 2 new, 1 fixed, 5 still open</strong></summary>
  Commits since (3) · Files changed since (4) · New (2) · Fixed (1) · Still open (5)
</details>
```

- **Contents.** Commits as short ids in code spans with their subject lines, files changed since as code spans, and one small table per finding group (severity, rule, file, finding id).
- **Untrusted text.** Commit subjects and file names come from the pull request, and a fixed finding's rule and file come from the earlier artefact. All are cleaned as Review details cleans file names (invisible, format and control characters removed, white space folded, redacted with the `secretScan` and built-in PII patterns, one line in a code span), cut to 80 characters for a subject and 200 for a file. A rule must also match the pattern of a rule id.
- **Size budget.** At most 20 commits, 50 files and 25 rows per group, each list ending in `- … and N more`, and the block stays under 6,000 characters within the existing 60,000-character budget. **The current Findings list has priority:** when the comment is over budget, `eip_comment_budget.py` first replaces the block with its one-line summary, and only then cuts the Findings list as it does today. So a forged artefact full of "fixed" rows can never push a current finding out of the comment.
- **Fork pull requests.** The block is not built for fork pull requests, because the fork controls the earlier runs' artefacts. The comment says "Since last review is not built for fork pull requests", in the bold summary form the fork publisher keeps.

## Trust

Earlier artefacts and the comment marker are untrusted input. A `pull_request` run takes the caller workflow from the pull request, so an earlier commit can have uploaded a forged `findings.json` or `run-summary.json` under the right name.

- **Never the gate.** The earlier run is read only by the code that builds the block and the record. It never sets a finding's `Status`, feeds `gate.newFindingsOnly`, suppresses or dismisses a finding, or changes the risk tier.
- **Deterministic findings.** A forgery can invent "fixed" rows or label a current finding "still open" instead of "new". It cannot hide a current deterministic finding, because the full findings table comes from the current run and has priority in the budget.
- **AI delta mode can hide AI findings.** In delta mode the AI sees only the commits since the last review, and earlier AI findings are not carried forward, by design. A run from an edited caller workflow can cover commit A without an AI review, so only A→B is reviewed and A's changes never get one. AI is advisory, so the gate is unaffected, but the AI section is incomplete. So delta mode runs only when the caller workflow file on the earlier run's head commit has the same blob as on the default branch, and the earlier run's AI audit reports a completed review; otherwise the full AI review runs.
- **Validation.** Artefacts are read as `fetch-baseline.sh` reads the baseline: outside the checkout, at most 10 MB compressed, exactly one expected member that is not a symbolic link, at most 5 MB uncompressed, schema major version 1. The `HeadSha` must equal the run's `head_sha` from the API, the repository must match, every fingerprint must be 32 lowercase hexadecimal characters, and at most 5,000 findings are read.
- **Signals.** When a commit since the last review touches `.github/workflows/`, `.github/eip/` or the policy file, the block says the earlier results may not come from the trusted workflow, as the [caller workflow change notice](../wiki/Adoption-2-Enforce.md#the-caller-workflow-change-notice) does for the current run. When the effective-policy SHA-256 differs, it says the policy changed.
- **Missing or refused.** No earlier run, an expired artefact (`artifact-retention-days` defaults to 14), an API error or a failed check gives one line with a reason code and a log notice. The run continues and the gate is unaffected.

## Cost: AI review of the delta

`ai.incremental.enabled` sends the AI only the hunks that differ between the last reviewed commit and the head, in files the pull request changes, after the same redaction and under the same governance (`ai.allowedProviders`, `ai.allowedModels`, `ai.maxCostPerRun`; [AI providers](../ai-providers.md#governance)).

- **Saving.** Input tokens scale with the delta, not the pull request; the system prompt and reviewer notes are a fixed overhead.
- **Loss of context.** The model does not see the rest of the change, so it misses issues that span an old hunk and a new one, and the AI section covers the delta only, linking to the earlier run.
- **Fallback.** The full AI review runs when the branch was rewritten, no earlier run counts, the trust condition above fails, or the delta is over half of the pull request's diff.

## Settings

```yaml
report:
  sinceLastReview:
    enabled: true       # default true once built
ai:
  incremental:
    enabled: false      # off by default; sends only the delta to the AI
```

Both keys follow the existing layering: read from the base-commit policy by default, `report` replaces the whole base section, and an organisation can lock either key. A non-boolean value is an Info `EIP-Config` finding and the default applies. Reading earlier runs uses the optional `baseline-token` secret when set and otherwise the run's own token, as `use-baseline` does; the run token reads artefacts of a public repository, and in a private repository without the secret the block shows a reason line. The token is passed only to the fetch step.

## Records

`run-summary.json` would gain `SinceLastReview`:

| Field | Meaning |
|-------|---------|
| `Status`, `Reason` | `compared`, `no-new-commits`, `rewritten`, `no-previous-run`, `unavailable`, `refused`, `fork` or `disabled`, with a reason code for every status but `compared` |
| `PreviousRunId`, `PreviousHeadSha`, `Source` | The accepted run, and `marker` or `search` |
| `CommitsSince`, `FilesSince` | Counts from the compare endpoint |
| `NewFindings`, `FixedFindings`, `StillOpenFindings` | Counts of active deterministic findings |
| `FixedFingerprints` | At most 100, as `Baseline.ResolvedFingerprints` |
| `PolicyChanged`, `WorkflowChanged` | The trust signals above |

The `Ai` audit would gain `Mode` (`full` or `incremental`) and `DeltaBaseSha`. `dashboard-record.json` would gain `sinceLastReview` (`status`, `previousHeadSha`, `commitsSince`, `new`, `fixed`, `stillOpen`) and `ai.mode`. Each addition raises the minor version of the schema and of its file in `schemas/`, with tests and an entry in `review-host/VERIFICATION.md`.

## Steps

1. **Comment block from artefacts.** A `fetch-previous-review.sh` beside `fetch-baseline.sh`, reusing the run-matching and blob checks of the `/eip` commands, downloads the earlier `<artifact-prefix>-findings` and `<artifact-prefix>-run-summary` outside the checkout; the host reads them from `EIP_PREVIOUS_REVIEW_DIR`, writes the block into `report.md` and fills the records; the comment step adds the marker and applies the budget order above. Tests cover each compare status, each refusal and a forged artefact.
2. **AI delta mode.** `ai.incremental.enabled`, the delta prompt, the trust condition, the fallback rules and the `Ai` audit fields.
3. **Evaluation.** Pairs of synthetic commits in `eval/ai`, scored for recall and cost in delta mode against a full review of the same head ([AI evaluation](../ai-evaluation.md)), before any change to the default.

## Open questions

| Question | Recommended default |
|----------|---------------------|
| Which source is primary, the marker or the run search? | The Actions API always decides; the marker only names the first candidate |
| Should the block itself require the caller workflow blob to match the default branch, as delta mode does? | No; a mismatch adds a warning line, because the block cannot hide a current finding |
| Should the fork publisher build the block for fork pull requests? | No; fork pull requests get the one-line note |
| After a force-push or rebase, compare findings anyway, since fingerprint v2 has no line numbers? | Not in the first step: full review only |
| Which earlier run counts? | The newest completed run with artefacts, whatever its gate result; cancelled runs are skipped |
| Include AI findings in the groups? | No; their fingerprints churn between calls |
| Merge queue runs? | No block; there is no earlier review of the same pull request |
