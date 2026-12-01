# Add EIP to your repository

This is the onboarding checklist for adding the iCode Engineering Intelligence Platform (EIP) to any company's GitHub repository. When you finish, EIP runs on every PR and posts a single sticky comment with findings and a link to the artefacts.

**Detailed reference:** [Cross-repo consumption guide](cross-repo-consumption.md) covers access, inputs, cross-organisation tokens and troubleshooting.
**Copy-paste workflow:** [workflow-template.yml](workflow-template.yml).

Examples use an invented app, `acme-orders-web`, in the organisation `acme-co`.

---

## 1. Access to the EIP workflow (one-time)

Your repository must be allowed to call the EIP reusable workflow at `IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml`.

- **EIP repo public:** nothing to do, as long as your organisation's Actions policy allows reusable workflows from public repositories.
- **EIP repo private:** the EIP repo owner grants access under **Settings → Actions → General → Access** (for example to repositories in the same organisation or enterprise account), or your organisation uses a fork or mirror of EIP that it controls.
- **Restrictive Actions policy:** if your organisation only allows listed actions and reusable workflows, add the EIP workflow (pinned to a tag or SHA) to the allow list.

See [cross-repo-consumption.md](cross-repo-consumption.md#1-access-and-trust).

---

## 2. Add the workflow file

In your repository, create `.github/workflows/eip-review.yml` from the [workflow template](workflow-template.yml) and replace the placeholders:

- **`EIP_REF`**: replace both occurrences with a release tag (for example `v1.0.0`) or a commit SHA.
- **`policy-path`**: path to your policy file relative to the repository root (default `.github/eip/policy.yml`).
- **`artifact-prefix`**: prefix for uploaded artefacts (for example `eip`).
- **Optional inputs**: `test-watch-paths`, `test-file-regex`, `architecture-scan-prefixes`, `architecture-forbidden-text`; keep them in line with your policy file.

Use the same pinned ref in `uses: ...@<ref>` and in `eip-ref:`.

Keep the template's `permissions:` block as it is. A called workflow gets at most the permissions its caller grants, and EIP needs all four:

- `contents: read` to check out the PR merge ref.
- `pull-requests: write` for the sticky PR comment and optional reviewer requests.
- `issues: write` for the `eip-risk-*` label, because GitHub manages PR labels through the issues API.
- `security-events: write` to upload SARIF to Code Scanning.

---

## 3. Add the policy file

Create the policy file at the path you set in `policy-path`. It defines gate behaviour, architecture rules, secret patterns, test expectations and PR risk thresholds. The **policy overlay** applies: provide a full policy or only the sections you want to change; missing sections inherit from the EIP default at [review-host/policy/policy.yml](../review-host/policy/policy.yml).

A minimal starting point:

```yaml
gate:
  failThreshold: Blocker
  advisoryOnly: true        # start advisory; switch to false when the signal is trusted

architecture:
  forbiddenDependencies:
    - fromPrefix: src/ui
      toPrefix: src/server/db

testExpectation:
  enabled: true
  watchPathPrefixes: [src/]
  testPathPrefixes: [src/]
  testFileNameRegexes: ["\\.test\\.(ts|tsx)$"]
```

---

## 4. Cross-organisation token (only if needed)

The `eip-repo-token` secret is optional. Without it, the workflow checks out EIP with the run's own token. It is needed only when the EIP repo is private or in another organisation that the caller's token cannot read:

1. Create a fine-grained personal access token (or GitHub App token) with **Contents: Read-only** on the EIP repo.
2. In your repository: **Settings → Secrets and variables → Actions → New repository secret**, named `EIP_REPO_READ_TOKEN`.
3. In your workflow, pass it under `secrets:` as `eip-repo-token: ${{ secrets.EIP_REPO_READ_TOKEN }}`.

---

## 5. Trigger and verify

- Open a PR (or push to an existing one). The workflow runs on `pull_request` (opened, synchronize, reopened, ready_for_review).
- In the run, check that "Build Review Host" and "Run Review Host" succeed.
- On the PR, a single **EIP sticky comment** appears with "What is EIP?" and a link to the run; download `findings.json` and `report.md` from the run artefacts.

If no comment appears, check that the organisation allows **GitHub Actions to create and approve pull requests**. Fork PRs never get a comment (by design).

---

## 6. Optional: AI review and persistence

Add optional secrets to enable AI code review and/or finding persistence:

| Secret | Purpose |
|--------|---------|
| `AZURE_AI_ENDPOINT` | Azure AI Foundry / Azure OpenAI endpoint |
| `AZURE_AI_KEY` | Azure AI API key |
| `AZURE_AI_DEPLOYMENT` | Model deployment name (optional) |
| `AZURE_STORAGE_CONNECTION_STRING` | Azure Blob Storage for finding persistence |

Pass them under `secrets:` as `azure-ai-endpoint`, `azure-ai-key`, `azure-ai-deployment` and `azure-storage-connection-string`. Without them, AI returns no findings and persistence is skipped. Enable AI in policy with `ai: { enabled: true }`. See [Azure AI setup](azure-ai-setup.md).

---

## 7. Optional: integrations

Turn findings into GitHub issues (`gh`) or Azure Boards work items (`az boards`), hook follow-on workflows into each run, and feed dashboards from the run summary. See [integrations.md](integrations.md).

---

## Summary

| Step | Action |
|------|--------|
| 1 | Make sure your repository can call the EIP reusable workflow. |
| 2 | Add `.github/workflows/eip-review.yml` from the [workflow template](workflow-template.yml). |
| 3 | Add your policy file (for example `.github/eip/policy.yml`). |
| 4 | Only if the caller's token cannot read EIP (private or another organisation), add `EIP_REPO_READ_TOKEN` and pass `eip-repo-token`. |
| 5 | Open a PR and confirm the run and the sticky comment. |
| 6 | Optionally add Azure AI and Azure Storage secrets. |
| 7 | Optionally wire up integrations. |

The supported integration is the **reusable workflow** (`eip-pr-review.yml`). An action or container image may be offered later for repositories that cannot call external workflows.
