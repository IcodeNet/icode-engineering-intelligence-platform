# EIP commands

EIP reads three commands from pull request comments. All three go through one opt-in reusable workflow, `.github/workflows/eip-baseline-command.yml`, which an `issue_comment` caller starts; the caller template and the repository settings are in [Baseline decisions](baseline-decisions.md#caller-template).

| Command | Who | What happens |
|---------|-----|--------------|
| `/eip explain <finding-id>` | Anyone with read access or more | One reply that explains the finding, built from the rule catalogue in EIP and the finding's fields; no AI |
| `/eip dismiss <finding-id> <reason>` | Write, maintain or admin | A pull request that records the dismissal in the decisions file ([Baseline decisions](baseline-decisions.md)) |
| `/eip accept <finding-id>` | Write, maintain or admin | A pull request that records the acceptance in the decisions file |

A fourth command, `/eip fix [<finding-id> ...]`, asks an AI model to propose fixes that EIP posts as suggestions in one review. It runs through its own opt-in workflow, `.github/workflows/eip-fix-command.yml`, so that the three commands above never need AI secrets, and it stays off until the policy sets `ai.autofix.enabled: true`; see [AI fix command](fix-command.md).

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

## Verification

`test_eip_explain_command.py` covers the parser, the read permission gate, the lookup, fork refusal, the reduction of a finding to safe values, the reply template with hostile evidence, the rejected replies and rule coverage. `test_baseline_command_workflow.py` covers the explain job's permissions and inputs. The command has not run live yet; see [Verification status](verification-status.md).
