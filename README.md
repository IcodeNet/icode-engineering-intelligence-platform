# iCode Engineering Intelligence Platform (EIP)

<p align="center">
  <img src="docs/images/eip-tower.svg" width="760" alt="EIP as a tower: iCode's AI head at the top, a face of light and circuitry, above four floors of rooms for checks, gates, repositories and reports. Signals travel from EIP to every room and back.">
</p>

[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/IcodeNet/icode-engineering-intelligence-platform/badge)](https://scorecard.dev/viewer/?uri=github.com/IcodeNet/icode-engineering-intelligence-platform)

The iCode Engineering Intelligence Platform (EIP) is a GitHub-native engineering quality and governance system.
It builds deterministic inspection, policy enforcement and optional AI-assisted reasoning into the pull request lifecycle of any company's repositories.

EIP is not a bot.
It is an extensible inspection runtime and policy engine.

---

## Purpose

Modern engineering teams cannot rely on manual review alone to protect architecture, enforce standards and prevent regressions.

EIP provides:

* Deterministic rule enforcement
* Structured PR findings
* Merge gating via native GitHub checks
* Reviewer routing via ownership rules (CODEOWNERS)
* Optional AI-assisted deep reasoning (advisory only)
* An extensible plugin architecture

The objective is simple:

> Increase delivery velocity while strengthening engineering discipline.

---

## What a review looks like

EIP posts one sticky comment on every pull request and updates it on each push. The images below are rendered from real comments: the first two from the [Icode Workshop](https://github.com/IcodeNet/Icode-workshop), which runs EIP in advisory mode ([the run's PR](https://github.com/IcodeNet/Icode-workshop/pull/67)), and the third from EIP reviewing one of its own pull requests.

**The PR comment:** risk label, why the PR got that risk level, and the findings, each with a file link and a suggestion.

<p align="center">
  <img src="docs/images/report-pr-comment.png" width="720" alt="EIP sticky PR comment: an eip-risk-low label, an explanation that the risk level comes from deterministic PR signals with PrRisk-HotspotChurn triggered, and one Info finding on README.md, a file with 15 commits in 90 days, with a suggestion to prioritise review.">
</p>

**Risk dimensions:** each PR is scored on 14 deterministic dimensions, from files touched and complexity to ownership spread, hotspot churn and public interface changes.

<p align="center">
  <img src="docs/images/report-dimensions.png" width="720" alt="EIP risk dimensions table: risk tier Low, risk score 25 of 100, with a score, a Low, Medium or Critical level and a one-line summary for each of 14 dimensions, including NestingDepth Medium, OwnershipDispersion Medium and HotspotChurn Critical.">
</p>

**Findings on code:** complexity findings name the file, line and function, with the measured value and the policy threshold. The first four of twelve findings are shown.

<p align="center">
  <img src="docs/images/report-findings.png" width="720" alt="EIP findings list: four Minor PrRisk findings on BlastRadiusAnalyzer.cs at lines 61 and 131, reporting conditional and branching logic above their thresholds for the functions EstimateImporterCount and EnumerateWorkspaceFiles, each with a suggestion to split the function and add focused tests.">
</p>

Each run uploads `findings.json` and `report.md`, and can also upload `results.sarif` (shown as Code Scanning annotations on the diff), `routing.json` and `run-summary.json`. See [Artefacts](#artefacts).

---

## Why EIP for enterprises

Your code stays in your tenant, rules decide while AI only advises, policy is code you review, results appear in native GitHub surfaces, every run leaves evidence and the licence is MIT with no seat fee. [Why EIP for enterprises](docs/why-eip.md) states each property, names the file that backs it and shows how to verify it. The staged adoption path is in the [wiki](docs/wiki/Home.md).

---

## Architecture overview

```
Pull Request
    ↓
GitHub Actions
    ↓
Review Host runtime (.NET)
    ↓
Plugins (deterministic + AI)
    ↓
Findings artefacts (JSON / Markdown / SARIF / run summary)
    ↓
Native GitHub checks, Code Scanning annotations and a sticky PR comment
    ↓
Integrations: gh CLI issues, Azure DevOps work items, follow-on workflows, dashboards
```

Execution stays GitHub-native.
Inspection stays modular.
Communication stays structured.

---

## Core principles

### Deterministic first

Static inspection rules form the foundation.
AI augments reasoning; it does not replace enforcement.

### Diff-scoped intelligence

Full repository visibility, targeted analysis of the changed areas.

### Governance by policy

Rules and thresholds are declarative and version-controlled.

### Extensible plugin runtime

Inspection capabilities are modular and composable.

### Merge safety

Blocking is reserved for high-confidence violations. Rollout starts advisory-only.

---

## Core components

### 1. Review Host

A .NET runtime responsible for:

* Loading repository context and policy
* Computing diffs
* Running plugins in parallel, with failure isolation and timeouts
* Aggregating findings, applying suppressions and computing fingerprints
* Enforcing gate policy
* Writing artefacts

### 2. Plugin system

Each plugin implements a strict contract and returns structured findings.

Built-in checks:

* Architecture boundary enforcement
* Secret detection
* Custom rules written in policy (regex rules with a path scope, severity and suggestion)
* Action pinning (opt-in): a GitHub Actions reference in a changed workflow or composite action file that names a tag or branch instead of a full commit SHA (the commit's full 40-character id); see [Action pinning](docs/wiki/Policy-cookbook.md#action-pinning)
* Dependency review (opt-in): the packages a pull request adds, removes or changes in its npm, NuGet, pip, Poetry or uv lockfiles, checked against allowed and denied licences and denied packages; see [Dependency review](docs/wiki/Policy-cookbook.md#dependency-review)
* AI use inventory (opt-in, Info only): a changed file that adds an import of an AI provider's SDK (software development kit) or its package, a model name such as `gpt-4o`, or an MCP (Model Context Protocol) server configuration such as `.mcp.json`; see [AI use inventory](docs/wiki/Policy-cookbook.md#ai-use-inventory)
* Test expectations
* Changed-line coverage (opt-in): the share of the pull request's added or changed executable lines that your tests ran, read from a coverage report your test job already wrote (Cobertura XML or LCOV), with a minimum that can gate; see [Changed-line coverage](docs/wiki/Policy-cookbook.md#changed-line-coverage)
* API contract and interface-change risk (part of PR risk)
* PR risk dimensions (size, complexity, blast radius, test impact and more)
* Cross-repo boundaries
* Work-item linkage and incident correlation (advisory)
* Pre-merge checks on the pull request: title, description, linked work item, linked issue state, changes in scope and docstring coverage (how many changed functions have a doc comment; opt-in, off by default), each `off`, `warning` or `error`, with a merge risk line (one of five levels from Minimal to Critical, saying how careful the merge should be, from the PR risk tier, the findings and these checks) and template drift (whether the repository's pull request template and issue forms match the policy's, shown as an Info note that never blocks a merge); see [Pre-merge checks](docs/wiki/Policy-cookbook.md#pre-merge-checks)
* AI code review (advisory only, never gates)

### 3. Policy engine

Controls:

* Severity thresholds
* Gate behaviour (advisory or blocking)
* Enforcement modes per plugin
* Architectural rules
* Risk scoring

### 4. Native GitHub publishing

* PR comments (one sticky comment, updated in place)
* Workflow status checks
* Branch protection gating
* SARIF upload for inline Code Scanning annotations
* CODEOWNERS-based reviewer routing

### 5. Integrations

Every run produces a machine-readable run summary, so findings can flow wherever a team already works:

* **GitHub CLI (`gh`)**: turn findings into GitHub issues, labels and comments.
* **Azure DevOps CLI (`az boards`, `az devops`)**: turn findings into Azure Boards work items and link them back to the PR.
* **GitHub Actions**: hook follow-on workflows into each run (artefacts, outcomes, trend reports).
* **Dashboards**: `run-summary.json` (and optional Azure Blob persistence) feeds any dashboard.
* **n8n (optional extra)**: for teams that already run n8n, the same artefacts can drive n8n workflows.

See [docs/integrations.md](docs/integrations.md).

### 6. Reporting

The [Reporting module](reporting/README.md) holds scheduled reports that run in a target repository and never block a PR:

* **Weekly repo health report** ([reporting/repo-health](reporting/repo-health/README.md)): a reusable workflow, `eip-repo-health.yml`, called from a short caller file ([docs/repo-health-template.yml](docs/repo-health-template.yml)), that opens a GitHub issue each week with a three-sentence headline, two scores (Delivery health and Repo hygiene) each with its 4-week average and direction, at most three recommended actions, then the delivery flow, the blockages, quality and stability (CI pass rate, flaky runs, reverts, new EIP findings), repeated issues and hotspots, the file checks in a folded section at the end (with LICENSE and CODEOWNERS not applicable in a private repository by default), and the week's numbers as JSON, and closes last week's. The 4-week averages and directions, the recommended actions, repeated issues and hotspots, the folded file checks and the not applicable checks need 1.10.0 or later.
* **Daily delivery digest** ([reporting/daily-delivery-digest](reporting/daily-delivery-digest/README.md)): PRs merged in the last 24 hours, enriched with Azure DevOps work items and AI summaries for product managers, posted as a Teams Adaptive Card through Power Automate.
* **Playbook** ([reporting/WORKFLOWS_POWER_AUTOMATE_TEAMS_PLAYBOOK.md](reporting/WORKFLOWS_POWER_AUTOMATE_TEAMS_PLAYBOOK.md)): how to wire GitHub Actions to Power Automate and Teams.

* **Delivery metrics** ([docs/wiki/Delivery-metrics.md](docs/wiki/Delivery-metrics.md)): a reusable workflow, `eip-delivery-metrics.yml`, that reports pull request lead time, time to first review, size, merge rate, gate pass rate, suppression rate and findings per pull request, and says which DORA keys it covers. It needs `pull-requests: read`, so it is separate from the trend report.
* **EIP dashboard issue** ([docs/dashboard-issue.md](docs/dashboard-issue.md)): a reusable workflow, `eip-dashboard-issue.yml`, called from a short caller file ([docs/dashboard-issue-template.yml](docs/dashboard-issue-template.yml)), that keeps one living status issue per repository with the repo health scores and the EIP review dimensions (gate trend, risk, findings, baseline debt, AI cost, review effort and open pull requests) and edits it in place only when its content changes.
* **Trend report** ([docs/wiki/Trend-report.md](docs/wiki/Trend-report.md)): a reusable workflow, `eip-trend-report.yml`, that aggregates the run summaries and findings of recent runs into a Markdown report, a static HTML dashboard and a JSON file. A sample is in [docs/samples](docs/samples).

---

## Repository structure

```
/review-host
    /src
        /ReviewHost              # Main console app
        /ReviewHost.Contracts    # Finding, Severity, IReviewPlugin, IAIReviewPlugin, IReviewSkill
        /ReviewHost.Core         # GateLogic, PolicyLoader, PluginRunner, ArtifactWriter, SarifWriter,
                                 # SuppressionEngine, FingerprintHelper, RunSummaryWriter,
                                 # BlobPersistenceService, CodeownersParser, DiffService
        /ReviewHost.Plugins      # Deterministic plugins and the skills they delegate to
        /ReviewHost.Plugins.AI   # AI plugins (AICodeReviewPlugin, ReasoningStubPlugin)
        /ReviewHost.Tests        # xUnit tests, including the synthetic golden set
    /policy                      # Default EIP policy (base for overlay)
    /tools/BootstrapGolden       # Bootstraps or checks golden-case expectations
/.github/workflows               # Reusable review workflow, outcome recording, trend report, CI
/.github/scripts                 # Comment, baseline, ingest and outcome helpers
/docs                            # Onboarding, integrations, Azure AI setup, roadmap
/reporting                       # Reporting module: weekly repo health, daily delivery digest, trend report, Teams playbook
```

---

## Getting started

### 1. Run locally

```bash
cd review-host/src/ReviewHost
dotnet restore
dotnet run
```

Run the tests:

```bash
cd review-host
dotnet test ReviewHost.slnx
```

### 2. GitHub integration

The reusable workflow:

* Triggers on `pull_request` events in the calling repository
* Checks out the merge ref
* Runs the Review Host
* Uploads artefacts
* Publishes a consolidated PR report
* Blocks the merge if the gate threshold is exceeded (when gating is enabled)

Branch protection should require this workflow to pass.

#### Use as a step

A team that prefers a step to a reusable workflow can use the composite action at the repository root. It runs the verified prebuilt Review Host of a release inside the team's own job and exposes the gate result and artefact paths as outputs; the caller posts the comment and uploads SARIF.

```yaml
      - uses: IcodeNet/icode-engineering-intelligence-platform@<tag-commit-sha>  # v1.11.0
        with:
          eip-version: v1.11.0
```

See [docs/cross-repo-consumption.md](docs/cross-repo-consumption.md#13-use-as-a-step) for the inputs, outputs, permissions and a complete caller example.

### 3. Onboarding a repository

Any company's GitHub repository can adopt EIP by adding one workflow file and one policy file. Start with [docs/quickstart.md](docs/quickstart.md): ten minutes to a first advisory review on a pull request.

- [docs/quickstart.md](docs/quickstart.md): the canonical setup path
- [docs/add-eip-to-your-repo.md](docs/add-eip-to-your-repo.md): where each further topic is documented
- [docs/install-for-another-company.md](docs/install-for-another-company.md): adopt EIP in your own company: public action or your own fork, prerequisites, signing setup, names to change, what is verified live
- [docs/cross-repo-consumption.md](docs/cross-repo-consumption.md): access, cross-organisation tokens, inputs and troubleshooting
- [docs/workflow-template.yml](docs/workflow-template.yml): copy-paste caller workflow
- [docs/wiki/Organisation-policy.md](docs/wiki/Organisation-policy.md): one policy for many repositories, locked keys, the rollout script and a ruleset recipe
- [docs/integrations.md](docs/integrations.md): issues, work items, follow-on workflows and dashboards
- [docs/baseline-decisions.md](docs/baseline-decisions.md): accept or dismiss a finding from the pull request, recorded in the repository by pull request
- [docs/eip-commands.md](docs/eip-commands.md): the `/eip` pull request commands, including `/eip explain` for a deterministic explanation of a finding
- [docs/artefact-schemas.md](docs/artefact-schemas.md): JSON Schemas of the run artefacts and the versioning rules for readers
- [docs/schema-versioning.md](docs/schema-versioning.md): the version of every artefact, what a minor and a major version allow, how long readers accept the previous major version, and how to check a version
- [docs/roadmap.md](docs/roadmap.md): roadmap phases and candidate capabilities
- [docs/verification-status.md](docs/verification-status.md): how each capability is verified today, and which paths have no live run
- [CHANGELOG.md](CHANGELOG.md): what each release adds, changes, secures and fixes
- [docs/upgrade-to-1.11.md](docs/upgrade-to-1.11.md): upgrading to release 1.11: how the new dependency review, when turned on, treats private npm packages marked `UNLICENSED`, what to check when the policy lists a plain word in `prRisk.componentPathIndicators`, how to pin the release, and a link to every other 1.11 change
- [docs/upgrade-to-1.10.md](docs/upgrade-to-1.10.md): what changes for an adopter in release 1.10 (the review result always comes from the Review Host; Actions Runner 2.327.1 or later on self-hosted runners; the merge risk line in the comment; the opt-in pre-merge checks, override, templates, recheck and check runs)
- [docs/upgrade-to-1.9.md](docs/upgrade-to-1.9.md): what changes for an adopter in release 1.9 (the redesigned repo health report and its four caller permissions, the opt-in dashboard controls issue and controls workflow, version currency and setup checks of the dashboard issue, the "Since last review" block), who must act, and how to pin it
- [docs/upgrade-to-1.8.md](docs/upgrade-to-1.8.md): what changes for an adopter in release 1.8 (the opt-in AI fix command and EIP dashboard issue, the runs and outcomes views of the dashboard aggregate, the `comment-key`, `sarif-category` and `risk-label` inputs), who must act, and how to pin it
- [docs/upgrade-to-1.7.md](docs/upgrade-to-1.7.md): what changes for an adopter in release 1.7 (the dashboard record, dashboard aggregate and fleet view, the reusable repo health workflow, the `review-workflow` input of the `/eip` commands), who must act, and how to pin it
- [docs/upgrade-to-1.6.md](docs/upgrade-to-1.6.md): what changes for an adopter in release 1.6 (findings schema 1.6, stricter policy path checks, secret handling of ingested scanners, new report blocks), who must act, and how to pin it
- [docs/upgrade-to-1.5.md](docs/upgrade-to-1.5.md): what changes for an adopter in release 1.5 (schema 1.8, comment layout, new policy keys), and how to pin it
- [docs/upgrade-to-1.4.md](docs/upgrade-to-1.4.md): what changes for an adopter in release 1.4, who must act, and how to pin it
- [docs/upgrade-to-1.3.md](docs/upgrade-to-1.3.md): what changes for an adopter in release 1.3, and how to pin it
- [docs/upgrade-to-1.2.md](docs/upgrade-to-1.2.md): what adopters may change in release 1.2, and how to pin it

---

## Artefacts

Each PR run produces:

* `findings.json`: machine-readable inspection results (schema v1.8, fingerprints v1 and v2, status, plugin outcomes)
* `report.md`: human-readable review summary
* `results.sarif`: SARIF 2.1.0 for GitHub Code Scanning inline annotations, Minor and above by default (`report.annotations.minSeverity`; the other findings stay in the comment and `report.md`)
* `routing.json`: reviewers suggested from CODEOWNERS, written on every run (`suggestedReviewers` is empty when nothing matches)
* `baseline.json`: fingerprints of the active findings; the reusable workflow uploads it from the default branch as `eip-baseline` (`publish-baseline`) and gives it to pull requests (`use-baseline`)
* `run-summary.json`: lightweight per-run digest for dashboards and integrations (schema 1.17, with an `Ai` audit block, a `Baseline` comparison, the `Limits` of the analysis, the `Cost` of the run, the `ReviewEffort` estimate (test and moved lines weighted less), the `PreMergeChecks` results (docstring coverage included), the `MergeRisk` level, the `Templates` drift of the PR template and issue forms and the `SecuritySurface` rating with its callers and operators line)
* `dashboard-record.json`: one compact record of the run for dashboards: counts, gate, risk, AI usage and, unless `dashboard.details` is false, one entry per finding (schema 1.2, [docs/dashboard-record.md](docs/dashboard-record.md))

`findings.json`, `run-summary.json`, `routing.json`, `baseline.json` and `dashboard-record.json` have published JSON Schemas in [`schemas/`](schemas/findings.schema.json); see [docs/artefact-schemas.md](docs/artefact-schemas.md) for the versioning rules and how a consumer matches versions.

These artefacts provide:

* Auditability and compliance
* Inline annotations on PR diffs (via SARIF)
* Dashboard and analytics readiness
* Optional Azure Blob Storage persistence

---

## Roadmap

The roadmap runs in four phases. Each phase builds on the one before it.

### Phase 1: Deterministic foundation (delivered)

* Deterministic inspection engine (architecture, secrets, tests, PR risk)
* Merge gating (advisory and blocking modes)
* PR reporting, sticky comments, artefact upload
* Reusable workflow and multi-repository onboarding

### Phase 2: Enterprise trust (delivered)

* CODEOWNERS-based reviewer routing
* Policy overlay (EIP base policy plus repository overrides)
* SARIF 2.1.0 output for Code Scanning inline annotations
* Finding suppression (inline and policy-level, with expiry)
* Fingerprints for de-duplication and analytics
* Comprehensive automated test suite, including a synthetic golden set
* Enhanced artefact metadata (schema v1.1)

### Phase 3: Extensibility (delivered)

* Skills framework (portable, testable review logic)
* Policy-driven plugin enablement and advisory-only plugins
* AI reasoning plugin framework
* Multi-assembly split (Contracts, Core, Plugins, Plugins.AI)
* Custom rules in policy (`customRules`)
* Cross-repo boundaries, work-item linkage and incident correlation hooks

### Phase 4: AI and analytics (current)

* AI code review plugin (Azure OpenAI, OpenAI, Anthropic, OpenAI-compatible servers, Ollama), advisory only
* Secret redaction before AI calls; cost and token budgets
* Finding persistence (Azure Blob Storage) and run summaries with trend aggregates
* Full work-item context from Azure DevOps
* Pre-merge checks: a table of the pull request rules near the top of the report, a merge risk line, the `templates` policy section with template drift, the `/eip recheck` and `/eip override` commands ([EIP commands](docs/eip-commands.md)) and one GitHub check run per check from the opt-in `eip-check-runs.yml`
* Leadership dashboard across repositories: a dashboard record per run, an aggregate workflow that gathers them in your own private repository and a static fleet view with gate trends, runs and outcomes; see [docs/dashboard-aggregate.md](docs/dashboard-aggregate.md)

### Next

Candidate capabilities, in no fixed order: an MCP work-item provider, incident data integration, dynamic plugin loading, other CI platforms, compliance and access control, suggested fixes for built-in rules, an AI human-review flag, and repository skills as AI context. Finding lifecycle and suggested fixes are delivered in part (suggested fixes exist for custom rules; patches for built-in rules remain); the roadmap lists what remains. See [docs/roadmap.md](docs/roadmap.md).

---

## Non-goals

* Replacing human judgement
* Auto-merging code
* Acting as a conversational AI reviewer
* Generating unstructured commentary

Engineers remain accountable.
The platform provides inspection and signal.

---

## Long-term vision

EIP grows into an engineering quality operating system that:

* Protects architectural boundaries
* Reduces regression risk
* Accelerates delivery cycles
* Scales standards without scaling headcount
* Enables sustainable engineering growth

---

## Security

See [SECURITY.md](SECURITY.md) for the supported versions, the scope and how to report a vulnerability privately.

## Licence

MIT. See [LICENSE](LICENSE).
