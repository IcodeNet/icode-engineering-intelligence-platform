# Organisation policy

One policy file governs many repositories. The effective policy has three layers: the EIP base policy, the organisation policy and the repository policy. The organisation policy can lock keys, so a repository cannot change them.

[Wiki home](Home.md) | [Adoption 3: Organisation](Adoption-3-Organisation.md) | [Policy cookbook](Policy-cookbook.md)

## The three layers

| Layer | Source | Who owns it |
|-------|--------|-------------|
| EIP base | `review-host/policy/policy.yml` in the EIP release | EIP |
| Organisation | A file in a repository of your organisation, pinned to a full commit SHA | The organisation policy owner |
| Repository | `.github/eip/policy.yml` of the repository under review | The repository team |

The host builds the effective policy in this order: base, then organisation, then repository. A higher layer wins, except for the keys the organisation locks.

Without an organisation policy (`org-policy-repo` unset) there are two layers, and a section in the repository policy replaces the whole base section. See [How the overlay works](Policy-cookbook.md#how-the-overlay-works).

## How layers merge

When an organisation policy is set, every step merges key by key:

- A map (a section, or a map inside a section) merges: keys of the higher layer replace the same keys of the lower layer, and keys it leaves out keep the lower value.
- A scalar or a list is replaced whole by the higher layer. A list is never combined with the list below it. This holds for `secretScan.patterns`, `architecture.forbiddenDependencies`, `customRules.rules`, `suppressions`, `ingest` and `crossRepo.forbiddenCrossings`, so a repository that sets one of these lists replaces the organisation list unless the organisation locks it.
- A key with no value is ignored.
- `plugins` and `prRisk.dimensions.analyzers` merge by entry name, then by key.
- `EIP_POLICY_OVERLAY=false` does not apply when an organisation policy is set; the host logs an Info note and merges the layers.

Example. The base policy has `gate: { failThreshold: Blocker, advisoryOnly: true, pluginTimeoutSeconds: 30 }`.

```yaml
# Organisation policy
gate:
  failThreshold: Major
```

```yaml
# Repository policy
gate:
  advisoryOnly: false
```

The effective gate is `failThreshold: Major`, `advisoryOnly: false`, `pluginTimeoutSeconds: 30`.

## The organisation policy file

The file is an ordinary policy file plus two settings that belong to the layer. They are not part of the effective policy.

```yaml
# eip/org-policy.yml in the repository acme-co/eip-policy
lockViolation: warn        # warn (default) or block
locked:
  - ai.allowedProviders
  - ai.allowedModels
  - ai.maxCostPerRun
  - gate.newFindingsOnly
  - secretScan

gate:
  failThreshold: Major
  newFindingsOnly: true

secretScan:
  enabled: true
  severity: Blocker
  patterns:
    - id: acme-token
      regex: "acme_[A-Za-z0-9]{32}"

ai:
  allowedProviders: [azure-openai]
  allowedModels: [gpt-4o*]
  maxCostPerRun: 0.5
```

The file is at most 256 KB.

## Locks

`locked` lists dotted policy keys. A key is a path through the policy, such as `ai.allowedProviders`, or a whole section, such as `secretScan`. A lock on a section covers every key inside it. Entries for named maps use the name: `plugins.SarifIngest.enabled`, `prRisk.dimensions.analyzers.BlastRadius.enabled`.

Before the repository policy is merged, the host removes every locked key from it. The value that applies is the organisation value, or the base value when the organisation sets none. A repository cannot change a locked key.

- Setting a locked key is a violation, even to the same value as the organisation.
- Names match without regard to case, so `plugins.sarifingest.enabled` is caught by a lock on `plugins.SarifIngest.enabled`.
- A repository value of the wrong shape that would replace a map holding a locked key (for example `ai: off` with `ai.allowedProviders` locked) is removed whole and counts as a violation.
- A lock whose key is not a policy key (a misspelling, or a key of a later EIP version) still applies, and the host reports an Info note.
- `locked` and `lockViolation` in a repository policy are unknown sections: they have no effect and the validator reports them.

Lock at least the governance keys of the AI review (`ai.allowedProviders`, `ai.allowedModels`, `ai.allowedHosts`, `ai.maxCostPerRun`), `secretScan`, and the gate keys you want to hold constant.

### What a violation causes

| `lockViolation` | Finding | Gate |
|-----------------|---------|------|
| `warn` (default) | Info `EIP-Config`, one per locked key the repository set | Never gates |
| `block` | Major `EIP-Policy-Lock`, one per locked key, marked as always gating | A gating run fails, even when `gate.failThreshold` is above Major |

A run gates when `advisory-only` is false in the workflow and the effective policy has `gate.advisoryOnly: false`. In an advisory run a `block` violation is reported as a Major finding and the run does not fail. When the run fails, `run-summary.json` has `GatePassed: false` and `Organisation.LockViolations` lists the keys.

A policy suppression for `EIP-Policy-Lock` hides the finding but does not stop the run from failing. Lock `suppressions` as well when repositories must not hide organisation findings.

## Where the organisation policy comes from

The file comes from outside the pull request. The workflow checks out a repository at a full commit SHA that the caller sets, copies the one file to `$RUNNER_TEMP/eip-org-policy/policy.yml`, removes the checkout from the workspace and gives the host the path in `EIP_ORG_POLICY_PATH`. The host refuses a path inside the pull request checkout, a symbolic link, a file over 256 KB, a file that is not a YAML map, an empty file, a `locked` that is not a list of dotted keys, and a `lockViolation` that is not `warn` or `block`.

| Input | Meaning |
|-------|---------|
| `org-policy-repo` | `<owner>/<repository>` that holds the file. Needs `eip-ref`. |
| `org-policy-ref` | Full 40-character lower-case commit SHA. A branch or tag is refused. |
| `org-policy-path` | Path of the file in that repository. Default `eip/org-policy.yml`. |

Pass the `org-policy-token` secret (contents read access) when the repository is private. See [cross-repo-consumption.md](../cross-repo-consumption.md#12-organisation-policy).

```yaml
    with:
      eip-ref: <tag-or-sha>
      org-policy-repo: acme-co/eip-policy
      org-policy-ref: 0123456789abcdef0123456789abcdef01234567
      org-policy-path: eip/org-policy.yml
```

The caller workflow is in the repository under review, so protect `.github/workflows/` with CODEOWNERS before relying on the layer: on a `pull_request` trigger the workflow file comes from the merge ref, and a pull request that edits it could drop the inputs.

To change the organisation policy, merge a change in the policy repository and raise `org-policy-ref` in each caller workflow. The rollout kit below does that for a repository list.

### A policy that cannot be used

A configured organisation policy that cannot be read is never replaced by a weaker policy in a gating run:

- Gating run (`advisory-only: false`): the run fails with the reason in the log. A file that the workflow cannot fetch or copy fails the workflow step. A file that the host refuses is an Info `EIP-Config` finding, and `run-summary.json` has `Organisation.Applied: false` and `GatePassed: false`.
- Advisory run: the run continues with the base and repository layers, and one Info `EIP-Config` finding gives the reason.

## What the run records

`run-summary.json` has an `Organisation` block, null when no organisation policy is set:

| Field | Meaning |
|-------|---------|
| `Applied` | `true` when the layer was read and merged |
| `Source` | `<owner>/<repository>@<commit>:<path>` as the workflow states it |
| `Sha256` | Hash of the organisation policy file |
| `LockViolation` | `warn` or `block` |
| `Locked` | The locked keys |
| `LockViolations` | The locked keys the repository policy set |

`Policy.Sha256` is the hash of the effective policy of all layers.

## Rollout kit

`tools/rollout/onboard.sh` opens the onboarding pull request in every repository of a list. It uses `gh api` (REST) and adds two files:

- `.github/workflows/eip-review.yml`, from [workflow-template.yml](../workflow-template.yml), with the EIP reference and, when given, the organisation policy inputs filled in.
- `.github/eip/policy.yml`, a minimal repository policy (advisory gate).

```bash
printf 'acme-co/orders-web\nacme-co/orders-api\n' > repos.txt

# Print the planned calls; nothing is called.
tools/rollout/onboard.sh --repos repos.txt --eip-ref v1.2.3 \
  --org-policy-repo acme-co/eip-policy \
  --org-policy-ref 0123456789abcdef0123456789abcdef01234567 \
  --dry-run

# Open the pull requests.
tools/rollout/onboard.sh --repos repos.txt --eip-ref v1.2.3 \
  --org-policy-repo acme-co/eip-policy \
  --org-policy-ref 0123456789abcdef0123456789abcdef01234567
```

Use a tag as `--eip-ref` only when the caller can pin it; a full commit SHA is stricter. The script is safe to run again:

- A repository with both files on its default branch is skipped.
- A repository with an open pull request from the branch (default `eip/onboard`, set with `--branch`) is skipped.
- A file already on the branch is not written again, so a repeated run finishes an interrupted one.

The token that `gh` uses needs contents and pull requests write access to each repository. The kit changes no repository setting.

### Require the check with a ruleset

A repository ruleset can require the EIP check before merge. The recipe is [tools/rollout/ruleset-require-eip.json](../../tools/rollout/ruleset-require-eip.json). An organisation owner applies it to the repositories that have the workflow:

```bash
# One repository
gh api -X POST repos/acme-co/orders-web/rulesets --input tools/rollout/ruleset-require-eip.json

# Many repositories: an organisation ruleset that targets them by name
gh api -X POST orgs/acme-co/rulesets --input tools/rollout/ruleset-require-eip-org.json
```

The check name is the caller job name, a slash, then the called job name. With the workflow template it is `EIP deterministic review / EIP deterministic review`. Open one pull request first and copy the name from its checks, because a required check that no workflow reports blocks every merge. The check passes in an advisory run, so require it from the first day and move to gating when the findings are trusted ([Adoption 2](Adoption-2-Enforce.md)).

Combine the ruleset with CODEOWNERS on `.github/workflows/` and `.github/eip/`, so a pull request cannot change the caller workflow or the repository policy it is judged by.
