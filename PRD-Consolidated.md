# iCode Engineering Intelligence Platform (EIP): Product Requirements Document (Consolidated)

**Document status:** Single source of truth for EIP requirements.  
**Rollout model:** Advisory first; phased enforcement.  
**Version:** 1.0 (consolidated from earlier planning documents).

**PRD audience and lifecycle:** This PRD is the single specification for EIP. The **codebase is the ultimate source of truth**. When the PRD and the code conflict, prefer the code. As implementation progresses, keep this PRD in sync with the latest code — reconsider and adjust every part of the plan so it stays current. The PRD may be retired once the product is stable and the code (and README and docs) fully describe behaviour. When implementing, consider similar projects (e.g. open-source PR review bots, GitHub Actions–based review tools) and follow the same ask: code-first, PRD aligned to implementation.

---

## 1. Product Definition and Scope

### 1.1 Product Name

**iCode Engineering Intelligence Platform (EIP)**

### 1.2 Purpose

EIP is a GitHub-native engineering quality and governance system. It embeds deterministic inspection, policy enforcement, and optional AI-assisted reasoning into the pull request lifecycle.

**EIP is not a bot.** It is an extensible inspection runtime and policy engine.

**In scope:**

- Enforce architectural boundaries
- Detect security risks (including secrets)
- Ensure test discipline
- Reduce review noise and mechanical overhead
- Improve merge quality via structured findings
- Intelligently route reviewers (CODEOWNERS + optional routing.json)
- Optional AI augmentation (later phase; non-blocking)

**Objective:** Increase delivery velocity while strengthening engineering discipline.

### 1.3 Scope Boundaries

- **Execution:** GitHub Actions only for the critical path; integrations (GitHub CLI, Azure DevOps CLI, follow-on workflows, optional n8n) run downstream only.
- **Analysis surface:** PR merge ref; diff- and changed-file-scoped where possible.
- **Output:** Structured artefacts (findings.json, report.md, optional routing.json, optional SARIF); single sticky PR comment; workflow status for merge gating when enabled.

### 1.4 Platform, Not a Single-Repo Tool

EIP is a **reusable platform** that can be run against **any** company's GitHub repository. It is not tied to a single app or codebase.

- **Who runs it:** A platform or engineering team owns the EIP installation for an organisation and onboards repositories.
- **How it scales:** Each repository adds a thin caller workflow and its own policy (or policy overrides). New repositories need no change to the EIP platform repository.
- **How adoption starts:** The first repository onboarded in an organisation runs in advisory mode until the signal is trusted; the same integration pattern is then reused for further repositories.

---

## 2. Problem Statement and Goals

### 2.1 Problem Statement

Engineering teams experience:

- Inconsistent review quality
- Architectural drift
- Missed security issues
- Mechanical review overhead
- Delayed reviewer routing
- Growing PR cycle time

Manual review scales poorly. A governed, extensible inspection system that runs on every PR is required.

### 2.2 Primary Goals

- Enforce non-negotiable engineering standards
- Reduce human review load on mechanical issues
- Gate merges only for high-confidence violations (after advisory phase)
- Improve reviewer routing precision

### 2.3 Secondary Goals

- Provide structured findings for analytics and auditability
- Enable future AI augmentation without core refactor
- Turn findings into tracked work (GitHub issues via `gh`, Azure Boards work items via `az boards`) and feed dashboards from the run summary; n8n is an optional extra

---

## 3. Non-Goals

- **Replacing human code review** — Engineers remain accountable; the platform provides inspection and signal.
- **Auto-merging or auto-fixing code**
- **Acting as a conversational AI reviewer** or generating unstructured commentary
- **Reviewing entire repo blindly via LLM** — AI, when introduced, operates on diff and targeted context only.
- **Complex ML-based ranking systems** in V1

V1 is deterministic, high-signal, low-noise.

---

## 4. System Context and Architecture

### 4.1 High-Level Flow

```
Pull Request
    ↓
GitHub Actions (merge ref)
    ↓
Review Host Runtime (.NET)
    ↓
Plugins (Deterministic, then optional AI)
    ↓
Findings Artefacts (JSON / Markdown / SARIF)
    ↓
Native GitHub Checks & Sticky PR Comment
    ↓
Integrations (gh CLI, Azure DevOps CLI, follow-on workflows, dashboards; optional n8n)
```

Execution is GitHub-native; inspection is modular; communication is structured.

### 4.2 Core Principles

| Principle | Requirement |
|-----------|-------------|
| **Deterministic first** | Static inspection rules form the foundation. AI augments reasoning and does not replace enforcement. |
| **Diff-scoped intelligence** | Full repository visibility where needed; targeted analysis of changed areas. |
| **Governance by policy** | Rules and thresholds are declarative and version-controlled (policy.yml). |
| **Extensible plugin runtime** | Inspection capabilities are modular and composable. |
| **Merge safety** | Blocking is reserved for high-confidence violations; rollout starts advisory-only. |

### 4.3 Component Responsibilities

| Component | Responsibility |
|-----------|----------------|
| **Review Host** | Load policy; compute diff and changed files; run plugins in parallel; aggregate findings; enforce gate policy; write artefacts. |
| **Plugins** | Rule evaluation; return structured findings per contract. |
| **GitHub Actions** | Execution, artefact upload, PR comment publishing, optional check run. |
| **GitHub** | Merge gating (when enabled), CODEOWNERS-based reviewer routing. |
| **Integrations** | `gh` and `az boards` / `az devops` turn findings into issues or work items; follow-on GitHub Actions workflows and dashboards consume the run summary; n8n is optional. Never in the critical merge path. |

### 4.4 Repository Structure

- `review-host/src/ReviewHost` — .NET console (Contracts, Core, Plugins)
- `review-host/policy/policy.yml` — gate, architecture, secretScan, testExpectation, prRisk, etc.
- `.github/workflows/` — pr-review.yml and related
- `docs/` — runbooks and reference

### 4.5 Technology Stack (Summary)

- **Execution:** GitHub Actions on PR merge ref; GitHub-hosted runners preferred; self-hosted only where private network/feeds required.
- **Review Host:** .NET; plugin interface; parallel execution; policy-driven behaviour.
- **Deterministic tooling (per-repo):** e.g. ESLint/Prettier/tsc/Jest for TS/React; dotnet format/analyzers/tests for C#; CodeQL and dependency review; regex-based secret scan in host.
- **Publishing:** Sticky PR comment (marker `<!-- REVIEW_HOST_REPORT -->`), workflow status/check run, optional SARIF upload.
- **AI (later):** Semantic Kernel or equivalent; diff + context only; structured JSON findings with confidence; never gate merges initially.

### 4.6 Multi-Repo Integration and Adoption

EIP is designed so that **many GitHub repos** can use the same platform without each repo hosting the full Review Host codebase.

**EIP platform repo (this repo)**

- Holds the Review Host runtime, plugins, canonical workflows, and default policy.
- Publishes a **reusable workflow** (and/or a GitHub Action or container image) that any other repo can call.
- Versioning: consuming repos pin to a branch, tag, or release of the EIP repo (or to a specific action/container version) for repeatability.

**Consuming repos (any web app, service or library)**

- **Integration pattern:** Each consuming repo adds a thin workflow that runs on `pull_request` and either:
  - **Calls the reusable workflow** in the EIP repo (e.g. `IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml`), so the job runs in the **caller’s** context (caller’s repo, PR, and permissions), or
  - **Uses an EIP action/container** that runs the Review Host against the current repo’s workspace, with policy supplied by the caller.
- **Per-repo policy:** Each repo may provide its own policy (e.g. `.github/eip/policy.yml` or an overlay). This allows:
  - Different architectural boundaries per repo (e.g. web front end vs backend service).
  - Different severity thresholds or rule enablement.
  - Repo-specific paths for test expectations, risk rules, and secret patterns.
- **Per-repo behaviour:** Each repo gets its own PR comments, artefacts, and (when enabled) merge gate. No shared state between repos beyond the shared EIP code/version.
- **Scaling:** New repos adopt EIP by adding the thin workflow and optional policy file; no change required in the EIP platform repo for each new consumer (unless a new plugin or feature is needed).

**Onboarding and rollout**

- **First repository:** The platform team wires the reusable workflow into the first repository, adds a policy tailored to that repository's structure, and runs in advisory mode until stable.
- **Next repositories:** Once the first repository meets the acceptance criteria, further repositories are onboarded with the same integration pattern and their own policy. The organisation decides who enables EIP for a given repository (platform team or repository owners).

**Onboarding guide:** [docs/add-eip-to-your-repo.md](docs/add-eip-to-your-repo.md) and [docs/cross-repo-consumption.md](docs/cross-repo-consumption.md).

---

## 5. Functional Requirements

### 5.1 PR Trigger

- **Events:** `pull_request` (opened, synchronize, reopened, ready_for_review).
- **Behaviour:** Ignore draft PRs unless configured otherwise.
- **Checkout:** Always use merge ref (`refs/pull/<PR>/merge`) for analysis.

### 5.2 Review Host Core Execution

- Must run inside GitHub Actions.
- Must analyse the PR merge ref only.
- Must output structured artefacts: `findings.json`, `report.md`, optional `routing.json`, optional SARIF.
- Must return exit code 0 (pass) or 1 (fail) for merge gating when gating is enabled (see Rollout).

### 5.3 Deterministic Plugin System

- **Host:** Load plugins via a single interface; execute in parallel; isolate plugin failures (one plugin failure must not crash the host); aggregate structured findings.
- **Contract:** Each plugin returns a list of findings. Each finding includes:
  - Id, Severity (Info | Minor | Major | Blocker), Rule, Message, File, Line (optional), Suggestion, Confidence, Category.
- **Plugin behaviour:** Parallel-safe; avoid scanning entire repo unnecessarily; respect diff-scoping; be policy-driven via policy.yml; honour timeouts and cancellation.

### 5.4 Core Plugins (V1)

1. **Architecture Boundary Plugin** — Enforce forbidden dependencies (e.g. path-based rules).
2. **Secret Detection Plugin** — Regex-based patterns (e.g. AWS keys, private keys, Slack/GitHub tokens).
3. **Test Expectation Plugin** — When certain paths change, require at least one test file change.
4. **PR Risk Heuristic Plugin** — Warn on large PRs (file count, line count, deletes under sensitive paths).

AI plugin is excluded from V1.

### 5.5 Merge Gate Logic

- Gate threshold is defined in `policy.yml` (e.g. `failThreshold: Blocker`).
- **Semantic:** Fail if any finding has Severity >= threshold.
- **Rollout:** In Phase 1 (Advisory), the host never fails the job based on findings; gate is informational only. Gating behaviour is enabled in later phases per this PRD.

### 5.6 PR Comment Publishing

- Post exactly **one** sticky PR comment per run.
- Identify comment by marker: `<!-- REVIEW_HOST_REPORT -->`.
- On each run: find comment by marker; update if exists, otherwise create.
- Comment body must include: gate result (pass/fail when gating enabled), summary counts, ordered findings, clear suggestions; keep comment concise (summary + top findings; avoid walls of text).

### 5.7 Reviewer Routing

- **Priority:** (1) CODEOWNERS native routing, (2) routing.json from host, (3) manual mapping fallback.
- Must not spam reviewers; optional “request reviewers” step is off by default and configurable.

### 5.8 Artefact Upload

- GitHub Actions must upload: `findings.json`, `report.md`, optional `routing.json`.
- These artefacts form the integration contract for downstream consumers and audit.

---

## 6. Non-Functional Requirements

### 6.1 Performance

- Typical PR: execution time under 60 seconds.
- Plugins run in parallel.
- Avoid scanning entire repo when unnecessary; prefer diff/changed-file scope.
- Skip or limit analysis of large files and binaries; configurable size limits.

### 6.2 Security

- **Untrusted PR code:** Treat PR code as untrusted; analyse only the merge ref; no execution of PR code in privileged mode.
- **Secrets:** No broad secrets exposed to PR code; use least-privilege tokens; workflow permissions minimal (`contents: read`, `pull-requests: write` for comment step only as needed).
- **Containers:** No privileged containers; no Docker socket.
- **Forks:** When PRs from forks are allowed, do not run steps that require secrets; fork-safe guard recommended.

### 6.3 Reliability

- Plugin failure must not crash the entire host; convert plugin exceptions into a single “PluginFailure” finding (e.g. Major severity).
- Artefacts must be written even when one or more plugins fail or when the host exits with fail.
- Partial success: emit findings.json and report.md with whatever findings were collected plus any PluginFailure entries.

### 6.4 Extensibility

- Plugin system must support independent assembly loading and explicit registration.
- AI plugin must integrate without core refactor (e.g. same Finding contract, optional IAIReviewPlugin extension).

### 6.5 Build and Correctness

- `dotnet build` passes with warnings-as-errors.
- Review Host exits 0 on pass, 1 on fail (when gating is enabled and threshold exceeded).

---

## 7. Policy and Governance Model

### 7.1 Policy File

- **Location:** `review-host/policy/policy.yml` (or equivalent under policy/).
- **Contents (minimum):** Gate threshold; architecture forbidden-dependency rules; secret scan regex list; test expectation config (watchPathPrefixes, testPathPrefixes, testFileNameRegexes); PR risk thresholds (e.g. warnIfChangedFilesOver, warnIfDiffLinesOver, warnIfDeletesUnderPaths).

### 7.2 Rule Governance

- **Versioning:** Policy and rule IDs should be versioned; breaking changes to rule semantics require explicit version bump or migration notes.
- **Exceptions:** Suppressions (e.g. inline or file-level) must be explicit; where supported, exceptions should have an expiry or review date and approval where required by org policy.
- **Change process:** Policy changes are version-controlled; significant threshold or rule changes should follow change approval where applicable.

### 7.3 Schema Versioning

- Findings and artefact schemas must include a `schemaVersion` (or equivalent) for backward compatibility and tooling.
- Stable, opaque rule IDs for each finding to support deduplication, fingerprinting, and suppression.

---

## 8. Findings Schema Contract

### 8.1 Finding Fields

- **Required:** Id, Severity, Rule, Message, File (or scope), Category.
- **Optional:** Line, Suggestion, Confidence, fingerprint/stable ID for dedup and suppression.
- **Schema version:** Artefacts (e.g. findings.json) must declare schema version for consumers.

### 8.2 Severity Enum

- Info | Minor | Major | Blocker (ordered for threshold comparison).

### 8.3 Artefacts

- **findings.json** — Machine-readable list of findings; schema version; metadata (run id, repo, PR, timestamp; optionally branch, base/head SHA, duration) for cross-PR and cross-repo analytics.
- **report.md** — Human-readable summary and top findings for PR comment body.
- **routing.json** (optional) — Reviewer routing hints.
- **SARIF** (optional) — For integration with GitHub code scanning and other SARIF consumers.

### 8.4 Plan alignment (findings and analytics)

- **Stable rule IDs and optional fingerprint:** Every finding has a stable rule ID and, where useful, a fingerprint. Required for deduplication, suppressions, and analytics (trends, hotspots, team/repo comparison).
- **Metadata in artefacts:** Keep run id, repo, PR, timestamp (and optionally branch, base/head SHA, duration) so dashboards and integrations can consume without changing the host contract.
- **Optional telemetry / run summary:** A lightweight, optional step can emit a small run summary (run id, PR, duration, finding counts by severity, plugin outcomes) to a blob or log for dashboards and integrations (implemented as `run-summary.json`).

---

## 9. Rollout Strategy (Advisory First)

### 9.1 Phased Rollout

Rollout is **advisory first**; merge gating is introduced only in later phases with measurable exit criteria.

| Phase | Name | Behaviour | Exit criteria to next phase |
|-------|------|-----------|-----------------------------|
| **1** | **Advisory only** | Run system; post comment; **do not gate merge** (workflow may still run and fail for infra/tooling reasons; findings do not cause job failure). | Stable runs; low false-positive rate; team sign-off. |
| **2** | **Soft gate (Blocker only)** | Gate only when Severity >= Blocker; monitor noise and override rate. | Blocker precision acceptable; override rate below org target. |
| **3** | **Full deterministic enforcement** | Gate on configurable threshold (e.g. Major or Blocker); mature rule set. | Mature rules; no unresolved high-severity noise. |
| **4** | **AI augmentation (non-blocking)** | Introduce AI plugin; findings are informational only; do not gate on AI findings. | AI evaluation framework in place; confidence and evidence requirements met. |

### 9.2 Measurable Exit Criteria (Summary)

- **Phase 1 → 2:** N consecutive successful runs; false positive rate below X%; product/security/devex sign-off.
- **Phase 2 → 3:** Blocker-level precision and recall acceptable; gate override rate within target; no critical incidents from over-blocking.
- **Phase 3 → 4:** Deterministic baseline trusted; AI safety and evaluation process defined (see AI section).

---

## 10. Operational Readiness

### 10.1 Runbooks and Ownership

- Document: how to run Review Host locally (`dotnet run` from review-host), how to add/disable plugins, how to update policy.yml.
- Define ownership for: policy changes, plugin additions, workflow and action version upgrades, incident response.

### 10.2 Incident and Failure Handling

- Plugin timeout: configurable per plugin or global; on timeout, emit PluginFailure finding and continue.
- Workflow failure: artefacts should still be uploaded when possible (e.g. upload on success and on failure).
- Fork PRs: skip steps that require secrets; document fork-safe behaviour.

### 10.3 Supply Chain and Workflow Hygiene

- **Pinned versions:** Use full-length commit SHA for actions (e.g. `actions/checkout@<sha>`); avoid mutable tags for critical actions. The reusable workflow uses: **actions/checkout**, **actions/setup-dotnet**, **actions/upload-artifact**, **actions/github-script**. Review pinned SHAs periodically and update only after reading release notes and re-running verification.
- **Documentation:** Document supply chain and dependency review for workflow and host dependencies.
- **Integrity:** Where applicable, consider artifact signing or attestation for findings artefacts in high-assurance environments.

### 10.4 Observability and SLOs

- **Targets (example):** Execution time p95 &lt; 60s; artefact emission success rate 100% for non-crash runs; false positive rate &lt; X% (defined per phase).
- **Telemetry:** Optional structured logging or metrics (run id, PR, duration, plugin outcomes, finding counts by severity) for dashboards and alerts.
- **Review loop:** Periodic review of findings quality (noise, precision, recall) and gate behaviour; adjust rules and thresholds based on data.

---

## 11. AI Augmentation (Future Phase)

When AI is introduced:

- **Scope:** AI reviews only changed files and context-selected dependencies (diff-scoped); not entire repo.
- **Output:** Structured JSON findings with required confidence score and, where possible, evidence anchors (file, line, snippet).
- **Gating:** AI findings must **not** gate merges initially; only deterministic findings may gate.
- **Governance:** Model and provider abstraction; prompt versioning; redact secrets/PII before sending to external models; token and cost budgets; comment caps; auto-disable or alert when precision drops below threshold.
- **Evaluation:** Define precision/recall or quality scorecards before enabling broadly; require sustained quality before any future consideration of AI-based gating.

---

## 12. Optional Extensions

### 12.1 Integrations

- **GitHub CLI (`gh`):** turn findings from `findings.json` / `run-summary.json` into GitHub issues, labels and comments.
- **Azure DevOps CLI (`az boards`, `az devops`):** turn findings into Azure Boards work items and link them to the PR.
- **GitHub Actions:** follow-on workflows hook into each run (artefacts, PR outcome recording, weekly trend report).
- **Dashboards:** the run summary (and optional Blob persistence) feeds dashboards.
- **n8n (optional extra):** teams that already run n8n can consume the same artefacts.
- Integrations must not be in the critical merge path and should be guarded by a feature flag or opt-in input.
- Document how integrations consume artefacts (workflow run id, PR number, artefact names). See [docs/integrations.md](docs/integrations.md).

### 12.2 SARIF

- Optional SARIF export for findings to integrate with GitHub code scanning and other SARIF consumers; recommended for security/static analysis.

### 12.3 CODEOWNERS and Routing

- Sample CODEOWNERS and policy-driven routing rules; coarse-grained at first; refine based on repo structure.

### 12.4 Engineering intelligence value (beyond PR review)

EIP is an engineering intelligence platform; value extends beyond merge-time findings.

- **Analytics and auditability:** Structured findings support aggregation by rule, severity, repo, and time (e.g. “where do we see the most architecture violations?”, “is secret-scan noise going down?”). Ensure findings.json (and any future export) is easy to consume (schema version, stable IDs).
- **Cross-repo and org-wide visibility:** Multi-repo adoption enables comparison of quality and compliance across repos/teams. Later: a small aggregator (or an optional n8n workflow) that collects findings from multiple runs/repos and feeds org-wide dashboards (e.g. “EIP findings by repo last 30 days”).
- **Downstream publishing:** GitHub issues (`gh`), Azure Boards work items (`az boards`), Teams/Slack notifications and metrics dashboards. Findings and metadata are the contract; the integration does the rest.
- **Reviewer routing and load:** CODEOWNERS + optional routing.json support faster, more accurate reviewer assignment and less overload. Keep routing optional so repos can adopt when ready.
- **SARIF and security tooling:** SARIF export positions EIP in the security and compliance story. SecretScan findings appear in Code Scanning.
- **Quality and tech-debt signals:** Recurring rule IDs, suppressions, and trends (e.g. “same rule in many PRs”) can signal tech debt or training needs. Findings and suppressions are designed with analytics in mind.
- **DORA-style and delivery metrics:** If run metadata (PR, duration, outcome) is persisted, downstream systems can compute time-to-merge, PR throughput, or EIP-related failure rate. Keep metadata in findings.json and any run summary; document what’s available for metrics pipelines.
- **Architecture drift and release validation:** Architecture *boundary* (forbidden dependencies) exists at PR time. “Drift” (periodic or release-time checks across the repo) may be a separate workflow or a “full-repo” mode of the host later. Cross-repo boundary checks exist; full-repository drift scans are a future extension.

---

## 13. Metrics and Success Criteria

### 13.1 Metrics to Track

- PR cycle time (before/after EIP)
- Blocker (and Major) detection rate and precision
- False positive rate by rule/plugin
- Review turnaround time
- Reviewer load distribution
- Merge failure rate post-merge (regression signal)
- Gate override rate (once gating enabled)
- Run duration and artefact emission success rate

### 13.2 V1 Acceptance Criteria (Production-Ready)

- A PR with a forbidden architecture import produces a finding and (in gating phases) can fail the gate.
- A PR containing a configured secret pattern produces a finding and (in gating phases) can fail the gate.
- A PR with no violations passes when gating is enabled.
- A single structured comment (sticky, marker-based) appears/updates on every PR run.
- Artefacts are downloadable from the workflow run.
- Engineers can understand and act on findings (clear message, file, line, suggestion).

---

## 14. Risks and Mitigations

| Risk | Mitigation |
|------|-------------|
| Engineers ignore or bypass the system | Start advisory-only; keep deterministic signal high and noise low; involve teams in rule design. |
| Over-blocking | Conservative threshold (e.g. Blocker-only) in early gating; monitor override rate; suppression and exception process. |
| AI hallucinations or noise | AI non-blocking; structured output; confidence scores; evidence anchors; evaluation before scaling. |
| Performance degradation | Diff-scoped analysis; parallel plugins; timeouts; skip large/binaries; SLO monitoring. |
| Supply chain compromise | Pinned action SHAs; least-privilege tokens; fork-safe workflow; no secrets in PR code path. |
| Plugin or host failure hides real issues | Partial artefact emission; PluginFailure findings; runbooks and ownership. |

---

## 15. Roadmap Phases and Acceptance Gates

### 15.1 Phases

| Phase | Name | What it delivers |
|-------|------|------------------|
| **1** | **Deterministic foundation** | Review Host runtime and contracts; diff and context; parallel plugin runtime with failure isolation and timeouts; architecture, secret, test-expectation and PR-risk plugins; GitHub Actions workflow on the merge ref; sticky PR comment; hardening (size limits, binary skip, pinned actions, fork safety, artefacts on failure); reusable workflow and onboarding docs for any repository. |
| **2** | **Enterprise trust** | CODEOWNERS reviewer routing (`routing.json`, optional reviewer requests); policy overlay (EIP base plus repository overrides); automated test suite and synthetic golden set; SARIF 2.1.0 with Code Scanning upload; suppression engine (inline `eip-ignore` and policy-level with expiry); fingerprints; enhanced metadata (schema v1.1). |
| **3** | **Extensibility** | `IReviewSkill` and skills extracted from plugins; policy-driven plugin enablement; `advisoryOnly` plugins excluded from the gate; `IAIReviewPlugin` marker and stub; multi-assembly split; cross-repo boundary checks; work-item linkage and incident correlation hooks (advisory). |
| **4** | **AI and analytics** | AI code review plugin (Azure AI Foundry / Azure OpenAI, OpenAI, OpenAI-compatible servers, Anthropic, Ollama) with secret redaction, cost and token budgets; Azure Blob persistence; `run-summary.json` with trend aggregates; weekly trend report; PR title/body and full Azure DevOps work-item context. |

Later candidates are listed in [docs/roadmap.md](docs/roadmap.md). Detailed verification criteria per capability are in [review-host/VERIFICATION.md](review-host/VERIFICATION.md).

### 15.2 Re-evaluation practice

At the end of each phase, re-evaluate the plan against the wider engineering-intelligence vision (§12.4), not only PR review. Keep the reusable workflow's pinned actions (**actions/checkout**, **actions/setup-dotnet**, **actions/upload-artifact**, **actions/github-script**) under periodic review (§10.3).

### 15.3 Acceptance Gates for Go-Live (Advisory Phase)

- Workflow runs on every target PR (opened, synchronize, reopened, ready_for_review).
- Merge ref is used for analysis.
- One sticky comment per PR; content includes summary and findings.
- findings.json and report.md uploaded and downloadable.
- No merge blocking based on findings (advisory only).
- Build and checklist: dotnet build with warnings-as-errors; artefacts written even when a plugin fails; no privileged containers; least-privilege tokens.
- **First repository:** EIP runs end-to-end on the first onboarded repository with a tuned policy; the same integration pattern is reusable for further repositories.

---

## 16. Review and Sign-off

This PRD is intended for:

1. **Product/Platform review** — Requirement completeness and prioritisation.
2. **Security review** — Trust boundaries, secret handling, fork safety, supply chain.
3. **DevEx review** — Noise, adoption risk, comment and finding quality.

Upon approval, this document is the single source of truth for EIP requirements. Previous planning documents have been consolidated here.

---

## 17. Final Product Definition

The platform must behave as:

> A deterministic, extensible, governed engineering inspection system integrated natively into GitHub, with advisory-first rollout and phased merge gating, capable of future AI augmentation and optional cross-platform orchestration.

---

## 18. PRD–Code Alignment

- **Code is the ultimate source of truth.** When this PRD and the repository code disagree, the code wins. Update the PRD to match the code, or fix the code to match the intended behaviour; do not leave the PRD and code out of sync.
- **Keep the PRD current.** As implementation moves forward, reconsider each section (milestones, requirements, integration model, rollout) and adjust the PRD so it reflects the latest structure, APIs, and behaviour in the codebase. Remove or rewrite obsolete parts.
- **Similar projects.** When implementing or refining EIP, consider existing projects in the same space (e.g. GitHub-native PR review tools, reusable workflows for lint/security, bot-style reviewers). Follow the same ask: implement behaviour that matches or improves on those patterns; document decisions in code and, where useful, in this PRD.
- **PRD retirement.** This PRD exists to guide implementation to the final product. Once the product is stable and the code (plus README and in-repo docs) fully describes how EIP works, the PRD can be deleted. Until then, treat it as a living spec that tracks the code.

---

*End of consolidated PRD.*
