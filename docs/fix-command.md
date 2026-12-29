# AI fix command

`/eip fix` asks an AI model to propose fixes for EIP findings on a pull request. EIP checks each proposed patch, posts the ones that fit as suggestion comments in one review, and replies with what it suggested, what it did not, and why. It pushes no commit and writes no file of the repository: the author applies a suggestion with GitHub's **Commit suggestion** button, or ignores it. The command is step 3 (proposal mode) of the [AI autofix design](design/ai-autofix.md). It is off until the policy turns it on with `ai.autofix.enabled: true`.

It runs through the opt-in reusable workflow `.github/workflows/eip-fix-command.yml`, which an `issue_comment` caller starts. It is separate from the [baseline command workflow](baseline-decisions.md#caller-template), so a repository that records decisions gains no AI secret by upgrading.

## Commands

```text
/eip fix
/eip fix 0123456789abcdef0123456789abcdef
/eip fix 0123456789abcdef0123456789abcdef fedcba9876543210fedcba9876543210
```

- `/eip fix` alone asks for every eligible finding of the pull request's head commit, at most 20.
- `/eip fix <finding id> ...` asks for up to 20 named findings. A finding id is the finding's v2 fingerprint: 32 lower-case hexadecimal characters that stay the same when the finding's lines move. It is the `Id` column of the findings table in the sticky pull request comment, `Finding id:` in `report.md` and `fingerprintV2` in `findings.json`.
- The comment holds the command alone on one line. An edited or deleted comment is never acted on.

**Eligible findings.** Only rule-based (deterministic) findings with a file and a line can go to a model. These never do, whatever the command names, and the reply lists each with its reason: secret findings and findings near a line a secret finding flags, `Blocker` findings (the highest severity), findings whose category is `Security`, findings from another scanner's results that EIP imported (ingested SARIF; SARIF is the standard results format of code scanners), findings raised by the AI reviewer, suppressed findings, and findings that already carry a rule-based fix (EIP posts those as suggestions in the review itself). The Review Host also refuses findings in files that the fix command never changes (for example under `.github/`, policy files, `CODEOWNERS`, lockfiles, CI pipeline files such as `Jenkinsfile`, and files that a build or CI step runs); see [Diff limits](design/ai-autofix.md#diff-limits).

## Set up

1. **Review workflow.** The repository runs the EIP review on pull requests ([workflow template](workflow-template.yml)), so each head commit has a `findings.json` artefact.
2. **Policy.** The policy file on the default branch sets `ai.enabled: true` and `ai.autofix.enabled: true`, the provider and model, and the allow-lists of [AI governance](ai-providers.md#governance) (`ai.allowedProviders`, `ai.allowedModels`, `ai.allowedHosts`: which providers, models and endpoint hosts may be called). See [Turn it on in the policy](#turn-it-on-in-the-policy) and [Which policy applies](#which-policy-applies).
3. **Secrets.** Store the key of the provider that the policy names as a repository secret (the same names as for the review, see [AI providers](ai-providers.md)).
4. **Caller workflow.** Copy [`fix-command-template.yml`](fix-command-template.yml) to `.github/workflows/eip-fix-command.yml`. Pin the full commit SHA of an EIP release tag that includes `eip-fix-command.yml` (1.8.0 or later; the template names `v1.11.0`) in `uses:` and `eip-ref`, and set `eip-version` to that tag. Every job checks that `eip-ref` is that tag's commit. The workflow downloads that release's prebuilt Review Host and verifies its checksum and its build provenance before it runs: a signed record (a GitHub attestation) that EIP's own release workflow built that exact file from that tag's commit, so a file swapped after the release is refused.
5. **Push ruleset.** Protect `.github/workflows/**` with a push ruleset, as for the baseline command ([who can run a command](baseline-decisions.md#who-can-run-a-command)): it closes the routes by which a pull request could supply its own review run.

### Inputs and secrets

| Input | Default | Meaning |
|-------|---------|---------|
| `eip-ref` | (required) | Full commit SHA of the EIP release tag that `eip-version` names. The job refuses any other commit |
| `eip-version` | (required) | Release tag, for example `v1.11.0`, whose prebuilt Review Host proposes the fixes |
| `artifact-prefix` | `eip` | The review workflow's `artifact-prefix`; findings come from `<prefix>-findings`, and the run uploads `<prefix>-fix-proposals` and `<prefix>-fix-summary` |
| `review-workflow` | `.github/workflows/eip-review.yml` | Path of the caller workflow that runs the EIP review; only its runs count |
| `policy-path` | `.github/eip/policy.yml` | The repository policy file, read from the default branch's head commit only |
| `org-policy-repo` | empty | Repository (`<owner>/<repository>`) of the organisation policy, as for the review workflow ([cross-repository consumption](cross-repo-consumption.md)); empty means none |
| `org-policy-ref` | empty | Full 40-character commit SHA of `org-policy-repo`; required with it |
| `org-policy-path` | `eip/org-policy.yml` | Path of the organisation policy file in `org-policy-repo` |

| Secret | Meaning |
|--------|---------|
| `azure-ai-endpoint`, `azure-ai-key`, `azure-ai-deployment` | Azure OpenAI (`ai.provider: azure-openai`) |
| `openai-api-key` | OpenAI (`ai.provider: openai`) |
| `ai-api-key` | An OpenAI-compatible server (`ai.provider: openai-compatible`) |
| `anthropic-api-key` | Anthropic (`ai.provider: anthropic`) |
| `eip-repo-token` | Read access to EIP, only when EIP is private or in another organisation |
| `org-policy-token` | Read access to `org-policy-repo`, only when it is private |

## Turn it on in the policy

```yaml
ai:
  enabled: true
  provider: azure-openai
  model: gpt-4o
  allowedProviders: [azure-openai]
  allowedModels: ["gpt-4o*"]
  autofix:
    enabled: true          # off (false) unless set; the command is refused with autofix-disabled
    maxFiles: 5            # files the accepted fixes of one run may change: 1 to 20
    maxChangedLines: 100   # added plus removed lines per run: 1 to 800
    lineWindow: 3          # lines either side of the finding's line that its fix may change: 0 to 10
    # ciFiles: [...]       # replaces the built-in list of files that a build, test or CI step runs
```

| Key | Default | What it does |
|-----|---------|--------------|
| `ai.autofix.enabled` | `false` | Lets `/eip fix` send eligible findings to the model. With `ai.enabled: false` the reply says that AI is off (`ai-disabled`); with `ai.enabled: true` and this key not `true`, it says that the fix command is off (`autofix-disabled`). A value that is not a recognised boolean counts as `false` and adds a configuration note |
| `ai.autofix.maxFiles` | 5 | The most files the accepted fixes of one run may change. At most 20, because one review holds at most 20 suggestions |
| `ai.autofix.maxChangedLines` | 100 | The most added plus removed lines the accepted fixes of one run may hold. At most 800: 20 findings of at most 40 changed lines each. Each finding's fix also stays within 40 changed lines, which the policy cannot raise |
| `ai.autofix.lineWindow` | 3 | How many lines either side of the finding's line its fix may change. At most 10; a fix that needs more is out of scope for the command |
| `ai.autofix.ciFiles` | the built-in list | Path globs of files that a build, test or CI step runs, which a fix never changes (the list is under [Diff limits](design/ai-autofix.md#diff-limits)). A list replaces the built-in one. An empty list `[]` turns this protection off, so a fix may change code that CI runs with the repository's secrets; EIP then adds a configuration note. A value that is not a list keeps the built-in list. Whatever the list says, a fix never changes anything under `.github/` (workflows and the EIP policy), a `CODEOWNERS` file, a lockfile or a CI pipeline file (`azure-pipelines*.yml` and `azure-pipelines*.yaml`, `.gitlab-ci.yml` and `.gitlab-ci.yaml`, `bitbucket-pipelines.yml`, `.travis.yml`, `Jenkinsfile` and `Jenkinsfile.*`, and anything under a `.circleci` folder, in any folder and in any letter case) |

The denied names above match in any letter case, and so does the rule of one fix per file per run, but the check that a fix changes only the finding's own file compares exact spelling: the patch must name the file exactly as `findings.json` spells it, letter case included. The fix command runs on Linux runners (`ubuntu-latest`), whose file system is case-sensitive, so `Src/App.cs` and `src/App.cs` are different files there even where a case-insensitive file system (the default on Windows and macOS) treats them as one.

A limit outside its range is kept within it, and the review reports the change as a configuration note (an Info `EIP-Config` finding). The limits that applied are in the `Limits` object of `fix-proposals.json`. The policy validator knows these keys, so a misspelt one is reported as unknown.

An organisation policy can set any of these keys and freeze it under `locked:`, for example `locked: [ai.autofix.enabled]` with `ai.autofix.enabled: false` to keep the command off in every repository, or `locked: [ai.autofix.ciFiles]` so that no repository can narrow the built-in list. The `security` lock preset (`lockPresets: [security]`) locks both, so with it only the organisation policy can turn the command on ([Organisation policy](wiki/Organisation-policy.md#lock-presets)).

## Which policy applies

The fix run composes three layers, as a review does, and never reads the pull request's copy of any of them:

1. **EIP's base policy** (`review-host/policy/policy.yml` of the pinned release). It holds the built-in secret patterns that redaction uses, so a credential near a finding is replaced before anything is sent to the model. If the file is missing, the command is refused (`no-eip-base-policy`) and nothing is sent. If the composed policy has no secret pattern at all, for example because a repository `secretScan` section without `patterns` replaces the built-in ones, the Review Host refuses the run (`no-secret-patterns`) and nothing is sent.
2. **The organisation policy**, when `org-policy-repo` is set, from the commit that `org-policy-ref` pins. Keys it lists under `locked:` (for example `ai.enabled: false` or the AI allow-lists) cannot be loosened by the repository policy, so they bind `/eip fix` too. A policy that cannot be fetched stops the run.
3. **The repository policy** at the default branch's head commit when the command runs. The default branch is the reviewed source of the policy, the same trust as the pull request's base commit, but it is never older than the pull request: a maintainer who turns AI off, or narrows an allow-list, on the default branch stops the next `/eip fix` on every open pull request, including those whose base commit is older.

The opt-in is therefore threefold: the caller workflow, `ai.enabled` and `ai.autofix.enabled` in the policy, and the AI secrets.

## Who and when

- Only a commenter whose `permission` from the REST collaborators endpoint is `write` or `admin` (maintain reports `write`). Others, and bots and apps, get no reply.
- The pull request must be open, come from a branch of this repository and target the default branch, and its head branch must not be the default branch.
- The findings come only from a completed `pull_request` run of the review workflow on the head commit, for this pull request into the default branch, and only when the review workflow file is the same on the head commit, the run's base commit and the default branch. The lookup is the one of [`/eip explain`](eip-commands.md#explain-who-and-when) and the decision commands.
- One AI run at a time per pull request: the `propose` job has a concurrency group per pull request, so a second command's `propose` waits for the first to finish, and a running job is never cancelled. GitHub keeps only one job waiting per group, so a third command replaces a waiting second one, which then replies that its propose job did not finish (`propose-failed`). The group sits after the permission check, so only commands from commenters with write, maintain or admin permission can wait in it: a comment from anyone else ends in `check` and never displaces a maintainer's waiting run.
- One run per head commit and finding set: when EIP's reply for the same findings on the same head commit is already on the pull request, the command is refused (`already-run`). The `propose` job checks again once it holds its concurrency group, before the model is called: a second identical command that waited behind the first finds the first one's reply, or the small claim artefact (`<artifact-prefix>-fix-claim-<pull request>-<head commit>-<set>`, kept for one day) that the first uploaded before its model call while that run is still working (`already-running`), and asks the model nothing. A run that ended without a reply does not block a new command, and re-running a failed `propose` job replaces that run's own claim. Push a new commit, or name other findings, to ask again.

When the command is not carried out, EIP replies with the reason and its code:

| Code | What it means |
|------|---------------|
| `not-open` | The pull request is not open |
| `fork-pr` | The pull request comes from a fork, whose findings artefact and branch the fork controls |
| `default-branch-head` | The pull request's head branch is the default branch |
| `base-not-default` | The pull request does not target the default branch |
| `review-workflow-changed` | The review workflow file differs on the head commit, the run's base commit or the default branch |
| `no-review-run`, `no-artefact`, `bad-artefact` | No completed review run, no findings artefact, or one that cannot be read |
| `unknown-id` | A named finding id is not in the findings of the head commit |
| `too-many-ids` | The command names more than 20 finding ids |
| `no-eligible-finding` | None of the findings may go to a model; the reply lists each with its reason |
| `already-run` | EIP already proposed fixes for the same findings on this head commit |
| `already-running` | Another `/eip fix` run for the same findings on this head commit is still working; its reply follows |
| `no-base-policy` | The default branch's head commit has no readable policy file at `policy-path` |
| `no-eip-base-policy` | EIP's own base policy, with the built-in secret patterns, was not found, so no code was sent |
| `no-git-folder` | The checkout has no `.git` folder, so the Review Host could not confirm that it reads the head commit |
| `host-failed` | The Review Host stopped with an error, or refused the run; the reply says why, for example AI is off (`ai-disabled`), the fix command is off (`autofix-disabled`) or the policy has no secret patterns (`no-secret-patterns`) |
| `artefact-mismatch` | An artefact did not match the id, run or SHA-256 checksum that the run recorded |
| `head-moved` | The pull request's head commit changed while EIP was working |
| `propose-failed` | The job that asks the model for fixes did not finish |

## The reply

The reply names the head commit and the commenter, lists each suggested fix with its finding, rule and lines, and lists every finding that got no suggestion with a plain-English reason followed by its reason code in brackets. The reason codes of the Review Host are those of [Records](design/ai-autofix.md#records), and those of the renderer are its codes for patches that do not fit a suggestion. The review's suggestions name their finding and rule with a link to the rule's description. Every suggestion is advisory: deterministic checks still decide the gate, and a committed suggestion is a new commit that the review judges again.

## Trust boundary

The workflow grants no permission at the top level. Three jobs keep their tokens apart:

| Job | Permissions | Secrets | What it does |
|-----|-------------|---------|--------------|
| `check` | `actions: read`, `contents: read`, `pull-requests: read` | none | Parses the comment, checks the commenter and the pull request, finds the review run, selects the eligible findings, and records the head SHA, the findings artefact id and its SHA-256 checksum |
| `propose` | `contents: read`, `actions: read`, `pull-requests: read` | AI keys, in the Review Host step only; `org-policy-token` in the organisation policy checkout | Refuses a repeated run before any model call (it reads the replies and the other runs' claim artefacts) and uploads its own claim, verifies and downloads the prebuilt Review Host of `eip-version`, places the three policy layers and `findings.json` (checked by artefact id, run and checksum) outside the checkout, checks out the pull request's head as data with no stored credential, and runs `ReviewHost --fix`. Uploads `fix-proposals.json` and sets its artefact id and checksum as job outputs |
| `reply` | `actions: read`, `pull-requests: write` | none | Downloads `fix-proposals.json` and `findings.json` by artefact id, checks their run and checksum, refuses when the head moved, renders the review with `render-fix-suggestions.py` and posts it with the reply |

- **No pull request code runs.** Nothing from the checkout is built, installed or run, and the Review Host is the release's verified binary, never a build from the pull request.
- **Inputs.** The comment, the inputs and every value one job passes to the next reach the scripts through environment variables only, and each is checked against a fixed pattern.
- **Model output.** The only model text that reaches the pull request is the patched lines inside a suggestion block that passed the [fix contract](design/ai-autofix.md#prompt-safety) and the renderer's checks; every other text comes from a fixed template.
- **Pinned actions and scripts.** Every action is pinned to a full commit SHA, and every job checks that the EIP scripts it runs are the commit of the `eip-version` tag.
- **File paths.** A path shown in the reply is escaped as text, so no backtick, link or mention in a file name takes effect.

## Live self-test

`.github/workflows/eip-fix-self-test.yml` runs the released proposal path of the command end to end in this repository (the scripts of the `check`, `propose` and `reply` jobs, the prebuilt Review Host, the review of suggestions and the reply), started by hand (`workflow_dispatch`, a manual run from the Actions tab or `gh workflow run`) on the default branch. Pull request CI cannot run the command: an `issue_comment` run always takes the default branch's copy of the caller workflow, a comment made with the workflow's own token (`GITHUB_TOKEN`) starts no workflow, and a bot's comment is refused. So the self-test repeats the `check`, `propose` and `reply` jobs of `eip-fix-command.yml` with the same permissions and the same environment values, for the comment `/eip fix` by the person who started the run, and runs the scripts and the prebuilt Review Host of the release that its `eip-version` input names (by default the release that `eip-review.yml` pins). `test_fix_self_test_workflow.py` checks that the copies keep the same values. It does not exercise the `issue_comment` trigger or a caller workflow: a passing self-test shows that the proposal path works, not that a repository's caller is wired correctly.

| Job | Permissions | What it does |
|-----|-------------|--------------|
| `fixture` | `contents: write`, `actions: read`; in the `eip-fix-self-test` environment | Creates one commit with two synthetic files under `eip-fix-self-test-fixture/` on the branch `eip-fix-self-test/fixture`, opens the fixture pull request with the self-test App's token, and waits up to 30 minutes for the EIP review (`eip-review.yml`) of that commit to complete. Each file has a `var` line that the custom rule `fix-self-test-var` of `.github/eip/policy.yml` reports: `greeting.js`, which the AI may fix, and `Jenkinsfile`, a CI pipeline file that the fix command always refuses |
| `check`, `reply` | As in [Trust boundary](#trust-boundary) | As in `eip-fix-command.yml` |
| `propose` | As in [Trust boundary](#trust-boundary); in the `eip-fix-self-test` environment | As in `eip-fix-command.yml`, with the policy `.github/eip-self-test/fix-policy.yml` (AI fix command on, at most one file, 10 changed lines and 0.25 USD per run) and the Anthropic key only |
| `verify` | `actions: read`, `pull-requests: read` | Downloads `fix-proposals.json` by the artefact id that `propose` set and checks its run and SHA-256 checksum, then checks that exactly one AI fix suggestion is on the pull request (on `greeting.js`, at the head commit), that the `Jenkinsfile` finding was refused with `path-denied` (a file the fix command never changes) and that EIP's reply is there. The result is a table in the job summary |
| `cleanup` | `contents: write`, `pull-requests: write` | Always runs, also after a failure: closes the fixture pull request and deletes the fixture branch. It touches no other branch |

**Why an App opens the pull request.** GitHub starts no workflow for a pull request opened with the workflow's own token, and the fix command reads only the findings of a real completed review run. The App's token has Pull requests write on this repository only; the workflow's own token creates the branch.

**Set up once.**

1. Create a GitHub App with the repository permission Pull requests: Read and write and nothing else, and install it on this repository only.
2. Create the environment `eip-fix-self-test` (repository settings, Environments) and allow only the default branch to deploy to it. That branch rule is the control that keeps the App's key away from a copy of the workflow edited on another branch: a job on any other branch cannot read the environment's secrets. You can also add required reviewers; each run then asks for approval twice, because both the `fixture` job and the `propose` job use the environment.
3. Add the environment secrets `FIX_SELF_TEST_APP_CLIENT_ID` (the App's client ID) and `FIX_SELF_TEST_APP_PRIVATE_KEY` (a private key of the App).
4. The AI key is `ANTHROPIC_API_KEY`: an environment secret of `eip-fix-self-test` when it has one, otherwise the repository secret that `eip-review.yml` uses.

**Run it.**

```bash
gh workflow run eip-fix-self-test.yml --ref master -f eip-version=v1.11.0
```

If the check that the fix for `greeting.js` was accepted fails, read the reason in the summary table first: the AI model's answer can vary from run to run, so one failure can be model variance rather than a bug. Run it again before you look for a fault.

A run pays for the fix call, plus the advisory AI review of the fixture pull request when `ai.enabled` is true in `.github/eip/policy.yml` (that review can add a repair call when the model's reply is not valid JSON). `ai.maxCostPerRun` stops each run before a call whose estimated cost would take it over 0.25 USD. The estimate uses planning rates, not the provider's bill, so set a spending limit with the provider for a hard cap.

## Not covered yet

- The command has not run live yet. The [live self-test](#live-self-test) exercises its proposal path once the App and the environment are set up, but not the `issue_comment` trigger. See [Verification status](verification-status.md).

## Verification

`test_eip_fix_command.py` covers the parser, eligibility, every refusal of the check, the repeat marker, the repeat check of `propose` (a reply, or a claim of another unfinished run of the same caller workflow, refuses before anything is downloaded), the artefact checks, the base policy, the `.git` folder, the Review Host call and the reply paths with the real renderer, and gives every Review Host reason code a label. `test_eip_fix_self_test.py` and `test_fix_self_test_workflow.py` cover the [live self-test](#live-self-test): its fixture, wait, checks and cleanup, and that its jobs keep the permissions and environment values of `eip-fix-command.yml`. `test_fix_command_workflow.py` covers the workflow's trigger, permissions, AI secrets in one step only, the prebuilt binary, the checkout, the concurrency group, the claim upload before the model call, environment-only inputs and the caller template. `FixCommandTests` and `PolicyLoaderAutofixTests` (.NET) cover the `ai.autofix` keys: the refusals `autofix-disabled` and `no-secret-patterns` before any call, the limits taken from the policy and kept within the hard maximums, `ciFiles`, the configuration notes, the validator and an organisation lock.
