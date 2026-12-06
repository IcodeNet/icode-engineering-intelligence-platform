# Dashboard aggregate

The reusable workflow `.github/workflows/eip-dashboard-aggregate.yml` gathers the [dashboard records](dashboard-record.md) of many repositories into one dataset in a private repository of your organisation. A static dashboard reads that dataset.

## What stays inside your GitHub

- The workflow runs in **your** private dashboard repository, on **your** runners, with **your** GitHub App.
- It reads the `<artifact-prefix>-dashboard-record` artefacts of your repositories through the GitHub REST API and commits the dataset to your dashboard repository. Nothing is sent anywhere else, and no EIP service receives data.
- The only thing it takes from the public EIP repository is the script and the schema, at the `eip-ref` you pin.

## Set it up

1. **Create a private repository** for the dataset, for example `acme-co/eip-dashboard`.
2. **Create a GitHub App** owned by the organisation, with the repository permission **Actions: Read** (Metadata: Read is added by GitHub). It needs no write permission and no webhook. Install it on the repositories you want on the dashboard. The workflow mints a token with Actions read only, for the listed repositories only, and the token is revoked when the job ends.
3. **Add the secrets** to the dashboard repository: `EIP_DASHBOARD_APP_CLIENT_ID` (the App's client ID) and `EIP_DASHBOARD_APP_PRIVATE_KEY` (a private key of the App).
4. **Add a caller workflow** on a schedule: copy [dashboard-aggregate-template.yml](dashboard-aggregate-template.yml) to `.github/workflows/eip-dashboard.yml`, set the repository list and pin `EIP_REF` to the commit SHA of a release tag. The calling job grants `contents: write`, which the workflow uses with the run's own `GITHUB_TOKEN` to commit to the dashboard repository only.

If a ruleset protects the default branch of the dashboard repository, allow the workflow to push to it, or run the caller on another branch.

## Inputs and secrets

| Input | Default | What it does |
|-------|---------|--------------|
| `repositories` | (required) | Repositories to read, one `owner/name` per line, all with the same owner (the account the App is installed on), at most 100. `#` starts a comment |
| `artifact-prefix` | `eip` | The `artifact-prefix` the review workflow runs with in those repositories |
| `review-workflow` | `eip-review.yml` | File name of the caller workflow that runs the EIP review in those repositories |
| `days` | `30` | Lookback window in days, 1 to 90. Artefacts are kept for the retention the review workflow sets, so a longer window finds only the records that remain |
| `output-dir` | `data` | Folder of the dashboard repository that holds the dataset; relative, without `..` or a leading `.` |
| `eip-ref` | (required) | Tag or commit SHA of the EIP repository to take the script and schema from; use the same value as in the `uses:` line, so no unpinned code runs with write access |

| Secret | What it is |
|--------|------------|
| `app-client-id` | Client ID of the GitHub App |
| `app-private-key` | Private key of the GitHub App |

The output `records-accepted` is the number of records accepted in the run.

## What it does

The **fetch** job, with the App token, lists the completed runs of `review-workflow` created in the window in each repository, lists the `<artifact-prefix>-dashboard-record` artefacts of those runs and downloads only those. Each record is validated and the accepted ones are staged as a short-lived artefact of the run. The **commit** job, with the run's `GITHUB_TOKEN` and no App credential, validates the staged records again, writes the dataset and commits it with the message `Update EIP dashboard data`. When nothing changed, or the caller runs on a tag rather than a branch, it commits nothing.

## Dataset

```text
data/
  index.json
  acme-co/
    acme-orders-web/
      7000000001-1.json
      7000000002-2.json
```

- `data/<owner>/<repo>/<runId>-<attempt>.json` holds `record`, one validated record, and `source`, what the Actions API says about its run (`repository`, `runId`, `latestAttempt`, `runCreatedAt`, `runUpdatedAt`, `headSha`, `event`, `headRepository`, `headBranch` and `kind`), written as sorted, indented JSON. A record that is already there is left as it is, so a re-run gives the same files. Records are never deleted; a record that leaves the window stays in the dataset.
- `kind` sorts runs by how far their result can be trusted, from the run's event, head repository and head branch and the repository's default branch (read through the API): `default-branch` (a push to the default branch), `merge-queue`, `pull-request` (a pull request from the same repository), `fork` (the head repository is another one, or unknown) or `other`.
  A tag named like the default branch also gives a `push` run with that name as its head branch, so a review caller that triggers on every `push` could have such a tag's run classed as `default-branch`. Give the `push` trigger of the review caller a `branches:` filter, as the [workflow template](workflow-template.yml) does (`push: branches: [<default-branch>]`).
- `data/index.json` holds `schemaVersion` (`1.0`) and `repositories`, one entry per listed repository and per repository folder in the dataset, sorted by name:

| Property | What it holds |
|----------|---------------|
| `repository` | `owner/name` |
| `records`, `forkRecords` | Number of records in the dataset, and how many of them come from fork runs |
| `lastRun` | `runId`, `runAttempt`, `runCreatedAt`, `timestamp`, `event`, `pullRequest` and `headSha` of the last run: the newest `default-branch` or `merge-queue` run when there is one, otherwise the newest `pull-request` run, ordered by the API's creation time (never by the record's own time); `null` when there is neither. Fork and `other` runs are never the last run |
| `lastGateSource` | The `kind` of that run (`default-branch`, `merge-queue` or `pull-request`), or `null` |
| `eipVersion`, `lastGate`, `lastRiskTier` | The EIP version, the gate (`result` and `gatePassed`) and the risk tier of that record, or `null` |
| `totals` | Over all records except fork records: `gatePass`, `gateFail` and `gateAdvisory` runs, and the sums of `activeFindings`, `totalFindings` and `suppressedFindings` |

A `default-branch` or `merge-queue` run outranks newer pull request runs however old it is, so read `lastRun.runCreatedAt` to judge how current `lastGate` is.

The index has no generation time, so an unchanged dataset gives an unchanged index.

## Records are untrusted

A record comes from a run in another repository, so the workflow treats it as data. Anyone who can write to the dashboard repository is trusted: the second validation of stored files against their `source` is a consistency check, not a security boundary. The content of a pull request run's record, its counts and gate, cannot be verified: the binding below stops a record from passing as another run or pinning the summary, but not from misreporting its own run, which is why the index prefers default-branch and merge-queue runs and keeps fork runs apart.

- **Caps.** At most 1,000 runs and 1,000 artefacts listed per repository (a listing that reaches the cap is reported as `listing-capped`); at most 200 records per repository and 2,000 per run, newest first; an archive of at most 2 MiB plus zip overhead, holding exactly one member, `dashboard-record.json`, which is not a symbolic link and at most 2 MiB, a cap that applies again to the compact encoding of the validated record, at fetch and at merge alike; strings of at most 4,000 characters, at most 10,000 `details` entries and 500 keys per count map.
- **Strict validation.** Strict UTF-8 JSON with no duplicate keys, `NaN` or `Infinity`; `schemaVersion` with major version 1; every type, required property, pattern and date-time of [the schema](../schemas/dashboard-record.schema.json); the values listed there for `event`, `riskTier` and `gate.result`, with `gatePassed` agreeing with a `pass` or `fail`; every number from 0 to 10^9.
- **Bound to the run.** A pull request can upload its own record, so every record must agree with what the Actions API says about the run it came from: the same repository (never `null`), run id, `event` and `headSha` (`headSha` may be `null` only for `other`), an attempt no higher than the run's, and a `timestamp` between the run's creation and last update, within 10 minutes. A `pull_request_target` run is refused as `pull-request-target-unsupported`, because the API gives the base commit as its head while the record carries the pull request head. The index orders runs by the API's creation time, so a record cannot claim to be the newest.
- **Refusals.** A record that fails is not written. The job summary lists each refusal with the repository, run, artefact and a reason, for example `too-large`, `unexpected-members`, `not-json`, `schema-version`, `schema:$.gate:required`, `schema:$.counts.activeFindings:range`, `repository-mismatch`, `run-mismatch`, `event-mismatch`, `head-sha-mismatch` or `timestamp-outside-run`. A repository that cannot be listed is reported as `listing-failed` and the other repositories go on.
- **Normalised.** Properties the schema does not describe are dropped, and every string and map key has invisible, bidirectional and control characters removed again.
- **No symbolic links.** The dataset is never written through a symbolic link, at a file or at a folder.
- **Never run or followed.** Nothing in a record is executed, and no link or path in it is opened or fetched.
- **Details as written.** `details` is kept as the record has it: a list stays a list, and `null` (when the repository sets `dashboard.details: false`) stays `null`.

Planned: dashboard views over the dataset (risk, quality and trend views across repositories).
