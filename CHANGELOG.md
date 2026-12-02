# Changelog

All notable changes to the iCode Engineering Intelligence Platform (EIP) are listed here, newest version first. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the versions are [semantic](https://semver.org/spec/v2.0.0.html).

Each release is published at <https://github.com/IcodeNet/icode-engineering-intelligence-platform/releases>. For what an adopter must or may change, read [Upgrade to 1.2](docs/upgrade-to-1.2.md).

## [Unreleased]

### Added

- **Fork pull request comment.** A second reusable workflow, `eip-publish-fork-comment.yml`, called from a `workflow_run` workflow, posts the sticky comment for pull requests from forks, which the review job cannot (its token is read-only). It needs `actions: read` and `pull-requests: write` only. It never checks out or runs anything from the fork: it downloads the report and run-summary artefacts of the triggering run under a 2 MB cap, reads exactly `report.md` and `run-summary.json` from them in memory (a zip with another entry, a path separator, a symbolic link or an oversize file is refused), takes the pull request from the trusted event and the API (head commit, head repository id and base repository must match) and never from an artefact, escapes the report (no HTML, no mentions, no images, no marker spoofing), takes one gate line from strictly typed fields of the run summary and updates only a marker comment of `github-actions[bot]`. It reports no check and never gates. `pull_request_target` stays unsupported. See [Fork pull requests](docs/wiki/Fork-pull-requests.md).
- **Delivery metrics.** A reusable `eip-delivery-metrics.yml` workflow and `reporting/trend/delivery.py` report pull request lead time (opened to merged), time to first review, pull request size (lines and files), merge rate, gate pass rate, suppression rate and findings per pull request, as medians and 90th percentiles per window and per week, in Markdown, a static HTML page and `delivery.json` (schema 1.0). Pull requests come from the GitHub REST API (`pull-requests: read`, which is why the workflow is separate and `eip-trend-report.yml` keeps `contents` and `actions` read only); bot pull requests and the pull requests of EIP's own reports are left out. Optional deployment and incident event files add deployment frequency and change failure rate; the report states which DORA keys it covers, which it covers by proxy and which it does not. See [Delivery metrics](docs/wiki/Delivery-metrics.md).
- **Self-hosted runners.** The reusable workflow takes a `runs-on` input (default `ubuntu-latest`; a label, or a JSON array of labels as a string such as `'["self-hosted","linux","x64"]'`) for the review job and the baseline job, so the review can reach a model server such as Ollama on your own machine. Linux runners only: a step in each job fails the run early, with a message that names the runner, when the runner is not Linux, or is not x64 while `eip-version` is set; a build from source needs .NET 10 on the runner. The documentation says why to use ephemeral, dedicated runners and to avoid self-hosted runners for public repositories. See [Self-hosted runners](docs/cross-repo-consumption.md#self-hosted-runners).
- **Policy commands.** `ReviewHost --init-policy [--profile advisory|enforce] [--output <path>] [--force]` writes a commented starter policy (`.github/eip/policy.yml` by default) with the editor-completion line, a comment and a documentation link for each section, and AI review off. The `advisory` profile sets `gate.advisoryOnly: true`; the `enforce` profile sets `failThreshold: Major`, `advisoryOnly: false` and `inlineSuppressions.enabled: false`. The command keeps an existing file unless `--force` is given and refuses an output path outside the current directory or under a symbolic link. `ReviewHost --explain-policy [--policy <path>] [--org-policy <path>]` composes the base, organisation and repository layers with the code that a run uses and prints the effective policy with the layer that set each key, the locked keys, the keys that no layer sets, the notes of the run and the AI provider and governance settings. It makes no network call, prints no environment value and hides values that look like credentials. Exit codes: 0 done, 1 refused, 2 invalid arguments. See [Quickstart](docs/quickstart.md#3-add-a-minimal-policy-one-minute) and [Policy not picked up](docs/wiki/Troubleshooting.md#policy-not-picked-up).
- **Verification status.** [Verification status](docs/verification-status.md) lists each capability with how it is verified (CI tests, the CI self-test, stub tests or not yet verified live) and the command that checks it live.
- A run-summary 1.4 fixture in the trend report tests shows that the trend report reads schema 1.4.
- **Azure DevOps token for work-item context.** The reusable workflow takes an optional `azure-devops-pat` secret (scope Work Items: Read), mapped to `EIP_AZURE_DEVOPS_PAT` for the Review Host step on pull request runs only, like the AI keys: a merge queue run and the baseline job get none. With the composite action the caller sets `EIP_AZURE_DEVOPS_PAT` in the step `env:`. With `businessContext.fetchFullContext: true` and no credential the host adds one Info `EIP-Config` note that names the variable, the secret and `az login`, loads no work items and runs every other check; a missing organisation or project adds one more note when the pull request links work items. Work-item text passes through secret redaction before an AI provider sees it, and a credential never reaches a log line or an artefact. See [Azure DevOps token](docs/cross-repo-consumption.md#9-optional-secrets-ai-and-persistence).
- **Work items from findings.** `.github/scripts/create-ado-work-items.sh` opens one Azure Boards work item per finding that is new, not suppressed and at or above `--min-severity`, tagged `eip-fp-<FingerprintV2>` (the line-independent fingerprint) so a second run, also after the code moved to another line, creates nothing. Findings with a missing or unknown severity are counted and reported; control characters in a finding's text never reach a title or a log line. `--dry-run` lists the work items without an `az` call. It is an optional step of the caller's workflow; EIP's workflows do not run it and need no permission for it. See [Azure Boards work items](docs/integrations.md#2-azure-boards-work-items-with-the-azure-devops-cli).
- **Merge queue support.** The reusable workflow also runs on `merge_group` events: it checks out the merge group head, reviews the range from the merge group's base to its head with the policy from the base commit, and gates as a pull request run does, so a ruleset that requires the EIP check with a merge queue gets a report instead of waiting. Steps that need a pull request (sticky comment, risk label, reviewer requests, fix suggestions, Code Scanning upload) are skipped. The caller template includes the `merge_group` trigger, and the composite action takes the range from the merge group. A structure test asserts that every pull request step is guarded. See [Merge queue](docs/cross-repo-consumption.md#merge-queue).
- **Artefact retention.** The reusable workflow takes an `artifact-retention-days` input (default `14`; an integer from 1 to 90) for the five review artefacts. The trend report reads 28 days by default, so a repository that runs it sets 28 or more (30 is recommended). See [Artefact retention](docs/cross-repo-consumption.md#artefact-retention).
- **Checkout depth.** The reusable workflow takes a `fetch-depth` input (default `0`, the full history; a non-negative whole number). A shallow checkout fetches the base and head commits one commit deep with the job token, which needs read access to the repository's contents, and fails with a message when a commit cannot be fetched. Hotspot churn counts the history that was fetched and says so. The composite action's policy step does the same for a shallow caller checkout. The self-test runs a one-commit checkout. See [Checkout depth and cost limits](docs/cross-repo-consumption.md#checkout-depth-and-cost-limits).
- **PR risk time budget.** `prRisk.timeBudgetSeconds` (default `25`, under the 30 seconds of `gate.pluginTimeoutSeconds`; `0` for no budget) bounds one PR risk run. Blast radius and hotspot churn that cannot run within it, or whose git call times out, are skipped and raise an Info finding, `PrRisk-DimensionSkipped`, that names the dimension and the reason. The risk score counts a skipped dimension at its own weight as unknown, with the larger of a neutral 0.5 and the average of the other dimensions, so a skip does not lower the score and a risky pull request keeps its `PrRisk-RiskScore` finding.
- **Path exclusion.** `paths.exclude` lists globs of files that no check analyses: generated, vendored and lock files and build output. The built-in list covers `node_modules`, `dist`, `vendor` and `generated` folders, `*.lock`, `package-lock.json`, `pnpm-lock.yaml`, `*.snap` and `*.min.js`; a repository list replaces it and `[]` excludes nothing. The secret scan and ingested scanner results still see excluded files, and `secretScan.excludePaths` skips paths in the secret scan. An organisation policy can lock the key. See [Exclude paths](docs/wiki/Policy-cookbook.md#exclude-paths).
- **Per-function complexity limits.** `prRisk.warnIfFunctionCyclomaticOver`, `warnIfFunctionCognitiveOver`, `warnIfFunctionConditionalOver` and `warnIfFunctionBranchingOver` (15 each) set the limit for one function. See [Risk thresholds](docs/wiki/Policy-cookbook.md#risk-thresholds-and-critical-paths).
- `run-summary.json` schema 1.4 adds `AnalysedFileCount`.
- **Analysis limits.** A cap that was reached, a part of the analysis that was skipped, a time limit that stopped work, an input that was cut (the diff sent to the AI review, a scanner file with more results than are read, a shallow history) and the files `paths.exclude` removed are now listed in an "Analysis limits" section of `report.md`, so also in the pull request comment and the job summary, and in a `Limits` array of `run-summary.json`. Each entry has `Area`, `Kind` (`cap`, `skip`, `timeout`, `truncated` or `excluded`), `Detail` and an optional `Count`. The section is absent, and `Limits` is empty, when nothing was limited. `run-summary.json` schema 1.5 adds `Limits` (additive; a reader of 1.x ignores it). See [Troubleshooting](docs/wiki/Troubleshooting.md#why-does-my-report-say-analysis-was-limited).
- **Artefact schemas.** `schemas/findings.schema.json`, `schemas/run-summary.schema.json`, `schemas/routing.schema.json` and `schemas/baseline.schema.json` are JSON Schemas (draft 2020-12) of the run artefacts, with the version in `x-eip-schemaVersion`. Contract tests check them against real writer output, and the docs facts guard checks their versions against the writers. [Artefact schemas](docs/artefact-schemas.md) explains the versioning rules: a minor version adds optional properties, a major version breaks, and readers match the major only.

### Changed

- Hotspot churn reads the history of every changed file with one `git log` pass limited to 20,000 commits and 20 seconds, with NUL-separated output so that no path is quoted. A pass that reaches the commit cap, or a shallow checkout, says that the churn counts are lower bounds. A pass that runs past its timeout is stopped with its child processes and the dimension reports `skipped (timeout)`.
- Blast radius finds the changed module names on an import line with one automaton lookup. The match timeout of its keyword pattern is two seconds, the scan reads at most 20,000 source files and stops after 10 seconds, and a capped scan says that the count is a lower bound. The same files count as importers as with the earlier alternation pattern.
- A function that is over a per-function limit raises one finding, `PrRisk-FunctionComplexity`, from AST metrics. The finding is at the function's first line and lists every metric that is over its limit (``Function `Route` is over its per-function limits: cyclomatic complexity 21 (limit 15); cognitive complexity 20 (limit 15).``), so one function never raises several findings at one line. A run reports at most five functions, the one furthest over its limits first; the dimension summaries list the functions of each dimension and how many more are over the limit. The message carries no PR total. The PR total stays in the dimension summary and scores the dimension, and the tier and score are unchanged. A pull request whose functions are all within their limits has no complexity finding, whatever its total, and the per-dimension rules `PrRisk-CyclomaticComplexity`, `PrRisk-CognitiveComplexity`, `PrRisk-ConditionalLogic`, `PrRisk-BranchingLogic` and `PrRisk-NestingDepth` come only from the per-file diff proxy, where no changed file is in a language the AST reader covers. A dimension whose analyzer is switched off adds no metric to the finding.
- A suppression or an `eip-ignore` marker that names one of the per-dimension ids `PrRisk-CyclomaticComplexity`, `PrRisk-CognitiveComplexity`, `PrRisk-ConditionalLogic`, `PrRisk-BranchingLogic` or `PrRisk-NestingDepth` does not match a complexity finding from AST metrics, because that finding has the id `PrRisk-FunctionComplexity`. Name `PrRisk-FunctionComplexity` instead. The per-dimension ids still apply to the per-file diff proxy.
- With no `testFileNameRegexes`, the test expectation check recognises the test files of C#, Java, Kotlin, Scala, Python, Go, JavaScript, TypeScript and Ruby by file name; a fixture or a README under a test path is not a test. The check stays off until `testExpectation.enabled` is set.
- The files that `paths.exclude` removes take no part in PR risk (file counts, totals, hotspot, blast radius), custom rules, architecture rules, test expectation, cross-repo boundaries or AI review.
- Complexity finding messages and anchors differ from earlier versions (the id, the text, and a line at the function instead of the file), and a finding's fingerprint is made from its message. With `gate.newFindingsOnly`, expect a one-time baseline reset: old baseline entries stop matching and the findings that remain appear as new. Publish the baseline again from the default branch after the upgrade (see [Baseline for new findings only](docs/cross-repo-consumption.md#10-baseline-for-new-findings-only)).
- `run-summary.json` (schema 1.4) has `AnalysedFileCount`: the changed files that the checks analysed. `ChangedFileCount` counts every changed file that the host reads, `paths.exclude` not applied, and the difference is the number of excluded files. The final line of the run prints both (`12 changed file(s), 9 analysed (3 excluded by paths.exclude)`).
- The test expectation check recognises `TestOrder.java`, `OrderTestCase.java`, Cypress `*.cy.ts` and `*.cy.js` files and JavaScript or TypeScript files under a `__tests__` folder, and does not take an interface such as `ITest.cs` for a test.

### Security

- The `security` lock preset also locks `paths.exclude`. A repository policy can no longer set `paths: { exclude: ["**"] }`, which hides every finding except the secret scan and ingested scanner results, including organisation custom rules and architecture rules. An organisation that uses `lockPresets: [security]` gets the lock with this release; a repository `paths.exclude` is then ignored and reported as a lock violation.

### Fixed

- The time limit of the hotspot git call stops the call: the output is read on another thread while the caller waits with the timeout, and git is stopped with its child processes when the time is up, so a git call that never finishes cannot hold the PR risk run.

## [1.2.0]

### Added

- **AI providers.** `ai.provider` selects `azure-openai` (on the stable OpenAI SDK), `openai`, `openai-compatible`, `anthropic` (official Anthropic SDK) or `ollama` (a local model, no key). `ai.model`, `ai.timeoutSeconds`, `ai.baseUrl`, `ai.allowedHosts`, `ai.allowPrivateNetwork` and `ai.responseFormat` configure the client. The reusable workflow maps the secrets `openai-api-key`, `ai-api-key` and `anthropic-api-key`. See [AI providers](docs/ai-providers.md) and [Choose your model provider](docs/wiki/Choose-your-model-provider.md).
- **AI governance.** `ai.allowedProviders`, `ai.allowedModels` and `ai.allowedHosts` allow-lists, an `ai.fallback` chain that runs only on a timeout, HTTP 429, HTTP 5xx or a network failure, and `ai.maxCostPerRun` as a hard cost stop. A refusal makes no call and is recorded in the `Ai` block of `run-summary.json`, including `Ai.Chain` for each provider tried. See [Governance](docs/ai-providers.md#governance).
- **AI audit and validation.** The `Ai` block of `run-summary.json` records provider, model, prompt hash, tokens (including cached input tokens), estimated cost, attempts, response format, finish reason and the validator's drop counts. `ai.minConfidence` drops low-confidence findings. A host-side validator checks every AI finding against the diff.
- **AI evaluation harness.** Fifteen labelled synthetic pull requests, offline record and replay through the real parser, validator and redaction, a scorer and scorecard, a redaction canary test for every provider and a manual live workflow under a budget. See [AI evaluation](docs/ai-evaluation.md).
- **SARIF ingest.** The `ingest:` policy section reads SARIF 2.1.0 files from scanners and reports their results as findings under one policy and gate. The reusable workflow takes an `ingest-artifacts` input. See [Ingest scanner results](docs/wiki/Ingest-scanner-results.md).
- **Baseline and new-findings-only gating.** Fingerprint v2 (no line number), a per-finding `status` of `new` or `existing`, `baseline.json`, the `gate.newFindingsOnly` policy key, and the `publish-baseline`, `use-baseline` and `baseline-retention-days` workflow inputs. See [Baseline for new findings only](docs/cross-repo-consumption.md#10-baseline-for-new-findings-only).
- **Trend report and per-finding outcomes.** A reusable trend report workflow aggregates recent runs into Markdown, a static HTML dashboard and JSON, and records fixed, suppressed and present-at-merge or close outcomes per finding in `outcomes.json`. See [Trend report](docs/wiki/Trend-report.md).
- **Import-aware architecture rules.** `architecture.matchMode: imports` reads the imports of C#, TypeScript, JavaScript, Python and Java files, resolves relative imports and `tsconfig.json` path aliases, and checks added lines. See [Architecture boundaries](docs/wiki/Policy-cookbook.md#architecture-boundaries).
- **Organisation policy.** An organisation layer between the EIP base policy and the repository policy, with `locked` keys, `lockPresets` and `lockViolation`, set by the `org-policy-repo`, `org-policy-ref` and `org-policy-path` workflow inputs, and an `Organisation` block in `run-summary.json`. The rollout kit (`tools/rollout/onboard.sh` and ruleset recipes) opens the onboarding pull request across a list of repositories and requires the EIP check. See [Organisation policy](docs/wiki/Organisation-policy.md).
- **Fix suggestions.** A custom rule with a `replacement` gives its finding a fix (`fix` in `findings.json`, `fixes` in `results.sarif`). The `suggestions` workflow input with `review.suggestions.enabled` posts the fixes as suggestion comments. See [Fixes and suggestions](docs/wiki/Policy-cookbook.md#fixes-and-suggestions).
- **Composite action.** `uses: IcodeNet/icode-engineering-intelligence-platform@<ref>` runs the verified prebuilt Review Host as one step and exposes the gate result and artefact paths as outputs. See [Use as a step](docs/cross-repo-consumption.md#13-use-as-a-step).
- **File-level suppressions.** `eip-ignore-file` markers suppress a rule for a whole file.
- **Version stamping.** The tag names the version the binary reports: `ReviewHost --version`, the run banner, `findings.json` `eip.version` and `run-summary.json` `Eip.Version` carry `<version>+<commit>`, and `results.sarif` `tool.driver.version` carries the version. A build from source reports `0.0.0-dev+<commit>`. See [Releasing](docs/releasing.md).
- **Pre-release tags.** A tag with a suffix (`v1.2.0-rc.1`) is published as a pre-release, and the release notes are the tag's section of this file.
- **Release dry run.** A workflow builds, packs, extracts and runs the release binary on a synthetic repository for every pull request that touches the release build; the release workflow runs the same check before it attests the archive.
- **Documentation.** A provider chooser, a gateway safety page and a relative-link check for the Markdown files (`.github/scripts/check-doc-links.py`) and a [security policy](SECURITY.md) with private vulnerability reporting.

### Changed

- The bootstrap engine (an empty `eip-ref`) is deprecated and prints one warning that it is not pinned and lacks the Review Host features. The inputs `test-watch-paths`, `test-file-regex`, `architecture-scan-prefixes`, `architecture-forbidden-text` and `secret-regex-overrides` are read only by that engine and are deprecated; no example sets them. See [Deprecated bootstrap engine](docs/cross-repo-consumption.md#deprecated-bootstrap-engine-and-its-inputs).
- `findings.json` has `schemaVersion` 1.4: each finding also has `fingerprintV2` and `status`, and a finding has a `fix` object only when it has a fix. `run-summary.json` has `schemaVersion` 1.3 with the additive `Ai`, `Baseline` and `Organisation` blocks.
- AI findings are capped at `Major`. A governance key that cannot be read skips AI review instead of being ignored.
- `results.sarif` sets `run.columnKind` to `utf16CodeUnits`, so every column counts UTF-16 code units.
- `SecretScan` reports the true line of a finding in the file and scans a diff that the parser could not follow as a whole. The fingerprint of a `SecretScan` finding in a modified file follows the line in the file.
- `gate.newFindingsOnly` never exempts `SecretScan` findings.
- The release workflow attaches the assets to a draft release and then publishes it.

### Fixed

- The prebuilt single-file binary loads the tree-sitter native libraries, so the AST dimensions (function-level complexity findings) are available in it. Before, the libraries were not found and the host fell back to regex analysis.

### Security

- Every `actions/checkout` step in the reusable workflows and the composite action sets `persist-credentials: false`, so no token stays in the checkout's git configuration. The fetch of the `eip-version` tag receives the token through the environment of that one command, masked first and scoped to the server URL of the run, so it also works on GitHub Enterprise Server.
- The workflow input `allow-head-policy-gating` (and the action input of the same name) is `false` by default. `policy-source: head` together with `advisory-only: false` fails early unless it is `true`, because the pull request's own policy then decides the gate. See [Cross-repo consumption](docs/cross-repo-consumption.md#4-how-the-reusable-workflow-stays-safe-across-repositories).
- Policy YAML is bounded: a layer over 50,000 nodes or 64 levels once aliases are expanded, or one with an alias inside its own anchor, is refused.
- The AI client never follows redirects, guards the endpoint against private and link-local hosts unless `ai.allowPrivateNetwork` is set, and restricts the endpoint host with `ai.allowedHosts`.
- Redaction covers the diff, the pull request title and body and work-item text before any AI call, and a redaction timeout skips the call.
- Baseline, ingest and organisation policy files are read only from a path outside the checkout, as regular files without symbolic links and under a size cap.
- Organisation policy is pinned to a full commit SHA and copied out of the checkout before the Review Host reads it.

### Fixed

- A suggestion or SARIF fix on the last line of a file without a final newline stays inside the file.
- An invalid or over-budget policy layer is refused with an Info `EIP-Config` finding instead of ending the run with an exception.
- A baseline that cannot be read adds one Info `EIP-Config` finding and the run continues with every finding marked `new`.

## [1.1.0]

### Added

- A prebuilt, checksummed Review Host with build provenance for each release, selected with the `eip-version` workflow input.
- Policy validation with a JSON Schema, a run stamp (effective policy hash, policy source, EIP version and commit) in `findings.json` and `run-summary.json`, and the workflow outputs `gate-passed`, `risk-tier` and `active-findings`.
- Custom rules in policy (`customRules`).
- `sourcePlugin` and `advisoryOnly` on each finding (`findings.json` schema 1.3).
- The `inlineSuppressions.enabled` policy switch.

### Changed

- The repository policy is read from the pull request base commit by default (`policy-source: base`).
- AI findings never gate a merge, whatever the policy says. Configuration findings never gate.
- The work-item reference and full-context options default to off.

### Security

- Untrusted text is escaped in `report.md` and the pull request comment.
- Files that a pull request controls are read through one shared safe reader, with a per-line budget for backtracking rules.
- A repository policy that is refused fails a gating run.

### Fixed

- `persistence.enabled` is honoured when a connection string is set.
- Unrecognised boolean values warn and keep the default.

## [1.0.0]

First release. See the [release page](https://github.com/IcodeNet/icode-engineering-intelligence-platform/releases/tag/v1.0.0).
