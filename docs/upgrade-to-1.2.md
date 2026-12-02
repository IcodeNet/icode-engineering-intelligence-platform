# Upgrade to 1.2

Release 1.2.0 needs no change to a working 1.1.0 caller workflow or repository policy. Every new input, secret and policy key is optional, and every new capability is off until you switch it on. This page lists what you may add, what behaves in a way that can surprise you, and how to pin the release.

[Changelog](../CHANGELOG.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## Pin the release

Pin the workflow, the scripts and the prebuilt Review Host to the same release. After `v1.2.0` is published, find the commit of the tag:

```bash
gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/ref/tags/v1.2.0 --jq '.object | "\(.type) \(.sha) \(.url)"'
```

If the type is `commit`, the SHA is the commit of the tag. If it is `tag` (an annotated tag), request the printed URL with `gh api <url> --jq .object.sha` to get the commit SHA. Then set `uses:` and `eip-ref` to the full 40-character commit SHA and `eip-version` to the tag:

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<tag-commit-sha>  # v1.2.0
    with:
      eip-ref: <tag-commit-sha>
      eip-version: v1.2.0
```

The workflow downloads the prebuilt `linux-x64` Review Host of the release, checks its SHA-256 and its build provenance, and fails unless the tag points at the commit of `eip-ref`. Details are in [Pin a release and run the prebuilt binary](cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary).

## New optional workflow inputs

All of these default to off or empty. The inputs marked "needs `eip-ref`" need the Review Host path of the workflow.

| Input | Default | Turns on | Guide |
|-------|---------|----------|-------|
| `use-baseline` | `false` | Pull request runs download the default-branch baseline so findings already there are `existing` | [Baseline](cross-repo-consumption.md#10-baseline-for-new-findings-only) |
| `publish-baseline` | `false` | A push to the default branch (or a `workflow_dispatch` there) uploads `baseline.json` | same |
| `baseline-retention-days` | `30` | Days the baseline artefact is kept, 1 to 90 | same |
| `ingest-artifacts` | empty | Scanner SARIF artefacts of the same run are read by the `ingest:` policy section (needs `eip-ref`) | [Ingest scanner results](wiki/Ingest-scanner-results.md) |
| `org-policy-repo`, `org-policy-ref`, `org-policy-path` | empty | An organisation policy layer pinned to a full commit SHA (needs `eip-ref`) | [Organisation policy](wiki/Organisation-policy.md) |
| `suggestions` | `false` | Fixes are posted as suggestion comments, together with `review.suggestions.enabled` in the policy (needs `eip-ref`) | [Fixes and suggestions](wiki/Policy-cookbook.md#fixes-and-suggestions) |

## New optional secrets

| Secret | Used by |
|--------|---------|
| `openai-api-key` | `ai.provider: openai` |
| `ai-api-key` | `ai.provider: openai-compatible` (optional for a server that needs no key) |
| `anthropic-api-key` | `ai.provider: anthropic` |
| `baseline-token` | `use-baseline` in a repository whose Actions artefacts need a token to read |
| `org-policy-token` | `org-policy-repo` when that repository is private |

`ai.provider: ollama` reads no key. The `azure-ai-endpoint`, `azure-ai-key` and `azure-ai-deployment` secrets keep their names; `azure-openai` runs on the stable OpenAI SDK. See [AI providers](ai-providers.md#workflow-secrets).

## Policy keys

A policy that sets none of these behaves as before, apart from the points under "Behaviour to check".

| Section | Keys |
|---------|------|
| `ai` | `provider`, `model` (`deployment` is an alias, and `model` wins when both are set), `timeoutSeconds`, `baseUrl`, `allowedHosts`, `allowPrivateNetwork`, `responseFormat`, `minConfidence`, `allowedProviders`, `allowedModels`, `fallback`, `maxCostPerRun`, `costPerMillionInputTokens`, `costPerMillionOutputTokens`, `costCurrency` |
| `gate` | `newFindingsOnly` |
| `architecture` | `matchMode` (`substring` by default, or `imports`) |
| `ingest` | A list of scanner sources |
| `review` | `suggestions.enabled` (off) |
| `customRules` | `rules[].replacement` gives a finding a fix |
| Organisation policy file only | `locked`, `lockPresets`, `lockViolation` |

Put the `ai` governance keys in a policy that is read from the base commit (`policy-source: base`, the default), so a pull request cannot loosen them. See [Governance](ai-providers.md#governance).

## Behaviour to check

- **AI findings are capped at `Major`.** A model cannot raise a `Blocker`, and AI findings never gate a merge. The `SeverityCapped` count in the `Ai` block records each cap. See [Reply format](ai-providers.md#reply-format).
- **Governance keys fail closed.** An `ai.allowedProviders`, `allowedModels` or `allowedHosts` that is not a list, or a `maxCostPerRun` that is not a number of at least 0, skips AI review with `Ai.Reason: governance-invalid` and an Info `EIP-Config` finding. An empty list `[]` restricts nothing: use `ai.enabled: false` to allow no provider. With a non-empty `allowedHosts`, the list must name the host of every provider in use, including `api.openai.com` and `api.anthropic.com`.
- **Policy YAML limits.** A policy layer that holds more than 50,000 nodes or nests more than 64 levels once aliases are expanded, or that has an alias inside its own anchor, is refused. A gating run fails and an advisory run uses the layers that remain, with an Info `EIP-Config` finding.
- **`tsconfig.json` and `imports` rules.** With `architecture.matchMode: imports`, path aliases come from the `tsconfig.json` in the pull request checkout, so a pull request can re-map an alias. The specifier as written is always matched too. Review changes to `tsconfig.json`, or keep `substring` mode for a strict boundary. See [Architecture boundaries](wiki/Policy-cookbook.md#architecture-boundaries).
- **SARIF `columnKind`.** `results.sarif` sets `run.columnKind` to `utf16CodeUnits`, so every column counts UTF-16 code units.
- **Schemas.** `findings.json` is schema 1.4: each finding has `fingerprintV2` and `status`, and a finding has a `fix` object only when it has a fix. Readers that accept schema major 1 keep working. `run-summary.json` is schema 1.3, with the additive `Ai`, `Baseline` and `Organisation` blocks, which are null or minimal when the feature is off. The 1.1.0 files carry `findings.json` 1.3 and `run-summary.json` 1.1.
- **`SecretScan` fingerprints.** A `SecretScan` finding in a modified file is fingerprinted with its line in the file at the pull request head. A de-duplication key you stored for such a finding does not match, so expect one new item per such finding. See [Integrations](integrations.md).
- **Baseline comparison.** Under `gate.newFindingsOnly`, `SecretScan` findings still gate by `gate.failThreshold`, and the `<name>.ingest-incomplete` finding of a gating ingest source always gates.

## Composite action

The action is the step-shaped alternative to the reusable workflow. It runs the verified prebuilt Review Host of a release, so it needs `eip-version`. `eip-ref` (not combined with `eip-version`) builds the Review Host from that commit with the .NET SDK for a commit that has no release; that path runs no checksum or build provenance check, so use only a SHA you have reviewed. It does not post comments, upload SARIF or touch labels: the caller's job does that, and so decides the permissions.

```yaml
      - name: EIP review
        id: eip
        uses: IcodeNet/icode-engineering-intelligence-platform@<tag-commit-sha>  # v1.2.0
        with:
          eip-version: v1.2.0
          policy-source: base
          advisory-only: "true"
          build-comment: "true"
```

Outputs include `gate-passed`, `risk-tier`, `active-findings`, `sarif-path` and `comment-path`. The full input and output tables and a complete job are in [Use as a step](cross-repo-consumption.md#13-use-as-a-step).

## Check the upgrade

1. Update `uses:`, `eip-ref` and `eip-version` to the release.
2. Open a pull request and check that the run uploads `findings.json` (schema 1.4) and `run-summary.json` (schema 1.3).
3. Add one optional capability at a time, in a pull request of its own, starting with the wiki page of that capability.
