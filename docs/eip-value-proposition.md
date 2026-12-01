# Why EIP: the iCode Engineering Intelligence Platform

## What it does today

EIP runs automatically on every pull request as a GitHub Actions step. It performs deterministic checks and optional AI-assisted code review, producing structured output — with zero developer effort required.

### Checks

| Check | What it catches | Example |
|-------|----------------|---------|
| **Architecture Boundary** | Forbidden imports between layers | `src/ui` must not import the database layer in `src/server/db`; catches architectural drift the moment it appears in a PR |
| **Secret Scan** | Credentials leaked in the diff | AWS keys, GitHub PATs, Slack tokens, private keys — scans only added lines, so no noise from existing code |
| **Test Expectation** | Source changes without corresponding test changes | If you touch `src/`, at least one `.test.ts(x)` file must also change |
| **PR Risk** | Oversized or risky PRs with deterministic dimensions | Scores changed-files scope, component complexity proxies, conditional and branching logic, cyclomatic proxy, data/API touches, test-impact gaps, and risk-unknowns |
| **AI Code Review** | Semantic code issues | Security vulnerabilities, bug risks, performance issues, maintainability — AI findings are advisory-only and never gate merges |

### PR Risk Dimensions (Deterministic)

EIP's `PrRisk` skill now exposes policy-driven deterministic dimensions intended to prioritise reviewer attention:

- **Component complexity** (proxy from touched component paths + added logic)
- **Files touched** (scope signal)
- **Conditional logic** (added `if/switch/?:/&&/||`)
- **Branching logic** (added branch-path statements)
- **Cyclomatic complexity** (deterministic proxy from diff-introduced branch points)
- **Data/API dependency** (API/client/contract path indicators)
- **Test impact** (source changes with no matching test change)
- **Risk/unknowns** (critical-path touches, sensitive deletes, missing tests)

These signals produce actionable findings and a weighted risk score in advisory mode by default.

### Best-practice alignment

EIP's deterministic PR-risk model follows widely used industry patterns:

- **Diff-aware PR analysis** (Semgrep and CodeQL direction): focus on newly introduced risk in changed code.
- **Quality-gate style thresholds** (SonarQube model): policy thresholds for complexity and test-impact indicators.
- **Complexity + churn heuristics** (CodeScene style): combine scope and complexity to rank review risk.
- **Maintainability deltas** (PyDriller/OS-DMM influence): measure whether PR changes skew toward higher-risk code shape.
- **Automated PR governance** (Danger/reviewdog ecosystem): explainable signals surfaced directly in PR workflows.

The result is explainable, deterministic, and enterprise-friendly advisory output rather than opaque scoring.

### Output

- **Single sticky PR comment** — updates in place on each push, never spams the PR thread.
- **SARIF upload to GitHub Code Scanning** — findings appear as inline annotations directly on the PR diff (yellow for warnings, red for errors) and as persistent alerts in the repo's Security tab.
- **Structured artifacts** — `findings.json` (machine-readable, schema v1.1), `report.md` (human-readable summary), `results.sarif` (GitHub Code Scanning), `routing.json` (suggested reviewers), `run-summary.json` (dashboard digest).
- **Automatic reviewer routing** — parses CODEOWNERS and assigns reviewers based on the changed files.
- **Merge gate** — currently advisory (findings don't block merge). Flippable to blocking per-repo by setting `advisoryOnly: false` in the repo's policy file.

### Suppression support

- **Inline suppression** — developers can add `// eip-ignore SecretScan` to acknowledge a finding with an audit trail.
- **Policy-level suppression** — suppress known findings globally with optional expiry dates.

---

## What each roadmap phase means in practice

### Deterministic foundation: the inspection engine runs on every PR

EIP runs on a PR, loads a policy file, runs its checks in parallel (architecture boundaries, secret scan, test expectations, PR risk) and produces `findings.json` and `report.md`. A plugin that crashes or times out logs a failure finding instead of taking the run down. The GitHub Actions workflow posts one sticky comment that updates in place, uploads artefacts even when the job fails, handles fork PRs safely and pins actions by SHA. A reusable workflow means onboarding any company's repository takes two files: a caller workflow and a policy file.

### Enterprise trust: auditable and safe to rely on

CODEOWNERS parsing produces `routing.json` so the right reviewers are suggested. Policy overlay means repositories define only the sections they care about. SARIF output puts findings inline on the PR diff via Code Scanning; the suppression engine (`// eip-ignore:SecretScan` in code, or policy-level with expiry dates) keeps noise down with an audit trail; stable fingerprints and schema v1.1 metadata make results traceable. An automated test suite, including a synthetic golden set, guards against regressions.

### Extensibility: room to grow

Plugin logic lives in portable skills that are tested independently. Plugins can be enabled or disabled per repository via policy. The `advisoryOnly` flag lets a deterministic plugin report findings without blocking a merge. AI plugins are always advisory: their findings never gate, whatever the policy says.

### AI and analytics: deeper signal, and the data to act on it

**AI reviews the code.** With an Azure OpenAI or Azure AI Foundry key, each PR diff is sent to the model with secrets stripped out first. Structured findings come back beside the deterministic ones, advisory only. No key means the step is silently skipped.

**Findings are persisted.** With an Azure Storage connection string, each run's artefacts are kept under `{repo}/{year-month}/{run-id}/`, the basis for dashboards, trend tracking and audits.

**A run summary feeds integrations.** `run-summary.json` carries the numbers (counts by severity and rule, gate result, duration, trend), ready for the GitHub CLI, the Azure DevOps CLI, follow-on workflows or a dashboard.

**Cost to adopt:** nothing if you do not want AI or persistence. To opt in: one to three GitHub secrets and `ai.enabled: true` in policy.

---

## Why EIP matters

### 1. It runs on every PR, automatically

No human consistently remembers to check for leaked secrets in every diff, enforce architecture boundaries across 40 changed files, or verify that source changes have corresponding tests. EIP does — every time, in 1 second, with no action required from the developer.

### 2. It's policy-as-code, per-repo

Each repository gets its own `policy.yml` defining its own thresholds, watch paths, forbidden dependencies, and secret patterns. A base policy provides sensible defaults; each repo overrides what it needs. This is governance that scales without re-educating every team.

### 3. The output is structured, not just text

Most tools print text to a log. EIP produces machine-readable JSON, SARIF for GitHub's native Code Scanning UI, and markdown for humans. This means teams can build dashboards, track finding trends over time, and feed data into compliance audits — all from day one.

### 4. It's zero-infrastructure

There are no services to deploy, no databases to manage, and no costs beyond the GitHub Actions minutes a team already pays for. Adding EIP to a repo is one workflow file and one policy file.

### 5. It's the foundation, not the ceiling

The plugin architecture means adding a new check is a single class implementing a standard interface. AI-augmented review is available via Azure AI Foundry, always advisory-only. The deterministic layer remains the guaranteed baseline that doesn't hallucinate, doesn't have rate limits, and doesn't cost per-token.

---

## What it's not

Being upfront about scope:

- **Not a code review replacement** — engineers remain accountable for logic and design. EIP handles mechanical inspection.
- **Not a linter, test runner, or E2E suite** — it's complementary to those tools, not a replacement.
- **AI findings are advisory, not authoritative** — The AI code review plugin provides additional signal but never gates merges. Deterministic checks remain the enforcement layer.
- **The secret scan is regex-based** — it catches known credential patterns (AWS keys, PATs, private keys), not novel or entropy-based secrets.

---

## What adopting it looks like

For any GitHub repo:

1. Add `.github/workflows/eip-review.yml` (6 lines of config pointing to the shared reusable workflow).
2. Add `.github/eip/policy.yml` (define your architecture rules, test expectations, risk thresholds).
3. Done. Every PR now gets inspected.

No build changes. No dependency changes. No developer workflow changes. Advisory by default — teams see findings as informational and build confidence before any enforcement.

---

## The cost of not having it

Every PR today relies entirely on human reviewers to catch:

- Secrets accidentally committed in a diff
- Architecture violations (e.g. frontend importing backend internals)
- Source changes shipped without corresponding tests
- Oversized PRs that get rubber-stamped because they're too large to review properly

These are exactly the things humans are worst at catching consistently — they're repetitive, mechanical, and easy to miss under time pressure. EIP automates this baseline so reviewers can focus on what humans are actually good at: logic, design, and intent.

---

## Current maturity

- **Comprehensive automated tests** covering every plugin and skill, core logic, SARIF output, policy loading, the suppression engine, fingerprinting, AI parsing, secret redaction and the run summary, plus a synthetic golden set.
- **Production-hardened:** fork-safe, time-limited, binary files skipped, actions pinned, concurrency-controlled.
- **Ready for any company's repository** in advisory mode, with blocking enabled per repository when the signal is trusted.
- **Four roadmap phases delivered or in progress:** deterministic foundation, enterprise trust, extensibility, and AI and analytics.
