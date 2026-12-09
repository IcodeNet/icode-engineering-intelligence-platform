# Adoption 3: Organisation

Roll EIP out across many repositories on one pinned version, with the same stage-2 gate and rules that cross boundaries.

[Wiki home](Home.md) | Previous: [Adoption 2: Enforce](Adoption-2-Enforce.md) | Next: [Adoption 4: AI-assisted](Adoption-4-AI-assisted.md)

## Entry criteria

- At least one repository meets the [Adoption 2](Adoption-2-Enforce.md) exit criteria.
- A named policy owner for the organisation.
- The organisation's Actions policy allows the EIP reusable workflow, pinned to a tag or SHA. See [cross-repo-consumption.md](../cross-repo-consumption.md#1-access-and-trust).

## What exists and what is planned

| Capability | Status |
|------------|--------|
| One reusable workflow, pinned by tag or commit SHA, used by every repository | Built |
| A thin policy file per repository on top of the EIP base policy | Built |
| Forbidden crossings between path prefixes (`crossRepo`) | Built |
| SARIF to Code Scanning in every repository | Built |
| Artefacts kept in Azure Blob Storage for audit | Built |
| [Organisation policy](Organisation-policy.md): one policy file that governs many repositories, with locked keys | Built |
| Rollout kit: one script opens the onboarding pull request across a repository list, and a ruleset requires the check | Built |
| Default pull request template and issue forms in the onboarding pull request (`onboard.sh --templates-from`; a repository's own file wins) | Built |
| Cross-repository trend dashboard (one view across all repositories): the [fleet view](../dashboard-aggregate.md#fleet-view) of the dashboard aggregate, with a gate trend per repository | Built |
| Finding lifecycle per repository (new, existing, resolved; default-branch baseline; per-finding outcomes in the trend report) | Built |

Keep the organisation policy in one repository, pin it by full commit SHA in every caller workflow, and let each repository hold a thin overlay. The organisation policy locks the keys that repositories must not change, such as the AI governance keys and the secret scan. See [Organisation policy](Organisation-policy.md).

Without an organisation policy each repository holds its own full policy sections, because a section in the repository policy replaces the whole base section.

## Policy to switch on

Pin one EIP version in every caller workflow, with the same full commit SHA in `uses:` and `eip-ref:`. Move all repositories to a new version in one coordinated set of pull requests. The [rollout kit](Organisation-policy.md#rollout-kit) opens the onboarding pull request in each repository of a list and the [ruleset recipe](Organisation-policy.md#require-the-check-with-a-ruleset) requires the check. To add the default pull request template and issue forms to those pull requests, render them from your policy and pass the folder with [`--templates-from`](Organisation-policy.md#add-the-pull-request-template-and-issue-forms); a repository keeps any template file it already has.

Set the organisation policy with `org-policy-repo`, `org-policy-ref` and `org-policy-path` ([inputs](../cross-repo-consumption.md#12-organisation-policy)).

Add boundary rules that span layers or services. The check scans changed files in the repository under review and flags a file under `fromPrefix` whose content contains the text `toPrefix`:

```yaml
crossRepo:
  enabled: true
  forbiddenCrossings:
    - fromPrefix: src/clients
      toPrefix: acme-orders-db
    - fromPrefix: src/ui
      toPrefix: acme-payments-internal
```

The check reads `enabled` and `forbiddenCrossings` only. A `repositories` key has no effect and is reported as one Info `EIP-Config` note. `enabled: true` is required unless an organisation policy is set, because without one the section replaces the base section.

Keep findings in Azure Blob Storage for audit and trends:

```yaml
persistence:
  enabled: true
  containerName: eip-findings
```

Pass `azure-storage-connection-string` under `secrets:` in the caller workflow. The host uploads `findings.json`, `run-summary.json`, `results.sarif` and `report.md` to `<repo>/<year-month>/<run-id>/` in the container. The upload runs only when the policy has `persistence.enabled: true` and the connection string is present. With persistence off the secret is ignored, so the policy decides whether findings reach storage.

## What to measure

| Question | Source |
|----------|--------|
| Repositories onboarded and the stage of each | Your own register; EIP does not keep one |
| Rule hit rates across repositories | `CountsByRule` in each run summary, collected from the Blob container |
| Weekly trend | `eip-trend-report.yml`; see [Trend report](Trend-report.md) |
| Gate pass rate by repository | The gate section of the [trend report](Trend-report.md), or `GatePassed` per run summary |

## Exit criteria

- The target repositories are at stage 2, on one pinned EIP version.
- Policy changes flow by pull request to one policy repository, callers raise `org-policy-ref` to adopt them, and the organisation policy has an owner.
- A quarterly rule review is in the calendar: look at `CountsByRule` and the suppression list, retire rules nobody acts on and tighten the ones that catch real defects.

Stage 4 is independent of this stage: go to [Adoption 4: AI-assisted](Adoption-4-AI-assisted.md) when you want advisory AI review.
