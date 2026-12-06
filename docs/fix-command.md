# AI fix command

`/eip fix` asks an AI model to propose fixes for EIP findings on a pull request. EIP checks each proposed patch, posts the ones that fit as suggestion comments in one review, and replies with what it suggested, what it did not, and why. It pushes no commit and writes no file of the repository: the author applies a suggestion with GitHub's **Commit suggestion** button, or ignores it. The command is step 3 (proposal mode) of the [AI autofix design](design/ai-autofix.md).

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

**Eligible findings.** Only rule-based (deterministic) findings with a file and a line can go to a model. These never do, whatever the command names, and the reply lists each with its reason: secret findings and findings near a line a secret finding flags, `Blocker` findings (the highest severity), findings whose category is `Security`, findings from another scanner's results that EIP imported (ingested SARIF; SARIF is the standard results format of code scanners), findings raised by the AI reviewer, suppressed findings, and findings that already carry a rule-based fix (EIP posts those as suggestions in the review itself). The Review Host also refuses findings in files that the fix command never changes (for example under `.github/`, policy files, `CODEOWNERS`, lockfiles and files that a build or CI step runs); see [Diff limits](design/ai-autofix.md#diff-limits).

## Set up

1. **Review workflow.** The repository runs the EIP review on pull requests ([workflow template](workflow-template.yml)), so each head commit has a `findings.json` artefact.
2. **Policy.** The policy file on the default branch sets `ai.enabled: true`, the provider and model, and the allow-lists of [AI governance](ai-providers.md#governance) (`ai.allowedProviders`, `ai.allowedModels`, `ai.allowedHosts`: which providers, models and endpoint hosts may be called). See [Which policy applies](#which-policy-applies).
3. **Secrets.** Store the key of the provider that the policy names as a repository secret (the same names as for the review, see [AI providers](ai-providers.md)).
4. **Caller workflow.** Copy [`fix-command-template.yml`](fix-command-template.yml) to `.github/workflows/eip-fix-command.yml`. Pin the full commit SHA of an EIP release tag that includes `eip-fix-command.yml` (a release after 1.7.0) in `uses:` and `eip-ref`, and set `eip-version` to that tag. Every job checks that `eip-ref` is that tag's commit. The workflow downloads that release's prebuilt Review Host and verifies its checksum and its build provenance before it runs: a signed record (a GitHub attestation) that EIP's own release workflow built that exact file from that tag's commit, so a file swapped after the release is refused.
5. **Push ruleset.** Protect `.github/workflows/**` with a push ruleset, as for the baseline command ([who can run a command](baseline-decisions.md#who-can-run-a-command)): it closes the routes by which a pull request could supply its own review run.

### Inputs and secrets

| Input | Default | Meaning |
|-------|---------|---------|
| `eip-ref` | (required) | Full commit SHA of the EIP release tag that `eip-version` names. The job refuses any other commit |
| `eip-version` | (required) | Release tag, for example `v1.8.0`, whose prebuilt Review Host proposes the fixes |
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

## Which policy applies

The fix run composes three layers, as a review does, and never reads the pull request's copy of any of them:

1. **EIP's base policy** (`review-host/policy/policy.yml` of the pinned release). It holds the built-in secret patterns that redaction uses, so a credential near a finding is replaced before anything is sent to the model. If the file is missing, the command is refused (`no-eip-base-policy`) and nothing is sent.
2. **The organisation policy**, when `org-policy-repo` is set, from the commit that `org-policy-ref` pins. Keys it lists under `locked:` (for example `ai.enabled: false` or the AI allow-lists) cannot be loosened by the repository policy, so they bind `/eip fix` too. A policy that cannot be fetched stops the run.
3. **The repository policy** at the default branch's head commit when the command runs. The default branch is the reviewed source of the policy, the same trust as the pull request's base commit, but it is never older than the pull request: a maintainer who turns AI off, or narrows an allow-list, on the default branch stops the next `/eip fix` on every open pull request, including those whose base commit is older.

The design's `ai.autofix.*` keys are not read yet (step 3d of the [design](design/ai-autofix.md#rollout-steps)); until then the opt-in is the caller workflow, `ai.enabled` in the policy and the AI secrets.

## Who and when

- Only a commenter whose `permission` from the REST collaborators endpoint is `write` or `admin` (maintain reports `write`). Others, and bots and apps, get no reply.
- The pull request must be open, come from a branch of this repository and target the default branch, and its head branch must not be the default branch.
- The findings come only from a completed `pull_request` run of the review workflow on the head commit, for this pull request into the default branch, and only when the review workflow file is the same on the head commit, the run's base commit and the default branch. The lookup is the one of [`/eip explain`](eip-commands.md#explain-who-and-when) and the decision commands.
- One AI run at a time per pull request: the `propose` job has a concurrency group per pull request, so a second command's `propose` waits for the first to finish, and a running job is never cancelled. GitHub keeps only one job waiting per group, so a third command replaces a waiting second one, which then replies that its propose job did not finish (`propose-failed`). The group sits after the permission check, so only commands from commenters with write, maintain or admin permission can wait in it: a comment from anyone else ends in `check` and never displaces a maintainer's waiting run.
- One run per head commit and finding set: when EIP's reply for the same findings on the same head commit is already on the pull request, the command is refused. Push a new commit, or name other findings, to ask again.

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
| `no-base-policy` | The default branch's head commit has no readable policy file at `policy-path` |
| `no-eip-base-policy` | EIP's own base policy, with the built-in secret patterns, was not found, so no code was sent |
| `no-git-folder` | The checkout has no `.git` folder, so the Review Host could not confirm that it reads the head commit |
| `host-failed` | The Review Host stopped with an error, or refused the run; the reply says why (for example AI is off in the base policy) |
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
| `propose` | `contents: read`, `actions: read` | AI keys, in the Review Host step only; `org-policy-token` in the organisation policy checkout | Verifies and downloads the prebuilt Review Host of `eip-version`, places the three policy layers and `findings.json` (checked by artefact id, run and checksum) outside the checkout, checks out the pull request's head as data with no stored credential, and runs `ReviewHost --fix`. Uploads `fix-proposals.json` and sets its artefact id and checksum as job outputs |
| `reply` | `actions: read`, `pull-requests: write` | none | Downloads `fix-proposals.json` and `findings.json` by artefact id, checks their run and checksum, refuses when the head moved, renders the review with `render-fix-suggestions.py` and posts it with the reply |

- **No pull request code runs.** Nothing from the checkout is built, installed or run, and the Review Host is the release's verified binary, never a build from the pull request.
- **Inputs.** The comment, the inputs and every value one job passes to the next reach the scripts through environment variables only, and each is checked against a fixed pattern.
- **Model output.** The only model text that reaches the pull request is the patched lines inside a suggestion block that passed the [fix contract](design/ai-autofix.md#prompt-safety) and the renderer's checks; every other text comes from a fixed template.
- **Pinned actions and scripts.** Every action is pinned to a full commit SHA, and every job checks that the EIP scripts it runs are the commit of the `eip-version` tag.
- **File paths.** A path shown in the reply is escaped as text, so no backtick, link or mention in a file name takes effect.

## Not covered yet

- The policy keys `ai.autofix.*` of the design are not read yet (step 3d).
- The command has not run live yet; see [Verification status](verification-status.md).

## Verification

`test_eip_fix_command.py` covers the parser, eligibility, every refusal of the check, the repeat marker, the artefact checks, the base policy, the `.git` folder, the Review Host call and the reply paths with the real renderer, and gives every Review Host reason code a label. `test_fix_command_workflow.py` covers the workflow's trigger, permissions, AI secrets in one step only, the prebuilt binary, the checkout, the concurrency group, environment-only inputs and the caller template.
