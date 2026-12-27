# Self-checking AI findings (design note)

> **Status: plan.** Nothing on this page is built. It is the design note that feature 25 of the [CodeRabbit parity list](../competitor-review-2026-12.md#coderabbit-parity-ranked) asks for before any code. No `ai.selfCheck` key, claim field or verification record exists; the policy validator (`review-host/src/ReviewHost.Core/PolicyValidator.cs`) reports such a key as unknown and ignores it.

Before EIP shows an AI finding, it would check the finding's claim against the checkout and label it **confirmed**, **refuted** or **not checked**. Refuted findings are dropped and counted. Deterministic checks still decide the gate; AI findings never gate.

## Problem and user value

A model can describe code that is not there: a call that does not exist, a line it misread, a function it assumes is unguarded. Each false finding costs a reviewer time and lowers trust in the rest. A cheap, deterministic check of what the model claims removes the worst of these before anyone reads them, and tells the reviewer which findings were checked.

## What CodeRabbit does

From search results, not read: CodeRabbit has an article on "agentic code validation" in code reviews [CR1], and its Verify API reference has a setup command for a run environment [CR2]. The titles suggest that review comments are checked against the code before they are posted; what is run, and with which limits, was not confirmed.

## What EIP has today

| Existing part | What the self-check takes from it |
|---------------|-----------------------------------|
| The AI switch (`ai.enabled`, `false` in `review-host/policy/policy.yml`) | Nothing on this page runs when it is off |
| `AiFindingValidator` (`review-host/src/ReviewHost.Plugins.AI/AiFindingValidator.cs`) | A kept finding names a changed file and, when it gives a line, a line inside a changed hunk; severity at most `Major`. Properties the model adds are never read today, so the validator must change to read and bound the claims |
| `GateLogic` (`review-host/src/ReviewHost.Core/GateLogic.cs`) | AI findings are always excluded from the gate |
| `ai.minConfidence` and the `Ai` audit (`AiAudit.cs`: `FindingsReturned`, `FindingsKept`, `FindingsBelowMinConfidence`) | The pattern for dropping findings and counting what was dropped |
| `SafeFileReader` (`review-host/src/ReviewHost.Core/SafeFileReader.cs`) | Reading checkout files with size, type and symbolic link limits |
| The change call view parser (`ChangeCallViewBuilder`, `CallGraphExtractor`) | Parsed functions and resolved calls of the changed source. Today only `Build` is public: it returns the drawn diagram, or null past 8 participants or 20 messages, and parsing stops past 40 changed files. The functions (`ParsedFunction`) and call edges are internal; a public read of them, apart from the diagram's caps, would have to be added |
| `ProcessGitRunner` (`review-host/src/ReviewHost.Plugins/Skills/Dimensions/GitRunner.cs`) | A precedent for a child process with a timeout and an output cap |
| The sandbox job ([Finishing touches](finishing-touches.md#the-sandbox-job)) | Planned; the only place a command may run |

## Design

### Claims

The review prompt would ask the model to attach to each finding at most three **claims** of fixed kinds. A claim is data, never an instruction:

| Kind | What the model states | How EIP checks it |
|------|-----------------------|-------------------|
| `quote` | The exact text of the line the finding is about | The text, after white-space folding, is on that line of the checkout file |
| `calls` | Function A calls function B | The call view has that edge |
| `not-called` | Nothing in the changed files calls function A | No call edge to A in the parsed files; "not checked" when any call in them did not resolve or a cap stopped parsing |
| `defined` / `not-defined` | A symbol is or is not defined in a named changed file | The parsed functions of that file; `not-defined` is "not checked" when the file did not parse fully |
| `text-absent` | A plain string, such as a null check, does not appear in a named function | A literal search of the function's span |

A claim of any other kind, or one the parser cannot answer, is **not checked**. A finding with no claim is **not checked**.

### Two tiers

- **Tier 1, in the Review Host (first release).** Every check above is in-process: files are read with `SafeFileReader`, functions with the existing parser, and no program is started. It adds no workflow job and runs where the AI review already runs.
- **Tier 2, in the [sandbox job](finishing-touches.md#the-sandbox-job) (later).** A type check or a test command, chosen only from the trusted policy's `sandbox.commands`. The model gives only a command key: no argument, filter or test name, so it cannot change what runs. The review job would hand the AI findings to a sandbox job and post them after it, so this tier needs a workflow change.

### Outcome

- **Confirmed:** every claim checked holds. The finding shows "checked against the code".
- **Refuted:** any claim fails. Dropped from `findings.json` and the comment, counted in the audit, with its claim kind (never its text) in the record.
- **Not checked:** shown as now, with "not checked" and the reason. With `mode: drop-unconfirmed` such findings are dropped too.

## Safety and trust boundaries

- **The claims are untrusted model text.** A claim names only a changed file and, where used, a function name that matches an identifier pattern; quoted text is compared, never run or used as a pattern, and is cut to 200 characters.
- **Never from the pull request branch:** the policy (read from the base commit with `policy-source: base`), the command list and the image. With `policy-source: head` tier 2 is refused (`untrusted-policy`); tier 1 reads only files.
- **Time limit:** tier 1 shares one budget per run (default 10 seconds) and stops with "not checked" when it runs out. Tier 2 uses the sandbox limits.
- **Commands:** none in tier 1. In tier 2, only the [sandbox job](finishing-touches.md#the-sandbox-job), with its inputs, limits and residual risks.
- **No effect on the gate**, and no merge or push of any kind.

## When AI is off

There are no AI findings, so nothing is checked. The AI section would say "Self-check: not checked (AI review is off)"; with AI on and `ai.selfCheck.enabled: false`, "Self-check: not checked (self-check is off)", the same form as the change type line's AI reading (`ChangeType.AiOff` in `review-host/src/ReviewHost.Core/ChangeType.cs`).

## Configuration

```yaml
ai:
  selfCheck:
    enabled: false          # off by default
    mode: label             # label (drop refuted only) or drop-unconfirmed
    budgetSeconds: 10       # 1 to 60, tier 1
    commands: []            # tier 2: keys of sandbox.commands the model may name
```

Read with the rest of the `ai` section, so an organisation can lock it. A value that cannot be used is an Info `EIP-Config` finding and the default applies.

## Artefacts and schema impact

- Each AI finding in `findings.json` gains `Verification` (`confirmed`, `refuted`, `not-checked`) and `VerificationReason`.
- The `Ai` block of `run-summary.json` gains `SelfCheck`: claims checked, findings confirmed, refuted and not checked, time used, and whether the budget ran out.
- Both raise their minor versions in `schemas/`, with tests and entries in `review-host/VERIFICATION.md`.
- The claim field changes the review prompt, so `AICodeReviewPlugin.PromptVersion` (`review-v1`) and `PathNotesPromptVersion` (`review-v1-notes.2`, the version used with reviewer notes) both change, and the recordings under `eval/ai/recordings` are refreshed in the same pull request, as `AGENTS.md` requires.

## Workflow changes (needs owner approval)

- Tier 1: none.
- Tier 2: the sandbox job in `eip-pr-review.yml` between the review and the comment, fed by an artefact of the review job, and a self-test fixture for it.
- `check-doc-facts.py` updates if the new verification reasons are listed in the docs.

## Test plan

- **Golden cases:** a recorded reply with one true and one false `quote` claim gives one confirmed and one refuted finding; the same reply with AI off gives no AI section change.
- **Planted bugs and lies:** a finding that quotes a line that is not in the file; a `calls` claim for a call that the code makes only in a comment; a `not-called` claim when a cap stopped parsing or a call did not resolve (must be not checked, never confirmed); a tier 2 reply that adds arguments to a command key (ignored); a claim that names a file outside the diff, a path with `..` or a symbolic link; a 10,000-character quote; a claim kind that does not exist; a claim whose text asks the host to run a command.
- **Evaluation:** a `self-check` class in `eval/ai/` that scores how many false findings are refuted and how many true ones are wrongly refuted; the default `mode` changes only on that evidence.

## Pull request slices

1. This note.
2. The claim reader in `AiFindingValidator` and tier 1 checks, offline, with unit tests.
3. A public read of parsed functions and call edges from the call view parser.
4. The prompt change, the new prompt versions and refreshed recordings.
5. Records and schemas.
6. Policy keys and docs.
7. Tier 2, after the sandbox job of [Finishing touches](finishing-touches.md#the-sandbox-job).

## Open questions

| Question | Recommended default |
|----------|---------------------|
| Drop not-checked findings by default? | No: label them, until evaluation shows the claim rate is high |
| Should a refuted finding stay visible, folded? | No in the comment; yes as a count, so a reviewer knows checks ran |
| Should tier 2 run on fork pull requests? | No; a fork gets no secrets, but the sandbox still runs its code, and tier 1 is enough there |

## Out of scope

A second model call to judge the first, free-form searches chosen by the model, network lookups, and any use of the self-check in the gate.

## Sources

From search results, not read:

- [CR1] CodeRabbit blog, how agentic code validation helps with code reviews: <https://coderabbit.ai/blog/how-coderabbits-agentic-code-validation-helps-with-code-reviews>
- [CR2] CodeRabbit API reference, Verify setup command: <https://docs.coderabbit.ai/api/reference/exec-verify-setup-command.md>
