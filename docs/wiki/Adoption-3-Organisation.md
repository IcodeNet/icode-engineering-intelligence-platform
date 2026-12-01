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
| Organisation-level policy inheritance (one policy governing many repositories) | Planned |
| Cross-repository trend dashboard | Planned |
| Finding lifecycle (new, recurring, resolved) | Planned |

Until organisation-level inheritance exists, each repository holds its own full policy sections. Keep one reference policy in a template repository, copy it into each repository by pull request, and let each repository change only what it needs. Treat the copy as a convention, not a feature: EIP does not compare the copies.

## Policy to switch on

Pin one EIP version in every caller workflow, with the same full commit SHA in `uses:` and `eip-ref:`. Move all repositories to a new version in one coordinated set of pull requests.

Add boundary rules that span layers or services. The check scans changed files in the repository under review and flags a file under `fromPrefix` whose content contains the text `toPrefix`:

```yaml
crossRepo:
  enabled: true
  repositories:
    - name: acme-orders-web
      dependsOn: [acme-orders-api]
      boundaryPaths: [src/clients]
  forbiddenCrossings:
    - fromPrefix: src/clients
      toPrefix: acme-orders-db
    - fromPrefix: src/ui
      toPrefix: acme-payments-internal
```

`repositories` documents the intended dependencies. The check reads `forbiddenCrossings`; no check reads `repositories` today. `enabled: true` is required because the section replaces the base section.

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
| Weekly trend | `eip-weekly-report.yml` and `build-trend-report.sh`; see [integrations](../integrations.md#weekly-trend-report) |
| Gate pass rate by repository | `GatePassed` per run summary |

## Exit criteria

- The target repositories are at stage 2, on one pinned EIP version.
- Policy changes flow by pull request to the repositories, and the reference policy has an owner.
- A quarterly rule review is in the calendar: look at `CountsByRule` and the suppression list, retire rules nobody acts on and tighten the ones that catch real defects.

Stage 4 is independent of this stage: go to [Adoption 4: AI-assisted](Adoption-4-AI-assisted.md) when you want advisory AI review.
