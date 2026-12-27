# Finishing touches (design note)

> **Status: plan.** Nothing on this page is built. It is the design note that feature 24 of the [CodeRabbit parity list](../competitor-review-2026-12.md#coderabbit-parity-ranked) asks for before any code. No `/eip finish` command, `ai.finishingTouches` key or sandbox job exists; the policy validator (`review-host/src/ReviewHost.Core/PolicyValidator.cs`) reports such a key as unknown and ignores it.

Finishing touches let a maintainer ask EIP for small, routine changes to a pull request (fix eligible findings, add doc comments to changed functions, and later add tests) and get them back as a **separate pull request** into the pull request's branch. A person reviews and merges it. EIP never merges it and never pushes to the default branch.

## Problem and user value

Authors spend review rounds on chores: a missing doc comment, a style finding with an obvious fix. Today EIP can only *suggest* fixes (`/eip fix`, [AI fix command](../fix-command.md)), one suggestion block per finding, and a person commits each one. A single follow-up pull request that holds every chore, built and tested in an isolated copy, saves those rounds while keeping a person at the merge.

## What CodeRabbit does

From search results, not read: CodeRabbit documents "Finishing Touches" as actions on a pull request that fix review findings, generate unit tests and docstrings (doc comments), and run custom "recipes" [CR1, CR2, CR3]. Whether its changes land as a commit or a separate pull request, and how its tests are run, was not confirmed.

## What EIP has today

| Existing part | What finishing touches take from it |
|---------------|-------------------------------------|
| `FixEligibility.Check` and `FixPaths` (`review-host/src/ReviewHost.Plugins.AI/Autofix/FixEligibility.cs`, `FixRules.cs`) | Which findings may go to a model: no secret, `Blocker`, `Security`, ingested, AI, suppressed or location-less finding, none near a line a secret finding flags, and no denied, lockfile or CI file. `FixPaths.BuiltInCiFiles` also refuses build files and test files |
| The auto-fix eligibility rule ([Auto-fix eligibility](../wiki/Auto-fix-eligibility.md), data in `review-host/policy/auto-fix-eligibility.json`) | Only further limits; it never releases what the fix rules refuse. `allowedRuleIds` is empty today, so **no finding is eligible for an automatic fix yet**. The rule also needs `isolatedCopy`, `buildMustPass`, `testsMustPass`, `testerIsNotFixer` and `autoMerge: false`. Nothing reads the file at run time; only `AutoFixEligibilityTests` does |
| The fix patch contract (`FixPatch.cs`, `FixPromptBuilder.cs`, prompt version `fix-v1`) and `SecretRedactionService` | A strict unified-diff parser that only modifies text files and never runs a program, and redaction before any model call |
| `eip-fix-command.yml` and `.github/scripts/eip-fix-command.py` | The `issue_comment` trigger, the `check`, `propose` and `reply` jobs, empty top-level permissions, AI keys only in `propose`, and commenters with `write`, `maintain` or `admin` only. The job's `if:` acts only on a created comment that starts with `/eip fix`, so an edited comment is ignored, not refused |
| The planned `apply` job and `pull-request` output ([AI autofix, rollout step 4](ai-autofix.md#rollout-steps)) | The App token for this repository only, the branch `eip-fixes/<pr-number>-<short-head-sha>`, the artefact id and patch SHA-256 handed between jobs, and no merge call. Not built |
| The change call view parser (`ChangeCallViewBuilder`, `CallGraphExtractor` in `review-host/src/ReviewHost.Plugins/Skills/CallGraph/`) | Function spans read with tree-sitter (a source code parser) for C#, TypeScript, JavaScript, Python and Java (`LanguageMap.cs`). Today only `Build` is public and returns the drawn diagram or null; the spans (`ParsedFunction`, which has no visibility field) are internal, and parsing stops past 40 changed files. A public read of the changed functions' spans would have to be added |

## Design

**Trigger.** One command alone on one line in a pull request comment, with the commenter and pull request checks of `/eip fix`:

```text
/eip finish fixes
/eip finish docstrings
/eip finish tests
```

Tick boxes in the sticky comment are left for later (see [Open questions](#open-questions)): a tick is an edit, and edits are ignored.

**Actions.**

- **`fixes`** runs the `/eip fix` proposal path for every finding that passes both `FixEligibility.Check` and the eligibility rule. With today's empty `allowedRuleIds` the reply says "no finding is eligible" and nothing else happens.
- **`docstrings`** asks the model for a doc comment for each changed function that has none, from the spans above. The function's text is redacted with `secretScan.patterns` before it is sent, and a function within the `/eip fix` reach of a line or file that a secret finding flags is skipped (`not-eligible-secret`), as `FixEligibility` skips such findings. The patch must pass the [comment-only check](#comment-only-check).
- **`tests`** is refused with `tests-not-built` until [generated tests](generated-tests-sandbox.md) exist and the owner accepts the [generated test path rule](#generated-test-path-rule).

**Output.** One branch and one pull request whose base is the pull request's head branch, from a fixed template that lists each change with its finding id or function, and each refusal with its reason. Model text never reaches a commit message or the pull request body.

### Comment-only check

A docstring patch adds lines and removes none. Per language:

| Language | Accepted | Placement |
|----------|----------|-----------|
| C# | Lines starting `///` | Directly above the function's attributes, or above its first line when it has none (the usual C# convention) |
| Java, TypeScript, JavaScript | One `/** … */` block, opened on its first line and closed on its last, with no `*/` in between | Directly above the function's annotations or decorators, or above its first line when it has none (the usual Javadoc and JSDoc convention) |
| Python | One plain triple-quoted string (no `r`, `f`, `b` or `u` prefix), opened and closed in the added lines, with no other triple quote inside | The first statement of the body, at the body's indentation, only when the body has no docstring yet |

Any added line that also holds code, or any of these markers in any letter case, refuses the patch for that function (`not-comment-only`): `eip-ignore`, `nosec`, `noqa`, `eslint-disable`, `NOSONAR`, `type: ignore`, `pragma`, `@ts-ignore`, `@ts-nocheck`, `//go:build`, `//go:generate`, a `coding:` or `-*-` encoding line, and a line starting `#!`. Doc comments are text for people; none of them may change what a tool checks.

### Generated test path rule

`FixPaths.BuiltInCiFiles` refuses test files, and the eligibility rule cannot release them, because a pushed test runs in CI with the repository's secrets. **Decision proposed:** test files never go through the fix rules. They get their own, separate rule, used only by `tests`:

- new files only: never an edit, rename or deletion of an existing file;
- only inside a folder that already holds a test file of the stack at the base commit (by the `testExpectation` patterns), and with a name that matches them;
- no build file of any kind (the build-file entries of `BuiltInCiFiles`, such as `*.csproj`, `package.json`, `conftest.py` and `pytest.ini`), even a new one;
- only tests that passed in the sandbox, and never under `.github/` or a people-only path;
- the eligibility rule's `deniedSegments` still apply (folders such as `vendor`, `node_modules`, `third_party`, `generated`, `dist`, `build`, `bin`, `obj` and `migrations`), as do its denied globs for generated files and lockfiles.

This needs the owner's decision before any code (see [Open questions](#open-questions)).

### The sandbox job

The eligibility rule asks for a build and tests in an isolated copy before anything is pushed. This is the one definition of the sandbox; [self-checking AI findings](ai-self-check.md) and [generated tests](generated-tests-sandbox.md) link here.

- **Inputs.** The job checks nothing out (with `permissions: {}` it cannot read a private repository). An earlier job of the same run uploads the head tree and the patch as one artefact; `propose` passes its artefact id and SHA-256 as job outputs, and the sandbox downloads exactly that id and checks the hash, as [AI autofix](ai-autofix.md#isolation) does between `propose` and `apply`.
- **Job.** `permissions: {}`, no secrets, no cache, and not the job that wrote the patch (`testerIsNotFixer`).
- **Container.** `docker run` of a **public** image named in the trusted policy and pinned by its `@sha256:` digest (the hash of the image's content, so it cannot change under the same name), with `--network none`, `--read-only` and one writable scratch folder, `--cap-drop ALL`, `--security-opt no-new-privileges`, a non-root user, and CPU, memory and process caps. No environment variable of the runner is passed in. Private images, which need a registry credential, are not in the first release.
- **Commands.** Only the named commands of the trusted policy, as argument lists with no shell. The model never chooses or changes a command. With no network, the image must already hold the packages the build restores.
- **One time limit.** `sandbox.timeoutSeconds` (default 600, 60 to 1,800) covers every command of the run together; a command still running when it runs out is stopped. At most 1 MB of output is kept, redacted with `secretScan.patterns`.
- **Result.** The host side of the job is the only writer of `sandbox-result.json`. It takes each command's exit code (and whether it timed out) from `docker run` itself, and writes the file outside the scratch folder, with the input artefact id and SHA-256. Nothing the code in a container writes can change it. Pass only when every command exits 0; otherwise the touch is refused (`build-failed`, `tests-failed`, `sandbox-timeout`, `sandbox-unavailable`).
- **Files read from the scratch folder.** Only these, all untrusted, each read as a regular file with no symbolic link and a size cap: the TRX or JUnit XML result file of [generated tests](generated-tests-sandbox.md) (at most 16 MB, with the document type limits of `CoverageReports.cs`) and the failure text taken from it (at most 2,000 characters per scenario). They are shown to people only. **None of them decides pass or fail; the exit codes do.** Nothing else in the scratch folder is read.
- **Container lifetime.** Every container of the run is stopped and removed (`docker rm --force`) when the last command ends or the time limit runs out, before the upload step, so no process started in them is still alive while the host uploads.
- **Upload.** The host copies each of the files above that is within its cap, under fixed names that it chooses, into a folder of its own outside the scratch folder, writes `sandbox-result.json` there, and uploads that folder as one artefact. `sandbox-result.json` lists the fixed names of the copies the host made in this run. A result file that is missing, empty or over its cap is not copied at all: it is listed as absent, with the reason, and never changes the verdict. So a `fixes` or `docstrings` run, a build that fails before the tests run, or a test command that writes no report still yields a complete artefact. It never uploads a path inside the scratch folder, so a file or symbolic link that the code in a container leaves there cannot reach the artefact.
- **Checked before it is read.** The sandbox job passes the id of its output artefact as a job output. `apply` downloads exactly that artefact id into a folder of its own and checks that the artefact belongs to this run, as the input artefact is checked; otherwise nothing is pushed (`artefact-mismatch`). It then checks that the artefact holds exactly `sandbox-result.json` and the copies that file lists, each a regular file with no symbolic link and nothing else, as `check-artefact-files.sh` does for the release artefacts. Otherwise nothing is pushed (`artefact-files-mismatch`: the artefact holds a file that `sandbox-result.json` does not list, lacks one that it lists, or holds a symbolic link or anything that is not a regular file). From that artefact `apply` reads only `sandbox-result.json`; the other files are for people to see.
- **Tied to the push.** `apply` pushes only the patch whose SHA-256 the passing `sandbox-result.json` names, from the same artefact id, and only while the pull request's head is still the head SHA that `check` recorded; otherwise nothing is pushed (`head-moved`, `artefact-mismatch`).

**Residual risks.** This reverses the choice in [AI autofix, Before pushing](ai-autofix.md#before-pushing), which left out running pull request code in an `issue_comment` run. The container lowers the risk; it does not remove it:

- the Actions runtime token is still on the runner, outside the containers, so an escape could reach it and write default-branch caches (cache poisoning) or artefacts;
- a container escape through a kernel or Docker flaw is possible;
- the runner user can use Docker, which is root-equivalent on the runner, so after every container is stopped and removed the job runs only one host-side step: the upload of the host's own folder with `sandbox-result.json` and the copies listed above, as one artefact;
- the bind-mounted scratch folder is written by untrusted code, so the host never runs, sources or uploads anything from it; it only copies the listed files out of it, each only when it is within its cap, and `sandbox-result.json` is never in it.

## Safety and trust boundaries

- **Never from the pull request branch:** the policy, the sandbox commands and image, the eligibility rule and the prompt. The policy is read at the default branch's head commit, as `/eip fix` reads it ([Which policy applies](../fix-command.md#which-policy-applies)); the eligibility rule from the EIP release that runs.
- **Allow-lists:** `allowedRuleIds`, the denied paths of `FixRules.cs`, the people-only paths of the rule, and the named sandbox commands.
- **Caps:** the `ai.autofix` caps (`maxFiles`, `maxChangedLines`, `lineWindow`) apply to the whole touch; docstrings add at most `maxDocstrings` functions per run.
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
  image: docker.io/acme-co/build-image@sha256:<64-hex>
  commands:
    build: ["dotnet", "build"]
    test: ["dotnet", "test", "--no-build"]
  timeoutSeconds: 600
```

Trusted policy only, with the organisation able to lock every key. An empty `commands` map refuses every touch (`no-sandbox-commands`), because the rule needs a build and tests.

## Artefacts and schema impact

- `fix-proposals.json` and `fix-summary.json` gain an `Action` field (`fixes`, `docstrings`, `tests`) and the new reason codes, among them `artefact-files-mismatch`; each raises its minor version in `schemas/`.
- A new `sandbox-result.json` (input artefact id and SHA-256, commands, exit codes, durations, timed out, output truncated, the fixed names of the copies the host made, and each absent result file with the reason: missing, empty or over its cap), with its schema, tests and an entry in `review-host/VERIFICATION.md`.
- No change to `findings.json` or the gate.

## Workflow changes (needs owner approval)

Named only; none is made by this note:

- the `apply` job in `eip-fix-command.yml`, or a new `eip-finish-command.yml`; the job `if:` that today checks `startsWith(github.event.comment.body, '/eip fix')` would also need `/eip finish`;
- a `.github/scripts/eip-finish-command.py` (or a mode of `eip-fix-command.py`) for the parser, checks and reply;
- the `sandbox` job and a caller template, for example `docs/finish-command-template.yml`;
- an `eip-autofix` environment that holds the App secrets;
- `check-doc-facts.py` updates for the new reason codes;
- a structure test and a hand-started live self-test like `eip-fix-self-test.yml`.

## Test plan

- **Golden cases:** a pull request with one eligible finding (once an id is allowed) and one changed function gives one branch with two changes; the same with AI off gives the refusal.
- **Comment-only check:** one case per language that passes; and refusals for a doc comment that holds code after `*/`, a Python docstring with an `f` prefix or a second triple quote, and one case per marker above (`# eip-ignore`, `# nosec`, `# noqa`, `// eslint-disable-next-line`, `// NOSONAR`, `# type: ignore`, `//go:generate`, `# -*- coding: latin-1 -*-`, `#!/bin/sh`).
- **Secrets:** a changed function that holds a seeded `{{canary:name}}` token is sent redacted; a function next to a secret finding's line is skipped.
- **Planted bugs:** a patch on `auth_helper.py`; a reply that names a `.github/workflows/` file; a build that hangs past the time limit; a build that prints a canary token, redacted in the log; a sandbox command that tries the network; a head that moves between `sandbox` and `apply`; a patch hash that differs from the tested one; code in the pull request that writes a fake passing `sandbox-result.json` and a passing result file into the scratch folder while its tests fail (the host's file still records the failing exit code, and nothing is pushed).
- **Structure tests:** the sandbox job has no permissions and no secrets; AI keys appear only in `propose`.

## Pull request slices

1. This note.
2. The comment-only check, offline, with evaluation cases under `eval/ai/`.
3. A public read of changed function spans from the call view parser.
4. The sandbox job, behind a hand-started self-test.
5. The `apply` job and `pull-request` output of [AI autofix](ai-autofix.md#rollout-steps), with the sandbox result as the gate before the push. AI autofix's own `apply` ships without the sandbox, as [Before pushing](ai-autofix.md#before-pushing) says; finishing touches adds the sandbox gate to it later, for touches only.
6. The `/eip finish` command, policy keys and docs.
7. `tests`, after [generated tests](generated-tests-sandbox.md) and the owner's decision on the path rule.

## Open questions

| Question | Recommended default |
|----------|---------------------|
| Accept the separate [generated test path rule](#generated-test-path-rule)? | Owner decision. Until then `tests` stays refused |
| Commands or tick boxes? | Commands first; tick boxes need an `issue_comment` edited trigger and the tamper check of the [dashboard controls](../dashboard-controls.md) |
| Which ids join `allowedRuleIds` first? | None until a record of reviewed fixes exists, as the rule says |
| Does a doc comment on an `auth` path need a person? | Yes: the people-only paths apply to comments too |
| Private sandbox images? | Later, with the registry credential used only by the pull step outside the container |
| Docker on self-hosted runners? | Refuse with `sandbox-unavailable`; never fall back to running on the runner. That GitHub-hosted Linux runners provide Docker is an assumption to confirm |

## Out of scope

Resolving merge conflicts, custom recipes, pushing to the pull request's own branch, changes to files the pull request does not change, and any automatic merge.

## Sources

From search results, not read:

- [CR1] CodeRabbit, Finishing Touches: <https://docs.coderabbit.ai/finishing-touches>
- [CR2] CodeRabbit, Docstrings and Unit Test Generation: <https://docs.coderabbit.ai/finishing-touches/docstrings>, <https://docs.coderabbit.ai/finishing-touches/unit-test-generation>
- [CR3] CodeRabbit blog, custom finishing touch recipes: <https://coderabbit.ai/blog/why-do-that-stuff-manually-when-you-have-custom-finishing-touch-recipes>
