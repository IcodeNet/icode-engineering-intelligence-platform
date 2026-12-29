# Troubleshooting

[Wiki home](Home.md)

Start with the run log. The Review Host prints which policy files it used, which plugins ran and any configuration warnings; configuration warnings also appear as `EIP-Config` findings in the report. These findings never affect the gate.

## No comment appears

Work through these in order:

1. **Fork pull request.** The comment step is skipped for forks. Read the report in the job summary or the `eip-report` artefact, or add the [fork comment publisher](Fork-pull-requests.md).
2. **Read-only token.** Dependabot pull requests and some organisation defaults give the job a read-only `GITHUB_TOKEN`. Grant `pull-requests: write` in the caller workflow. For Dependabot, either skip the job with `github.actor != 'dependabot[bot]'` in the job `if:` or accept the missing comment.
3. **Missing permission in the caller.** A called workflow gets at most the permissions its caller grants. The caller needs all four: `contents: read`, `pull-requests: write`, `issues: write`, `security-events: write`.
4. **Read-only default token.** The organisation or repository default token is read-only and the caller grants no write permissions. Grant the four permissions in the caller. If the organisation caps the maximum token permission, ask an administrator to allow them.
5. **Draft pull request.** The template skips drafts (`!github.event.pull_request.draft`). Mark the pull request ready for review.

The log line `Sticky comment upsert: head.repo.fork = ...` shows which branch the step took, and the marker the step looks for.

## Two reviews overwrite one comment

Two EIP reviews of one pull request (two jobs that call the workflow, or two caller workflows) find the same sticky comment by its hidden marker, `<!-- REVIEW_HOST_REPORT -->`, so the comment shows whichever review finished last. Set a different `comment-key` on one of them (letters, digits and `-`); its comment then carries `<!-- REVIEW_HOST_REPORT:<key> -->` and the report title `# EIP review (<key>)`, and each review keeps its own, also next to a review of EIP 1.7.0 or earlier. Give it its own `sarif-category` and `risk-label: false` too, so the two do not replace each other's Code Scanning annotations or risk label. A review that changes its key leaves the old comment in place; delete it by hand. See [Two reviews on one pull request](../cross-repo-consumption.md#two-reviews-on-one-pull-request).

## The risk label is missing

The label step needs `issues: write` and a non-fork pull request. A failed label update logs a warning and does not fail the job.

## SARIF upload is skipped or fails

The `Upload SARIF to Code Scanning` step runs only when `eip-ref` is set and the pull request is not from a fork. It continues on error, so a failure never fails the review.

| Symptom | Cause and fix |
|---------|---------------|
| Step skipped | Fork pull request, or the engine is `bootstrap` (it writes no SARIF). |
| `Resource not accessible by integration` | The caller does not grant `security-events: write`, or the token is read-only. |
| Code Scanning is not enabled | Enable Code Scanning for the repository. Private repositories need the GitHub feature that provides it for your plan. |
| Warnings about `actions:read` | Harmless. The upload needs only `security-events: write`, and the step does not wait for processing. |
| No annotations on the diff | Check the **Security** tab for the `eip-review` category (or the caller's `sarif-category`), then check that the changed lines have findings in `results.sarif`. Code Scanning receives findings of Minor and above that name a file; Info findings and pull request level signals stay in the comment and `report.md` (`report.annotations.minSeverity`, see [Code Scanning annotations](Policy-cookbook.md#code-scanning-annotations)). The run property `eip/annotationBudget` in `results.sarif` gives the minimum and the number of findings held back. |

The SARIF file is always available as the `eip-sarif` artefact, so you can inspect it or upload it by another route.

## Setup status

Every run on the Review Host path (`eip-ref` set) writes a collapsed **Setup status** block at the end of the job summary, and `setup-status.json` and `setup-status.md` in the `<artifact-prefix>-setup-status` artefact. The deprecated bootstrap engine (empty `eip-ref`) writes none. The block has one row per setup check. A row is **OK**, **Needs attention** (a feature is configured but not working, or a setting is risky) or **Not used** (an opt-in feature that is off; this is not a fault). When the run creates the first EIP comment on a pull request and at least one row needs attention, the sticky comment carries the same block; later runs on that pull request update the comment without it and keep the block in the job summary. The block reads only workflow inputs, step outcomes and whether a secret is set. It never shows a secret value.

### Setup status: Code Scanning

Shows whether the `Upload SARIF to Code Scanning` step succeeded. It needs attention when the upload failed: Code Scanning is off, a private repository has no GitHub Advanced Security, or the caller does not grant `security-events: write`. The review itself is unaffected and `results.sarif` stays in the `-sarif` artefact. The row is not used for fork pull requests and merge queue runs. See [SARIF upload is skipped or fails](#sarif-upload-is-skipped-or-fails).

### Setup status: Repository policy file

Shows whether the repository policy file (`policy-path`) exists. Without one the base defaults apply and the row needs attention. Fix: run `ReviewHost --init-policy`, commit the file to the default branch and see [Policy not picked up](#policy-not-picked-up).

### Setup status: Policy source and gating mode

Shows where the policy was read from and whether the gate can fail the job. `base` is OK. `head-fallback` needs attention: the base commit has no policy file yet, so the pull request copy applied this once; merge the file to the default branch. `head` with `advisory-only: false` needs attention because a pull request can loosen the policy that gates it; use `policy-source: base`.

### Setup status: Baseline

Shows whether a default-branch baseline is in use. **Not used** means neither `use-baseline` nor `publish-baseline` is set. Needs attention means `use-baseline` is on but no baseline was found (none published, expired or unreadable). Fix: set `publish-baseline: true` on the default branch and pass `baseline-token` when artefacts need a token.

### Setup status: AI review

Shows the `Ai` block of `run-summary.json` and which provider key secrets are set (names only, never values). **Not used** means `ai.enabled` is false. Needs attention means AI review is enabled and failed or was skipped with a reason code; read the reason in [AI review reason codes](#ai-review-reason-codes). A skip without a reason code is shown as not used: it covers a missing key and a run with nothing to review, and `ollama` and a keyless `openai-compatible` endpoint need no key. Fork pull requests and merge queue runs get no AI key, so AI review does not run there by design.

### Setup status: Organisation policy

Shows whether an organisation policy is merged in. **Not used** means `org-policy-repo` is empty. Needs attention means it is set but nothing loaded: check `org-policy-ref` (a full commit SHA), `org-policy-path` and `org-policy-token` for a private repository.

### Setup status: EIP version and binary

Shows how the Review Host was obtained. OK when a prebuilt release binary passed its checksum and build provenance check (`eip-version`), or when it was built from a pinned `eip-ref`. Needs attention when `eip-ref` is a branch name or other moving ref, or when `eip-version` is set but the verification step did not succeed.

## Policy not picked up

- **Check what policy EIP sees.** `ReviewHost --explain-policy` composes the layers as a run does (the EIP base policy, an optional organisation policy, your repository policy), validates the result and prints it. Run it at the repository root, with `--policy <path>` for a policy file elsewhere and `--org-policy <path>` for an organisation policy file outside the checkout, as in a run. Set `EIP_BASE_POLICY_PATH` to `review-host/policy/policy.yml` of an EIP checkout when the host is not started from `review-host/src/ReviewHost`. The output has the effective policy with a comment after each value that names the layer that set it (`base`, `org` or `repo`; `(locked)` marks a key that the organisation policy locks), the keys that no layer sets (the built-in default applies), the locked keys and the repository values they ignored, the notes that a run reports as Info `EIP-Config` findings (unknown keys, wrong types, `governance-invalid` AI keys) and the AI provider and governance settings. It reads files only: it makes no network call, prints no environment value and hides values that look like credentials. It exits 1 when a layer is refused (an unsafe or oversize repository policy, an organisation policy that cannot be read, a locked key set under `lockViolation: block` in a gating run), and 0 otherwise.
- The log says `Policy overlay: base policy only (no repo override found)`: `policy-path` does not point at a file in the checked-out pull request. The path is relative to the repository root; the default is `.github/eip/policy.yml`.
- The log says `repo overrides:` without your section: the key is misspelt. The sections are `gate`, `architecture`, `paths`, `secretScan`, `customRules`, `actionPinning`, `testExpectation`, `changedLineCoverage`, `dependencyReview`, `aiInventory`, `portability`, `prRisk`, `suppressions`, `inlineSuppressions`, `ingest`, `plugins`, `ai`, `persistence`, `crossRepo`, `businessContext`, `prHygiene`, `incidentFeedback`, `review`, `report`, `dashboard` and `templates` (the top-level keys of `review-host/policy/policy.schema.json` except `schemaVersion`, which is not a section; the same list as the [Policy cookbook](Policy-cookbook.md#how-the-overlay-works)).
- A rule stopped working after you added a section: the section replaces the base section as a whole. A `secretScan` section needs `patterns`; `testExpectation`, `crossRepo`, `ai`, `persistence`, `businessContext` and `incidentFeedback` need `enabled: true`. See [Policy cookbook](Policy-cookbook.md#how-the-overlay-works).
- The overlay is off: `EIP_POLICY_OVERLAY=false` makes the host read only your file.
- The policy is not valid YAML: validate it with a YAML parser before you push.
- An Info `EIP-Config` note says `Repository policy: the file in the pull request checkout is not read`: the policy file is part of the pull request checkout (`policy-source: head` or `head-fallback`, or an unrecognised source), so the host reads it only when no part of its path is a symbolic link, it is a regular file and it is at most 256 KB. The note gives the reason. With `advisory-only: true` the run uses the EIP base policy. With `advisory-only: false` the run fails: the host writes the artefacts, prints `EIP gate failed` with the reason and exits 1, because a gating run does not fall back to the base policy. Fix the policy file (a regular file, not a link, under 256 KB) and re-run. A policy read from the base commit (`policy-source: base`) is not checked.

## Some changed files are not read

An Info `EIP-Config` note says `Safe file reads: N changed file(s) were not read`, with a count for each reason: a symbolic link (or a file under one), a file larger than 2 MB, and a file whose name is not valid UTF-8. A run shows this one combined note, however many checks skipped a file, and each file counts once.

- The secret scan reads the unified diff, so the diff path is not affected by file size or links. When no diff is available (a run without base and head commits), the scan falls back to reading the changed files and does not read files over 2 MB or symbolic links, so a secret in one of them is not reported on that path.
- Custom rules in whole-file mode, the inline `eip-ignore` scan, the architecture boundary check and AST metrics skip the same files.
- A named pipe (FIFO), a socket or a device at a changed path is not a regular file. It is skipped without waiting on it and without a count in this note; a check that names such files, such as the changed-line coverage, action pinning and dependency review checks, says so in its own Analysis limits entry. The SARIF ingest names a refused scanner file in an Info `EIP-Config` note for an advisory source, or in the source's `ingest-incomplete` finding for a gating source (see [Ingest scanner results](Ingest-scanner-results.md)).
- A file whose name is not valid UTF-8 (UTF-8 is the usual way of writing text as bytes) is one that git writes in quotes with escapes that do not form text, such as `"src/caf\351.js"`. Its name is kept as git wrote it, so it is not taken for a different file whose name holds the replacement character U+FFFD (the symbol shown for unreadable text). The file is not read whole, because opening it by that name could open a different file; checks of the added lines, the secret scan included, still read them from the diff. The host's own runs read git's output as bytes, so this holds there too: a name that git writes as raw bytes (the host runs git with `core.quotePath` off) is written in git's quoted form before it is read, in the diff and in the changed file list alike, so both give the file the same name. Such a name is also read in the form it reads as text, with one U+FFFD in place of each longest run of bytes that is not valid UTF-8 (the two bytes `E2 82`, the start of a three-byte letter cut short, give one U+FFFD; `FF FE` give two). A glob that selects files, such as custom rule `include`, applies when it matches either reading; a glob that hides files, such as `paths.exclude` or a suppression, applies only when it matches both, so an exclude or a suppression never hides such a file where it would not hide the name read as text. A file whose valid name is itself such quoted text, such as a file literally named `"\377"`, is a different file: it is keyed with a `/` in front (`/"\377"`), a form git never writes, and it is read whole like any other file.
- To have a file read, replace the symbolic link with a regular file, keep the file under 2 MB, or rename the file so that its name is valid UTF-8.

## Why does my report say analysis was limited?

The report, the pull request comment and the job summary have an "Analysis limits" section when a check could not look at everything. The same entries are in the `Limits` array of `run-summary.json` (see [Analysis limits](../artefact-schemas.md#analysis-limits)). The section is absent when nothing was limited. A limit is not an error and never fails the gate by itself: it says that a result is a lower bound, a sample or missing, so read a clean result in that area with care.

Each entry names an area and a kind. What to do about each one:

| Area | Kind | What happened and what to change |
|------|------|----------------------------------|
| `Paths` | `excluded` | `paths.exclude` removed files from the checks (by default lock files, `node_modules`, `dist`, `vendor`, `generated`, snapshots and minified scripts). Intended; change the `paths.exclude` list if a file should be analysed. The secret scan and ingested scanner results still read excluded files. |
| `Diff` | `skip` | Changed files larger than `EIP_MAX_FILE_BYTES` (1 MiB by default) are not read by any check. Keep generated or large files out of the pull request, or raise the variable. Or git could not read the change between the base and head commits, so no check saw the pull request: see [The gate fails because git could not read the change](#the-gate-fails-because-git-could-not-read-the-change). Or the checkout holds no merge base of the base and head commits (a shallow checkout, `fetch-depth` above 0), so the change is read from the base commit to the pull request's merge commit or, when there is none, to the head commit, where base commits made after the branch started may show as the pull request undoing them: use `fetch-depth: 0`. |
| `SafeFileReader` | `skip` | Changed files that are a symbolic link, larger than 2 MB, or have a name that is not valid UTF-8 were not read (see "Some changed files are not read"). |
| `PrRisk.BlastRadius` | `cap`, `timeout`, `skip` | The importer scan stopped at 20,000 source files or 10 seconds, skipped a source file over 512 KB or a directory it could not read, or its pattern timed out on a file. The count of downstream importers is a lower bound. |
| `PrRisk.HotspotChurn` | `cap`, `truncated`, `skip` | The git log reached 20,000 commits, the checkout is shallow (set `fetch-depth` to `0`), or the history could not be read. Churn counts are lower bounds. |
| `PrRisk.<Dimension>` | `skip`, `timeout` | A dimension did not run because the run budget (`prRisk.timeBudgetSeconds`, 25 seconds by default) was used up, or its git call timed out. The risk score counts it as unknown, not as zero. Raise the budget or review a smaller change. |
| `PrRisk.AstMetrics` | `skip` | A changed source file of more than 500,000 characters was not parsed, so its functions are not measured. |
| `PrRisk.FunctionComplexity` | `cap` | More than 5 functions are over their per-function limits; findings are raised for the 5 that are most over. |
| `PrRisk.InterfaceChangeRisk` | `cap` | More than 5 files have public interface changes; findings are raised for the 5 files with the most changes. |
| `SarifIngest` | `cap`, `truncated`, `skip` | A scanner file, a source or the run reached a limit: more than 50 scanner files, 20,000 results in a file or in scope, `maxFindings`, a scanner file over 10 MB, or results with a location outside the repository. A gating source also reports `<name>.ingest-incomplete`. See [Ingest scanner results](Ingest-scanner-results.md). |
| `CustomRules` | `cap`, `timeout`, `truncated` | A custom rule hit a cap (matches per file, lines per file, findings in total), a time budget, or a line over 2,000 characters that was matched only up to that length. |
| `Report.CallView` | `cap`, `skip` | No call view of the changed code is drawn: the change has more than 8 participants or 20 calls, more than 40 changed source files, 5,000 functions or 2,000,000 characters of source, or no call to or from a changed function resolves from what the caller's file declares. The diagram is display-only, so nothing else is affected; review a smaller change, or set `report.sequenceDiagram.enabled: false` to leave the view out. See [Call view of changed code](Policy-cookbook.md#call-view-of-changed-code). |
| `Report.CallerImpact` | `timeout` | A pattern of the callers and operators line ran past its time limit on some lines and was skipped there, so the line, and `SecuritySurface.CallerImpact` in `run-summary.json`, may miss a change or count one too many. The security rating, the merge risk and the gate are not affected. See [Callers and operators](Policy-cookbook.md#callers-and-operators). |
| `Report.RelatedPullRequests` | `skip`, `timeout`, `cap` | No related pull requests are listed when the checkout is shallow (set `fetch-depth` to `0`), git cannot tell whether it is, or the base commit is not a commit id. An entry that names the pull requests that touched the same files or modules means only that list is missing, because the git log could not be read or was not read in time; the pull requests that last changed the edited lines are still listed. A `cap` entry means the log stopped at 5,000 commits, so older pull requests that touched the same files may be missing, or that more than 2,000 edited or removed lines were changed, so only the first 2,000 were traced with `git blame`. A `timeout` or `skip` entry about the edited or removed lines means `git blame` did not finish within its 20 seconds or could not read the history of some of them (the other files are still traced), so the pull requests that last changed them may be missing. The list is display-only, so nothing else is affected; set `report.relatedPullRequests.enabled: false` to leave it out. See [Related pull requests](Policy-cookbook.md#related-pull-requests). |
| `PrHygiene.LinkedIssue` | `skip`, `timeout`, `cap` | The [linked issue state](Policy-cookbook.md#linked-issue-state) check could not read a linked issue, so it raised no finding for it. The entry reads `linked-issue: #123 not checked (<reason code>)`; the codes are in [Why does the linked issue check say not run?](#why-does-the-linked-issue-check-say-not-run). |
| `PrHygiene.Scope` | `skip`, `timeout`, `cap` | The [changes in scope](Policy-cookbook.md#changes-in-scope) check stopped short and says what it left out: out-of-scope files beyond `prHygiene.scope.maxFiles` (reported as a count, not one by one), more than 100 declared area names or 10 unknown names, more than 5,000 changed files or the 5-second limit of the comparison, or linked issues that could not be read (listed here when `prHygiene.linkedIssue` is off; otherwise the `PrHygiene.LinkedIssue` entry names them). The check never fails because of a limit. |
| `PrHygiene.Overrides` | `skip`, `cap` | The [one-pull-request override](Policy-cookbook.md#override-a-check-for-one-pull-request) could not read what it needs, so the affected override is refused and a check in `error` mode keeps blocking. The entry starts with a code: `override-unavailable` (the comments, the reviews or the pull request could not be read, or the override step failed), `override-comments-capped` (the pull request has more comments or reviews than the run reads, 1,000 comments and 500 reviews: with too many comments no override is applied, because a later clear may be unseen, and with too many reviews no approval counts), `override-entries-capped` (more override comments than the run judges: the newest 5 of each person and the newest 50 in all), `override-permission-unavailable` (whether a person has write access could not be read) or `base-unavailable` (the base commit is not in the checkout, or git did not answer within its 30-second time limit, so `CODEOWNERS` was not read: set `fetch-depth` to `0`). Also an entry when a merge queue branch name does not end in `pr-<number>-<commit>`. All override reads share a limit of 30 seconds; when it runs out the entry is `override-unavailable` and no override is applied. |
| `Templates` | `skip` | The [template drift check](Policy-cookbook.md#template-drift) could not read the files that the `templates` policy section manages, because the base commit (the commit of the target branch that the pull request is compared with) is not in the checkout. The entry reads `templates: <n> managed file(s) not compared with the policy (base-unavailable)`, also when git did not answer within its 30-second time limit, and `Templates` in `run-summary.json` says `Unknown`. The reusable workflow fetches the base commit itself; a caller of the composite action needs it in the checkout, for example with `fetch-depth: 0`. |
| `PrHygiene.DescriptionTemplate` | `skip` | The [template-aware description check](Policy-cookbook.md#template-aware-description-check) could not read the repository's own pull request template (`templates.pullRequest.source: repo-file`), because the base commit is not in the checkout, so the description was not checked against the template's sections. The entry reads `description-template: ... (base-unavailable)`, also when git did not answer within its 30-second time limit. Fetch the base commit, for example with `fetch-depth: 0` in the checkout step of a composite action caller; the reusable workflow fetches it itself. |
| `AI` | `truncated` | The diff was cut to `ai.costBudgetPerRun`, the pull request text was cut to its length limit, or the reply stopped at `ai.maxTokens`. The AI review is advisory and did not see the rest. |

Entries from the same area are not repeated: an identical entry is listed once. At most 50 entries are listed, the last one included. When more distinct limits were recorded, the first 49 in the order of the table's areas (sorted by area, kind and detail) are listed and the last entry, in the area `Limits`, says how many were left out.

A dimension that did not run shows twice by design: as a `PrRisk.<Dimension>` limit and as a `PrRisk-DimensionSkipped` finding. A shallow checkout always shows a `PrRisk.HotspotChurn` limit and, when related pull requests are on, a `Report.RelatedPullRequests` limit, because the history is cut; set `fetch-depth: 0` to remove them.

## Performance

The workflow `.github/workflows/eip-perf.yml` (EIP performance) measures the Review Host on a repository that it generates: 20,000 files in TypeScript, C#, Python and Java, with imports between them, a short history, and a pull request that changes 600 of them. It builds the host from source in locked mode, runs it with the environment of the reusable workflow and the base policy, and fails when the host takes longer than the budget. It runs weekly, on demand, and on pull requests that change `review-host/src/**`, `review-host/policy/**` or the files under `.github/scripts/perf/`.

- **The budget.** Two times are compared with it: the wall time of the host process (including .NET start-up) and `Cost.HostDurationMs` of `run-summary.json`. The default is 30 seconds on `ubuntu-latest`. A run of the 20,000-file repository takes about 5 seconds there, so the budget leaves room for a slower runner and fails a change that makes the host several times slower; 30 seconds is also the default `gate.pluginTimeoutSeconds`, the longest a plugin may run. The job also fails when a time limit stopped work (a `timeout` entry in `Limits`) or a plugin did not succeed, because its timing is that of a run that did less than it should. The budget is not a promise for your repository: a self-hosted runner, a slow disk or a larger change takes longer.
- **The blast radius budget comes first.** The blast radius scan has its own 10 second budget (`BlastRadiusAnalyzer`), and the job also fails on any `timeout` entry in `Limits`. A runner that is about twice as slow on that scan fails the job although the 30 second budget is far away, so do not read the 30 seconds as slack on the scan. The job also fails when the BlastRadius summary does not show more than 0 and fewer than 100 importers, because a scan that stopped at the importer cap timed less work than a real one. Re-run the job on a noisy runner.
- **What the job summary shows.** The two times, the changed files and the files analysed, the slowest plugins, the summary of each PR risk dimension and the `Limits` array of the run. A limit that the run records (a scan that reached 20,000 source files or its 10 second budget, for example) is a measurement, not a failure.
- **Run it by hand.** From the Actions tab, run `EIP performance` and set `files`, `changed` and `budget-seconds`. To generate the repository on your machine, run `python3 .github/scripts/perf/make-synthetic-repo.py <empty-dir> --files 20000 --changed 600`. It prints the base and head commits and a tree hash; the same arguments and `--seed` give the same tree. Run the host with `EIP_BASE_SHA` and `EIP_HEAD_SHA` set to those commits and `GITHUB_WORKSPACE` set to the directory, then compare `Cost.HostDurationMs` with your own budget.
- **What it does not measure.** The time before the job starts, the checkout of your repository, the build of the host, AI review and calls to other services. A budget failure with no limit in the run points at a plugin: the summary lists the slowest ones.

See [Why does my report say analysis was limited?](#why-does-my-report-say-analysis-was-limited) for what each limit means.

## The gate does not fail the job

The job fails only when both switches allow it and an active finding reaches the threshold:

- `gate.advisoryOnly` in the policy is `false`.
- `advisory-only` in the caller workflow is `false`.
- The worst active finding is at or above `gate.failThreshold`.
- The finding is not suppressed, not from an AI plugin and not from a plugin marked `advisoryOnly: true`.

`run-summary.json` shows `GatePassed`. See [Adoption 2](Adoption-2-Enforce.md#how-the-gate-works).

## The gate fails unexpectedly

- Open the report and read the worst finding.
- A `PluginFailure` finding (`Major`) means a plugin crashed or exceeded `gate.pluginTimeoutSeconds` (default 30). Check `PluginOutcomes` in `run-summary.json`: `failure` or `timeout`. Raise the timeout for a large repository.
- An `ArchitectureBoundary` finding in `substring` mode is a text match. Check that `toPrefix` is not a common substring, or set `architecture.matchMode: imports` to match import statements only. A finding in `imports` mode names the resolved import in its message.

## The gate fails because git could not read the change

When a base and a head commit are set and git cannot read the change between them, the review sees no changed file and no diff. EIP does not show that as an empty, passing review:

- An Analysis limits entry in the area `Diff` says `git could not read the change between the base and head commits`, with the reason: when git ran and failed, its exit code and the first line of its error output; otherwise that git could not be run (for example, git is not on `PATH`), that git did not finish in time, or that the checkout has no `.git` folder or file.
- An Info `EIP-Config` note says the same.
- In a gating run (`gate.advisoryOnly: false` in the policy, and `EIP_ADVISORY_ONLY` not `true`; the base policy sets `gate.advisoryOnly: true`, so a run is advisory until the policy turns it off), the gate fails: the note ends `so the gate fails`, the job exits with `EIP gate failed: git could not read the change ...`, `run-summary.json` records the gate as failed, and the merge risk is Critical. An advisory run reports the failure and does not fail.

A git call that runs longer than 120 seconds is stopped, with every process it started, and is a failure too (`git did not finish within 120 second(s)`). Its output and error output are read at the same time, so a git that writes much to one of them never waits on the other. The limit is far above what a real diff takes: the whole history of the EIP repository, 11.5 MB of diff, takes git about 0.2 seconds. To set another limit, set `EIP_GIT_TIMEOUT_SECONDS` to a whole number of seconds from 1 to 3600. A value that is set but is not a whole number from 1 to 3600 gives an Info `EIP-Config` note, and 120 seconds applies. The note quotes the value cleaned and cut short: each control or format character (a line break or an invisible character, for example) is shown as `?`, and a value longer than 40 characters is cut, with `...` at the end. When the file list cannot be read, the diff is not asked for, so a git that hangs costs one limit, not two.

Common causes:

- **Git is not installed, or not on `PATH`** (`git could not be run (...)`): there is no exit code, because git never started. Install git in the job, or put it on `PATH`.
- **The base commit is not in the checkout** (`fatal: bad object ...`): a shallow clone. Set `fetch-depth: 0` in the checkout step, or fetch the base commit.
- **A broken `.git` file** (`fatal: not a git repository: ...`): a linked worktree or a submodule whose repository has moved or is not in the job.
- **Git does not trust the checkout** (`fatal: detected dubious ownership in repository at ...`): another user owns the folder, as can happen in a container. Run the job as the owner, or add the folder to git's `safe.directory` list (`git config --global --add safe.directory <path>`).

## EIP ref and version pinning

- **Use one value in two places.** `uses: ...@<ref>` selects the workflow file; `eip-ref: <ref>` selects the Review Host that is built. Set both to the same full commit SHA (recommended; a tag name is accepted, but a moved tag moves the scripts with it).
- **Use a full SHA.** A short SHA does not resolve in `uses:`.
- **Do not use a branch in production.** A branch moves with every EIP commit, so two runs of the same pull request can behave differently.
- **Check what ran.** The step `Log EIP ref and commit` prints `EIP ref (input)` and `EIP commit SHA`.
- **Empty `eip-ref` fails the run.** The `engine` input defaults to `reviewhost`, which needs `eip-ref`. The deprecated bootstrap engine runs only with `engine: bootstrap` and `advisory-only: true` (a gating run is refused). It prints a deprecation warning and runs a smaller Python check from the EIP `master` branch and does not build the Review Host. It covers policy file presence, test expectation, secret scan and architecture only: no risk dimensions, no AI review and no SARIF upload. Set `eip-ref` and leave `engine` at `reviewhost` for the full host.

## Checkout of EIP fails with exit code 128

The EIP repository is private, or in an organisation that the run's token cannot read. Pass a read-only token as `eip-repo-token` under `secrets:`. See [cross-repo-consumption.md](../cross-repo-consumption.md#5-cross-organisation-token).

## Build of the Review Host fails

- The workflow installs the .NET SDK `10.0.x`. A runner without outbound access to the NuGet feed cannot restore packages.
- The EIP checkout is built from the runner temp directory on purpose. Do not move it back into the workspace.

## AI review or persistence does nothing

- For AI review, read [AI review reason codes](#ai-review-reason-codes) first.
- Secrets are not available to fork pull requests. Dependabot pull requests read Dependabot secrets, not Actions secrets.
- The log says `AICodeReview: skipped (no AZURE_AI_ENDPOINT / AZURE_AI_KEY)`: pass `azure-ai-endpoint` and `azure-ai-key` under `secrets:`. The secret for each provider is in [Workflow secrets](../ai-providers.md#workflow-secrets).
- The log says `disabled in policy`: set `ai.enabled: true` in a complete `ai` section.
- HTTP 404 `DeploymentNotFound` (`http-404`): set the `azure-ai-deployment` secret or `ai.deployment` to your deployment name.
- A configuration warning `Persistence enabled in policy but AZURE_STORAGE_CONNECTION_STRING not set`: pass `azure-storage-connection-string`. The upload needs both `persistence.enabled: true` and the connection string; with persistence off the host logs that the connection string is ignored.

## `/eip recheck` does not run the review again

[`/eip recheck`](../eip-commands.md#run-the-review-again-with-eip-recheck) is an opt-in command: it needs the caller workflow from [recheck-command-template.yml](../recheck-command-template.yml) in the repository. EIP replies on the pull request with the reason when it does not start the review. Nothing at all happens in these cases:

- The repository has no `eip-recheck-command.yml` caller, or its `uses:` and `eip-ref` pin a release older than the one that ships the workflow. Needs 1.10.0 or later: 1.9.0 has no eip-recheck-command.yml. Open the Actions tab: a comment that the caller accepts starts a run named "EIP recheck command".
- The commenter has read or triage permission on the repository, or is a bot. Only write, maintain and admin count.
- The comment is not `/eip recheck` alone on one line (for example, it has a second line). Text after the command on the same line gets a reply that says the command takes none.
- The caller grants less than `actions: write` and `pull-requests: write`. GitHub does not start a called workflow whose jobs ask for more than its caller grants, so the run fails at start-up with no reply; fix the caller's `permissions:`.
- Two or more commands arrive while one waits for the same pull request: the waiting command is replaced by the newer one and gets no reply, which is the intended one-at-a-time rule.

| Reply says | Cause | What to do |
|------------|-------|------------|
| No run of the EIP review workflow exists for the current head commit | The review has not started, its caller workflow does not run for this pull request, or the caller's `review-workflow` input names another file than the one that runs the review | Wait for the review, push a commit, or set `review-workflow` to the path of the review caller |
| The review is still running | The newest run for the head commit has not finished; EIP never starts a run that is in progress | Comment again when it has finished |
| The run is more than 30 days old | GitHub does not run a workflow run again after 30 days | Push a commit |
| The pull request comes from a fork | Rechecks are not started for forks | Push a commit to the fork's branch, or ask a maintainer to choose "Re-run all jobs" on the review run |
| GitHub refused to start the review again | The rerun request failed: the run already has 50 reruns (GitHub's cap), it just started another attempt, or it is older than 30 days | Push a commit, or choose "Re-run all jobs" in the Actions tab |

The review took a rerun but the report still shows the old description: the review workflow reads the current title and description from the second attempt on, only in the reusable workflow `eip-pr-review.yml` with `eip-ref` set. The composite action does not, and an `eip-ref` older than the release that ships the step warns "This eip-ref has no eip-current-pr-text.py" in the run's log.

## Why does the linked issue check say not run?

The `Linked issue state` row of the Pre-merge checks table shows `not run` with "The issue could not be read, so the check did not decide." when the [linked issue state](Policy-cookbook.md#linked-issue-state) check (`prHygiene.linkedIssue`) raised no finding but could not read at least one issue that the pull request closes. Analysis limits names each such issue with a reason code, for example `linked-issue: #123 not checked (api-unavailable)`. None of these is a finding, so none fails a merge.

| Reason code | What happened | What to do |
|-------------|---------------|------------|
| `api-unavailable` | GitHub answered with a status of 500 or more or another unexpected status, the network failed, the answer was larger than 2 MB or was not an issue, the run does not name its repository (`GITHUB_REPOSITORY` is not set), or `GITHUB_API_URL` (the API address of the run) is not an `https` address, in which case nothing is sent. | Run the review again later; check [GitHub's status page](https://www.githubstatus.com/) when it repeats. For a local run, set `GITHUB_API_URL` to an `https` address or leave it unset. |
| `rate-limited` | GitHub answered 429 (too many requests), or 403 (forbidden) with a rate-limit header: the token has used up its API requests for now. | Run the review again after the limit resets, usually within the hour. |
| `timeout` | The 10-second limit for reading all the linked issues of the run ran out before this issue was read. | Run the review again; close fewer issues from one pull request. |
| `no-token` | No token reached the Review Host (`EIP_ISSUES_TOKEN` is not set), for example in a local run, or the issues were not read by the host. | In a workflow nothing is needed: the reusable workflow and the composite action pass the run's token on pull request runs. Locally, set `EIP_ISSUES_TOKEN` to a token that can read the issues. |
| `no-access` | The token may not read the issue: GitHub answered 401 (unauthorised) or 403 (forbidden) without a rate-limit header, or 404 (not found) for an issue in another repository without the `issues-token` secret, which is also GitHub's answer for a private repository the token cannot see. | With the composite action, grant `issues: read` to the caller's job. For another private repository, pass `issues-token` with **Issues: read** on it ([Issues token](../cross-repo-consumption.md#9-optional-secrets-ai-and-persistence)). |
| `cap-reached` | The pull request closes more than 5 issues; the check reads the first 5 by their place in the title and description, and lists how many it left out. | Close at most 5 issues from one pull request, or accept that the rest are not checked. |

A 404 for an issue in this repository is not a reason code: GitHub answered that the issue does not exist, so it is the finding `PrHygiene-LinkedIssueNotFound`.

## AI review reason codes

Read `Ai.Status` and `Ai.Reason` in `run-summary.json` (the `eip-run-summary` artefact), the `AICodeReview:` lines of the run log and the Info `EIP-Config` findings in the report. AI review never gates a merge, so none of these fails a run. The reference is [AI providers](../ai-providers.md#failures-and-the-audit-block).

### The run was skipped and made no call

A skipped call sends no request, so no key or diff leaves the runner. Each refusal adds one Info `EIP-Config` finding that names the policy key and never its value.

| `Ai.Reason` | Cause | What to do |
|-------------|-------|------------|
| `provider-not-allowed` | `ai.allowedProviders` is a non-empty list and does not name the provider (the note reads `ai.allowedProviders: the provider is not listed; AI review skipped.`) | Add the provider to the list, or change `ai.provider`. Fallback entries pass the same list |
| `model-not-allowed` | `ai.allowedModels` does not match the model. An entry is an exact name or a name ending in one `*`; for `azure-openai` the model is the deployment name, so `AZURE_AI_DEPLOYMENT` counts | Add the name or a prefix such as `gpt-4o*`, or change the model |
| `host-not-allowed` | `ai.allowedHosts` is not empty and does not list the host that the call would reach, or `openai-compatible` has an empty list. The default hosts `api.openai.com` and `api.anthropic.com`, and the host of `AZURE_AI_ENDPOINT`, are checked too | Put the exact host name in the list (no scheme, port, path or wildcard) |
| `governance-invalid` | A governance key cannot be read: `allowedProviders`, `allowedModels` or `allowedHosts` is not a list, or is a list of only blank entries or with a nested entry; or `maxCostPerRun` is not a number or is negative | Fix the key named in the note. `[]` restricts nothing; use `ai.enabled: false` to allow nothing |
| `cost-rates-missing` | `ai.maxCostPerRun` is set without both `ai.costPerMillionInputTokens` and `ai.costPerMillionOutputTokens`, so a call cannot be priced | Set both rates |
| `cost-cap` | The estimate of the next call would take the run over `ai.maxCostPerRun`. With no call made yet the status is `skipped`; after an earlier call it is `failed` | Raise the cap, lower `ai.maxTokens`, or set `ai.costBudgetPerRun` so that a large diff is cut |
| `diff-redaction-timed-out` | A secret pattern ran past its two-second match timeout, or the run used up its ten-second redaction budget, so the whole diff was replaced by `[REDACTED:timeout]` and no part of it was sent | Simplify the slow pattern in `secretScan.patterns`; see `Ai.Redactions.Timeouts` |

Other skips have an Info note and a console line but no code from this table: an unknown `ai.provider`, an `ai.model` that `anthropic` or `ollama` needs and the policy does not set, an `ai.baseUrl` that the endpoint guard refuses (`ai.baseUrl: not allowed (<reason>)`), and a missing key. The note for a missing key reads `AI code review enabled in policy but <variable> not set; plugin skipped.`, where the variable is `ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, or `AZURE_AI_ENDPOINT or AZURE_AI_KEY` (only `AZURE_AI_KEY` when the policy sets `ai.baseUrl`), and the console line names it as `no <variable>`. `openai-compatible` and `ollama` have no required key. Read the note and fix the named key. See [Endpoint allow-list](../ai-providers.md#endpoint-allow-list).

### The call was made and failed

A failed call returns no findings. `Ai.Status` is `failed`.

| `Ai.Reason` | Cause | What to do |
|-------------|-------|------------|
| `http-<status>`, for example `http-401`, `http-404`, `http-429`, `http-503` | The provider answered an HTTP error status. The client retried a `429`, a `5xx` or a network error up to twice first | `401` or `403`: check the key. `404`: check the model or deployment name and the base URL path (for Azure, the deployment name). `429`: you are rate limited; a fallback can take over. `5xx`: the provider failed. `400`: the request was refused, for example for its length; shorten the diff with `ai.costBudgetPerRun` |
| `http-30x` | The server answered a redirect. Redirects are never followed, so that the key and diff cannot go to another host | Put the final host in `ai.baseUrl` and in `ai.allowedHosts` |
| `timeout` | The AI step did not finish within `ai.timeoutSeconds` | Raise `ai.timeoutSeconds`, and raise it again when you add a fallback: the deadline covers the whole chain |
| `output-truncated` | The reply stopped at the output token limit and was not complete JSON. No repeat call is made | Raise `ai.maxTokens` |
| `reply-not-json` | The reply and the one repeat were not JSON | Try `responseFormat: json-object` (or `none` if the server rejects `response_format`), or a different model |
| `provider-error` | Another error, such as a network failure | Check the runner's access to the endpoint. The log prints only the exception type |

With `ai.fallback`, `Ai.Chain` shows each provider and its outcome. `not-configured` means that the entry's key variable is not set, and `deadline` means that no time was left for it.

### Nothing in the report

- `Ai.Status: disabled`: `ai.enabled` is false in the effective policy, or a repository `ai` section replaced the base section without `enabled: true`.
- The log says `AICodeReview: skipped (no diff available).`: the run had no diff to send.
- Secrets are not available to fork pull requests, and Dependabot pull requests read Dependabot secrets, not Actions secrets.

## Reviewer requests fail

Reviewer requests run only when `request-reviewers: true` and the pull request is not from a fork. The author is never requested, and at most five reviewers are requested. If GitHub rejects the request (HTTP 422), the step logs the status. Check that `routing.json` lists logins or teams that can be requested, and check your `CODEOWNERS` file.

## Where is each artefact?

| Artefact | Workflow artefact (prefix `eip`) | Other places |
|----------|----------------------------------|--------------|
| `findings.json` | `eip-findings` | Blob container, when persistence is on |
| `report.md` | `eip-report` | Sticky comment, job summary |
| `results.sarif` | `eip-sarif` | Code Scanning |
| `routing.json` | `eip-routing` | |
| `run-summary.json` | `eip-run-summary` | Blob container, when persistence is on |
| `setup-status.json`, `setup-status.md` | `eip-setup-status` | Job summary (`setup-status.md`), first sticky comment |

Download one with `gh run download <run-id> -n eip-run-summary`. Workflow artefacts are kept for 14 days.
