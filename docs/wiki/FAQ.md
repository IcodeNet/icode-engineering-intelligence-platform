# FAQ

[Wiki home](Home.md)

## Does our code leave our tenant?

The Review Host runs on your runner and reads the diff and working tree there. It calls out only for features you turn on: the model endpoint you choose (AI review, with a redacted diff; see [Choose your model provider](Choose-your-model-provider.md)), your Azure Blob Storage account (persistence) and the Azure DevOps API for your organisation (work-item context). It contains no telemetry code. The build downloads NuGet packages. See [Why EIP](../why-eip.md#1-it-runs-in-your-ci).

## Does AI ever block a merge?

No. Findings from the AI plugins (`AICodeReview`, `ReasoningStub`) are excluded from the gate whatever the policy says, and so are `EIP-Config` findings. A policy line `plugins.AICodeReview.advisoryOnly: false` is ignored and reported as an `EIP-Config` finding. A failed, skipped or refused AI call returns no findings and does not fail the run, whichever provider serves it.

## Can EIP tell me how careful a merge should be?

Yes. The [merge risk](Policy-cookbook.md#merge-risk) line near the top of the sticky comment gives one level, `Critical` (do not merge), `High` (merge only after a careful review), `Moderate` (a normal review is needed), `Low` (a light review is enough) or `Minimal` (nothing found), for the commit it names, with its top 3 reasons. AI findings never change it. The workflow outputs `merge-risk` and `merge-risk-sha` carry it, and [Merge automatically only at low risk](Adoption-2-Enforce.md#merge-automatically-only-at-low-risk) shows a caller job that merges at `Minimal` or `Low` only.

## Which model provider should I use?

EIP builds five: `azure-openai`, `openai`, `openai-compatible`, `anthropic` and `ollama`. One recorded run holds a live scorecard, for one model, so EIP does not rank them on review quality. Choose on where the redacted diff goes, what it costs, whether it can stay local and what your organisation allows. See [Choose your model provider](Choose-your-model-provider.md).

## Can I run AI review without sending code to a third party?

Yes, in two ways. `ollama` with a server on a self-hosted runner keeps the diff on that machine. An `openai-compatible` server inside your own network keeps it on that network. In both cases you run the model, and you choose the retention and logging. With a hosted provider, the redacted diff goes to that provider. Or turn AI off: set `ai.enabled: false`, and the deterministic checks run as before. See [Keep it local or offline](Choose-your-model-provider.md#keep-it-local-or-offline).

## What does the AI see?

The unified diff, the pull request title and body, and linked work-item text when it is on, each after redaction (`secretScan.patterns`, email addresses and IPv4 addresses become `[REDACTED:<id>]`) and truncation, plus the system prompt. Redaction cannot find a secret that no pattern matches, and it does not remove source code, names or comments. See [What is sent to the model](Adoption-4-AI-assisted.md#what-is-sent-to-the-model).

## How do I cap AI cost?

Set `ai.costPerMillionInputTokens` and `ai.costPerMillionOutputTokens` from your price list, then `ai.maxCostPerRun` as a hard stop for a run, and `ai.costBudgetPerRun` to cut a large diff before it is sent. Set a limit with the provider as well, because EIP does not count the retries that the client library makes inside one call. See [Control cost](Choose-your-model-provider.md#control-cost).

## How do I tell AI findings apart from deterministic ones?

Each finding in `findings.json` (since schema 1.3) carries `sourcePlugin`, the name of the plugin that produced it (`null` for host and configuration findings), and `advisoryOnly`. `advisoryOnly` is `true` when the finding can never affect the gate: it comes from an AI plugin, it is an `EIP-Config` finding, or its plugin is in the policy's advisory-only set. Filter on `advisoryOnly` or `sourcePlugin` rather than on the `Id` prefix. `results.sarif` carries `sourcePlugin` in each result's `properties`. A suppressed finding keeps its own `advisoryOnly` value and is shown by `isSuppressed`. A policy with `gate.advisoryOnly: true` makes the whole run advisory and does not change the per-finding value.

## What does the policy overlay do?

The effective policy is the base policy plus your repository policy. A section in your file replaces the whole base section; keys are not merged, and a missing key takes the reader's default, not the base value. Sections you leave out use the base. With an organisation policy set, the layers merge key by key instead; see [Organisation policy](Organisation-policy.md). See [Policy cookbook](Policy-cookbook.md#how-the-overlay-works).

## Which permissions does the workflow need?

The caller grants four, because a called workflow gets at most what its caller grants:

| Permission | Used for |
|------------|----------|
| `contents: read` | Checking out the pull request merge ref |
| `pull-requests: write` | The sticky comment and optional reviewer requests |
| `issues: write` | The `eip-risk-*` label |
| `security-events: write` | The SARIF upload to Code Scanning |

## What happens on pull requests from forks?

The review runs and uploads artefacts. The sticky comment, the risk label, the SARIF upload and reviewer requests are skipped, because a fork pull request has a read-only token. Secrets are not available to fork runs, so AI review and persistence do not run. An optional second workflow posts the sticky comment for fork pull requests; see [Fork pull requests](Fork-pull-requests.md).

## Can a pull request weaken its own policy?

Only if you let it. With `policy-source: base` (the default) the policy is read from the base commit, so editing the policy file does not change that pull request's own review. A pull request can still change the caller workflow, and with it `policy-source`, unless you protect the workflow. Put `.github/eip/` and the caller workflow under `CODEOWNERS` and require code owner review. See [Adoption 2](Adoption-2-Enforce.md#caution-a-pull-request-can-change-the-caller-workflow).

## Can a pull request silence its own findings?

Yes, with inline markers, unless you turn them off. An `eip-ignore:<Rule>` marker in a changed file suppresses the finding on that line before the gate, and an `eip-ignore-file: <Rule>[, <Rule>...]` marker in the first 10 lines suppresses the listed rules for the whole file, including findings that have no line, such as `ArchitectureBoundary` and `TestExpectation`. For gating, set `inlineSuppressions.enabled: false` in your repository policy. The host then ignores every marker, line and file markers alike, reports the number ignored as one Info `EIP-Config` finding, and still applies policy suppressions.

```yaml
inlineSuppressions:
  enabled: false
```

See [Policy cookbook](Policy-cookbook.md#turn-inline-markers-off-for-gating).

## How do I pin a version?

Use the same full commit SHA in `uses:` and in `eip-ref:`. The SHA is the recommended pin; the workflow also accepts the tag name, but a moved tag then moves the scripts with it. A branch name moves on every EIP commit. See [Troubleshooting](Troubleshooting.md#eip-ref-and-version-pinning).

## Does it work with a private mirror of EIP?

Yes. Set `eip-repository` to the mirror (`owner/name`) and call the mirror's workflow by its own `uses:` path. Pass `eip-repo-token` when the caller's token cannot read the mirror. A mirror that copies the upstream release assets keeps the default `eip-signer-repository`, so the upstream build provenance still verifies; a fork that builds its own releases names itself there. Verification is never skipped. The other reusable workflows (outcome, trend, delivery metrics, work items, fork comment) name the upstream repository in their own checkout, so a mirror edits that line in its copy. See [Mirrors and forks](../cross-repo-consumption.md#mirrors-and-forks) and [GitHub Enterprise Server](GitHub-Enterprise-Server.md).

## What does it cost?

GitHub Actions minutes for the review job (it has a 15-minute timeout), plus the charges of your model provider if you turn on AI review, and Azure usage in your subscription if you turn on persistence or work-item context. There is no seat licence; EIP is MIT licensed.

## Which languages does it support?

The secret scan, architecture (in `substring` mode), test expectation and cross-boundary checks work on any text file, because they match prefixes and text. The architecture check in `imports` mode reads the imports of C# (`.cs`), TypeScript and JavaScript (`.ts`, `.tsx`, `.mts`, `.cts`, `.js`, `.jsx`, `.mjs`, `.cjs`), Python (`.py`, `.pyi`) and Java (`.java`) files, and checks other files as text. The PR risk dimensions that measure complexity per function parse C# (`.cs`), TypeScript (`.ts`, `.tsx`), JavaScript (`.js`, `.jsx`), Python (`.py`) and Java (`.java`); other files still count towards size, scope and test-impact signals. Binary files and files over 1 MiB (`EIP_MAX_FILE_BYTES`) are skipped.

## Why does the architecture check not see my import?

By default (`architecture.matchMode: substring`) it checks whether a changed file contains the text in `toPrefix`, so choose text that appears in the import line, such as a package name or a path fragment. With `matchMode: imports` it reads the import statements of the file instead, ignores comments and strings, resolves relative imports and tsconfig `paths` aliases, and reports the import on its line. It does not follow project references or `extends` chains; see [Architecture boundaries](Policy-cookbook.md#architecture-boundaries).

## Can I turn a check off?

Yes: `plugins.<Name>.enabled: false`, or the section's own `enabled: false` for `secretScan`, `testExpectation`, `prRisk` and `crossRepo`. See [Policy cookbook](Policy-cookbook.md#advisory-versus-gating).

## Can one policy govern many repositories?

Yes. Set `org-policy-repo`, `org-policy-ref` and `org-policy-path` in the caller workflow: the organisation policy sits between the EIP base policy and each repository policy, and it can lock keys that a repository cannot change. See [Organisation policy](Organisation-policy.md).

## Does EIP track a finding across pull requests?

Yes, within one repository. Each finding carries a stable fingerprint, and with a baseline file each finding is `new` or `existing` and the run summary lists resolved findings (per run; on a pull request this includes baseline findings in untouched files). The reusable workflow can publish the default-branch baseline (`publish-baseline`) and supply it to pull requests (`use-baseline`), and the [trend report](Trend-report.md) records per-finding outcomes. Findings are not matched across repositories; the [fleet view](../dashboard-aggregate.md#fleet-view) of the dashboard aggregate shows a gate trend per repository.

## Where do the results go?

A sticky comment, an `eip-risk-*` label, Code Scanning annotations and up to six run artefacts. See [Why EIP](../why-eip.md#5-every-run-leaves-evidence).
