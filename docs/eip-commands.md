# EIP commands

EIP reads three commands from pull request comments. All three go through one opt-in reusable workflow, `.github/workflows/eip-baseline-command.yml`, which an `issue_comment` caller starts; the caller template and the repository settings are in [Baseline decisions](baseline-decisions.md#caller-template).

| Command | Who | What happens |
|---------|-----|--------------|
| `/eip explain <finding-id>` | Anyone with read access or more | One reply that explains the finding, built from the rule catalogue in EIP and the finding's fields; no AI |
| `/eip dismiss <finding-id> <reason>` | Write, maintain or admin | A pull request that records the dismissal in the decisions file ([Baseline decisions](baseline-decisions.md)) |
| `/eip accept <finding-id>` | Write, maintain or admin | A pull request that records the acceptance in the decisions file |

A fourth command, `/eip fix [<finding-id> ...]`, asks an AI model to propose fixes that EIP posts as suggestions in one review. It runs through its own opt-in workflow, `.github/workflows/eip-fix-command.yml`, so that the three commands above never need AI secrets, and it stays off until the policy sets `ai.autofix.enabled: true`; see [AI fix command](fix-command.md).

A fifth command, `/eip recheck`, runs the review again for the pull request's current head commit, so an edited description or linked issue is reviewed without a new commit. It also runs through its own opt-in workflow, `.github/workflows/eip-recheck-command.yml`, because starting a run again needs the `actions: write` permission, which none of the other command workflows have; see [Run the review again with `/eip recheck`](#run-the-review-again-with-eip-recheck).

A sixth pair of commands, `/eip override <check>@<commit> <reason>` and `/eip override-clear <check>`, lets a person with authority treat one pre-merge check as passed for one pull request, on one commit. They go through the same workflow as the three commands above, with no new permission; see [Override a check for one pull request](#override-a-check-for-one-pull-request).

The finding id is the finding's v2 fingerprint, 32 lower-case hexadecimal characters: the `Id` column of the findings table in the sticky pull request comment, `Finding id:` in `report.md` and `fingerprintV2` in `findings.json`. A comment holds one command, alone on one line. One more form is read, only to be refused: `/eip dismiss <id> <reason>` where the id is the name of the out-of-scope finding (`PrHygiene-OutOfScope`) instead of a fingerprint; see [Findings that cannot be dismissed](#findings-that-cannot-be-dismissed). A dismissal covers the finding's rule and normalised message in its file, not one line; see [What one dismissal covers](baseline-decisions.md#what-one-dismissal-covers).

## Findings that cannot be dismissed

`/eip dismiss` refuses a secret finding, a Blocker, a pull-request-level finding (one with no file) and an out-of-scope finding (`PrHygiene-OutOfScope`, from the [changes in scope check](wiki/Policy-cookbook.md#changes-in-scope)), and replies with the reason and a link to [Baseline decisions](baseline-decisions.md). The reply to an out-of-scope finding says: add the file's area to the pull request's Scope section, move the change to another pull request, or use a policy suppression with an expiry.

The refusal holds for every way of naming the finding:

- **By fingerprint.** `/eip dismiss <fingerprint> <reason>` is refused when the finding with that fingerprint has the id `PrHygiene-OutOfScope` or the rule `PrHygiene-Scope`.
- **By id.** `/eip dismiss PrHygiene-OutOfScope <reason>` is refused too. The id is compared after the letter case, spaces, punctuation and invisible characters (zero-width and bidirectional characters, soft hyphens, the byte order mark) are removed and full-width letters are folded to plain ones, so `prhygiene-outofscope`, `PrHygiene_OutOfScope`, `PrHygiene-OutOfScope` with a zero-width space inside, and the rule name `PrHygiene-Scope` all get the same reply. Spaces or tabs between the parts of the command do not matter. The refusal needs the same write permission as a dismissal, and comes before the check for a reason, so a command without a reason gets the same reply.

`/eip accept` and `/eip explain` are not affected. The reply of `/eip explain` for a finding that cannot be dismissed says so, instead of suggesting a dismissal.

## Explain a finding

```text
/eip explain 0123456789abcdef0123456789abcdef
```

The workflow looks the id up in the `findings.json` artefact of a run on the pull request's current head commit and replies once with a fixed template:

- **Rule and title.** The finding's rule, or its more specific finding id, and a short title, for example `PrRisk-FunctionComplexity`: Function over its per-function limits.
- **Severity, status, location and gate.** The severity (`Info`, `Minor`, `Major` or `Blocker`), whether the finding is `new` or `existing` against the baseline, the file and line, and whether it is suppressed, advisory only or able to gate.
- **What the rule checks.** One curated paragraph from the rule catalogue.
- **Why it fired.** The finding's message, reduced by the same sanitiser as a dismissal reason.
- **How to fix it.** One curated sentence and a link to the rule's page in these docs.
- **How to suppress it.** The policy suppression that names the rule, and how a maintainer records a dismissal.

An example reply, for a synthetic finding on `acme-co/acme-orders-web`:

```markdown
**EIP explain** for finding `0123456789abcdef0123456789abcdef`

| | |
|---|---|
| Rule | `PrRisk-FunctionComplexity`: Function over its per-function limits |
| Severity | Minor |
| Status | new |
| Location | `src/orders/route.ts` line 12 |
| Gate | can gate, at or above `gate.failThreshold` |

**What the rule checks.** Reads the changed functions in C#, TypeScript, JavaScript, Python and Java and reports a function whose cyclomatic, cognitive, conditional or branching count is over its own limit (default 15 each), or that is nested six levels deep or more. The message lists each metric with its value and limit.

**Why it fired.** The finding says: Function Route is over its per-function limits: cyclomatic complexity 21 (limit 15); cognitive complexity 20 (limit 15).

**How to fix it.** Extract smaller functions, return early and flatten nested branches until each metric is within its limit. See [the rule documentation](…/docs/wiki/Policy-cookbook.md#risk-thresholds-and-critical-paths).

**How to suppress it.** Add a policy suppression with `rule: PrRisk`, a reason and an expiry ([Suppressions with expiry](…)); for a finding with a line, an inline `eip-ignore:PrRisk` marker on or above the line also works where the policy allows inline markers. To record that it is a false positive or an accepted risk, a maintainer can comment `/eip dismiss 0123456789abcdef0123456789abcdef <reason>` ([Baseline decisions](…)).

<sub>Built deterministically from the EIP rule catalogue and the findings artefact of commit `1111111111111111111111111111111111111111`; no AI is involved. See [EIP commands](…).</sub>
```

The links in a real reply are full links to the pages of this repository; `…` shortens them here.

The Gate row says how the finding counts towards the gate: `suppressed: it does not gate`, `advisory only: it never gates`, `can gate, at or above gate.failThreshold` (the lowest severity that fails the run), or, for a finding of a [PR hygiene rule in `error` mode](wiki/Policy-cookbook.md#modes) (`blocksAtAnySeverity: true` in `findings.json`), `blocks at any severity: a PR hygiene rule in error mode`.

### The rule catalogue

The curated texts live in `.github/scripts/eip-rule-explanations.json`, next to the script, so the reply comes from the EIP version that `eip-ref` pins. Each entry holds a title, what the rule checks, how to fix it, a docs path in this repository and the rule a policy suppression names.

- **Lookup.** The finding id is looked up first (for example `PrRisk-CyclomaticComplexity`, whose rule is `PrRisk`), then the rule (for example `SecretScan`, whose finding ids carry the pattern name).
- **Families.** A rule whose name comes from your policy (`Custom-<id>`), from an ingested scanner (finding ids `SarifIngest-…`) or from the AI reviewer (finding ids `AICodeReview-…`) gets the text of its family. The reply describes the family and does not repeat the rule name.
- **Fallback.** Any other rule gets a generic line that says EIP has no curated text for it yet; the finding's message still shows.
- **Coverage.** A test reads the Review Host's production code and fails when a rule or finding id it emits has no catalogue entry and no family.

### Explain: who and when

- Anyone whose `permission` on the repository, read from the REST collaborators permission endpoint, is `read`, `write` or `admin` (triage reports `read`, maintain reports `write`). A commenter for whom the endpoint reports `none` or no answer gets no reply.
- On a public repository the endpoint reports `read` for any GitHub user who is not a collaborator, so anyone on GitHub can run `/eip explain` on a pull request from a branch of the repository. The reply holds only what the public repository already shows: the finding from its findings artefact and texts from these docs.
- Bots and apps get no reply.
- The pull request must be open and come from a branch of this repository. On a fork pull request the findings artefact comes from a run whose files the fork controls, so it is refused with a reply that says so, as for a dismissal.
- The findings come only from a completed `pull_request` run of the review workflow (the `review-workflow` input) on the head commit, only for this pull request into the default branch, and only when that workflow file on the head commit and on the run's base commit is the same file as on the default branch, as for a dismissal; an artefact that another workflow uploads is never read.
- An id that is not in the findings of the head commit, text after the id, a closed pull request, a pull request into another branch, no matching review run, a changed review workflow or a missing artefact gets a short reply that says why.

## Trust boundary of explain

`/eip explain` runs with the same model as the decision commands (see [Baseline decisions](baseline-decisions.md#trust-boundary)):

- **No pull request code.** Nothing of the pull request is checked out or run; the only checkout is the EIP scripts at the pinned `eip-ref`.
- **Inputs.** The comment reaches the script through an environment variable and must match `/eip explain <32 hex>` exactly.
- **Allow-lists and the sanitiser.** From the finding, the reading job passes on only a catalogue key (an exact catalogue entry, a family name or `fallback`), a severity from the four levels, a status of `new` or `existing`, a path of letters, digits, `.`, `_`, `-` and `/`, a line number, two flags and the message through the sanitiser (no `_`, `@`, `&`, backticks, `<`, `>`, `|`, `#`, `[`, `]`, `$`, `::`, links or `GH-` issue references). The reply job checks every value again before it renders the template, and a value that fails a check is left out.
- **Links.** Every link in the reply is the EIP repository's address followed by a `docs/` path from the catalogue, which the script and a test check.
- **Least privilege.** The reading job has `actions: read`, `contents: read` and `pull-requests: read`; the explain reply job has `pull-requests: write` only and never `contents: write`.
- **Pinned actions.** Every action is pinned to a full commit SHA.
- **One reply per comment.** The caller's concurrency group is keyed on the comment id, and each accepted command gets exactly one reply. The reusable workflow sets no concurrency group of its own, so no pending reply is cancelled: one reply per comment.

## Run the review again with `/eip recheck`

```text
/eip recheck
```

A **fork** is a copy of the repository owned by someone else; a pull request from one is a fork pull request. An **attempt** is one go at a workflow run: the first run is attempt 1 and each rerun is the next attempt, with the same run id.

`/eip recheck` asks GitHub to run the EIP review of the pull request's **current head commit** again (the same as choosing "Re-run all jobs" on the review run in the Actions tab). A person who edits the pull request description or a linked issue does not need to push a commit. The reusable review workflow reads the pull request's current title and description on a rerun, so the edit counts; the report and the pull request's EIP comment update when the run finishes. EIP replies once on the pull request, either that the review is running again (with a link to the run) or why it was not started.

### Turn it on

The command is off until a repository adds its own caller workflow. It is a separate workflow from the one that answers `/eip dismiss`, `/eip accept` and `/eip explain` so that adding it never changes what the existing callers need.

1. Copy the template below to `.github/workflows/eip-recheck-command.yml` in the repository, replace the placeholder commit SHA in `uses:` and `eip-ref` with the full commit SHA of an EIP release tag, and put the tag in the comment. Needs the first release after 1.9.0 (or any release after it): 1.9.0 has no eip-recheck-command.yml. The file is also in the repository as [recheck-command-template.yml](recheck-command-template.yml).
2. Keep `review-workflow` at the path of the caller workflow that runs the EIP review in this repository (`.github/workflows/eip-review.yml` in [the workflow template](workflow-template.yml)). Only a run of that workflow is ever started again.
3. Use the reusable review workflow, `eip-pr-review.yml`, in that caller, at a release that includes the rerun step. Needs the first release after 1.9.0 (or any release after it): 1.9.0 does not have the rerun step. The [composite action](cross-repo-consumption.md#13-use-as-a-step) keeps the title and description of the first run when it is run again, so a recheck there reviews the same text again; push a commit, or use the reusable workflow, to see an edit.
4. Nothing else is needed: no secret, no setting, no policy key. The permissions the template grants are explained below.

```yaml
name: EIP Recheck Command

# Copy to .github/workflows/eip-recheck-command.yml in your repository. Replace the placeholder commit SHA in uses: and eip-ref
# with the full commit SHA of an EIP release tag, and put the tag in the comment. Needs the first release after 1.9.0 (or any release after it): 1.9.0 has no eip-recheck-command.yml.
# See docs/eip-commands.md. This caller is separate from the baseline command caller: it is the only place that grants actions: write.
on:
  issue_comment:
    types: [created]

# The most the called workflow's jobs may use. Its reading job narrows this to actions: read and pull-requests: read, its reply job
# to pull-requests: write, and only the job that starts the rerun gets actions: write. No job gets any contents scope.
permissions:
  actions: write
  pull-requests: write

# One group per comment, so two comments do not cancel each other; the called workflow adds one group per pull request.
concurrency:
  group: eip-recheck-command-caller-${{ github.event.comment.id }}

jobs:
  recheck-command:
    name: EIP recheck command
    if: ${{ github.event.issue.pull_request && startsWith(github.event.comment.body, '/eip recheck') }}
    # The v1.9.0 in the comment below is the placeholder pin. Use a release that ships this workflow: needs the first release after 1.9.0 (or any release after it): 1.9.0 has no eip-recheck-command.yml.
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-recheck-command.yml@0123456789abcdef0123456789abcdef01234567 # v1.9.0
    with:
      eip-ref: 0123456789abcdef0123456789abcdef01234567
      # The caller workflow that runs the EIP review (docs/workflow-template.yml). Only a run of this workflow on the pull
      # request's current head commit is started again.
      review-workflow: .github/workflows/eip-review.yml
    # Only when EIP is private or in another organisation that this repository's token cannot read:
    # secrets:
    #   eip-repo-token: ${{ secrets.EIP_REPO_READ_TOKEN }}
```

### Who and when

- **Who.** A person whose `permission` on the repository, read from the REST collaborators permission endpoint, is `write`, `maintain` (reported as `write`) or `admin`. A commenter with less, and a bot or app, gets no reply.
- **The comment.** `/eip recheck` alone on one line. Text after it gets a reply that says the command takes none.
- **The pull request.** It must be open and come from a branch of this repository. A fork pull request is refused with a reply: the fork controls the files of its own runs and they run with a read-only token. Push a new commit to the fork's branch, or ask a maintainer to choose "Re-run all jobs" on the review run in the Actions tab.
- **Which run.** The newest run of the `review-workflow` file for this pull request's current head commit. It must be a `pull_request` run that GitHub lists for this pull request, with a branch of this repository as its head, as for the other commands. The comment never names a run, a workflow or a commit.
- **A run in progress is not started again.** The reply says so; comment again when the run has finished.
- **Limits on reruns.** GitHub does not run a workflow run again after 30 days, and allows at most 50 reruns of one run (its cap on attempts). The reply then says to push a commit.
- **One at a time.** The called workflow takes one concurrency group per pull request (a rule that lets one job of the group run at a time), so a burst of comments starts one rerun: a command that waits is replaced by a newer one and gets no reply, and a command that arrives after the rerun started finds the run in progress.

### Permissions

| Job | Permissions | Why |
|-----|-------------|-----|
| Top level of the called workflow | none | Every job asks for what it needs |
| `check` (reads) | `actions: read`, `pull-requests: read` | List the runs of the head commit and read the pull request |
| `rerun` (starts the run again) | `actions: write`, `pull-requests: write` | `actions: write` lets the job ask GitHub to run a workflow run again, the only thing EIP uses it for; `pull-requests: write` posts the reply |
| `reply-rejected` | `pull-requests: write` | Posts the reply when the command is refused |

The caller template grants the most of these (`actions: write` and `pull-requests: write`) and no contents scope, because GitHub fails a called workflow whose jobs ask for more than its caller grants. `actions: write` is the sensitive scope here: the token that has it can also cancel runs and delete artefacts. The workflow limits what it does with it as follows.

- **No pull request code runs.** Nothing of the pull request is checked out; the only checkout is the EIP scripts at the pinned `eip-ref`.
- **Nothing from the comment reaches a command line or the API.** The comment is matched against `/eip recheck` and its text is not used; every other value comes from the event or the REST API, reaches the script through `env:` only, and is checked against a strict pattern again in the `rerun` job.
- **The run is chosen twice, by the API.** The `check` job lists the runs of the head commit and picks the newest review run. The `rerun` job reads the pull request and the list again and starts the run only if the head commit and the run are the same; a new push or a newer run stops it with a reply.
- **Only the run's own rerun endpoint is called**, `POST /repos/<repo>/actions/runs/<run id>/rerun`, with a run id from that list.
- **Pinned actions.** Every action is pinned to a full commit SHA.

### Replies

| Reply says | What happened | What to do |
|------------|---------------|------------|
| The review is running again | EIP asked GitHub to run the review again for the commit it names | Wait for the run; the EIP comment updates when it ends |
| `/eip recheck` takes no text after it | The comment had more than the command | Comment `/eip recheck` alone |
| The pull request is not open | It is closed or merged | Reopen it, or nothing to do |
| The pull request comes from a fork | Rechecks are not started for a fork | Push a commit to the fork's branch, or a maintainer chooses "Re-run all jobs" in the Actions tab |
| No run of the EIP review workflow exists for the current head commit | The review has not started, or its caller does not run for this pull request, or `review-workflow` names another file | Wait, push a commit, or set `review-workflow` to the right path |
| The review is still running | The newest run is not finished | Comment again when it has finished |
| The run is more than 30 days old | GitHub does not run it again | Push a commit |
| The pull request or its review runs changed | A push or a newer run arrived while the command was checked | Comment `/eip recheck` again |
| GitHub refused to start the review again | The rerun request failed, for example the run just started another attempt, or the run already has 50 reruns (GitHub's cap) | Push a commit, or choose "Re-run all jobs" in the Actions tab |

Each reply also links back to this section. The [troubleshooting page](wiki/Troubleshooting.md#eip-recheck-does-not-run-the-review-again) lists the same cases with their causes.

### Related ways to run the review again

- An edit of the title or description starts a new run when the caller lists `edited` in its `pull_request` types ([workflow template](workflow-template.yml)); `/eip recheck` is for a caller that does not, and for a change in a linked issue, which starts no run.
- "Re-run all jobs" on the review run in the Actions tab does the same as the command, for a person who has the permission to use it.

## Override a check for one pull request

```text
/eip override scope@1a2b3c4d5e6f The change to docs/ was agreed in the design review
/eip override-clear scope
```

`/eip override <check>@<commit> <reason>` tells EIP to treat one [pre-merge check](wiki/Policy-cookbook.md#pre-merge-checks) as passed for **this pull request, on that commit only**. It is for the rare case where the rule is right in general and wrong here. The policy decides whether it can be used at all: `prHygiene.overrides.enabled` is false until the repository turns it on, and only the checks it lists can be overridden ([Override a check for one pull request](wiki/Policy-cookbook.md#override-a-check-for-one-pull-request) shows the keys).

- **The check** is one of `title`, `description`, `linked-work-item`, `linked-issue` or `scope`. Capital letters, underscores and invisible characters in the name are ignored, so `Scope` and `linked_work_item` work, but nothing else does: a secret finding, a finding of `Blocker` severity and a finding of the organisation lock (`EIP-Policy-Lock`) are not checks and can never be overridden.
- **The commit** is the head commit you looked at: the first 12 to 40 characters of its SHA (the commit's identifier), written after the check with an `@`. It must be the head of the pull request when you comment, or EIP refuses it (`not-head`). A short commit of fewer than 12 characters is refused, because a short one could be matched by trying commits until one fits. A new push ends the override: look at the new changes and comment again with the new commit.
- **The reason** is required, 10 to 300 characters of plain words. It stays in your comment: EIP does not copy it into the report, the table or the records. Characters that could make a link, a mention or a command are replaced by spaces if EIP ever repeats it.
- **Who.** The command workflow accepts a person with write, maintain or admin permission who did not open the pull request, on a pull request from a branch of this repository, and replies once. The review run then checks the person again against the policy, because only the review run reads it (the commit is read from the pull request on a merge queue run too): the person must also have an approving review of this commit, or be a code owner of a changed file, or be listed in `prHygiene.overrides.allowedUsers`. A bot is ignored, a person with less permission gets no reply (as for `/eip dismiss`), and the author is refused.
- **Take it back.** `/eip override-clear <check>` from anyone with write access who did not open the pull request ends the override of that check on every commit. It needs no approval, so a withdrawn approval cannot bring a cleared override back.

The command **starts no review run**. A review run is what decides, and a push would end the override anyway. The override takes effect in the next review run of the same commit, started in one of three ways:

1. **Edit the title or the description** of the pull request, when the caller's `pull_request` types include `edited` ([workflow template](workflow-template.yml)).
2. **Comment `/eip recheck`**, when the repository has added the opt-in recheck workflow ([above](#run-the-review-again-with-eip-recheck)).
3. **Choose "Re-run all jobs"** on the review run in the Actions tab.

When the command is accepted, EIP replies with the short commit, for example "EIP recorded the override of the `scope` check for commit `1a2b3c4d5e6f`", and a hidden line that holds the check, the comment number and the full commit. The review run looks for that line: an override without the reply of the command workflow (the `github-actions[bot]` account, never edited, newer than the command) is refused with `no-confirmation`. A refused command gets a reply that says why:

| Reply says | What happened | What to do |
|------------|---------------|------------|
| the author of a pull request cannot override its checks | The commenter opened the pull request | Ask a reviewer |
| that commit is not the pull request's current head commit | A push happened, or the commit is wrong | Look at the new changes, then comment again with the new head commit |
| write the command as `/eip override <check>@<commit> <reason>` | The commit is missing, shorter than 12 characters or not hexadecimal | Copy the first 12 characters of the head commit |
| the check must be one of `title`, `description`, `linked-work-item`, `linked-issue` or `scope` | The name is not one of the five | Use one of the five names |
| `/eip override` needs a reason of 10 to 300 characters | No reason, or one that is too short, too long or unreadable | Write the reason in plain words |
| overrides never apply to a pull request from a fork | The pull request comes from a fork | Fix the check, or ask a maintainer |
| the pull request is not open | It is closed or merged | Nothing to do |

The run's result is in `run-summary.json` as [`Overrides`](artefact-schemas.md#overrides), with a reason code for every refusal, and the Pre-merge checks table shows `pass (overridden)`.

**What the workflow can and cannot do.** The `check` job only reads (the same read permissions as before). The reply job has `pull-requests: write` only. Nothing of the pull request is checked out or run, and nothing from the comment reaches a command line: the check name is one of five fixed ids, the numbers and the commit are matched to their forms again in the reply job, and the reason is not repeated. Any other workflow of the repository that posts user text with the run's own token also posts as `github-actions[bot]`; see the [residual risk](wiki/Policy-cookbook.md#override-a-check-for-one-pull-request).

## Verification

`test_eip_explain_command.py` covers the parser, the read permission gate, the lookup, fork refusal, the reduction of a finding to safe values, the reply template with hostile evidence, the rejected replies and rule coverage. `test_eip_override_command.py` covers the override and clear commands (the parser, the check name folding, the commit rule, every refusal, the confirmation and its hidden line, and that the check job writes nothing). `test_baseline_command_workflow.py` covers the explain job's permissions and inputs. `test_eip_recheck_command.py` covers the recheck command (a refused commenter, a fork, the wrong commit, no run, a run in progress, a run older than 30 days, success and the second read before the rerun), `test_recheck_command_workflow.py` the workflow's permissions and the caller template (which must equal the one on this page), and `test_eip_current_pr_text.py` the rerun step of the review workflow. The command has not run live yet; see [Verification status](verification-status.md).
