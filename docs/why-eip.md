# Why EIP for enterprises

The iCode Engineering Intelligence Platform (EIP) reviews every pull request with deterministic rules, publishes the result through native GitHub surfaces and leaves evidence of every run. This page lists the properties that matter to an engineering organisation that has to answer for what ships, and shows how to check each one yourself.

Every claim names the file or artefact that backs it, and describes what EIP does now. Work that is not built is listed in the [roadmap](roadmap.md).

Adoption path: [wiki home](wiki/Home.md). Set-up: [Quickstart](quickstart.md).

---

## The problem

- Review load grows with team size, and mechanical checks (a leaked credential, a layer crossing, a source change without a test) are the first thing a tired reviewer misses.
- Governance needs evidence: what was checked, what was found, who accepted it and why.
- Tools that send code to a third party, or that put a model in the merge path, are hard to approve.

## How EIP is built

```
Pull request
    -> GitHub Actions (your runner, your repository)
    -> Review Host (.NET): policy, plugins, suppressions, fingerprints, gate
    -> Artefacts: findings.json, report.md, results.sarif, routing.json, run-summary.json
    -> GitHub: sticky PR comment, risk label, Code Scanning annotations, check result
```

The reusable workflow is [`.github/workflows/eip-pr-review.yml`](../.github/workflows/eip-pr-review.yml). The host is under [`review-host/`](../review-host/).

---

## What it checks

| Check | What it catches | Example |
|-------|----------------|---------|
| **Architecture boundary** | A changed file that contains text it must not contain, or an added import that names a forbidden module (`matchMode: imports`) | Files under `src/ui` must not mention `src/server/db`, so a layer crossing is flagged in the pull request that introduces it |
| **Secret scan** | Credentials in added lines | The default patterns cover AWS access keys, GitHub tokens, Slack tokens and private keys; you add your own patterns |
| **Test expectation** | Source changes without a test change | A change under `src/` must be accompanied by a change to a test file |
| **PR risk** | Large or risky pull requests | A weighted score over 14 deterministic dimensions |
| **Cross-repo boundary** | A forbidden crossing between path prefixes | Files under `src/clients` must not mention `acme-orders-db` |
| **Work-item linkage** | A pull request with no work-item reference | Advisory `Info` finding when `#123` or `AB#456` is missing and the check is on |
| **AI code review** | Semantic issues in the diff | Security, bug risk, performance and maintainability; advisory only |

The secret scan matches regexes against added lines. It does not detect secrets by entropy.

PR risk is deterministic and policy driven. The dimensions are files touched, component complexity, conditional logic, branching logic, cyclomatic complexity, nesting depth, cognitive complexity, data and API dependency, interface change risk, test impact, risk unknowns, blast radius, hotspot churn and ownership dispersion. Thresholds and weights are set in the `prRisk` policy section, and the weighted score sets the `eip-risk-low`, `eip-risk-medium` or `eip-risk-high` label.

Suppressions are inline (`// eip-ignore:SecretScan` on the line, or on the line above, for findings that carry a line number) or in the policy (a `suppressions` entry with a rule, an optional file glob, a reason and an optional expiry date). Suppressed findings stay in `findings.json` with the reason and the source. See [Policy cookbook](wiki/Policy-cookbook.md#suppressions-with-expiry).

---

## Six properties

### 1. It runs in your CI

**What it means.** The workflow checks out the pull request and a pinned EIP ref on the runner, builds the Review Host there and runs it there. The checks read the diff and the working tree on that runner.

**Optional outbound calls.** The Review Host makes a network call only when you turn the matching feature on:

| Feature | Destination | Code |
|---------|-------------|------|
| AI review | The model endpoint you choose: Azure OpenAI or Azure AI Foundry, OpenAI, Anthropic, an OpenAI-compatible server, or Ollama | `AICodeReviewPlugin.cs` |
| Finding persistence | Your Azure Blob Storage account | `BlobPersistenceService.cs` |
| Work-item context | Azure DevOps REST API for your organisation | `AzureDevOpsApiWorkItemProvider.cs` |

The host contains no telemetry or usage-reporting code. The build downloads NuGet packages, as any .NET build does. On GitHub-hosted runners the code is on GitHub infrastructure, which already hosts it.

**Verify it.** Read the workflow file, then search `review-host/src` for `HttpClient` and the Azure client constructors: the three files above are the only matches.

### 2. Rules decide; AI advises

**What it means.** Deterministic plugins use only the diff, the checked-out repository (files, git history, `CODEOWNERS`) and the policy. They make no network calls and use no model. AI findings never gate a merge, whatever the policy says.

- `IAIReviewPlugin` marks AI plugins and `AIPluginNames` lists them (`AICodeReview`, `ReasoningStub`).
- `GateLogic.Passes` drops every finding whose source plugin is in `AIPluginNames` before it compares severity with the threshold.
- `plugins.<AI plugin>.advisoryOnly: false` in a policy is ignored and reported as an `EIP-Config` finding.
- `EIP-Config` findings, which describe EIP's own set-up, never gate. A run with no active findings passes at every threshold, including `failThreshold: Info`.
- A deterministic plugin that crashes or times out produces a `Major` `PluginFailure` finding that gates. An AI plugin failure stays advisory.
- Deterministic plugins can also be marked advisory-only per plugin.

**Verify it.** Read `review-host/src/ReviewHost.Contracts/IAIReviewPlugin.cs` and `review-host/src/ReviewHost.Core/GateLogic.cs`. The tests `AIFinding_Blocker_NeverGates_WithNoPluginsSection` and `AIFinding_Blocker_NeverGates_WhenPolicyDeclaresAdvisoryOnlyFalse` in `GateLogicTests.cs` cover it, and golden case `case-11-advisory-findings-never-gate` covers advisory-only plugins end to end.

### 3. Policy is code you review

**What it means.** The policy is a YAML file in your repository, so a change to a threshold or a rule goes through the same pull request review as code. The effective policy is the EIP base policy plus your repository policy, with an optional organisation policy between them. A section in your repository policy replaces the whole base section; sections you omit use the base. Policy suppressions take a reason and an optional expiry date; inline `eip-ignore` markers carry neither, so a gating policy sets `inlineSuppressions: { enabled: false }` as a complete section to ignore them. By default the workflow reads the repository policy from the pull request base commit, which holds only while a pull request cannot change the caller workflow. On a `pull_request` trigger the caller workflow comes from the merge ref, so before gating protect `.github/workflows/` and `.github/eip/` with `CODEOWNERS` and branch protection, or require the workflow through an organisation ruleset.

**Organisation policy.** One policy file in a repository of your organisation, pinned by commit SHA, sits between the EIP base policy and each repository policy. It can lock keys, such as the AI governance keys, that a repository cannot change. See [Organisation policy](wiki/Organisation-policy.md).

**Verify it.** Read `PolicyLoader.GetEffectivePolicyPath`, `OrgPolicyLayer.Compose` and the [default policy](../review-host/policy/policy.yml). The run log prints which sections come from the repository and which from the base.

### 4. Results appear where you already work

**What it means.** EIP uses native GitHub surfaces:

- One sticky comment, updated on each push.
- An `eip-risk-low`, `eip-risk-medium` or `eip-risk-high` label.
- SARIF 2.1.0 uploaded to Code Scanning, so findings annotate the diff. Each result carries a `partialFingerprints` entry (`eip/v1`). Annotations cover Minor findings and above that name a file (`report.annotations.minSeverity`), so Info findings and pull request level signals stay in the comment.
- The job result, which branch protection or a ruleset can require.
- Reviewer suggestions from `CODEOWNERS` in `routing.json`, with optional reviewer requests.

**Verify it.** Read `SarifWriter.cs` and the upload, comment, label and reviewer steps in `eip-pr-review.yml`.

### 5. Every run leaves evidence

**What it means.** Each run writes up to six artefacts (`findings.json`, `report.md`, `results.sarif`, `routing.json`, `baseline.json` and `run-summary.json`). The workflow uploads the first five with `if: always()`, so a failed run still leaves its findings; `baseline.json` is uploaded only by the opt-in `publish-baseline` job.

| Artefact | Content |
|----------|---------|
| `findings.json` | Every finding, with a SHA-256 based fingerprint, the plugin outcomes and the suppression metadata |
| `report.md` | The human-readable report |
| `results.sarif` | Code Scanning input |
| `routing.json` | Suggested reviewers from `CODEOWNERS` |
| `baseline.json` | Fingerprints of the active findings; uploaded as `<prefix>-baseline` by the opt-in `publish-baseline` job on the default branch |
| `run-summary.json` | Gate result, counts by severity and rule, duration, plugin outcomes and trend block |

Suppressed findings stay in `findings.json` with `IsSuppressed`, `SuppressionReason` and `SuppressionSource` (`inline` or `policy`). The workflow keeps artefacts for 14 days; Azure Blob persistence keeps them longer.

**Built, for each repository.** With a baseline file, each finding is `new` or `existing` and the run summary lists resolved findings, keyed by a line-independent fingerprint (`eip/v2`). Trends across runs are reported by the [trend report](wiki/Trend-report.md). The reusable workflow can publish the default-branch baseline and give it to pull request runs (`publish-baseline`, `use-baseline`), and the trend report records per-finding outcomes. Findings are tracked within one repository; across repositories, the [fleet view](dashboard-aggregate.md#fleet-view) of the dashboard aggregate shows a gate trend per repository.

**Verify it.** Read `FingerprintHelper.cs`, `ArtifactWriter.cs`, `RunSummaryWriter.cs` and `SuppressionEngine.cs`, then download the artefacts from any run.

### 6. Optional AI in your own Azure subscription

**What it means.** AI review is off by default (`ai.enabled: false`). When you turn it on, the endpoint, key and deployment come from your repository secrets and point at resources you own.

- The diff, the pull request title and body, and work-item text are redacted before the call: every `secretScan.patterns` regex, email addresses and IPv4 addresses are replaced with `[REDACTED:<id>]`.
- `ai.costBudgetPerRun` caps the estimated input cost; a larger diff is truncated.
- Each run records its AI use (deployment, prompt hash, tokens, redaction counts) in the `Ai` block of `run-summary.json`, without the endpoint, key or prompt content.
- Without an endpoint and key the plugin makes no call and returns no findings.
- AI findings are advisory (property 2).

Redaction applies to the diff, the pull request title, the pull request body and linked work-item text, each truncated to a fixed size after redaction. A pattern that times out replaces the whole text with `[REDACTED:timeout]`. Decide what you are willing to send before you turn AI on; see [Adoption 4](wiki/Adoption-4-AI-assisted.md).

**Verify it.** Read `AICodeReviewPlugin.cs` and `SecretRedactionService.cs`.

---

## Open source, no seat licence

EIP is MIT licensed ([LICENSE](../LICENSE)). There is no per-seat or per-repository fee. You can read, fork and pin every line that runs on your runners.

## Built for untrusted pull requests

- Every third-party action is pinned to a full commit SHA.
- The workflow requests four permissions and no more: `contents: read`, `pull-requests: write`, `issues: write`, `security-events: write`.
- The EIP checkout is moved outside the pull request workspace before the build, so a pull request cannot inject build settings such as a `Directory.Build.props` file.
- The comment, label, SARIF upload and reviewer steps skip pull requests from forks. An optional `workflow_run` publisher posts the comment for them with a minimal token, reading two artefact files as escaped data ([Fork pull requests](wiki/Fork-pull-requests.md)).

**Verify it.** Read the `Move EIP outside the PR workspace` step and the `if:` conditions in `eip-pr-review.yml`.

## Tested against its own golden set

The synthetic golden set under `review-host/src/ReviewHost.Tests/Golden/Cases` holds 11 cases for the deterministic checks. A drift check in CI fails when plugin output differs from the expected findings. AI review has its own labelled synthetic set, replayed offline in CI with a redaction canary test for every provider; one recorded run holds a live scorecard, for one model, and it is not a comparison between providers (see [AI evaluation](ai-evaluation.md#live-results)).

---

## What EIP is not

- Not a linter, a test runner or a replacement for human review.
- Not a full secret scanner: the secret scan matches the regexes in your policy against added lines.
- Not a conversational reviewer.
- Not a hosted dashboard. Run summaries feed the dashboard you already use ([integrations](integrations.md)).
- Architecture rules check whether a file contains given text, or, with `matchMode: imports`, whether an import statement on an added line names the target. They read the imports of C#, TypeScript, JavaScript, Python and Java files and resolve relative imports and simple tsconfig path aliases. They do not follow project references, `extends` chains or package manifests.

## What it costs

- GitHub Actions minutes for the review job, which has a 15-minute timeout.
- Azure usage in your subscription if you turn on AI review, persistence or work-item context.

Nothing else.

## How to start

Start in advisory mode on one repository: [Adoption 1: Observe](wiki/Adoption-1-Observe.md). The [wiki home](wiki/Home.md) maps the four stages.
