# EIP roadmap

The iCode Engineering Intelligence Platform (EIP) roadmap is organised in four phases. Each phase builds on the one before it. Capabilities are grouped by what they make possible.

---

## Phase 1: Deterministic foundation (delivered)

The inspection engine and its place in the PR workflow.

- Review Host runtime, finding contract and gate logic
- Diff- and changed-file-scoped review context
- Parallel plugin runtime with failure isolation and timeouts
- Architecture boundary, secret scan, test expectation and PR risk plugins
- Secret pattern pack: 13 named provider patterns with their own severity and description, and a dedicated scanner through `ingest` as the recommended control, whose results are secret findings like `SecretScan` ([Secret scan](wiki/Secret-scan.md))
- Reusable GitHub Actions workflow on the merge ref, artefact upload and a single sticky PR comment
- Hardening: size limits, binary skip, pinned actions, fork safety (including a `workflow_run` publisher for the fork pull request comment, [Fork pull requests](wiki/Fork-pull-requests.md)), artefacts on failure
- Onboarding docs and a workflow template so any company's repository can adopt EIP
- A five-minute onboarding guide with a worked example, `docs/add-eip-to-your-repo.md`
- A CI self-test that runs the reusable review workflow on EIP's own pull requests and checks that the findings and run summary artefacts parse
- The review workflow runs without a token secret for a public EIP repository, using the run token instead
- `AGENTS.md` for contributors: rules, build and test commands and writing rules

## Phase 2: Enterprise trust (delivered)

What makes the output auditable and safe to rely on.

- CODEOWNERS reviewer routing (`routing.json`, optional reviewer requests)
- Policy overlay: EIP base policy plus repository overrides
- Organisation policy: a third layer between the base and the repository, read from a pinned repository commit, merged key by key, with `locked:` keys that a repository cannot change and a `lockViolation` mode (`warn` or `block`); recorded in `run-summary.json`
- Rollout kit: `tools/rollout/onboard.sh` opens the two-file onboarding pull request across a repository list (with a dry run), and a ruleset recipe requires the EIP check
- Policy read from the pull request base commit by default (`policy-source`), so a pull request cannot change the policy it is judged by
- SARIF 2.1.0 output with inline Code Scanning annotations, limited by an annotation budget: Minor and above that name a file by default, set with `report.annotations.minSeverity`, so Info findings and pull request level signals stay in the comment and the report
- Suppression engine (inline `eip-ignore` by line and `eip-ignore-file` by file, both behind the `inlineSuppressions.enabled` switch, and policy-level with expiry); `SecretScan` reports true file line numbers from the diff hunks
- Stable fingerprints for de-duplication and analytics, plus a line-independent fingerprint v2 (`eip/v2` in SARIF)
- Finding lifecycle, partly: each finding is `new` or `existing` against a baseline file (`EIP_BASELINE_PATH`), `run-summary.json` lists resolved findings, and `gate.newFindingsOnly` gates on new findings only. The reusable workflow publishes a default-branch baseline artefact (`publish-baseline`) and supplies it to pull request runs (`use-baseline`).
- Baseline decisions: each finding row carries its finding id, and the opt-in `eip-baseline-command.yml` turns a maintainer's `/eip dismiss <id> <reason>` or `/eip accept <id>` comment into a pull request that records the decision in the repository ([Baseline decisions](baseline-decisions.md)); `/eip explain <id>` replies with a deterministic explanation of the finding from a curated rule catalogue ([EIP commands](eip-commands.md)); a merged dismissal suppresses its finding in later pull request runs, read from the base commit, with an optional expiry
- Path prefixes in the boundary, test expectation and risk checks match whole path segments, so `src/app` does not match `src/application`
- Enhanced metadata (schema v1.1) and an automated test suite with a synthetic golden set
- Policy validation (unknown sections and keys and wrong types become `EIP-Config` findings) and a JSON Schema for editor completion
- Policy commands: `ReviewHost --init-policy` writes a commented starter policy (advisory or enforce profile) and `ReviewHost --explain-policy` prints the effective policy with the layer that set each key. See [Quickstart](quickstart.md#3-add-a-minimal-policy-one-minute)
- Test expectation stacks: `testExpectation.stacks` (`dotnet`, `node`, `python`, `java`, `go`) and `ReviewHost --init-policy --stack` turn the check on with the right source and test regexes for each stack, with no path prefixes
- Caller workflow change notice: the workflow and the action warn at the top of the comment and the summary, and set `caller-workflow-changed`, when a pull request changes the caller workflow, `.github/workflows/`, `.github/eip/` or the policy file (a signal for reviewers, not a control)
- Run stamp: the effective-policy SHA-256, policy source and EIP version and commit in `findings.json` and `run-summary.json`
- Workflow outputs `gate-passed`, `risk-tier` and `active-findings`, with one documented way to enforce

## Phase 3: Extensibility (delivered)

Room to grow without reworking the core.

- Skills framework (portable, testable review logic)
- Policy-driven plugin enablement and advisory-only plugins
- AI reasoning plugin framework (`IAIReviewPlugin`, stub plugin)
- Multi-assembly split (Contracts, Core, Plugins, Plugins.AI)
- Cross-repo boundary checks; work-item linkage and incident correlation hooks
- Import-aware architecture rules: `architecture.matchMode: imports` reads the import statements of C#, TypeScript, JavaScript, Python and Java files (comments and strings ignored), resolves relative imports and tsconfig path aliases, checks added lines only and reports the resolved import at its line; `substring` is the default and the fallback for other languages
- Custom rules in policy: regex rules with a path scope, severity, message, suggestion and an added-lines or whole-file scope, run with a match timeout through the same suppression, fingerprint and SARIF path as the built-in checks
- Fix suggestions: a custom rule with a `replacement` gives its finding a patch for the matched added line (`fix` in `findings.json`, `fixes` in `results.sarif`), never for a secret; with `review.suggestions.enabled` in the policy and `suggestions: true` in the workflow, the patches are posted as suggestion blocks in one review (at most 20, once per head commit, skipped for fork pull requests). See [Fixes and suggestions](wiki/Policy-cookbook.md#fixes-and-suggestions)
- SARIF ingest: the `ingest` policy section reads SARIF 2.1.0 files from the directory in `EIP_INGEST_DIR` (outside the checkout), maps scanner levels to EIP severities and reports the results as findings with a per-source advisory switch, scope and suppression setting. See [Ingest scanner results](wiki/Ingest-scanner-results.md). The `ingest-artifacts` input of the reusable workflow downloads scanner artefacts of the same run into that directory.

## Phase 4: AI and analytics (current)

Deeper signal and the data to act on it.

- AI code review (Azure AI Foundry / Azure OpenAI, OpenAI, an OpenAI-compatible server, Anthropic or Ollama), advisory only
- Provider-neutral AI client: `ai.provider` (`azure-openai`, `openai`, `openai-compatible`, `anthropic`, `ollama`), `ai.model`, `ai.timeoutSeconds`, an endpoint guard and the `ai.allowedHosts` allow-list for `ai.baseUrl`, and `ai.responseFormat` (`json-object` by default); the clients use the stable OpenAI SDK or the official Anthropic SDK, never follow redirects, and a host-side validator checks every AI finding against the diff (file, line, severity cap, text lengths); see [ai-providers.md](ai-providers.md)
- AI governance: `ai.allowedProviders` and `ai.allowedModels` (exact names or a trailing `*`) beside `ai.allowedHosts`, an `ai.fallback` chain that runs only on a timeout, HTTP 429, an HTTP 5xx status or a network failure and shares the single `ai.timeoutSeconds` deadline, and `ai.maxCostPerRun` as a hard cost stop; a refusal makes no call, adds an Info `EIP-Config` finding and records a reason, and `Ai.Chain` in `run-summary.json` records each provider tried; see [ai-providers.md](ai-providers.md#governance)
- Secret and PII redaction before AI calls, covering the diff, the pull request title and body and work-item text; cost and token budgets
- AI evaluation harness: 15 labelled synthetic pull requests (defect, clean, prompt-injection and redaction cases), record and replay through the real parser, validator and redaction, a matcher and scorer with precision, recall, injection compliance, schema validity, cost and latency, a scorecard artefact, a redaction canary test for every provider and a `workflow_dispatch` live run under a budget; the recordings in the repository are synthetic, and one recorded run holds a live scorecard for one model; see [ai-evaluation.md](ai-evaluation.md)
- AI audit block in `run-summary.json`: deployment, prompt hash and version, tokens, estimated cost from policy rates, truncation, redaction counts, finding counts, request attempts, response format, finish reason and the validator's drop counts; `ai.minConfidence` applied by the host
- Per-path AI system prompt overrides (for example a React front end and a .NET API in one repository)
- Per-path reviewer notes for the AI review (`ai.pathNotes`): a note from the base-commit policy goes into the prompt only when its glob matches a changed file, in a delimited reviewer-guidance block apart from the pull request data, redacted, within fixed limits; see [AI reviewer notes per path](wiki/Policy-cookbook.md#ai-reviewer-notes-per-path)
- Finding persistence in Azure Blob Storage
- `run-summary.json` with trend aggregates, and a reusable trend report workflow that aggregates the run summaries and findings of recent runs (gate result by week, rules, files, risk tiers, suppressions, AI status and cost) into Markdown, a static HTML dashboard and JSON, and records per-finding outcomes per pull request in `outcomes.json`; see [Trend report](wiki/Trend-report.md)
- Delivery metrics: a reusable `eip-delivery-metrics.yml` workflow that reports pull request lead time, time to first review, size, merge rate, gate pass rate, suppression rate and findings per pull request from the GitHub REST API and the run summaries, adds deployment frequency and change failure rate from supplied events, and states which DORA keys it covers; see [Delivery metrics](wiki/Delivery-metrics.md)
- A default repo-health report generator that needs only Python 3, with a workflow template that needs no pnpm and a synthetic sample report
- Reusable repo-health workflow (`eip-repo-health.yml`): adoption is one short caller file, `docs/repo-health-template.yml`; it creates its label, opens the weekly issue with the file checks in a folded section at the end, closes last week's issue and has a dry-run mode that EIP's own pull requests self-test
- Repo health report for product managers and CTOs: the weekly issue opens with a three-sentence headline and two scores with traffic lights, Delivery health and Repo hygiene, then the delivery flow (merged pull requests, cycle time in four stages with Swarmia's bands, size), the blockages (stuck pull requests and why, waiting for review, a failing default branch, dependency updates left open), quality and stability (the share of CI runs that passed first time on the default branch and on pull requests, flaky runs, reverts merged, and new EIP findings from the review results, with five quality rules in Delivery health), repeated issues and hotspots as information only (workflows failing again and again, files changed again within 14 days of a merge, hotspot files, knowledge concentration as one team-level share, recurring chores, and which permission each security alert count would need) and the file checks, every number with its 4-week average and direction, from the REST API only; the week's numbers are written as JSON (`repo-health-week.json`, [schema](repo-health-week.md)); and weekly trends: the two scores get a 4-week average and direction from the numbers stored in the report's own earlier issues, which also fill the earlier weeks the API data cannot show, and EIP findings fixed are counted on the whole default branch from its own baseline ([weekly trends](../reporting/repo-health/README.md#weekly-trends)); and at most three recommended actions after the headline, from fixed rules over the week's numbers in EIP's own priority order, each naming the number that triggered it with links, and saying for how many weeks running it was recommended ([recommended actions](../reporting/repo-health/README.md#recommended-actions)); and the file checks folded at the end under a one-line summary (the Repo hygiene score and how many checks fail), where a check can be marked "not applicable" so it neither counts nor costs points: LICENSE and CODEOWNERS by default in a private repository, and any check from a fixed list through the `not-applicable` input ([not applicable checks](../reporting/repo-health/README.md#not-applicable-checks)). See [the weekly repo health report](../reporting/repo-health/README.md).
- EIP dashboard issue, step 1: a reusable `eip-dashboard-issue.yml` workflow and its caller template keep one living status issue per repository, owned by the github-actions app, with an open "Needs you now" section and a folded repo health section, reopened when closed, pinned best effort, edited only when its content changes and never closed; see [EIP dashboard issue](dashboard-issue.md)
- EIP dashboard issue, step 2: the status issue carries the EIP dimensions read from the review caller's dashboard records (gate trend, risk, active findings, baseline debt, suppressions and dismissals, AI usage and cost, review effort and open pull requests with their gate), validated and bound to their runs with the dashboard aggregate's code, from merge queue runs or, without a merge queue, from pull request runs labelled as such, and a "Needs you now" list of what needs a person; see [How the issue reads review records](dashboard-issue.md#how-the-issue-reads-review-records)
- EIP dashboard issue, step 3: the status issue shows the EIP release the review caller pins against the latest EIP release, and setup checks (pins, the same release in every caller, the review caller's permissions, the baseline and a push ruleset on the workflow files), with an outdated pin and failed checks in "Needs you now"; see [Version currency](dashboard-issue.md#version-currency) and [Setup checks](dashboard-issue.md#setup-checks)
- EIP dashboard issue, step 4, parts 1 to 3: with `controls: true` the dashboard workflow keeps an optional controls issue of checkboxes, rendered from the default-branch facts and checked against tampering, and the opt-in `eip-dashboard-controls.yml` workflow acts on its two boxes that start a workflow (rebuild the dashboard, refresh the baseline) and replies on the issue with a link to the run; see [EIP dashboard controls](dashboard-controls.md)
- EIP dashboard issue, step 4, part 4 (setting boxes): a tick on a setting box of the controls issue (AI review on or off, advisory or gating, new findings only, finding details, the AI provider, the AI model or the hard cost stop) opens one pull request that changes only that value in the policy file, keeps its comments and order, adds one record file per tick, links an open pull request or an existing branch of the same box instead of opening another, and is merged only by a person; see [Setting boxes](dashboard-controls.md#setting-boxes)
- PR title, body and full Azure DevOps work-item context
- PR hygiene rules: opt-in `prHygiene` policy rules for the pull request title (minimum length, optional pattern), the description (not empty, minimum length, required headings and checkbox lines) and a linked issue or work item, reported as deterministic findings that gate by their severity. See [PR hygiene](wiki/Policy-cookbook.md#pr-hygiene)
- Pre-merge checks: `report.md` and the pull request comment carry a collapsed table of the enabled PR hygiene rules near the top, each with its result (pass, fail, warning or not run) and a short reason, without repeating the pull request text; see [Pre-merge checks](wiki/Policy-cookbook.md#pre-merge-checks)
- Pre-merge checks, wave 1, per-check modes: each PR hygiene rule has a `mode` of `off`, `warning` (reported, never blocks a merge) or `error` (blocks a gating run whatever its severity, marked `blocksAtAnySeverity` in `findings.json`); a policy without `mode` keeps `enabled` and gates by severity, and an organisation policy can lock a mode; see [Modes](wiki/Policy-cookbook.md#modes)
- Pre-merge checks, wave 1, merge risk: one line near the top of `report.md` and the pull request comment gives a level from `Minimal` (nothing found) to `Critical` (do not merge) for the commit it names, with its top 3 reasons; AI findings never count. `run-summary.json` (`MergeRisk`, since schema 1.10), `dashboard-record.json` (`mergeRisk`) and the workflow outputs `merge-risk` and `merge-risk-sha` carry it, and a documented caller job merges at `Minimal` or `Low` only; see [Merge risk](wiki/Policy-cookbook.md#merge-risk)
- Pre-merge checks, wave 1, linked issue state: the `prHygiene.linkedIssue` rule reads each GitHub issue a pull request closes (`Closes #123`) and checks that it exists, is open (or closed as completed when allowed), is in this repository or an allowed one and carries the required label; an issue GitHub cannot return gives no finding and an Analysis limits entry with a reason code, and the optional `issues-token` secret reads other private repositories; see [Linked issue state](wiki/Policy-cookbook.md#linked-issue-state)
- Pre-merge checks, wave 1, templates policy section: the `templates` section describes a pull request template, three GitHub issue forms (bug, feature and chore) with an "Affected areas" field, and the areas of the code (area name to path globs); it layers and locks like every section, a repository can override it through its policy or with `source: repo-file` (its own file, read at the base commit with `git show`), and `ReviewHost --render-templates <dir>` writes the files for a pull request that a person merges; see [Templates](wiki/Policy-cookbook.md#templates)
- Prebuilt Review Host: each release carries a self-contained linux-x64 binary and a linux-arm64 binary, each with a checksum, build provenance and an attested CycloneDX SBOM, and callers select it with `eip-version` to skip the build
- Analysis limits: a cap that was reached, a part that was skipped, a time limit that stopped work, an input that was cut and the files `paths.exclude` removed are listed in an "Analysis limits" section of `report.md` (so also in the pull request comment and the job summary) and in the `Limits` array of `run-summary.json` (since schema 1.5); see [Troubleshooting](wiki/Troubleshooting.md#why-does-my-report-say-analysis-was-limited)
- Call view of changed code: a deterministic Mermaid sequence diagram in `report.md` and the pull request comment, drawn from the tree-sitter parse of the changed files (C#, TypeScript, JavaScript, Python and Java), with at most 8 lifelines and 20 calls; on by default (`report.sequenceDiagram.enabled`); see [Call view of changed code](wiki/Policy-cookbook.md#call-view-of-changed-code)
- Walkthrough table: `report.md` and the pull request comment group the changed files by module, with files, lines and what changed per area, from the diff and not by AI; see [Walkthrough](wiki/Policy-cookbook.md#walkthrough)
- Related pull requests: `report.md` and the pull request comment list up to five merged pull requests of the last 90 days that touched the same files or modules, from the local git history and not by AI; see [Related pull requests](wiki/Policy-cookbook.md#related-pull-requests)
- Review details: `report.md` and the pull request comment end with a collapsed block of the commits reviewed, the files reviewed, the files skipped with their reasons and the run configuration; see [Review details](wiki/Policy-cookbook.md#review-details)
- Prompt for AI agents: `report.md` and the pull request comment carry a collapsed code block of the active findings, grouped by file and line, with a preamble that marks them as untrusted data, to paste into an AI coding agent; see [Prompt for AI agents](wiki/Policy-cookbook.md#prompt-for-ai-agents)
- Dashboard record: each run writes `dashboard-record.json`, one compact, versioned record of the run (counts, gate, risk, AI usage and, unless `dashboard.details` is false, one entry per finding with no secret text), uploaded with the other artefacts; see [Dashboard record](dashboard-record.md)
- Dashboard aggregate: a reusable `eip-dashboard-aggregate.yml` workflow, run on a schedule in an organisation's own private repository with its own read-only GitHub App, gathers the dashboard records of the listed repositories, validates each one strictly against the schema, and commits them with a per-repository `index.json`; see [Dashboard aggregate](dashboard-aggregate.md)
- Dashboard fleet view: the aggregate workflow renders `site/index.html`, one static page over the dataset with each repository's EIP version, last run and gate, risk tier, gate counts, a trend of the gate over the last trusted runs and a stale badge, under a strict Content-Security-Policy; see [Dashboard aggregate](dashboard-aggregate.md#fleet-view)
- Dashboard runs view: the aggregate writes a validated run list per repository (`runs.json`, the newest runs of the review workflow in any status), and the fleet view shows a Runs section with the queued and in-progress runs, the recent failures with links to their runs, and the time the runs were listed; it is as fresh as the aggregate's schedule, not live; see [Dashboard aggregate](dashboard-aggregate.md#runs)
- Dashboard outcomes view: the aggregate computes, per repository and for the fleet, over the records of the lookback window, the findings caught on pull requests and how many were fixed, dismissed, silenced or are still open (matched by fingerprint), the false-positive rate (dismissed divided by caught, a stand-in, not a measurement), the estimated review time and the estimated AI cost, and stores them in `index.json`; the fleet view shows them in an Outcomes section with plain-English terms and, for repositories whose records carry details, a capped list of the caught findings with their rule, severity, file, line and outcome. Time saved is not shown, because the records hold nothing that could measure it; see [Dashboard aggregate](dashboard-aggregate.md#outcomes)
- Composite action at the repository root (`uses: IcodeNet/icode-engineering-intelligence-platform@<ref>`): runs the verified prebuilt Review Host as a step and exposes the gate result and artefact paths as outputs; see [Use as a step](cross-repo-consumption.md#13-use-as-a-step). Listing it on GitHub Marketplace is a repository setting

---

## Candidates for later phases

These are not scheduled. They are ordered by theme, not priority; each organisation adopting EIP can weigh them against its own needs.

### Context and AI

| Capability | What it adds |
|-----------|--------------|
| **Repository skills as AI context** | Optionally read `.agents/skills/**` (and `AGENTS.md`) into the AI review prompt, within a character budget. See [plan-repo-skills-context.md](plan-repo-skills-context.md). |
| **MCP work-item provider** | An alternative `IWorkItemContextProvider` that uses MCP when available, with the same context shape. |
| **AI review precision** | Raise the precision of AI review, measured by the [live scorecard](ai-evaluation.md#live-results), through the prompt or a severity floor. |
| **AI autofix** | Step 3 (proposal mode) delivered: the opt-in [AI fix command](fix-command.md), `/eip fix`, asks an AI model to propose fixes for eligible rule-based findings and posts the patches that pass EIP's checks as suggestion comments on the pull request, which the author can commit with GitHub's **Commit suggestion** button; it pushes no commit. The offline evaluation cases of the fix proposal contract are in [Fix cases](ai-evaluation.md#fix-cases). Planned (step 4): an `apply` job that pushes the fix from a separate job, as a pull request into the pull request's branch by default. See [the design note](design/ai-autofix.md). |
| **Incremental review** | Step 1 delivered: the sticky comment shows, beside the full review, the commits, files and findings (new, fixed and still open by fingerprint v2) since the last reviewed commit, for information only ([Since last review](wiki/Policy-cookbook.md#since-last-review)). Planned: the `SinceLastReview` records in `run-summary.json` and `dashboard-record.json`, and an optional AI review of the delta only, off by default; the full review still decides the gate. See [the design note](design/incremental-review.md). |
| **AI human-review flag** | An optional human-review-required flag for AI findings, recorded in the AI audit block of `run-summary.json`. |

### Signal quality and visibility

| Capability | What it adds |
|-----------|--------------|
| **Finding lifecycle** | Partly delivered (new, existing and resolved against a baseline file; accept and dismiss decisions recorded by pull request in a decisions file, with dismissals that take effect). Trends across runs are in the [trend report](wiki/Trend-report.md). Per-finding outcomes (fixed, suppressed or present at merge or close, with a fix rate per rule) are in the trend report. |
| **Incident data integration** | Wire incident correlation to a hotspot file built from an incident tool, so PRs touching incident-prone areas are flagged. |
| **EIP dashboard issue** | Steps 1 to 3 delivered: `eip-dashboard-issue.yml` keeps one living status issue per repository with the repo health scores, the EIP dimensions from the dashboard records (gate trend, risk, findings, baseline debt, suppressions, AI usage and cost, review effort, open pull requests), the EIP version currency and setup checks, edited in place only when its content changes; the repo health score uses the weekly report's [not applicable](../reporting/repo-health/README.md#not-applicable-checks) rules and `not-applicable` input; see [EIP dashboard issue](dashboard-issue.md). Step 4, parts 1 to 3 delivered: the optional controls issue and the boxes that start a workflow (rebuild the dashboard, refresh the baseline); see [EIP dashboard controls](dashboard-controls.md). Step 4, part 4 partly delivered: every setting box opens a one-change policy pull request; see [Setting boxes](dashboard-controls.md#setting-boxes). Planned: the counts from the baseline decisions file, and the upgrade box of the controls issue. See [the design note](design/eip-dashboard-issue.md). |
| **Pre-merge checks, wave 1** | Planned: a template-aware description check, a check that the PR template and issue forms in a repository match the `templates` policy section, with a pull request from the rollout kit or the controls issue that writes them, a deterministic out-of-scope check, a one-PR `/eip override` for a check (the per-check modes `off`, `warning` and `error`, the linked issue state check, the merge risk line and the `templates` policy section with `ReviewHost --render-templates` are delivered in Phase 4), `/eip recheck` with a local rule dry run, and opt-in GitHub check runs per pre-merge check. See [the design note](design/pre-merge-checks-wave-1.md). |
| **Suggested fixes** | Partly delivered: custom rules with a `replacement` carry a patch and can post it as a suggestion on the pull request. Remaining: patches for built-in rules where the fix is exact. |

### Scale and ecosystem

| Capability | What it adds |
|-----------|--------------|
| **Dynamic plugin loading** | Load plugins from a path or manifest at run time. |
| **Other CI platforms** | Run the same host and artefacts from Azure DevOps Pipelines or GitLab CI. |
| **Compliance and access control** | Audit log of policy changes and gate overrides; access control for any dashboard or API. |

---

## How to use this page

When a candidate is scheduled, describe its scope in a PR, add a verification section to [review-host/VERIFICATION.md](../review-host/VERIFICATION.md), and move it into the phase it belongs to once delivered.
