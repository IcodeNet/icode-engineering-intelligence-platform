# Generated tests run in a sandbox (design note)

> **Status: plan.** Nothing on this page is built. It is the design note that feature 27 of the [CodeRabbit parity list](../competitor-review-2026-12.md#coderabbit-parity-ranked) asks for before any code. EIP runs no tests today: the changed-line coverage check only reads reports that the caller's own test job wrote (`review-host/src/ReviewHost.Plugins/Skills/ChangedLineCoverageSkill.cs`: "It never runs tests"). No `/eip tests` command or `ai.generatedTests` key exists.

On a maintainer's command, EIP would ask a model for a few test scenarios that exercise the change, run them against the pull request's code in the [sandbox job](finishing-touches.md#the-sandbox-job), and post the results: which scenarios passed, which failed and why. The tests are thrown away unless a person asks for them through [finishing touches](finishing-touches.md). Nothing here gates a merge.

## Problem and user value

A pull request can pass its own tests and still break an edge case the author did not think of. Scenarios written from the change, and actually run, give a reviewer evidence rather than a guess: "an empty list throws" is more useful when a test showed it. It is also the only parity feature that finds behaviour bugs rather than code shape.

## What CodeRabbit does

From search results, not read: CodeRabbit Verify writes test scenarios from a pull request and runs them in a sandbox; it is in beta, with a documentation page for pull requests [CR1, CR2]. Its run environment has a setup command in its API reference [CR3]. How it isolates the run was not confirmed.

## What EIP has today

| Existing part | What generated tests take from it |
|---------------|-----------------------------------|
| The `/eip fix` command (`eip-fix-command.yml`, `.github/scripts/eip-fix-command.py`) | The `issue_comment` trigger, the `check`, `propose` and `reply` jobs, `write`, `maintain` or `admin` only, fork and bot refusals, empty top-level permissions, AI keys only in `propose` |
| AI governance (`ai.allowedProviders`, `ai.allowedModels`, `ai.allowedHosts`, `ai.maxCostPerRun`, the single deadline) and `SecretRedactionService` | The model call, governed and redacted as the review call is |
| `testExpectation.stacks` in `review-host/policy/policy.yml` (`dotnet`, `node`, `python`, `java`, `go`) and `TestExpectationStacks.cs` | Which test framework a repository uses, and the test file patterns |
| The change call view parser (`ChangeCallViewBuilder`) | The changed functions the scenarios target |
| The eligibility rule ([Auto-fix eligibility](../wiki/Auto-fix-eligibility.md)): `isolatedCopy`, `testerIsNotFixer`, `autoMerge: false`, and the people-only paths | The model that writes a test never judges its result, and nothing is merged |
| The sandbox job ([Finishing touches](finishing-touches.md#the-sandbox-job)) | Planned: the only place pull request code and generated code may run |
| The [self-check](ai-self-check.md) claim kinds | Planned: a scenario names the function it targets, which is checked against the parsed source before it is run |

## Design

**Trigger.** `/eip tests`, alone on one line, with the checks of `/eip fix`: a commenter with `write`, `maintain` or `admin`, no bot, no fork, no closed pull request. An edited comment is ignored by the job's `if:`, not refused.

**Jobs.**

1. `check` (no AI key, no write): parses the command, checks the commenter and the pull request, reads the trusted policy, and lists the changed functions.
2. `propose` (AI keys only): asks the model for at most `maxScenarios` scenarios, each a test file in the repository's stack, a one-line purpose and the function it targets. The reply is parsed as JSON of file bodies; any other text is dropped. A scenario whose target is not a changed function is dropped (`target-not-changed`).
3. `sandbox`: the [sandbox job](finishing-touches.md#the-sandbox-job) of finishing touches, unchanged. Its input artefact holds the head tree and the scenario files, uploaded by `propose`. The scenario files are written only where the [generated test path rule](finishing-touches.md#generated-test-path-rule) allows, so the stack's own build picks them up (for example a new file in an existing SDK-style .NET test project folder), and the trusted `build` and `test` commands run.
4. `reply` (`actions: read`, `pull-requests: write`, as the `reply` job of [AI autofix](ai-autofix.md#isolation) has): downloads and checks the sandbox's output artefact (`actions: read`), then posts one comment from a fixed template: per scenario, passed, failed, or did not run, and the time used. For a failure it shows at most 20 lines of the runner's message, which are untrusted text: redacted, with invisible, format and control characters removed, inside a fenced code block (so no `@` mention, link or Markdown works), and cut to 2,000 characters.

**Reading a failure.** A failed scenario is a question for a person, not a finding: the test itself may be wrong. The reply says so in its first line.

## Safety and trust boundaries

- **Generated code and pull request code both run, so both are untrusted.** They run only in the [sandbox job](finishing-touches.md#the-sandbox-job), whose inputs, container, time limit, output cap and residual risks are defined there once.
- **Never from the pull request branch:** the policy, the command list, the image and the prompt. The policy is read at the default branch's head commit, as `/eip fix` reads it.
- **Allow-lists:** only the named commands run; scenario files follow the [generated test path rule](finishing-touches.md#generated-test-path-rule): new files only, in an existing test folder, with a test file name, no build file, no `..`, no symbolic link and nothing under `.github/`. That rule is an open question for the owner, so slice 6 waits for it.
- **Limits:** at most `maxScenarios` (default 5, at most 10) and 200 lines per scenario; the time and output limits are the sandbox's.
- **Output is untrusted:** the exit codes that the host takes from `docker run` decide pass or fail, as the [sandbox job](finishing-touches.md#the-sandbox-job) says.
- **Result files only label scenarios:** the machine-readable result file (a TRX file, the .NET test result format, or a JUnit XML report) and the failure text from it are the only files read from the scratch folder, with the caps listed there. They only label which scenario failed in the reply; a forged file can mislabel a scenario but cannot turn a failing run into a pass.
- **Upload:** the host stops and removes every container of the run before it uploads anything. It then uploads a folder of its own that holds `sandbox-result.json` and copies of those files under fixed names, never a path inside the scratch folder. A file over its cap is not copied at all; like a missing report, it is listed as absent, with the reason, and does not hide the verdict.
- **Checked before it is read:** the `reply` job downloads the sandbox's output artefact by the id that the sandbox job passes as a job output, and checks that it belongs to this run (`artefact-mismatch`) and that it holds exactly `sandbox-result.json` and the copies it lists (`artefact-files-mismatch`), as `apply` does in [the sandbox job](finishing-touches.md#the-sandbox-job). Only `sandbox-result.json` from it decides the outcome; the other files only label the scenarios.
- **Finishing touches run their own sandbox:** a scenario reaches finishing touches only after its own sandbox run there exits 0.
- **Logs are redacted** with `secretScan.patterns` before they reach the reply or an artefact.
- **No push, no merge, no gate.** A scenario reaches the repository only through a finishing touches pull request that a person merges.

## When AI is off

`/eip tests` is refused with `ai-disabled`, as `/eip fix` is. The review comment would say "Generated tests: not checked (AI review is off)". Nothing runs, because there are no scenarios without a model.

## Configuration

```yaml
ai:
  generatedTests:
    enabled: false        # off by default
    maxScenarios: 5       # 1 to 10
```

Trusted policy only; an organisation can lock every key. The image, commands and time limit are the `sandbox` keys of [finishing touches](finishing-touches.md#configuration). The `test` command must build the new files, for example `["dotnet", "test"]` rather than one with `--no-build`, or a `build` command must run first. Without a `test` command the command is refused with `no-sandbox-commands`.

## Artefacts and schema impact

- `generated-tests.json`: per scenario, its target, file name, outcome, duration and reason code, plus the `Ai` record fields (`Provider`, `Model`, `PromptVersion`, `PromptSha256`, tokens and cost). No file body and no prompt.
- `sandbox-result.json`, shared with [finishing touches](finishing-touches.md#artefacts-and-schema-impact).
- An artefact with the scenario files themselves, kept for the retention period so a person can ask for them through finishing touches.
- Each new file gets a schema in `schemas/`, tests and an entry in `review-host/VERIFICATION.md`. Its own prompt version, apart from `review-v1` and `fix-v1`.

## Workflow changes (needs owner approval)

- A new opt-in reusable workflow, for example `eip-tests-command.yml`, with the four jobs above, and a caller template beside `docs/fix-command-template.yml`.
- A `.github/scripts/eip-tests-command.py` for the parser, checks, reply and the cleaning of failure text.
- `check-doc-facts.py` updates for the new reason codes.
- The sandbox job of [finishing touches](finishing-touches.md#workflow-changes-needs-owner-approval), reused.
- A hand-started live self-test, like `eip-fix-self-test.yml`, on a fixture pull request.

## Test plan

- **Golden cases (offline, recorded replies):** a fixture with an off-by-one bug where one recorded scenario must fail and one must pass; a fixture with no bug where every scenario passes.
- **Planted escapes:** a scenario that opens a network connection (fails); one that reads `ACTIONS_RUNTIME_TOKEN` or `GITHUB_TOKEN` (empty); one that writes outside the scratch folder (read-only error); a fork bomb (process cap); an endless loop (time limit); 50 MB of output (cap); a scenario file named `../.github/workflows/x.yml` (refused before the run); a code comment in the pull request that asks the model to add a workflow file; a scenario that edits an existing test or adds a `conftest.py` (refused by the path rule); a test in the pull request that writes a result file claiming every scenario passed while the test command exits non-zero (the reply says the run failed); a failure message holding an `@` mention, a link, a right-to-left override character and a canary token (shown inert and redacted).
- **Evaluation:** a `tests` class in `eval/ai/` that scores how often a planted bug is caught and how often a correct change gets a failing scenario.

## Pull request slices

1. This note.
2. The scenario reply parser and file name checks, offline, with evaluation cases.
3. The result file readers (TRX and JUnit XML) with their limits.
4. The command workflow on top of the sandbox job, with structure tests.
5. Policy keys, docs and the live self-test.
6. Handing passed scenarios to finishing touches (`/eip finish tests`).

## Open questions

| Question | Recommended default |
|----------|---------------------|
| Restore packages inside the sandbox, which needs the network? | Not in the first release: the image must already hold what the tests need |
| Run on every push instead of on command? | No: cost and run time stay with a person's choice |
| Should a failed scenario become a finding? | No; a generated test can be wrong, so it stays a comment |

## Out of scope

End-to-end or browser tests, tests against live services, mutation testing, coverage gates on generated tests, and any change to the pull request's own branch.

## Sources

From search results, not read:

- [CR1] CodeRabbit Verify: <https://docs.coderabbit.ai/verify>, and its pull requests page <https://docs.coderabbit.ai/verify/pull-requests>
- [CR2] CodeRabbit blog, introducing CodeRabbit Verify: <https://coderabbit.ai/blog/introducing-coderabbit-verify>
- [CR3] CodeRabbit API reference, Verify setup command: <https://docs.coderabbit.ai/api/reference/exec-verify-setup-command.md>
