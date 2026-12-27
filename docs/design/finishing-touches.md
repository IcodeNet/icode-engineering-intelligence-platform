# Finishing touches (design note)

> **Status: plan.** Nothing on this page is built. It is the design note that feature 24 of the [CodeRabbit parity list](../competitor-review-2026-12.md#coderabbit-parity-ranked) asks for before any code. No `/eip finish` command, `ai.finishingTouches` key or sandbox job exists; the policy validator (`review-host/src/ReviewHost.Core/PolicyValidator.cs`) reports such a key as unknown and ignores it.

Finishing touches let a maintainer ask EIP for small, routine changes to a pull request (fix eligible findings, add doc comments to changed functions, and later add tests) and get them back as a **separate pull request** into the pull request's branch. A person reviews and merges it. EIP never merges it and never pushes to the default branch.

## Problem and user value

Authors spend review rounds on chores: a missing doc comment, a style finding with an obvious fix. Today EIP can only *suggest* fixes (`/eip fix`, [AI fix command](../fix-command.md)), one suggestion block per finding, and a person commits each one. A single follow-up pull request that holds every chore, checked and built in an isolated copy, saves those rounds while keeping a person at the merge.

## What CodeRabbit does

From search results, not read: CodeRabbit documents "Finishing Touches" as actions on a pull request that fix review findings, generate unit tests and docstrings (doc comments), and run custom "recipes" [CR1, CR2, CR3]. Whether its changes land as a commit or a separate pull request, and how its tests are run, was not confirmed.

## What EIP has today

| Existing part | What finishing touches take from it |
|---------------|-------------------------------------|
| `FixEligibility.Check` and `FixPaths` (`review-host/src/ReviewHost.Plugins.AI/Autofix/FixEligibility.cs`, `FixRules.cs`) | Which findings may go to a model: no secret, `Blocker`, `Security`, ingested, AI, suppressed or location-less finding, and no denied, lockfile or CI file |
| The auto-fix eligibility rule ([Auto-fix eligibility](../wiki/Auto-fix-eligibility.md), data in `review-host/policy/auto-fix-eligibility.json`) | Only further limits: `allowedRuleIds` is empty today, so **no finding is eligible for an automatic fix yet**; the rule also needs `isolatedCopy`, `buildMustPass`, `testsMustPass`, `testerIsNotFixer` and `autoMerge: false`. Nothing reads the file at run time yet; only `AutoFixEligibilityTests` does |
| The fix patch contract (`FixPatch.cs`, `FixPromptBuilder.cs`, prompt version `fix-v1`) | A strict unified-diff parser that only modifies text files and never runs `git` or any other program |
| `eip-fix-command.yml` and `.github/scripts/eip-fix-command.py` | The `issue_comment` trigger, the `check`, `propose` and `reply` jobs, empty top-level permissions, AI keys only in `propose` |
| The planned `apply` job and `pull-request` output ([AI autofix, rollout step 4](ai-autofix.md#rollout-steps)) | The App token for this repository only, the branch `eip-fixes/<pr-number>-<short-head-sha>`, and no merge call. Not built |
| The change call view parser (`ChangeCallViewBuilder` in `review-host/src/ReviewHost.Plugins/Skills/CallGraph/`) | The spans of the functions a diff changes, read with tree-sitter (a source code parser), within fixed caps on files, functions and characters |
| The decisions pull request flow ([Baseline decisions](../baseline-decisions.md)) | A precedent for EIP opening a pull request that a person merges |

## Design

**Trigger.** One command alone on one line in a pull request comment, from a commenter with `write` or `admin`, refused on forks, bots, edited comments and closed pull requests exactly as `/eip fix` refuses them:

```text
/eip finish fixes
/eip finish docstrings
/eip finish tests
```

Tick boxes in the sticky comment are left for later (see [Open questions](#open-questions)): `eip-fix-command.yml` acts only on a created comment, and a tick is an edit.

**Actions.**

- **`fixes`** runs the `/eip fix` proposal path for every finding that passes both `FixEligibility.Check` and the eligibility rule. With today's empty `allowedRuleIds` the reply says "no finding is eligible" and nothing else happens.
- **`docstrings`** asks the model for a doc comment above each public function that the change adds or alters, from the function spans of the change call view parser. A patch is accepted only when it **adds lines and removes none**, every added line is a comment in that file's language, and each block sits directly above a changed function. Any other token rejects the patch for that function (`not-comment-only`).
- **`tests`** is refused with `tests-not-built` until [generated tests](generated-tests-sandbox.md) exist; it then writes tests that passed in the sandbox.

**Output.** One branch and one pull request whose base is the pull request's head branch, from a fixed template that lists each change with its finding id or function, and each refusal with its reason. Model text never reaches a commit message or the pull request body.

### The sandbox job

The eligibility rule asks for a build and tests in an isolated copy before anything is pushed. The `apply` design in [AI autofix](ai-autofix.md#before-pushing) leaves this out because a job that runs pull request code in an `issue_comment` run can reach the Actions runtime token. This note adds a separate `sandbox` job, shared with [self-checking AI findings](ai-self-check.md) and [generated tests](generated-tests-sandbox.md):

- **Job.** `permissions: {}`, no secrets, no cache, `persist-credentials: false`, and it is not the job that wrote the patch (`testerIsNotFixer`).
- **Container.** The commands run inside `docker run` with an image named in the trusted policy and pinned by its `@sha256:` digest (the hash of the image's content, so the image cannot change under the same name), `--network none`, `--read-only` with a small writable scratch area, `--cap-drop ALL`, `--security-opt no-new-privileges`, a non-root user, and CPU, memory and process caps. No environment variable from the runner is passed in, so the runtime token stays outside. That GitHub-hosted Linux runners provide Docker is an assumption to confirm, not something EIP's code shows.
- **Commands.** Only the named commands of the trusted policy, run as argument lists with no shell. The model never chooses a command.
- **Limits.** A time limit per command (default 300 seconds, at most 1,800) and for the job, and at most 1 MB of output kept. Output is untrusted: only the exit code is read, and the kept log is redacted with `secretScan.patterns` before upload.
- **Result.** Pass only when every command exits 0. Anything else refuses the whole touch (`build-failed`, `tests-failed`, `sandbox-timeout`, `sandbox-unavailable`).

## Safety and trust boundaries

- **Never from the pull request branch:** the policy, the sandbox commands and image, the eligibility rule and the prompt. The policy is read at the default branch's head commit, as `/eip fix` reads it ([Which policy applies](../fix-command.md#which-policy-applies)); the eligibility rule from the EIP release that runs.
- **Allow-lists:** the eligibility rule's `allowedRuleIds`, the denied paths of `FixRules.cs`, the people-only paths of the rule (`auth`, `security`, `crypto`, `secret`, `credential`, `password`), and the named sandbox commands.
- **Caps:** the `ai.autofix` caps (`maxFiles`, `maxChangedLines`, `lineWindow`) apply to the whole touch; docstrings add at most 20 functions per run.
- **No automatic merge**, no auto-merge, no approval call, and no push to the default branch.

## When AI is off

With `ai.enabled: false` the command is refused with a reply that says AI is off (`ai-disabled`), as `/eip fix` does ([Turn it on in the policy](../fix-command.md#turn-it-on-in-the-policy)). The review comment would show "Finishing touches: not checked (AI review is off)". No deterministic part runs, because every action needs a model.

## Configuration

```yaml
ai:
  finishingTouches:
    enabled: false            # off by default
    actions: [fixes, docstrings]
    maxDocstrings: 20         # 1 to 50
sandbox:
  image: ghcr.io/acme-co/build-image@sha256:<64-hex>
  commands:
    build: ["dotnet", "build", "--no-restore"]
    test: ["dotnet", "test", "--no-build"]
  timeoutSeconds: 300
```

Trusted policy only, with the organisation able to lock every key. An empty `commands` map refuses every touch (`no-sandbox-commands`), because the rule needs a build and tests.

## Artefacts and schema impact

- `fix-proposals.json` and `fix-summary.json` gain an `Action` field (`fixes`, `docstrings`, `tests`) and the new reason codes; each raises its minor version in `schemas/`.
- A new `sandbox-result.json` (commands, exit codes, durations, timed out, output truncated), with its schema, tests and an entry in `review-host/VERIFICATION.md`.
- No change to `findings.json` or the gate.

## Workflow changes (needs owner approval)

Named only; none is made by this note:

- the `apply` job in `eip-fix-command.yml`, or a new `eip-finish-command.yml`;
- the `sandbox` job and its caller template, for example `docs/finish-command-template.yml`;
- an `eip-autofix` environment that holds the App secrets;
- a structure test and a hand-started live self-test like `eip-fix-self-test.yml`.

## Test plan

- **Golden cases:** a pull request with one eligible finding (once an id is allowed) and one changed public function gives one branch with two changes; the same with AI off gives the refusal.
- **Planted bugs:** a docstring patch that also edits code; a doc comment that closes the comment and adds a statement; a patch on a file named `auth_helper.py`; a model reply that names a `.github/workflows/` file; a build that hangs past its limit; a build that prints a secret-shaped canary token (`{{canary:name}}`) that must be redacted in the log; a sandbox command that tries the network.
- **Structure tests:** the sandbox job has no permissions and no secrets; AI keys appear only in `propose`.

## Pull request slices

1. This note.
2. `docstrings` validator (comment-only patch check), offline, with evaluation cases under `eval/ai/`.
3. The sandbox job, behind a hand-started self-test.
4. The `apply` job and `pull-request` output of [AI autofix](ai-autofix.md#rollout-steps), with the sandbox as the gate before the push.
5. The `/eip finish` command, policy keys and docs.
6. `tests`, after [generated tests](generated-tests-sandbox.md).

## Open questions

| Question | Recommended default |
|----------|---------------------|
| Commands or tick boxes? | Commands first; tick boxes need an `issue_comment` edited trigger and the tamper check of the [dashboard controls](../dashboard-controls.md) |
| Which ids join `allowedRuleIds` first? | None until a record of reviewed fixes exists, as the rule says |
| Does a doc comment on an `auth` path need a person? | Yes: the people-only paths apply to comments too |
| Docker on self-hosted runners? | Refuse with `sandbox-unavailable`; never fall back to running on the runner |

## Out of scope

Resolving merge conflicts, custom recipes, pushing to the pull request's own branch, changes to files the pull request does not change, and any automatic merge.

## Sources

From search results, not read:

- [CR1] CodeRabbit, Finishing Touches: <https://docs.coderabbit.ai/finishing-touches>
- [CR2] CodeRabbit, Docstrings and Unit Test Generation: <https://docs.coderabbit.ai/finishing-touches/docstrings>, <https://docs.coderabbit.ai/finishing-touches/unit-test-generation>
- [CR3] CodeRabbit blog, custom finishing touch recipes: <https://coderabbit.ai/blog/why-do-that-stuff-manually-when-you-have-custom-finishing-touch-recipes>
