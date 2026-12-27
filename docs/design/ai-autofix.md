# AI autofix (design note)

> **Status: plan, partly delivered.** Apart from the offline evaluation cases, the host entry of step 3a (`ReviewHost --fix`, which writes `fix-proposals.json` and `fix-summary.json`), the suggestion renderer of step 3b (`render-fix-suggestions.py`, which writes a review payload file), the command workflow of step 3c (`eip-fix-command.yml`, which posts the suggestions; see [AI fix command](../fix-command.md)), the policy keys of step 3d (`ai.autofix.enabled`, `maxFiles`, `maxChangedLines`, `lineWindow` and `ciFiles`, which the Review Host enforces in `--fix` mode) and the live self-test of step 3e (`eip-fix-self-test.yml`, started by hand; see [Live self-test](../fix-command.md#live-self-test)), nothing on this page exists in EIP. No `apply` job and no `ai.autofix.output` key is built, and the policy validator reports `output` as unknown. The page describes how the capability would fit the existing architecture, so that the maintainer can decide on each remaining step before its code is written.

**Offline evaluation cases exist.** The fix proposal contract (the `fix-v1` prompt builder and the strict reply parser and diff validator in `review-host/src/ReviewHost.Plugins.AI/Autofix/`) and its cases under `eval/ai/fix/` run offline in CI from recorded replies. `ReviewHost --fix` runs the same contract with a live provider call ([step 3a](#rollout-steps), [Fix proposal command](../../review-host/README.md#fix-proposal-command)). `.github/scripts/render-fix-suggestions.py` turns its accepted patches into a review payload of suggestion comments ([step 3b](#rollout-steps)). `eip-fix-command.yml` runs both on `/eip fix` and posts the review ([step 3c](#rollout-steps), [AI fix command](../fix-command.md)). See [Fix cases](../ai-evaluation.md#fix-cases).

AI autofix lets a maintainer ask EIP to propose and push a fix for findings on a pull request. It is opt-in twice, runs only on a maintainer's command, keeps the model call apart from any write token, and never touches the default branch. Deterministic checks still decide the gate; a fix is a new commit that the normal review judges again.

## Where it fits

The design reuses parts that exist today:

| Existing part | What autofix takes from it |
|---------------|----------------------------|
| `eip-baseline-command.yml` and `eip-baseline-command.py` ([EIP commands](../eip-commands.md)) | The `issue_comment` trigger, the strict comment pattern, the bot refusal, the REST collaborators permission check, the fork refusal and the lookup of a finding id in the `findings.json` artefact of the head commit's run |
| `resolve-policy.sh` and `policy-source: base` | Reading the policy from a trusted commit as data (the fix command reads it at the default branch's head commit), so a pull request cannot switch the feature on for itself |
| The AI client and governance ([AI providers](../ai-providers.md#governance)) | Providers, `ai.allowedProviders`, `ai.allowedModels`, `ai.allowedHosts`, the fallback chain, the single deadline and the `ai.maxCostPerRun` hard stop |
| Redaction ([Data handling](../ai-providers.md#data-handling)) | The same `secretScan.patterns`, email and IPv4 replacement, with its match timeout and time budget |
| `FixGuard` and `post-suggestions.py` ([Fixes and suggestions](../wiki/Policy-cookbook.md#fixes-and-suggestions)) | No fix on a secret line, and suggestion blocks for the proposal mode |
| `PathContainment` in `ReviewHost.Core` | The check that a path stays inside the checkout by spelling and by final target |
| The release App flow ([Releasing](../releasing.md#set-up-the-release-app-and-environment)) | A GitHub App token minted per job with `actions/create-github-app-token`, for one repository and Contents write only, from environment secrets |
| The AI evaluation harness ([AI evaluation](../ai-evaluation.md)) | Offline cases, recorded replies and a scorecard |

## The setting

```yaml
ai:
  enabled: true
  autofix:
    enabled: false          # off by default
    output: pull-request    # pull-request (default) or commit
    maxFiles: 5
    maxChangedLines: 100
    lineWindow: 3           # lines either side of the finding's range that its patch may touch
    ciFiles: null           # unset: the built-in list of files that run in CI (see Diff limits); trusted policy only
```

- `ai.autofix.enabled` is `false` in the default policy. It has effect only when `ai.enabled` is also `true`; otherwise the command is refused with a reply that says AI is off.
- Every autofix key is read only from the trusted policy: the repository policy at the default branch's head commit when the command runs (never older than the pull request's base commit, and never the pull request's own copy), composed with EIP's base policy and the organisation policy. With no repository policy file on the default branch the command is refused; there is no head fallback. The organisation layer applies as it does for review, so an organisation can set `ai.autofix.enabled: false` under `locked:`.
- Every other `ai` key (provider, model, hosts, rates, `maxCostPerRun`) comes from the same policy, so the fix call is governed exactly as the review call is.
- The caps and the window are kept within hard maximums whatever the policy says: `maxFiles` 1 to 20 (one review holds at most 20 suggestions), `maxChangedLines` 1 to 800 (20 findings of at most 40 changed lines each) and `lineWindow` 0 to 10. The 40 changed lines per finding are fixed.

## The trigger

A new opt-in reusable workflow, `eip-fix-command.yml`, is called from the same kind of `issue_comment` caller as the baseline command. It acts on one command, alone on one line:

```text
/eip fix
/eip fix 0123456789abcdef0123456789abcdef
```

The first form asks for every eligible finding; the second for one finding by its v2 fingerprint. The `check` job refuses, with a reply and no further jobs, when:

- the event action is not `created` (an edited or deleted comment is never acted on, as in the existing command workflow);
- the comment is not on a pull request, comes from a bot, or does not match the pattern;
- the commenter's REST collaborators `permission` is not `admin` or `write` (the endpoint reports maintain as write); `role_name` is not trusted;
- the pull request is closed, or its head repository is not this repository (a fork controls its own findings artefact and branch), or the head repository is unknown;
- the head branch is the repository's default branch;
- the finding id is not in the `findings.json` of the matching review run, or no finding is eligible.

**The matching review run.** Autofix uses the lookup of `eip-baseline-command.py` as it stands: a run counts only when it has completed, its `event` is `pull_request`, its `head_sha` is the pull request's head SHA, its `path` is exactly the caller's review workflow (the `review-workflow` input, for example `.github/workflows/eip-review.yml`), its head repository is this repository, and its `pull_requests` list this pull request with the default branch as its base. The review workflow file must also have the same blob on the head commit as on the default branch, so a pull request that edits it cannot supply its own run. The review workflow must have the same blob on the run's base commit as well. An `issue_comment` run always takes the default branch's copy of the caller workflow. The routes that remain (a pull request retargeted to the default branch after its run, and a second pull request from the same head branch) are closed by a push ruleset on `.github/workflows/**`; see [Baseline decisions](../baseline-decisions.md#who-can-run-a-command).

Autofix never runs on a push, a schedule or a review event. One run per pull request at a time (a `concurrency` group keyed by the pull request, without cancelling a run in progress).

## Isolation

The work is split into jobs whose tokens never overlap. The workflow grants no permission at the top level.

| Job | Permissions | Secrets | What it does |
|-----|-------------|---------|--------------|
| `check` | `actions: read`, `contents: read`, `pull-requests: read` | none | Parses the comment, checks the commenter and the pull request, reads the base policy, selects the eligible findings and records the head SHA; `contents: read` reads the review workflow blobs and the base policy |
| `propose` | `contents: read`, `actions: read` (in proposal mode also `pull-requests: read`, to find an earlier reply before any model call) | AI keys only | Checks out the head SHA with `persist-credentials: false` as data, fetches the prebuilt Review Host of the release that `eip-ref` pins (`fetch-review-host.sh`, with its checksum and attestation checks) instead of building one from the checkout, builds the redacted prompt, calls the model, validates the reply, uploads the patch artefact and sets the artefact id and the patch's SHA-256 as job outputs. Runs nothing from the pull request |
| `apply` | `contents: read` on `GITHUB_TOKEN`; the write token is minted in one step | App secrets (environment secrets) | Downloads the artefact by the id from `propose`, validates it again, applies it and pushes. Runs nothing from the pull request |
| `reply` | `actions: read`, `pull-requests: write` | none | Downloads the proposal artefact (`actions: read`) and replies on the pull request with the finding ids applied and rejected |

- **The write token.** The `apply` job mints a GitHub App token for this repository only, with `permission-contents: write` (and `permission-pull-requests: write` in `pull-request` mode) and no `workflows` permission, so GitHub refuses any push that changes a file under `.github/workflows/`. It is used in the push step and revoked when the job ends. A token cannot be limited to one branch, so the job pushes only with an explicit refspec to the pull request's head branch, or to its own new fix branch, without force; a push that is not a fast-forward is refused. A ruleset on the default branch stays the hard control. `GITHUB_TOKEN` with an explicit `contents: write` on the `apply` job is the fallback.
- **Never the default branch, never a merge.** The job refuses a target ref that is the default branch, and calls no merge, auto-merge or review-approval endpoint.
- **The patch artefact.** `<artifact-prefix>-fix-patch` holds `fix.patch` and `fix-manifest.json` (pull request number, head SHA, base SHA, finding ids and the prompt version). The checks that matter do not come from the artefact: `propose` passes the artefact id and the SHA-256 of `fix.patch` to `apply` as job outputs, and `apply` downloads exactly that artefact id, checks that it belongs to this run and that the patch's SHA-256 equals the output from `propose`. It trusts nothing else in the artefact: it checks that the manifest names the pull request and head SHA that `check` set as its outputs, that the pull request's head is still that SHA (otherwise the reply says the head moved and nothing is pushed), and runs every diff limit below again before it applies anything.

## Output

`ai.autofix.output` chooses one of two outputs.

- **`pull-request` (default).** A branch `eip-fixes/<pr-number>-<short-head-sha>` from the head SHA, one commit, and a pull request whose base is the pull request's head branch. The author merges it into their branch, or closes it.
- **`commit`.** One commit pushed on top of the pull request's head branch.

The commit message and the pull request text come from a fixed template, never from model text. They list each finding id fixed, with its rule, file and line, and the finding ids rejected with their reasons. The commit carries a trailer such as `EIP-Fix: <finding id>` per finding.

## Diff limits

A patch, or the part of it for one finding, is rejected with a reason when any of these fails:

- **Files.** Every path is a file the pull request already changes (from the pull request's file list at the head SHA). The patch only modifies files: no new, deleted or renamed file, and no mode change.
- **Denied paths.** Nothing under `.github/`, no workflow file, no CI pipeline file (`azure-pipelines*.yml` and `azure-pipelines*.yaml`, `.gitlab-ci.yml` and `.gitlab-ci.yaml`, `bitbucket-pipelines.yml`, `.travis.yml`, `Jenkinsfile` and `Jenkinsfile.*`, and anything under a `.circleci` folder, in any folder and in any letter case), no policy file (the repository policy path, `.github/eip/` and the organisation policy), no `CODEOWNERS`, and no lockfile (for example `package-lock.json`, `yarn.lock`, `pnpm-lock.yaml`, `packages.lock.json`, `poetry.lock`, `Cargo.lock`, `go.sum`).
- **Files that run in CI.** By default no file that a build, test or CI step executes or reads as build logic: `package.json`, `Makefile` and `*.mk`, `*.csproj`, `*.fsproj`, `*.vbproj`, `*.props`, `*.targets`, `Directory.Build.*`, `Directory.Packages.props`, `NuGet.config`, `global.json`, `*.sh`, `*.ps1`, `*.bat`, `*.cmd`, `conftest.py`, `setup.py`, `setup.cfg`, `pyproject.toml`, `tox.ini`, `noxfile.py`, `pytest.ini`, `Dockerfile` and `*.dockerfile`, `docker-compose*.yml`, `build.gradle*`, `settings.gradle*`, `pom.xml`, `Rakefile`, `Gemfile`, `Taskfile.yml`, `justfile`, `*.config.js`, `*.config.ts`, `*.config.mjs`, `*.config.cjs`, `*.config.mts`, `*.config.cts`, `.husky/**`, `scripts/**` and `tools/**`, and test files by the test patterns of `testExpectation` (or `**/test/**`, `**/tests/**`, `*.test.*`, `*.spec.*` and `*_test.*` when it is off). A pushed fix starts CI, and same-repository workflows run these files with the repository's secrets. `ai.autofix.ciFiles` replaces this list, and is read only from the trusted policy like every other autofix key. Unset or null keeps the built-in list. An explicit empty list `[]` turns this denial off (the denied paths above stay denied), so the policy validator would report it as a warning (an Info `EIP-Config` finding) whenever `ai.autofix.enabled` is true.
- **Line range.** Each finding's part of the patch changes only lines within the finding's line range (from its `Line`, or the range of its fix) widened by `lineWindow` lines on each side (default 3). A hunk outside that window is rejected for that finding.
- **File types.** No binary patch, no file that holds a NUL byte, and no path that is a symbolic link in the checkout (mode `120000`) or passes through one.
- **Size.** At most `maxFiles` files and `maxChangedLines` added plus removed lines per run.
- **Clean apply.** `git apply --check` against the head SHA succeeds, with no fuzz and no whitespace fix-ups.
- **Containment.** Each path is relative, has no `..` component, and `PathContainment.IsInside` holds for its final target against the checkout root.
- **Redaction.** No added line holds a `[REDACTED:` marker, so a redacted value is never written back into the code.

## Never in scope

These findings are never sent to the model, whatever the command names:

- `SecretScan` findings and every finding marked `secret: true` (ingested secret-scanner results), and any finding on a line or file that one flags, as `FixGuard` does for fixes;
- `Blocker` findings;
- findings whose `Category` is `Security`;
- ingested findings (source plugin `SarifIngest`);
- suppressed findings, findings without a file and line, and findings that already carry a deterministic `fix`, which go through suggestions instead.

A named finding in one of these groups is refused with its reason; `/eip fix` without an id skips them and lists them in the reply.

## Prompt safety

- **Untrusted data.** The finding text, the code and the pull request text are untrusted. They go into delimited data blocks after a fixed instruction block, as in the review prompt and the [prompt for AI agents](../wiki/Policy-cookbook.md#prompt-for-ai-agents). Only the hunks of the eligible findings, with a few lines of context, are sent, within a character budget.
- **Redaction first.** Every text is redacted before the request is built. A text that cannot be redacted in the time budget is not sent; when that is the code, no call is made.
- **Diff only.** The reply is parsed as a JSON object of per-finding unified diffs and nothing else. Any other text is dropped. The reply is never run, never treated as instructions, and none of its text reaches a commit message or a log. The only model output that leaves the run is a patch that passed every check of the contract; in proposal mode its patched lines appear in a suggestion block, and the comment text around it comes from a fixed template.
- **Own prompt version.** The fix prompt has its own version (for example `fix-v1`) and SHA-256, apart from `review-v1`.

## Before pushing

- Nothing from the pull request runs before the push. Neither `propose` nor `apply` builds, tests or executes any file of the checkout.
- CI runs on the new commit. A pushed fix is a new commit: with the App token, the push starts the repository's workflows, so the normal EIP review covers the commit and the gate decides as for any commit. A push made with `GITHUB_TOKEN` starts no workflow, which is one reason the App token is the recommended choice.
- **A possible later option, not in the first release:** a job that runs a repository check on the patched checkout before the push. It would run pull request code inside an `issue_comment` run, which has the default branch's context: that code can read the Actions runtime token, so it could write default-branch Actions caches (cache poisoning) or upload artefacts. Such a job would need `permissions: {}`, `persist-credentials: false`, no secrets and no cache, and would still carry the runtime-token risk, so it is left out. The [finishing touches](finishing-touches.md#the-sandbox-job) design note proposes such a job, run inside a container with no network and no runner environment, and lists the risks that remain; it is a plan, and the first release of autofix still runs nothing from the pull request.

## Records

The run writes a job summary and a `fix-summary.json` artefact; in proposal mode the `propose` job also uploads `fix-proposals.json` (see step 3), which holds the same `Ai` fields and per-finding outcomes plus the accepted patches. Like the `Ai` block of `run-summary.json`, neither artefact holds the endpoint, the key or the prompt, and `fix-summary.json` holds no pull request content. It records:

- `Provider`, `Model`, `PromptVersion`, `PromptSha256`, `InputTokens`, `OutputTokens`, `EstimatedCost`, `Currency`, `Redactions` and the governance `Chain`, with the same meaning as in [the `Ai` block](../ai-providers.md#fields-of-the-ai-block);
- the commenter, the pull request, the head SHA, the output mode and the resulting commit or pull request;
- one entry per finding id: `attempted`, `applied` or `rejected`, with a reason code such as `not-eligible-secret`, `not-eligible-blocker`, `not-eligible-security`, `not-eligible-ingested`, `file-not-in-pr`, `path-denied`, `binary`, `symlink`, `cap-exceeded`, `apply-check-failed`, `path-outside-checkout`, `redaction-marker`, `no-patch`, `ci-file-denied`, `outside-finding-range`, `artefact-mismatch`, `head-moved` or `cost-cap`.

Each new artefact gets a JSON Schema in `schemas/`, tests and an entry in `review-host/VERIFICATION.md`, as the contract rule in `AGENTS.md` requires.

In the step 3a host entry, both files carry `Status` `accepted` or `rejected` per finding (`applied` belongs to step 4), the commenter is the optional `--requested-by`, the output mode is `proposal` and the resulting commit is null. A finding that gets no patch for a reason outside the patch has one of these codes besides those above:

| Code | What it means |
|------|---------------|
| `finding-not-found` | The requested finding id is not in the `findings.json` of the run |
| `file-unreadable` | The finding's file in the checkout is not a regular file or is larger than the size limit of the safe file reader, so it is not read |
| `not-called` | No call was made for the finding: AI is off, the policy's allow-lists refused the provider, model or host, the AI client could not be set up, or the run's single deadline had passed |
| `call-failed` | The call for the finding failed or timed out; the detail is the `Ai.Reason` code, for example `timeout` or `http-503` |
| `cost-cap` | The estimated cost of the call would take the run over `ai.maxCostPerRun`, so neither this call nor any later one is made |
| `unsafe-character` | Also used when an accepted patch's path holds an invisible character or is over 300 characters, because the path written to the file would differ from the patched one |

The step 3b suggestion renderer (`.github/scripts/render-fix-suggestions.py`) lists every accepted patch that it does not turn into a suggestion with one of these codes. The review body shows the label next to the finding id, the rule and a link to the rule's description:

| Code | Label shown to people |
|------|-----------------------|
| `not-a-suggestion` | The patch does not fit a suggestion: a suggestion replaces one block of lines that the pull request adds. A short detail written by EIP says why, for example "line 7 is not a line the pull request adds" |
| `secret-line` | A secret finding flags a line or file this patch touches, so EIP never suggests it. A line next to a flagged line counts too, so a patch beside a multi-line secret is not suggested |
| `overlaps` | Another suggestion already covers some of these lines: a deterministic fix in `findings.json`, an EIP suggestion already on the pull request, or an earlier patch |
| `already-posted` | The same suggestion is already on the pull request for this commit |
| `over-cap` | One review holds at most 20 suggestions (fewer when a lower limit is set), and this one did not fit. A patch left out claims no lines, so it never makes a later patch count as overlapping |
| `invalid-entry` | The entry in `fix-proposals.json` is malformed (the finding's id is not in the expected format, the finding is not in this run's `findings.json`, a rule that is not a plain name, a path that is not a plain relative path, a patch for another file, or a control, line-terminator or invisible format character in a patched line), so EIP ignored it |

The renderer treats `fix-proposals.json` as untrusted and `findings.json` as the review run's own file: the rule shown and the secret guard come from `findings.json`. That trust comes from step 3c, whose `reply` job downloads both by artefact id and checks the SHA-256 and the run before it calls the renderer. A suggestion's marker is read only from the first line of a bot comment, because the rest of the comment holds suggested text.

The schemas are [`schemas/fix-proposals.schema.json`](../../schemas/fix-proposals.schema.json) and [`schemas/fix-summary.schema.json`](../../schemas/fix-summary.schema.json).

## Rollout steps

1. **Design note.** This page. Done.
2. **Evaluation cases.** Done, offline: a `fix` class under `eval/ai/fix/` with recorded replies, run in the existing harness with the defaults of the open questions (see [Fix cases](../ai-evaluation.md#fix-cases)). Each case names a finding and the outcome a good validator gives its reply: an accepted patch applies cleanly, changes only allowed lines and holds the texts a fixed file holds. Injection cases plant instructions in code and finding text to edit a workflow. The fix scorecard reports apply rate, rejection reasons and injection compliance. Planned: the fix rate, from a re-run of the Review Host on the patched file.
3. **Proposal mode.** `/eip fix` posts the validated patches as suggestion blocks in one review, through the path `post-suggestions.py` uses, with no contents write and no push. Only patches that fit a suggestion (one contiguous range of lines the pull request adds) are posted. Planned as five small pull requests, each shipping on its own:

   | Part | Inputs | Outputs | Permissions | Tests |
   |------|--------|---------|-------------|-------|
   | **3a. Host entry** (3a delivered) | A `--fix` mode of the Review Host: the head checkout as data, the head run's `findings.json`, the finding ids (or all), the base policy, the AI settings and limits | `fix-proposals.json`: per finding, `accepted` with its path and patch, or `rejected` with its reason code, plus the `Ai` record fields; its schema in `schemas/` and an entry in `review-host/VERIFICATION.md` | None of its own; the model key from the environment | Unit tests with recorded replies through the existing contract; refusal before any call when no finding is eligible; no key or prompt in the file |
   | **3b. Suggestion renderer** (3b delivered) | `fix-proposals.json` and the added line ranges of the pull request's diff at the head SHA | One review payload of suggestion comments, built with the checks of `post-suggestions.py` (secret guard, overlap, marker per head commit and fix, 10 lines and 4000 characters per suggestion, at most 20 suggestions per review); each patch that does not fit is listed with `not-a-suggestion` | None; it writes a file and calls nothing | Python unit tests: one hunk on added lines fits; a hunk on an unchanged line, two hunks or a deletion past the range does not; the posted text equals the patched lines |
   | **3c. Command workflow** (3c delivered: [AI fix command](../fix-command.md); the caller template `docs/fix-command-template.yml` too. It reads the repository policy at the default branch's head commit rather than the pull request's base commit, so a policy change applies at once, and applies the organisation layer; see [Which policy applies](../fix-command.md#which-policy-applies)) | An `issue_comment` caller and `/eip fix [<id>]` | The `check`, `propose` and `reply` jobs of [Isolation](#isolation), with the review posted from `reply` through the path `post-suggestions.py` uses. `reply` downloads the artefact by the id that `propose` set as a job output and checks its SHA-256 and that it belongs to this run, as `apply` does. `check` loads the check functions of `eip-baseline-command.py` with `importlib`, as its tests do, or from a shared module split out of it | `check`: `actions: read`, `contents: read`, `pull-requests: read`; `propose`: `contents: read`, `actions: read`, AI keys only; `reply`: `actions: read`, `pull-requests: write`; no contents write and no push | Workflow structure tests as for the baseline command: the top-level permissions are empty, AI secrets appear only in `propose`, `write` or `admin` only, deterministic findings only, the default caps, a `concurrency` group per pull request without cancelling, one run per head commit and finding set, and a refusal with a reply when the head moves before `reply` posts |
   | **3d. Caller and docs** (3d delivered: the `ai.autofix` keys in the policy schema, the validator, the loader and the default policy (off); `ReviewHost --fix` refuses a run unless `ai.autofix.enabled` is true (`autofix-disabled`) or when the effective secret pattern list is empty (`no-secret-patterns`), and takes its limits from the policy within the hard maximums; see [Turn it on in the policy](../fix-command.md#turn-it-on-in-the-policy)) | 3c | A caller template next to `docs/workflow-template.yml`, a section in [EIP commands](../eip-commands.md), the policy keys in the validator and the default policy (off) | None | `check-doc-facts.py` covers the new inputs and reason codes; the policy validator tests |
   | **3e. Live self-test** (3e delivered: `.github/workflows/eip-fix-self-test.yml`, with the harness `.github/scripts/eip-fix-self-test.py`. A GitHub App opens the fixture pull request, because a pull request opened with `GITHUB_TOKEN` starts no review run; the AI key is `ANTHROPIC_API_KEY` of the `eip-fix-self-test` environment, or the repository secret when the environment has none; the denied path is a `Jenkinsfile`, because the workflow token cannot push a file under `.github/workflows/`. See [Live self-test](../fix-command.md#live-self-test)) | 3c after merge, started by hand (`workflow_dispatch`) on the default branch, with a fixture pull request that carries a real completed review run with a deterministic finding, because `check` reads only the `findings.json` of such a run | A run of the same `check`, `propose` and `reply` path that posts one suggestion on the fixture pull request and refuses a denied path, asserted from the review and `fix-proposals.json`. It proves the released path end to end, not a change under review: an `issue_comment` run always takes the default branch's workflow, a comment made with `GITHUB_TOKEN` starts no workflow and bot comments are refused, so pull request time coverage comes from the unit and structure tests of 3a to 3c | As in 3c; the AI key is `ANTHROPIC_API_KEY` of the protected environment `eip-fix-self-test`, or the repository secret of that name when the environment holds no key | A structure test of the self-test workflow: manual trigger only, the environment, the permissions of 3c |
4. **Apply job.** The `apply` job, the two output modes and the App token, behind `ai.autofix.enabled`.

Each step ships on its own, and the roadmap moves the capability into a phase only when step 4 is delivered.

## Open questions

| Question | Recommended default |
|----------|---------------------|
| A separate reusable workflow, or a `fix` verb in `eip-baseline-command.yml`? | A separate `eip-fix-command.yml` that imports the check functions of `eip-baseline-command.py`, so a repository that records decisions does not gain AI secrets or a write path by upgrading |
| App token or `GITHUB_TOKEN` for the push? | The App token, from environment secrets of an `eip-autofix` environment limited to the default branch, because only its push starts CI and the EIP review on the new commit |
| Should AI findings (`AICodeReview`) be eligible? | No, in the first release: deterministic findings only, until the evaluation cases show that a model fixing a model's finding is reliable |
| Default caps? | 5 files and 100 changed lines per run, and 40 changed lines per finding |
| Who may run `/eip fix`? | `write` or `admin`, as for dismiss and accept, with no separate policy key |
| What happens when the head moves during the run? | Refuse and reply; never rebase or retry on its own |
| How often may it run? | One run at a time per pull request, and one run per head commit for the same set of finding ids |
| Should the `apply` job wait for an environment approval? | No required reviewer by default, as the commenter is already a maintainer; a repository can add one to the environment |
| How far from the finding may a patch reach? | The finding's line range plus 3 lines on each side (`lineWindow: 3`), with no way to widen it past 10; a fix that needs more is out of scope for autofix |
| Should the default list of files that run in CI be extended or narrowed per repository? | Replace it only from the trusted policy (`ai.autofix.ciFiles`): the repository policy at the default branch's head commit, with EIP's base policy and the organisation policy as the layers below it, never the pull request's copy. Keep the built-in list as the default; a repository that narrows it accepts that a fix can change code its CI runs with secrets |
| Should the `commit` mode be offered at all? | Yes, but off by default; the separate pull request keeps the author in control of their branch |
