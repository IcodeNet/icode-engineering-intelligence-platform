# What EIP does and why it matters

The iCode Engineering Intelligence Platform (EIP) runs on every pull request as a GitHub Actions workflow. It performs deterministic checks, optionally adds advisory AI review, and writes structured output. The reasons an engineering organisation adopts it, and how to verify each one, are on [Why EIP for enterprises](why-eip.md). The staged adoption path is in the [wiki](wiki/Home.md).

## Checks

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

### PR risk dimensions

PR risk is deterministic and policy driven. The dimensions are files touched, component complexity, conditional logic, branching logic, cyclomatic complexity, nesting depth, cognitive complexity, data and API dependency, interface change risk, test impact, risk unknowns, blast radius, hotspot churn and ownership dispersion. Thresholds and weights are set in the `prRisk` policy section, and the weighted score sets the `eip-risk-low`, `eip-risk-medium` or `eip-risk-high` label.

## Output

- **One sticky pull request comment**, updated in place on each push.
- **SARIF to GitHub Code Scanning**, so findings appear as annotations on the diff.
- **Run artefacts**: `findings.json` (schema v1.4), `report.md`, `results.sarif`, `routing.json` and `run-summary.json`.
- **Reviewer routing** from `CODEOWNERS`, written to `routing.json`, with optional reviewer requests.
- **A merge gate**: advisory by default. Set `advisoryOnly: false` in the policy and `advisory-only: false` in the workflow to block, then require the check in branch protection.

## Suppressions

- **Inline:** `// eip-ignore:SecretScan` on the line, or on the line above, for findings that carry a line number. A gating policy sets `inlineSuppressions: { enabled: false }` as a complete section, so markers do not suppress.
- **Policy:** a `suppressions` entry with a rule, an optional file glob, a reason and an optional expiry date.

Suppressed findings stay in `findings.json` with the reason and the source. See [Policy cookbook](wiki/Policy-cookbook.md#suppressions-with-expiry).

## AI and persistence

**AI review.** With `ai.enabled: true` and the provider you choose (Azure OpenAI, OpenAI, Anthropic, an OpenAI-compatible server or Ollama), the redacted diff goes to that endpoint and structured findings come back, advisory only. Without credentials the plugin makes no call. See [Choose your model provider](wiki/Choose-your-model-provider.md).

**Persistence.** With `persistence.enabled: true` and an Azure Storage connection string, each run's artefacts are kept under `{repo}/{year-month}/{run-id}/`.

**Run summary.** `run-summary.json` carries counts by severity and rule, the gate result, the duration, the plugin outcomes and a trend block, ready for the GitHub CLI, the Azure DevOps CLI, follow-on workflows or a dashboard.

**Cost.** GitHub Actions minutes for the review job, plus Azure usage in your subscription if you turn on AI review, persistence or work-item context.

## What it is not

- Not a replacement for human review. Engineers remain accountable for logic and design.
- Not a linter, a test runner or an end-to-end suite.
- Not authoritative when AI is involved. AI findings are advisory and never gate a merge.
- Not a full secret scanner.
- Not a hosted dashboard.

## Adopting it

1. Add `.github/workflows/eip-review.yml`, a short caller of the reusable workflow ([template](workflow-template.yml)).
2. Add `.github/eip/policy.yml` with the sections you want to change.
3. Open a pull request.

Start advisory, learn which rules are accurate for your code, then enforce. The step-by-step guide is [Add EIP to your repository](add-eip-to-your-repo.md), and the stages are in [Adoption 1: Observe](wiki/Adoption-1-Observe.md).
