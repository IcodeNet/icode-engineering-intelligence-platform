# Competitor review, December 2026

This page compares what EIP (the Engineering Intelligence Platform, the code review tool in this repository) does with what comparable code review, code quality and code security tools offer at the end of December 2026, and proposes which missing features EIP should add first. It is a planning page: every feature in the ranked list below is a **plan**, not something EIP does.

How the page was written:

- EIP's own column comes from the code in this repository (`review-host/`, `action.yml`, `.github/workflows/`, `reporting/`), not only from the README.
- A competitor feature is listed only when an official page or changelog dated 2025 or 2026 describes it, and each one links to that page. Where a page carries no date, the row says so.
- The text paraphrases the sources. Product names are the vendors' own: this page names public products on purpose, because a comparison needs identifiable products and their official pages. It names no client or employer.
- Each source has a short id in square brackets, such as [S1] or [G4]: one letter per vendor (for example S for SonarQube, G for GitHub, A for Amp) and a number for each of that vendor's pages. Every id is defined, with its link, in the [list of sources](#sources) below the table.
- "n/f" in the table means "not found in the pages read for this review". It does not mean the product lacks the feature.

---

## What EIP does today

Read from the code, the features fall into five groups:

1. **Deterministic checks on the pull request**, each a plugin under `review-host/src/ReviewHost.Plugins`: architecture boundaries (by text or by resolved imports in C#, TypeScript, JavaScript, Python and Java), a secret scan with 21 named credential shapes, custom regular-expression rules with optional fix patches, test expectations per stack, cross-repository boundaries, work-item linkage, incident correlation, and PR risk on 14 dimensions (size, cyclomatic and cognitive complexity per function, nesting depth, blast radius, hotspot churn, ownership spread, interface changes and others).
2. **Pre-merge checks and gating**: title, description (including the sections of the pull request template), linked work item, linked issue state and changes in scope, each `off`, `warning` or `error`; a merge risk level from Minimal to Critical; a gate that is advisory or blocking; baselines so that only new findings gate; suppressions with expiry; `/eip dismiss`, `/eip accept`, `/eip explain`, `/eip override` and `/eip recheck`; one GitHub check run per pre-merge check.
3. **Advisory AI review and fixes**: AI review through Azure OpenAI, OpenAI, Anthropic, an OpenAI-compatible server or Ollama, with secret redaction, provider and model allow-lists, a cost stop and an evaluation harness; `/eip fix` posts AI-proposed patches as suggestions after EIP's own checks. AI findings never gate.
4. **Report and evidence**: one sticky comment with a walkthrough, a call view diagram, related pull requests, "since last review", a prompt block for coding agents and review details; `findings.json`, `report.md`, SARIF (Static Analysis Results Interchange Format, the file format GitHub Code Scanning reads) for Code Scanning, `routing.json` from CODEOWNERS, `run-summary.json` and `dashboard-record.json`; of these, `findings.json`, `routing.json`, `run-summary.json` and `dashboard-record.json` have published JSON Schemas, SARIF follows the SARIF 2.1.0 standard, and `report.md` is for people and has no schema ([Artefact schemas](artefact-schemas.md)); SARIF ingest of other scanners.
5. **Fleet and reporting**: a weekly repo health issue, a living dashboard issue with a controls issue, delivery metrics, a trend report and a static fleet view across repositories; a composite action that runs a prebuilt, checksum- and provenance-verified Review Host; organisation policy with locked keys and a rollout script.

Everything runs inside the adopter's own GitHub Actions job, so no paid review service is required. Running costs still depend on the adopter's set-up: GitHub Actions minutes for the review job, and Azure usage in the adopter's own subscription if they turn on AI review, persistence or work-item context ([What it costs](why-eip.md#what-it-costs)).

---

## Comparison table

Legend: **Yes** = described in the linked source; **Part** = partly; **n/f** = not found in the pages read. EIP's column comes from this repository.

| Feature | EIP | SonarQube | CodeScene | Semgrep | Snyk | GitHub (Code Quality, Actions) | DeepSource | Codacy | Qodo | CodeRabbit | Others (2026) |
|---|---|---|---|---|---|---|---|---|---|---|---|
| Pass or fail gate on the pull request | Yes | Yes [S2] | Yes [C2] | n/f | Yes [K1] | Yes [G1] | n/f | n/f | n/f | Yes [R2] | |
| Secret detection | Yes (21 shapes) | Yes, 450+ patterns [S1] | n/f | Yes [M1] | Yes [K1] | n/f | Yes [D1] | Part [Y1] | n/f | n/f | |
| AI review of the pull request | Yes, advisory | n/f | n/f | Yes [M1] | n/f | Yes, AI findings [G1] | Yes [D1] | Yes [Y1] | Yes [Q1] | Yes [R1] | Bugbot [B1], Amp [A1] |
| AI-proposed fixes | Yes (`/eip fix`) | Yes, AI CodeFix [S1] | n/f | Yes [M1] | Yes, Agent Fix [K1] | Yes [G1] | Yes [D1] | n/f | n/f | Yes [R1] | |
| Coverage of new or changed code | No | Yes, 80% on new code [S2] | n/f | n/f | n/f | Yes, Cobertura [G1] | Part [D1] | n/f | n/f | n/f | |
| Duplication in new code | No | Yes, 3% on new code [S2] | n/f | n/f | n/f | n/f | n/f | n/f | n/f | n/f | |
| Dependency vulnerabilities, licences, malicious packages | Part (SARIF ingest) | Yes [S1] | n/f | Yes [M1] | Yes [K1] | Yes, dependency review [G3] | Yes [D1] | Yes [Y1] | n/f | n/f | |
| Pinning of GitHub Actions to a commit | No | n/f | n/f | Part [M2] | n/f | Yes, at run time [G2], lockfile [G4] | n/f | n/f | n/f | n/f | |
| Complexity and hotspots | Yes | n/f | Yes [C1] | n/f | n/f | n/f | n/f | n/f | n/f | n/f | |
| Code health decline compared with the base | No | n/f | Yes [C2] | n/f | n/f | n/f | n/f | n/f | n/f | n/f | |
| Files that usually change together | Part (related PRs) | n/f | Yes [C2] | n/f | n/f | n/f | n/f | n/f | n/f | n/f | |
| Pull request (PR) title, description, linked issue and scope checks | Yes | n/f | n/f | n/f | n/f | n/f | n/f | n/f | n/f | Yes [R2] | |
| Custom checks written in plain English | No | n/f | n/f | n/f | n/f | n/f | n/f | n/f | Part [Q1] | Yes [R1, R2] | |
| Custom pattern rules | Yes (regex) | n/f | n/f | Yes [M1] | Yes, rule extensions [K1] | n/f | n/f | n/f | n/f | n/f | |
| Learns from accepted and dismissed findings | Part (decisions, outcomes) | n/f | n/f | Yes, memories [M1] | n/f | n/f | n/f | n/f | Yes, rule deactivation [Q1] | Yes, learnings [R1] | Bugbot [B1] |
| Server for coding agents (MCP: Model Context Protocol, an open standard that lets coding agents call a tool's server) | No (prompt block only) | Yes [S1] | Yes [C1] | Yes [M1] | Yes [K1] | n/f | Yes [D1] | Yes [Y1] | n/f | Yes [R1] | |
| Inventory of AI use in the code | No | n/f | n/f | n/f | Yes, AI-BOM (AI bill of materials: a list of the AI models and services a project uses) [K1] | n/f | n/f | Yes [Y1] | n/f | n/f | |
| Findings and acceptance analytics | Yes (fleet view, outcomes) | n/f | n/f | Yes [M1] | n/f | n/f | n/f | n/f | Yes [Q1] | n/f | |
| Runs in the adopter's CI (continuous integration, the automatic build and test run) with no paid review service | Yes | n/f | Part, local MCP [C1] | n/f | n/f | n/f | n/f | n/f | n/f | n/f | |

### Sources

Read in December 2026, except where a source says it comes from search results only:

- [S1] SonarQube Server 2026.1 LTA (Long-Term Active, SonarSource's long-term support release), what's new: <https://www.sonarsource.com/products/sonarqube/whats-new/2026-1/>; and 2026.6 release notes (MCP sign-in, new secret shapes such as GitHub App tokens): <https://docs.sonarsource.com/sonarqube-server/2026.6/server-update-and-maintenance/release-notes>
- [S2] SonarQube Cloud, introduction to quality gates (the default gate: coverage on new code at least 80%, duplication on new code at most 3%, ignored below 20 new lines): <https://docs.sonarsource.com/sonarqube-cloud/standards/managing-quality-gates/introduction-to-quality-gates>. The page carries no date; it is the current version.
- [C1] CodeScene MCP and CodeHealth MCP (local server, Code Health review, hotspots, refactoring business case), © 2026: <https://codescene.io/docs/developer-tools/mcp/codescene-mcp-server.html>
- [C2] CodeScene pull request delta analysis (gates for code health decline, hotspot goals and low health in new code; a warning for files that usually change together; a recommended review level): <https://codescene.io/docs/guides/pr-integration/integrate-codescene-with-pull-requests.html>. The page carries no date; it is the current version.
- [M1] Semgrep, what shipped in November 2026 (agentic platform, supply chain scanning of lockfile changes, unpinned Python dependencies, reachability, AI triage, memories, secrets across repositories, MCP server, dashboard): <https://semgrep.dev/blog/2026/what-shipped-november-2026/>
- [M2] Semgrep, SHA pinning (pinning each action to its exact commit id) for GitHub Actions across an organisation, August 2026: <https://semgrep.dev/blog/2026/sha-pinning-for-github-actions-org-wide>
- [K1] Snyk, what's new (Code PR checks, Agent Fix in pull requests, Remediation Agent, rule extensions, AI-BOM, Studio MCP server, Secrets), 2025 to 2026: <https://docs.snyk.io/whats-new>
- [G1] GitHub Code Quality, about code quality (CodeQL findings on pull requests with one-click fixes, AI findings on recent changes, rulesets that block on thresholds, coverage from Cobertura reports in public preview), © 2026: <https://docs.github.com/en/code-security/concepts/about-code-quality>
- [G2] GitHub Actions policy supports blocking and SHA pinning, 15 August 2025: <https://github.blog/changelog/2025-08-15-github-actions-policy-now-supports-blocking-and-sha-pinning-actions/>
- [G3] GitHub dependency review action (fail on severity, allowed and denied licences), © 2026: <https://docs.github.com/en/code-security/how-tos/secure-your-supply-chain/manage-your-dependency-security/configure-dependency-review-action>
- [G4] GitHub changelog, GitHub Actions workflow lockfiles are generally available, 28 October 2026 (a lockfile that records the commits of actions and their dependencies, so a workflow runs the locked commits even if a reference moves; a "Require lockfile" policy): <https://github.blog/changelog/2026-10-28-github-actions-workflow-lockfiles-are-generally-available>
- [D1] DeepSource changelog (AI review engine, software composition analysis (SCA: checking the third-party packages a project uses) with reachability for Java, agentic secrets detection, MCP server with coverage and report card tools), 2025 to 2026: <https://www.deepsource.com/changelog>
- [Y1] Codacy, what shipped from January 2025 to August 2026 (AI Reviewer, AI Risk Hub, AI Inventory, malicious package and licence scanning, Guardrails in the IDE (the code editor) over MCP): <https://www.codacy.com/shipped-since-you-left>
- [Q1] Qodo 3.1, October 2026 (automatic deactivation of rules that teams ignore, analytics of findings and acceptance): <https://qodo.ai/blog/latest-updates-to-qodo-october-2026>
- [R1] CodeRabbit changelog, August to December 2026 (pre-merge checks as Markdown files, learnings, autofix, hosted MCP server, triage): <https://docs.coderabbit.ai/changelog>
- [R2] CodeRabbit pre-merge checks, March 2026 (title, description, linked issue and scope checks; custom checks in plain English; warning or error mode): <https://coderabbit.ai/blog/pre-merge-checks-built-in-and-custom-pr-enforced>
- [R3] CodeRabbit Explain, formerly Change Stack (a pull request as layers in a reading order, with chat and review actions; from search results, not read): <https://docs.coderabbit.ai/explain>
- [R4] CodeRabbit Verify (test scenarios written from a pull request and run in a sandbox; beta; from search results, not read): <https://docs.coderabbit.ai/verify>
- [R5] CodeRabbit Finishing Touches (fix review findings, resolve conflicts, generate unit tests and docstrings, custom recipes; from search results, not read): <https://docs.coderabbit.ai/finishing-touches>
- [R6] CodeRabbit merge risk (a risk level with its reason on each pull request; from search results, not read): <https://docs.coderabbit.ai/pr-reviews/merge-risk>
- [R7] CodeRabbit Security architecture review (design-level security risk; from search results, not read): <https://docs.coderabbit.ai/security/architecture-review>
- [R8] A CodeRabbit review of a pull request in this repository, read on 27 December 2026 beside EIP's comment on the same pull request (merge risk with its reason, security architecture risk with its impact on callers and operators, review effort, change type, possibly related issues, a walkthrough by layer, pre-merge checks and a line comment with severity, category, effort and a proposed fix). It is not linked, because this page names no pull request.
- [B1] Cursor Bugbot learning, April 2026 (rules learned from reactions, replies and reviewer comments, disabled when the signal turns negative): <https://cursor.com/blog/bugbot-learning>
- [A1] Amp news, Agentic Review, 18 December 2025 (a review agent in its own panel, a summary of the changes per file and overall, a recommended order in which to review the files): <https://ampcode.com/news/agentic-code-review>

Not covered: the Sourcegraph pages found were third-party reviews, not official pages, so Sourcegraph Cody is left out, and Amp appears only through its own news page [A1]. The GitHub changelog for agentic autofix of Code Quality findings (September 2026) could not be read for this review.

---

## Features EIP lacks, ranked

Ranked by value to a buyer for the effort, favouring features that run offline inside a GitHub Action with no paid service. Size: **S** is one small pull request (a day or two), **M** is two or three pull requests, **L** is a multi-step project with a design note.

### 1. Unpinned GitHub Actions in changed workflows (S)

- **What it is.** A check that reads the added lines of workflow files and composite action files in the pull request and reports a `uses:` reference to another repository's action, or a reusable workflow, that names a tag or branch (`@v4`, `@main`) instead of a full 40-character commit SHA. A tag can be moved by whoever controls that repository, so the code that runs can change without any change in yours.
- **Who has it.** GitHub can require SHA pinning by organisation policy and fail an unpinned workflow when it runs [G2], and offers a lockfile that records the commits instead [G4]. Semgrep describes rolling out pinning across an organisation and notes a rule could find unpinned tags [M2].
- **Why a buyer cares.** Supply-chain attacks through moved action tags are a known risk, and EIP's own rules already require pinning. A review-time finding, on the line, before merge, works on every GitHub plan and also covers composite actions in the repository.
- **How it fits.** A new deterministic plugin with its own policy section, off by default, reusing the added-line diff parser of the secret scan. Local actions (`./...`) are ignored, a `docker://` image passes only with an `@sha256:` digest, and a repository with an Actions lockfile can skip its workflow files.
- **Risk.** Low. Off by default, so no existing build changes. Some teams pin by tag on purpose for actions they own; an allow-list of owners covers that.

### 2. Coverage of changed lines (M)

- **What it is.** Read a coverage report that the caller's own test job produced (Cobertura XML or LCOV, two common coverage file formats) and report the share of added or changed lines that the tests run, with a threshold that can gate.
- **Who has it.** SonarQube's default gate asks for 80% on new code [S2]; GitHub Code Quality reads Cobertura reports [G1]; DeepSource exposes coverage through its MCP server [D1].
- **Why a buyer cares.** "Did the change come with tests that run it?" is the question managers ask most. EIP's test expectation check only sees whether a test file changed.
- **How it fits.** A new input that points at the report outside the checkout (as `baseline-path` does), a parser per format with size limits, a finding per file under the threshold and a `Coverage` record in `run-summary.json` (a minor schema version).
- **Risk.** Medium. Report paths differ between tools and need normalising; a report from the pull request's own job is untrusted input and must be capped and validated.

### 3. Dependency change review (M)

- **What it is.** List the packages that a pull request adds, removes or upgrades, from the changed manifests and lockfiles (npm, NuGet, pip, Go, Maven), and check them against allowed and denied licences and an optional denied-package list in policy.
- **Who has it.** GitHub's dependency review action [G3], Codacy's licence and malicious package scanning [Y1], Semgrep's lockfile scanning [M1], SonarQube's SCA [S1].
- **Why a buyer cares.** New dependencies are a security and legal decision that a reviewer often misses inside a large lockfile diff.
- **How it fits.** Deterministic and offline for the change list and the licence fields that lockfiles carry. Vulnerability data needs a feed, so that part stays with SARIF ingest of a scanner the adopter already runs.
- **Risk.** Medium. Lockfile formats change; licence data is often missing from lockfiles, so the check must say "unknown" rather than guess.

### 4. Inventory of AI use in the change (S)

- **Delivered** in [pull request #297](https://github.com/IcodeNet/icode-engineering-intelligence-platform/pull/297): the opt-in `aiInventory` policy section and an Info finding per file for AI provider SDKs, model names and MCP server configuration; see [AI use inventory](wiki/Policy-cookbook.md#ai-use-inventory).
- **What it is.** An Info finding when a pull request adds a call to an AI provider's SDK (software development kit, the code library for its service), a model name, or an MCP server configuration file, so reviewers and governance see new AI use.
- **Who has it.** Codacy AI Inventory [Y1]; Snyk AI-BOM [K1].
- **Why a buyer cares.** Organisations now have to answer "where do we use AI, and with which provider?" for their own governance and for regulators.
- **How it fits.** A built-in pattern pack, like the secret patterns, over added lines and file names; Info severity, so it never gates.
- **Risk.** Low. Pattern lists need upkeep as SDKs change.

### 5. Secret pattern pack refresh (S)

- **Delivered** in [pull request #292](https://github.com/IcodeNet/icode-engineering-intelligence-platform/pull/292): eight new credential shapes, taking the pack from 13 to 21.
- **What it is.** Add credential shapes that the current pack lacks, for example newer token formats of popular developer platforms and encrypted environment file keys.
- **Who has it.** SonarQube lists 450+ patterns and added new shapes in 2026.6 [S1]; Semgrep and Snyk ship secret products [M1, K1].
- **Why a buyer cares.** A missed secret is the most expensive finding to miss.
- **How it fits.** Entries in the base policy's `secretScan.patterns`, each with tests for a true and a false match; no code change.
- **Risk.** Low, provided each pattern has a fixed prefix so that false positives stay rare.

### 6. Code health decline compared with the base commit (M)

- **What it is.** Compare each changed function's complexity and nesting with the same function at the base commit and report the functions that got worse, instead of only those over a fixed threshold.
- **Who has it.** CodeScene's code health decline gate [C2].
- **Why a buyer cares.** Legacy code is already over every threshold; teams want to stop it getting worse without fixing it all first.
- **How it fits.** EIP already parses functions with tree-sitter and can read the base commit; the new part is matching functions between the two versions.
- **Risk.** Medium. Renamed or moved functions are hard to match; the first step should report only functions matched by name.

### 7. Noisy rule report from dismissals (M)

- **What it is.** Use the dismiss and accept decisions and per-finding outcomes that EIP already records to list the rules that people dismiss most, and propose, in a pull request a person merges, to lower or mute them.
- **Who has it.** Qodo 3.1 deactivates rules that teams ignore [Q1]; Bugbot learns rules from reactions [B1]; Semgrep memories change severity [M1].
- **Why a buyer cares.** Noise is the main reason teams switch review tools off.
- **How it fits.** Deterministic, from two files EIP already has: `outcomes.json`, which records each finding's outcome, and the baseline decisions file `.github/eip/baseline-decisions.json` ([Baseline decisions](baseline-decisions.md)), which records each `/eip dismiss` (with its reason) and each `/eip accept`. `outcomes.json` alone marks a finding as suppressed without saying whether a person dismissed it, so the report needs both. The change is a proposal, never automatic, in line with policy as code.
- **Risk.** Low to medium. Small samples mislead, so a minimum count is needed.

### 8. Duplicated code in the change (M)

- **What it is.** Report blocks of added lines that repeat code already in the repository or elsewhere in the change, with a share of duplicated new lines that can gate.
- **Who has it.** SonarQube's default gate allows at most 3% duplication on new code [S2].
- **Why a buyer cares.** Copy and paste is a common source of bugs fixed in one place only, and AI assistants produce a lot of it.
- **How it fits.** A token-based hash of normalised lines (comments and white space removed) over the changed files and their modules, within a time budget.
- **Risk.** Medium. Run time on large repositories; generated code must be excluded.

### 9. Files that usually change together (M)

- **What it is.** From the git history, find files that nearly always change with a changed file, and warn when the pull request leaves them out.
- **Who has it.** CodeScene's absent change pattern warning [C2].
- **Why a buyer cares.** Forgotten partner changes (a test fixture, a migration, a client of an API, the interface one program offers another) are a frequent cause of failed releases.
- **How it fits.** EIP already reads local history for hotspots and related pull requests; this adds a co-change count with a threshold.
- **Risk.** Medium. Needs enough history in the checkout (fetch depth).

### 10. Custom checks written in plain English (M)

- **What it is.** A policy rule written as a sentence ("a database migration must have a rollback") that the AI review evaluates and reports.
- **Who has it.** CodeRabbit custom pre-merge checks [R2]; Qodo rules [Q1].
- **Why a buyer cares.** Lets non-specialists add rules without writing regular expressions.
- **How it fits.** An extension of the advisory AI review, so it never gates; results in the Pre-merge checks table marked as AI.
- **Risk.** Medium. Model precision varies; it must stay advisory and be covered by the evaluation harness.

### 11. Recommended review order (S)

- **What it is.** Order the walkthrough's files by risk (complexity, churn, interface change) so a reviewer starts where problems are likeliest.
- **Who has it.** Amp's review panel [A1]; CodeScene's recommended review level [C2].
- **Why a buyer cares.** Saves reviewer time on large pull requests.
- **How it fits.** The walkthrough and PR risk data already exist; this is a sort and a column.
- **Risk.** Low, but the value is modest because EIP already shows risk and review effort.

### 12. A local MCP server over EIP's results (L)

- **What it is.** A read-only server, run on a developer's machine or in an agent's sandbox, that lets a coding agent ask for the findings, the policy and the explanation of a rule, so it fixes issues before a pull request exists.
- **Who has it.** SonarQube, CodeScene, Semgrep, Snyk, DeepSource, Codacy and CodeRabbit all offer an MCP server [S1, C1, M1, K1, D1, Y1, R1].
- **Why a buyer cares.** Coding agents are where code is now written; tools that talk to them catch issues earlier.
- **How it fits.** The Review Host can already run locally; a server mode would wrap it with no network access.
- **Risk.** High effort and a new attack surface (an agent passing untrusted input), so it needs a design note first. An agent that changes code from these results may take only the findings that [Auto-fix eligibility](wiki/Auto-fix-eligibility.md) allows.

## CodeRabbit parity, ranked

The owner asked on 27 December 2026 that EIP be at least as useful as CodeRabbit on each area of its pull request comment that the owner listed, and that every gap below be built. This section lists each area, says where EIP stands, and ranks the gaps the same way as the list above (value for the effort, offline first). AI-assisted features stay behind EIP's AI switch and show "not checked" when AI is off, so EIP keeps working with no model.

**Already equal or ahead:** a merge risk level with its reason, estimated review effort (feature 30 changes its weights), a review of only the commits since the last review, and a "Prompt for AI agents" block per finding. EIP is also ahead on a deterministic merge gate, an organisation policy that a pull request cannot weaken, the secret scan, action pinning, dependency and licence review, the AI use inventory, changed-line coverage, SARIF in and out, and running in the buyer's own CI with no rate limit. An MCP server is not yet built; it is feature 12 above.

### 13. One comment and a short top (S)

- **What it is.** One EIP comment per pull request, opening with one risk headline, the merge risk line, and its short reason, then folded sections with a count in each summary line (findings, walkthrough, pre-merge checks, since last review). The full report appears once.
- **Who has it.** CodeRabbit's comment opens with merge risk and folds the rest [R6].
- **How it fits.** A change to the report layout and golden tests; this repository's self-test stops posting its own comment.

### 14. Security surface rating (S)

- **What it is.** A deterministic Low, Medium or High rating with one line per signal: paths about auth, crypto, secrets or permissions; workflow `permissions:` or `secrets:` changes; a new network call or process start; a new dependency; CODEOWNERS or policy changes; unpinned actions.
- **Who has it.** CodeRabbit's "Security architecture risk" line, from its security architecture review [R7].
- **How it fits.** Built from signals EIP already computes, plus a few path and pattern rules; a folded line near the top.

### 15. Change type and severity of the issue fixed (S)

- **What it is.** A label such as "Bug fix · severity of the issue fixed: Low", from the title, the linked issue and the files changed, with "not sure" when the signals disagree.
- **How it fits.** Deterministic rules first (conventional-commit prefixes, issue labels, test-only or docs-only changes); an AI reading only when AI is on.
- **Delivered:** the folded change type line from the deterministic rules. In `report.md` it follows the merge risk line and the security surface block (which is on by default); in the pull request comment it is lifted to just after the merge risk line, and the security surface block stays further down with the rest of `report.md`. The AI reading is not built yet: the line always says "AI reading: not checked", with AI review off or on. See [Change type](wiki/Policy-cookbook.md#change-type).

### 16. Related pull requests and issues (M)

- **What it is.** The pull requests and issues that touched the same functions recently, including the one that most likely brought in the code this pull request fixes (from `git blame` on the changed lines).
- **How it fits.** Git history and the GitHub API in the workflow, capped and offline-safe (git only when the API is not available).
- **Scope.** Only what git history finds. Issues that the description or the branch name names are feature 33.

### 17. Walkthrough in prose (M)

- **What it is.** A few plain sentences per area saying what changed and why, above today's table.
- **How it fits.** A deterministic summary from the change call view first; an AI-written paragraph behind the AI switch.

### 18. Sequence diagram (M)

- **What it is.** A Mermaid diagram of the calls the change adds or alters, when it crosses several components.
- **How it fits.** Built from the change call view EIP already has; shown only when it has at least three steps.

### 19. Pre-merge checks and the linked issue check (M)

- **What it is.** A list of checks with pass, fail or "not checked" and one line of why: title, description against the template, docstring coverage on changed functions, and whether the pull request does what its linked issue asks. Custom checks in plain English are feature 10.
- **Who has it.** CodeRabbit pre-merge checks [R2].
- **How it fits.** Title, template and docstring coverage are deterministic; the issue check needs AI and says "not checked" without it.
- **Delivered, deterministic part:** the title and template checks were already in place, and the opt-in docstring coverage check adds a `Docstring coverage` row to the Pre-merge checks table; see [Docstring coverage](wiki/Policy-cookbook.md#docstring-coverage). The linked issue check, which needs AI, is not built yet.

### 20. Line comments with a suggested fix (M)

- **What it is.** A review comment on the line, with severity, a category and, where EIP can produce one safely, a GitHub suggestion block.
- **How it fits.** Uses the fix patches EIP already validates, only for findings that [Auto-fix eligibility](wiki/Auto-fix-eligibility.md) allows.

### 21. Replies in review threads (M)

- **What it is.** When a later commit fixes a finding, EIP replies "fixed in commit abc" and resolves its own thread; when an author replies, EIP answers or withdraws a finding it can show was wrong.
- **How it fits.** Fingerprints already say which findings are fixed between runs; replies need a small comment step in the workflow.

### 22. Learning from replies (M)

- **What it is.** A dismissal or an accepted reply recorded in a reviewed file on the default branch, so the same finding is not raised again where people agreed it does not apply.
- **How it fits.** Builds on feature 7 (noisy rules) and the decisions file; never read from the pull request's own branch.

### 23. Chat commands (M)

- **What it is.** More `/eip` commands in pull request comments beyond `/eip explain`, such as re-run, explain a rule, or show what changed since the last review.

### 24. Finishing touches (L)

- **What it is.** Tick boxes or commands that fix eligible findings, generate tests or add docstrings, as a separate pull request.
- **Who has it.** CodeRabbit Finishing Touches [R5].
- **How it fits.** Only within [Auto-fix eligibility](wiki/Auto-fix-eligibility.md), with tests run in an isolated copy and no automatic merge; needs a design note first.
- **Design note.** [Finishing touches](design/finishing-touches.md).

### 25. Self-checking AI findings (L)

- **What it is.** Before posting an AI finding, EIP runs a read-only check in the checkout (a search, a test or a type check) to confirm it, and drops what it cannot confirm.
- **How it fits.** Behind the AI switch, with a time and command allow-list; needs a design note.
- **Design note.** [Self-checking AI findings](design/ai-self-check.md).

### 26. An explain page for a pull request (L)

- **What it is.** A page that walks a reviewer through the change in a suggested order, with the findings beside the code.
- **Who has it.** CodeRabbit Explain [R3].
- **How it fits.** A static HTML artefact built from the walkthrough, the review order (feature 11) and the findings, so it works with no hosted service.
- **Design note.** [An explain page for a pull request](design/explain-page.md).

### 27. Generated tests run in a sandbox (L)

- **What it is.** Test scenarios written from the change and run against the pull request's code, with the results posted.
- **Who has it.** CodeRabbit Verify, in beta [R4].
- **How it fits.** Needs the buyer's own test environment and AI. It comes after features 24 and 25, which it builds on.
- **Design note.** [Generated tests run in a sandbox](design/generated-tests-sandbox.md).

**More gaps from a side-by-side review.**

On 27 December 2026 the owner compared one CodeRabbit review with EIP's comment on the same pull request: a test-heavy refactor of `review-host/src/ReviewHost.Core/SarifIngest.cs`, with about 300 changed source lines and about 570 changed test lines [R8]. EIP's comment came from the released version 1.10.0. Each item was checked against the code of that release and of `master`, not against what this page or other EIP documents say. Most of what CodeRabbit showed is already on `master` or already in features 13 to 27. The features below are the parts that were in neither.

### 28. Merge risk as "level N of 5", with one risk headline (S)

- **Delivered:** the merge risk line names its place on the scale, for example "Merge risk: Moderate (level 3 of 5)", and it is the one risk headline of `report.md` and of the pull request comment: the comment's first line has no PR risk tier badge, and the badge shows in the collapsed Dimensions block as one input to the merge risk; see [Merge risk](wiki/Policy-cookbook.md#merge-risk).
- **What it is.** The merge risk line names its place on the scale, for example "Merge risk: Moderate (level 3 of 5)", so a reader knows how far it is from the top without reading the legend. The top of the comment shows one risk, the merge risk, instead of the PR risk tier badge ("Risk: Low") beside a merge risk with another name ("Minimal").
- **Who has it.** CodeRabbit's comment opens with one merge risk level and a short paragraph of why [R6, R8].
- **How it fits.** EIP's merge risk already has five levels, Minimal to Critical, so this is a change to the text of the line and to golden tests. The PR risk tier stays in the Dimensions block, where it is one input to the merge risk.

### 29. Impact on callers and operators (M)

- **Delivered:** one line under the security surface block says "Callers and operators: no change needed" or names the changes with a count each, from changed public signatures, inputs and outputs of `action.yml` and of reusable workflows, policy and schema keys, environment variable names, configuration and deployment files and database migrations, and ends with "AI reading: not checked"; `run-summary.json` 1.17 has it as `SecuritySurface.CallerImpact`. The AI review does not add a sentence to it. See [Callers and operators](wiki/Policy-cookbook.md#callers-and-operators).
- **What it is.** One plain line under the security surface rating that says whether people who use or run the code need to change anything, for example "Callers and operators: no change needed" or "Callers and operators: 2 changes (a new required input of the action; a renamed policy key)". It looks for changed public signatures, inputs and outputs of `action.yml` and of reusable workflows, policy schema keys, environment variable names, configuration files, deployment files and database migrations.
- **Who has it.** CodeRabbit's security architecture review ends with whether callers and operators need to change how they use or deploy the code [R7, R8].
- **How it fits.** Deterministic, from signals EIP already reads (the interface change count of PR risk, the changed file list and the diff), with a fixed sentence per signal and no file content in the text. An AI reading, behind the AI switch, may add one sentence; with AI off the line says "AI reading: not checked".

### 30. Review effort that weighs test and moved lines less (S)

- **Delivered** in [pull request #435](https://github.com/IcodeNet/icode-engineering-intelligence-platform/pull/435): a test line weighs a quarter and a moved line a fifth of a source line, in the minutes and the `Lines` band, and `run-summary.json` 1.16 shows the split; see [Review effort](artefact-schemas.md#review-effort).
- **What it is.** The review effort estimate counts a changed test line as a quarter of a source line, and a line that the change only moved (removed in one place and added unchanged in another) as a fifth. Documentation, lock and generated files stay out, as they are today. The estimate shows the weights it used.
- **Why these weights.** Most test lines are arrange and assert lines that repeat one pattern, so a reviewer reads them much faster than new logic; a quarter is a starting point that the evaluation of real reviews can tune. A moved line needs only a check that it arrived unchanged, not a fresh reading, so it weighs less again.
- **Who has it.** CodeRabbit estimated 25 minutes for the refactor above; EIP 1.10.0 estimated 95 minutes, because every changed line counts the same (5 minutes, plus 0.1 minute per line, plus 1 minute per file) and most of the change was new tests [R8]. With the test weight alone, the same change gives 304 source lines plus 0.25 × 566 test lines = 445.5 weighted lines, so 5 + 0.1 × 445.5 + 3 files = 52.55 minutes, which the estimator rounds up to 55. The moved lines of the refactor bring it lower still.
- **How it fits.** A change to the weights of `ReviewEffortEstimator`, which already tells test files from source files. The line bands of the score use the weighted lines too. Unit tests pin the minutes for a test-only change, a moved block and the mix above, and the weights go in `ReviewEffortWeights` with the others.

### 31. A fixed category and a fix effort per finding (S)

- **Delivered:** every finding has a fixed category and a fix effort from one rule table, shown under its message in `report.md` and in the Prompt for AI agents, and `findings.json` 1.8 writes them as `standardCategory` and `fixEffort`; see [Finding category and fix effort](artefact-schemas.md#finding-category-and-fix-effort). Line comments (feature 20) show them once that is built; the findings table at the top of the comment does not show them yet.
- **What it is.** Each finding shows a category from a short fixed list (functional correctness, security, maintainability, performance, tests, documentation, configuration, governance) and a fix effort: "quick win" (a fix of a few lines, or one that EIP can propose), "moderate" or "larger change". Both appear in the findings list, in the prompt for AI agents and in line comments (feature 20) once both are built.
- **Who has it.** Every CodeRabbit line comment carries a severity, a category and an effort tag such as "Quick win" [R8].
- **How it fits.** Findings already carry a `Category` field, but its values are free text that each plugin chooses, and the report does not show it. A table from rule to category and effort, with a test that every rule has an entry, keeps it deterministic. An AI finding takes the category its rule names, or "not checked".

### 32. Platform rule for tests that depend on one operating system (M)

- **Delivered:** the opt-in `portability` policy section, turned on by naming two or more platforms, gives one Minor finding per added test line in C#, Python, Java, JavaScript or TypeScript that uses a path root or separator from the platform's API, a drive letter or a `/tmp` path in a string, or a file name that differs only in letter case, when the test, its class, its module or its describe block has no platform check or skip; category Functional correctness, fix effort Quick win; see [Tests that depend on one operating system](wiki/Policy-cookbook.md#tests-that-depend-on-one-operating-system).
- **What it is.** A deterministic check that reports a test using an API whose result differs between Windows and Linux or macOS, with no guard. Examples in C# are `Path.GetPathRoot`, `Path.DirectorySeparatorChar`, a drive letter or a `/tmp` path written in the test, and a case-sensitive file name; similar patterns exist for Python (`os.sep`, `os.path.splitdrive`), Java and TypeScript. A guard is a platform check in the same test, such as `OperatingSystem.IsWindows()` or `RuntimeInformation.IsOSPlatform`, or a skip attribute.
- **Who has it.** CodeRabbit raised this as a Major functional correctness finding on the refactor above: a new test expected a path at the file system root to be refused, which holds on Linux but not on Windows, where the root is a drive [R8].
- **How it fits.** A built-in pattern pack over added lines of test files, like the AI use inventory, off by default and turned on with the platforms the project supports. Minor severity, so it does not gate unless the policy says so, with "quick win" as its fix effort (feature 31). Golden cases cover a guarded test, an unguarded test and a source file, which the rule does not read.

### 33. Related issues and change type from the description and branch name (S)

- **What it is.** A "Possibly related issues" list from the issue references in the description that do not close an issue ("Part of #12", "see #12", "refs #12") and from an issue number in the branch name (`fix/12-…`). The same reading lets the change type line use a branch prefix such as `refactor/` or `fix/` and the words "no behaviour change" in the description.
- **Who has it.** CodeRabbit listed the issue that the refactor was part of, and labelled the change "Refactor" [R8]. EIP reads only closing references ("Closes #12") for the linked issue check, so it found no related issue. Its change type line on `master` reads the title prefix, the linked issue labels and the files, so it would have said "not sure" for this pull request, whose title has no prefix.
- **How it fits.** Deterministic: the existing reference parser with a second list of words, and a branch name read as untrusted text with a length cap. Issue titles come from the GitHub API when the token can read them, and only numbers otherwise. A match by meaning, an issue that the text does not name, needs AI and says "not checked" when AI is off. The split with feature 16: feature 16 covers the pull requests and issues found from git history (who last changed the lines), and this feature covers the issues that the description and the branch name name.
- **Delivered:** the "Related issues" list right after the change type line, from the description's non-closing references and the branch name's issue number, and the change type from the branch prefix or "no behaviour change" when the title has no prefix; see [Related issues](wiki/Policy-cookbook.md#related-issues) and [Change type](wiki/Policy-cookbook.md#change-type). Not built: issue titles, which the host does not read, and the match by meaning, which says "not checked".

### 34. Walkthrough grouped by the code under change (S)

- **Delivered:** a changed source file and the changed tests that carry its name share one walkthrough row with the changed documents that name it, such as "`SarifIngest.cs` and its 2 test files"; see [Walkthrough](wiki/Policy-cookbook.md#walkthrough).
- **What it is.** Walkthrough rows that keep a source file with its tests and the documents that name it, such as "`SarifIngest.cs` and its 2 test files", instead of one row for the whole `review-host/src` folder and another for documentation.
- **Who has it.** CodeRabbit's walkthrough groups the files by layer, each with its source, tests and documents and a summary of what changed [R8].
- **How it fits.** Deterministic: a test file joins the source file whose name it carries (`SarifIngest*Tests.cs` with `SarifIngest.cs`), and a changed document joins it when it names that file; anything else stays in today's folder rows. The prose per area (feature 17, on `master`) then describes each group.

---

## Proposed order of small pull requests

1. Unpinned GitHub Actions check, off by default (feature 1).
2. Secret pattern pack refresh (feature 5).
3. AI use inventory pattern pack, Info only (feature 4).
4. Coverage of changed lines: Cobertura parser and finding (feature 2, part 1).
5. Coverage: LCOV parser, `run-summary.json` record and action input (feature 2, part 2).
6. Dependency change list for npm and NuGet lockfiles (feature 3, part 1).
7. Licence allow and deny lists (feature 3, part 2).
8. Noisy rule report in the trend report (feature 7).
9. Code health decline for functions matched by name (feature 6).
10. Recommended review order in the walkthrough (feature 11).
11. Design notes for duplication, co-change, plain-English checks and the MCP server (features 8, 9, 10 and 12) before any code.
12. One comment and a short top (feature 13).
13. Security surface rating (feature 14).
14. Change type and severity, then related pull requests and issues (features 15 and 16).
15. Pre-merge checks and the linked issue check (feature 19, with feature 10).
16. Walkthrough in prose and the sequence diagram (features 17 and 18, with feature 11).
17. Line comments with suggested fixes, then replies in review threads (features 20 and 21).
18. Learning from replies and more chat commands (features 22 and 23).
19. Finishing touches, self-checking AI findings, the explain page and generated tests (features 24 to 27): each one starts with a short design note in the same pull request series, and is then built.
20. Merge risk as "level N of 5" with one risk headline, and review effort that weighs test and moved lines less (features 28 and 30).
21. A fixed category and a fix effort per finding (feature 31); line comments (feature 20) show them once both are built.
22. Related issues and change type from the description and branch name, then the walkthrough grouped by the code under change (features 33 and 34).
23. Impact on callers and operators (feature 29), with the security surface rating. It is size M but sits among the S features because it extends the security surface block (feature 14), which is already on `master`, and reuses signals EIP already computes.
24. Platform rule for tests that depend on one operating system, off by default (feature 32).

When one of these is delivered, [the roadmap](roadmap.md) is updated in the same pull request.
