# Changelog

All notable changes to the iCode Engineering Intelligence Platform (EIP) are listed here, newest version first. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the versions are [semantic](https://semver.org/spec/v2.0.0.html).

Each release is published at <https://github.com/IcodeNet/icode-engineering-intelligence-platform/releases>. For what an adopter must or may change, read [Upgrade to 1.2](docs/upgrade-to-1.2.md).

## [Unreleased]

### Added

- **Checkout depth.** The reusable workflow takes a `fetch-depth` input (default `0`, the full history). A shallow checkout fetches the base and head commits one commit deep when it lacks them; hotspot churn then counts the history that was fetched and says so. The self-test runs a one-commit checkout. See [Checkout depth and cost limits](docs/cross-repo-consumption.md#checkout-depth-and-cost-limits).
- **PR risk time budget.** `prRisk.timeBudgetSeconds` (default `60`, `0` for no budget) bounds one PR risk run. Blast radius and hotspot churn that have not started when the budget is used up are skipped with the note `skipped (time budget)`; a skipped dimension has no weight, no finding and no effect on the gate.
- **Path exclusion.** `paths.exclude` lists globs of files that no check analyses: generated, vendored and lock files and build output. The built-in list covers `node_modules`, `dist`, `vendor` and `generated` folders, `*.lock`, `package-lock.json`, `pnpm-lock.yaml`, `*.snap` and `*.min.js`; a repository list replaces it and `[]` excludes nothing. The secret scan and ingested scanner results still see excluded files, and `secretScan.excludePaths` skips paths in the secret scan. An organisation policy can lock the key. See [Exclude paths](docs/wiki/Policy-cookbook.md#exclude-paths).
- **Per-function complexity limits.** `prRisk.warnIfFunctionCyclomaticOver`, `warnIfFunctionCognitiveOver`, `warnIfFunctionConditionalOver` and `warnIfFunctionBranchingOver` (15 each) set the limit for one function. See [Risk thresholds](docs/wiki/Policy-cookbook.md#risk-thresholds-and-critical-paths).

### Changed

- Hotspot churn reads the history of every changed file with one `git log` pass limited to 20,000 commits and 20 seconds, instead of one `git rev-list` process for each of the first 20 files. It considers every changed file, and a pass that reaches the commit cap, or a shallow checkout, says that the churn counts are lower bounds. A pass that runs past its timeout is stopped and the dimension reports `skipped (timeout)` without gating.
- Blast radius finds the changed module names on an import line with one automaton lookup instead of an alternation of every changed file name. The match timeout of its keyword pattern is two seconds, the scan reads at most 20,000 source files and stops after 10 seconds, and a capped scan says that the count is a lower bound. Which files count as importers does not change.
- Complexity findings (`PrRisk-CyclomaticComplexity`, `PrRisk-CognitiveComplexity`, `PrRisk-ConditionalLogic`, `PrRisk-BranchingLogic` and `PrRisk-NestingDepth`, from AST metrics) exist only for a function that is over its own limit, at most five per dimension, highest value first. The message states the function's value and the limit (``Function `Route` has cyclomatic complexity 21; the limit per function is 15.``) and carries no PR total. The PR total stays in the dimension summary and scores the dimension. A pull request whose functions are all within their limits has no complexity finding, whatever its total.
- With no `testFileNameRegexes`, the test expectation check recognises the test files of C#, Java, Kotlin, Scala, Python, Go, JavaScript, TypeScript and Ruby by file name; a fixture or a README under a test path is not a test. The check stays off until `testExpectation.enabled` is set.
- The files that `paths.exclude` removes take no part in PR risk (file counts, totals, hotspot, blast radius), custom rules, architecture rules, test expectation, cross-repo boundaries or AI review.

### Fixed

- The five-second limit of the hotspot git call takes effect: the output is read on another thread while the caller waits with the timeout, and git is stopped with its child processes when the time is up. A git call that never finishes cannot hold the PR risk run.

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
