# Install EIP in your own company

This page is for a company that has no relationship with the maintainers and wants to adopt EIP alone. It tells you which of two ways to use EIP to choose, what you need first, and which steps to follow. It links to the existing pages for the detailed steps instead of repeating them.

Examples use the invented organisation `acme-co`, the invented application repository `acme-orders-web` and the invented fork `acme-co/eip-fork`.

## 1. What EIP is

EIP (the Engineering Intelligence Platform) reviews every pull request (a proposed code change) in your GitHub repositories using fixed rules, with optional advice from an AI model, and posts one comment with the risk, the findings and suggestions. It can also turn those rules into a merge gate (a check that must pass before a change can merge) using GitHub's own checks, and every run leaves evidence files you can keep.

It runs in your own GitHub Actions (GitHub's built-in automation) on your runners (the machines that run the jobs). It runs on its own. The licence is MIT ([LICENSE](../LICENSE)).

## 2. Choose one of two ways to use it

| | (a) Call the public action at a pinned version | (b) Fork or mirror EIP into your own organisation |
|---|---|---|
| What you do | Your workflow names the public EIP repository and one release, fixed by its full commit identifier (a 40-character code, called a SHA). | You copy EIP into `acme-co/eip-fork` and point your workflows at your copy with the inputs `eip-repository` and `eip-signer-repository`. |
| Updates | You move the pin yourself when you choose to. A new release changes nothing until you do. Each release has an upgrade page ([upgrade-to-1.10.md](upgrade-to-1.10.md) is the newest). | You decide when to take upstream changes into your copy. You carry the work of merging them. |
| Supply chain (who you trust to supply the code that runs in your pull requests) | You trust the public repository. Each release carries a build record (an attestation, a signed statement of how and where the file was built) that the action checks before it runs the binary. The check cannot be switched off. | You trust your own copy, which you can review and freeze. A mirror that copies the upstream release files unmodified can still rely on the upstream build record. A fork that builds its own releases needs its own signing setup (section 6). |
| Support | The maintainers' published channels and the documentation. See section 9. | You support your copy yourself. |
| Effort | About ten minutes per repository. | Section 6 and section 7 first, then the same steps as (a). |

Choose (a) unless a rule of your company forbids running code from a repository you do not control. The reasoning for each case, and the exact trust rules, are in [Mirrors and forks](cross-repo-consumption.md#mirrors-and-forks).

## 3. Prerequisites

| Need | Detail and source |
|------|-------------------|
| GitHub account type | A GitHub organisation or personal account where you have admin rights on the repository to review. GitHub Actions must be enabled. |
| Runner | A Linux runner, x64 or arm64. The prebuilt binary is published for `linux-x64` and `linux-arm64` only ([releasing.md](releasing.md#the-architectures)). |
| .NET 10 | Needed only when the Review Host is built from source (`eip-ref` without `eip-version`, or a fork that builds its own releases). Every workflow that builds it installs `dotnet-version: "10.0.x"` ([`ci.yml`](../.github/workflows/ci.yml), [`eip-pr-review.yml`](../.github/workflows/eip-pr-review.yml), [`release.yml`](../.github/workflows/release.yml), [`action.yml`](../action.yml)). A run of a prebuilt release needs no .NET setup from you. |
| Python 3 | The reporting and helper scripts use `python3` from the runner. The workflows pin no Python version. They install `pyyaml` (and, in EIP's own CI, `cmarkgfm==2025.10.22` and `jsonschema==4.23.0`) with `pip` at run time ([`ci.yml`](../.github/workflows/ci.yml)). Any current Python 3 on a GitHub-hosted runner works in EIP's own CI; no minimum is stated. |
| `gh` command-line tool | Signed in with `gh auth status`, for the quickstart and the rollout kit ([quickstart](quickstart.md)). |
| Runner version | Self-hosted runners (machines you run yourself) need Actions Runner 2.327.1 or later ([upgrade-to-1.10.md](upgrade-to-1.10.md)). |
| Workflow permissions | The caller grants `contents: read`, `pull-requests: write`, `issues: write` and `security-events: write` ([Prerequisites](cross-repo-consumption.md#2-prerequisites)). Turn on **Allow GitHub Actions to create and approve pull requests** if the comment does not appear ([Access and trust](cross-repo-consumption.md#1-access-and-trust)). |
| Plan for enforcing | To require the EIP check before merging you need branch protection or a repository ruleset (a set of GitHub rules for chosen branches) ([Adoption 2: Enforce](wiki/Adoption-2-Enforce.md)). On GitHub, protected branches and required checks on a private repository need a paid GitHub plan (Team or higher); public repositories can use them on the free plan. Check [GitHub's plans page](https://docs.github.com/en/get-started/learning-about-github/githubs-plans) for the current terms. Advisory mode needs none of this. |

## 4. Path (a): call the public action at a pinned version

1. **Pin a release.** The caller workflow names one full commit SHA, and the rollout kit finds the latest stable release for you. Follow [Quickstart, step 1](quickstart.md#1-pin-the-eip-release-two-minutes).
2. **Add the workflow file.** Copy the caller workflow into `.github/workflows/` of `acme-co/acme-orders-web`. The template is [workflow-template.yml](workflow-template.yml). The step-shaped alternative, with every input and output, is [Use as a step](cross-repo-consumption.md#13-use-as-a-step).
3. **Add a minimal policy** (the file of rules that EIP reads) at `.github/eip/policy.yml`, as in [Quickstart, step 3](quickstart.md#3-add-a-minimal-policy-one-minute). The first policy keeps `gate.advisoryOnly: true`.
4. **Read the first advisory review** (advisory: findings are shown but never fail the job or block a merge). Open a pull request ([step 4](quickstart.md#4-open-a-pull-request-one-minute)) and read the comment ([step 5](quickstart.md#5-read-the-result-three-minutes)).
5. **Learn from it.** Follow [Adoption 1: Observe](wiki/Adoption-1-Observe.md) until you trust the findings.
6. **Move to enforcing mode.** Follow [Adoption 2: Enforce](wiki/Adoption-2-Enforce.md): set the gate off advisory in the policy and in the caller workflow, then require the EIP check in branch protection or a ruleset. Protect the caller workflow with code owners, as that page describes.
7. **Many repositories.** [Adoption 3: Organisation](wiki/Adoption-3-Organisation.md) and [Organisation policy](wiki/Organisation-policy.md) cover one policy for many repositories and the rollout script.
8. **Optional AI advice.** [Adoption 4: AI-assisted](wiki/Adoption-4-AI-assisted.md) and [Choose your model provider](wiki/Choose-your-model-provider.md).

Public EIP needs no token. A private copy needs `eip-repo-token` ([Cross-organisation token](cross-repo-consumption.md#5-cross-organisation-token)).

## 5. Path (b): fork or mirror into your own organisation

Choose the kind of copy first. The table in [Mirrors and forks](cross-repo-consumption.md#mirrors-and-forks) has four cases: the upstream default and the three below. In short:

| Your copy | `eip-repository` | `eip-signer-repository` | Result |
|-----------|------------------|-------------------------|--------|
| Mirror of upstream with its release files and history unmodified | your mirror | leave the default (upstream) | The upstream build record still proves who built the binary. |
| Fork that builds and signs its own releases | your fork | your fork | Your own release workflow is the trust anchor (section 6). |
| Source-only mirror | your mirror | not used | Build from source: leave `eip-version` empty and set `eip-ref` to a full SHA you reviewed. |

Steps:

1. Create the copy in `acme-co` with its full git history. Review the commit you intend to run.
2. For a fork, change the IcodeNet-specific names and the default branch name listed in section 7. An unmodified mirror changes none of them: its callers set `eip-repository` and leave the upstream signer, as in the second example below.
3. If you build your own releases, set up signing (section 6) and publish your first release.
4. Write the caller workflow in your application repositories. Pin every action to a full SHA, with the version as a comment:

   Fork that builds and signs its own releases:

   ```yaml
   on:
     pull_request:
       types: [opened, synchronize, reopened, ready_for_review]

   permissions:
     contents: read
     pull-requests: write
     issues: write
     security-events: write

   jobs:
     eip:
       uses: acme-co/eip-fork/.github/workflows/eip-pr-review.yml@0123456789abcdef0123456789abcdef01234567 # <your fork's release tag>
       with:
         eip-repository: acme-co/eip-fork
         eip-signer-repository: acme-co/eip-fork
         eip-ref: 0123456789abcdef0123456789abcdef01234567
         eip-version: <your fork's release tag>
       secrets:
         eip-repo-token: ${{ secrets.EIP_REPO_READ_TOKEN }}
   ```

   Unmodified mirror of the upstream release files: the same file, but `eip-repository` names the mirror and `eip-signer-repository` is left out, so the upstream signer stays in force:

   ```yaml
       with:
         eip-repository: acme-co/eip-mirror
         eip-ref: 0123456789abcdef0123456789abcdef01234567
         eip-version: <the upstream release tag>
   ```

   The full caller, with the merge queue trigger and every input, is [workflow-template.yml](workflow-template.yml).

   The SHA and version above are placeholders. The caller needs the four permissions of section 3. A private fork in the same organisation also needs its **Settings, Actions, General, Access** setting to allow your repositories ([Access and trust](cross-repo-consumption.md#1-access-and-trust)).
5. Add the policy, read the first advisory review and move to enforcing mode exactly as in section 4, steps 3 to 6.
6. On GitHub Enterprise Server read [GitHub Enterprise Server](wiki/GitHub-Enterprise-Server.md) first: the prebuilt binary path is not available there, so build from source.

The other reusable workflows (outcome recording, trend report, delivery metrics, findings to work items, fork comment publishing) check out the upstream repository for their scripts and take no `eip-repository` input. In your copy, change the `repository:` of their checkout ([Mirrors and forks](cross-repo-consumption.md#mirrors-and-forks)). The rollout kit `tools/rollout/onboard.sh` names the upstream repository as a constant, so change it in your copy if you use the kit with your fork.

## 6. Release and signing setup a fork needs

You need this only if your fork builds its own releases (the "fork that builds and signs its own releases" row above). A mirror of upstream release files does not.

What the repository documents, in [releasing.md](releasing.md):

- **What a release holds.** Eight files: for each of `linux-x64` and `linux-arm64`, the archive, its checksum, a CycloneDX software bill of materials (a list of the packages inside) and its checksum, plus a build record for each archive and one for each bill of materials ([What a release contains](releasing.md#what-a-release-contains)).
- **How it is built.** `release.yml` builds, creates the bill of materials, signs and publishes. Only its `attest` job holds `id-token: write` and `attestations: write`; `upload` holds `contents: write` ([Jobs and permissions](releasing.md#jobs-and-permissions)). Releases cannot be changed after publishing.
- **How a tag is created.** The `EIP cut release` workflow ([`cut-release.yml`](../.github/workflows/cut-release.yml)) creates the version tag after a person approves it in a GitHub environment (a named gate with its own secrets) called `release` ([Cut a release](releasing.md#cut-a-release)).
- **Your own GitHub App.** A GitHub App is a small identity you create in GitHub that can hold narrow permissions. The documented set-up ([Set up the release App and environment](releasing.md#set-up-the-release-app-and-environment)) is:
  1. Create an App (for example `eip-release-tagger`), webhook off, with the repository permission **Contents: Read and write** and every other permission **No access**, installable on your own account only. Note its App ID and Client ID, generate a private key, and install it on the fork only.
  2. Create the `release` environment with a required reviewer, deployment branches limited to `master`, `prevent_self_review` off and `can_admins_bypass` off (the page gives the `gh api` commands).
  3. Set two environment secrets, never repository secrets: `RELEASE_APP_CLIENT_ID` and `RELEASE_APP_PRIVATE_KEY`.
  4. Create a tag ruleset (a GitHub rule that protects tags) on `v*` (creation, update, deletion and non-fast-forward blocked) with the repository admin role and your App on its bypass list.
- **Verifying a release.** The `gh attestation verify` commands, with `--signer-workflow` naming the repository that signed ([releasing.md](releasing.md#the-sbom)). Replace the IcodeNet names in those commands with your fork.
- **Owner steps.** Cut a release candidate, check its assets, cut the release on the same commit, then move the self-review pin ([Owner steps](releasing.md#owner-steps)). Before the first cut, open the Wiki tab once and create the first page, or `EIP wiki publish` fails and blocks the cut ([Checks before a tag](releasing.md#checks-before-a-tag)).
- **Pre-release checks.** The `EIP live verify` workflow, run after each release candidate ([Verification status](verification-status.md#running-the-live-checks)).

Not documented (gaps):

- **The App's permissions apart from Contents.** The page says every other permission stays at **No access**; it does not say whether your organisation needs any extra setting for an App on a private repository.
- **The secrets of `eip-dashboard-aggregate.yml`.** It uses a GitHub App token action; the docs for that workflow are [dashboard-aggregate.md](dashboard-aggregate.md). This page does not state them, and you should read that page before enabling the aggregate.
- **A second App** is used by the self-test of the fix command (`eip-fix-self-test.yml`, environment `eip-fix-self-test`). No page lists its permissions. It runs only in the upstream repository and is not needed for a fork.
- **Attestations on a private fork.** The docs do not say which GitHub plan a private fork needs to publish and verify build records.
- **A first release for a fork** with no release history: the release checks compare against the latest tag, and the docs do not describe starting a fork's version numbering.

## 7. Every IcodeNet-specific name to change in a fork

The repository name `IcodeNet/icode-engineering-intelligence-platform` and the account `@IcodeNet` appear in these places. They matter to a fork; an unmodified mirror changes none of them. List them in your copy with:

```bash
grep -rn "IcodeNet" .github action.yml tools docs README.md
```

| File | What it names | Change to |
|------|---------------|-----------|
| [`action.yml`](../action.yml) | Defaults of `eip-repository` and `eip-signer-repository` | Your fork (or set the inputs in every caller). |
| [`.github/workflows/eip-pr-review.yml`](../.github/workflows/eip-pr-review.yml) | Defaults of the `eip-repository` and `eip-signer-repository` inputs (the `default:` of each input), and `EIP_UPSTREAM` | Your fork. |
| [`.github/workflows/eip-review.yml`](../.github/workflows/eip-review.yml) | The `uses:` that makes EIP review itself with a pinned upstream release | Your fork at one of its releases, or remove the workflow. |
| [`.github/CODEOWNERS`](../.github/CODEOWNERS) | `@IcodeNet` as owner of `/.github/workflows/`, `/.github/eip/` and `/.github/CODEOWNERS` | Your own account or team, so required code owner review (a rule that the named owners must approve changes to those paths) works. |
| `tools/rollout/onboard.sh` | The upstream repository as a constant (`eip_repo`) | Your fork. |
| `.github/workflows/eip-baseline-command.yml`, `eip-recheck-command.yml`, `eip-check-runs.yml`, `eip-dashboard-issue.yml`, `eip-dashboard-controls.yml`, `eip-dashboard-aggregate.yml`, `eip-trend-report.yml`, `eip-delivery-metrics.yml`, `eip-repo-health.yml`, `eip-findings-to-workitems.yml`, `eip-publish-fork-comment.yml`, `eip-record-pr-outcome.yml` | `repository:` of the checkout that fetches EIP's scripts, and defaults of workflow inputs | Your fork. |
| [`.github/workflows/eip-fix-command.yml`](../.github/workflows/eip-fix-command.yml) | `repository:` of its three checkouts, and the environment values `EIP_REPOSITORY` and `EIP_SIGNER_REPOSITORY` (both name the upstream repository) | Your fork for the checkouts and `EIP_REPOSITORY`. Set `EIP_SIGNER_REPOSITORY` to your fork if it signs its own releases, or leave it upstream for an unmodified mirror. |
| [`.github/workflows/eip-live-verify.yml`](../.github/workflows/eip-live-verify.yml) | Every job has `if: github.repository == 'IcodeNet/icode-engineering-intelligence-platform' && ...`, so in a fork all its jobs are skipped | Before you run the live verification of a release (section 6), change that upstream-only condition in each job to your fork's name. |
| [`.github/workflows/eip-self-test.yml`](../.github/workflows/eip-self-test.yml) | Only the `differential` job names the upstream repository, so it skips in a fork. The other jobs run in a fork on a pull request from the same repository that touches the workflow, the action, `.github/scripts/`, `.github/eip-self-test/` or `review-host/`; they skip for fork-origin and Dependabot pull requests | Keep it to test your changes, or disable it: delete the file, or turn the workflow off in the Actions tab. Change the `differential` condition to your fork's name to run that job too. |
| [`.github/workflows/eip-fix-self-test.yml`](../.github/workflows/eip-fix-self-test.yml) | Runs only in the upstream repository, on its default branch | Leave it; it needs its own GitHub App (section 6). |
| [`.github/workflows/cut-release.yml`](../.github/workflows/cut-release.yml) and [`release.yml`](../.github/workflows/release.yml) | Repository-level settings, not names: the `release` environment, its two secrets and the tag ruleset (section 6) | Create them in your fork. |
| `docs/` and `README.md` | Example commands and links that name the upstream repository | Your fork, where you publish the docs. |

**Default branch.** EIP's own workflows assume the default branch is `master`. A fork whose default branch is `main` must change these places, or keep `master`:

- [`.github/workflows/ci.yml`](../.github/workflows/ci.yml), `eip-perf.yml`, `eip-repo-health-self-test.yml`, `eip-self-test.yml`, `eip-review.yml` and `eip-wiki-publish.yml`: the `branches: [master]` trigger.
- [`.github/workflows/eip-wiki-publish.yml`](../.github/workflows/eip-wiki-publish.yml): the condition `github.ref == 'refs/heads/master'`.
- [`.github/workflows/cut-release.yml`](../.github/workflows/cut-release.yml): the text of the `sha` input, and the `release` environment's deployment branch (section 6).
- [`.github/scripts/cut-release-checks.sh`](../.github/scripts/cut-release-checks.sh): the default of `EIP_DEFAULT_BRANCH`, which the cut-release workflow checks the commit against.
- The branch rules in [releasing.md](releasing.md) and the ruleset names in the CODEOWNERS header.

The policy default and the `.github/eip/policy.yml` of the fork are yours to edit. Two EIP files that check documentation facts (`.github/scripts/check-doc-facts.py` and several workflow tests under `.github/scripts/tests/`) also mention the name, so run `python3 .github/scripts/check-doc-facts.py` and the script tests after the rename and update what they report.

## 8. What is only tested against stand-ins

[Verification status](verification-status.md) is the ledger. A row at the level "Stub- or structure-tested only" means the code runs in EIP's CI against a stand-in for the real service (a fake `gh`, a fake server) and no live run is part of CI, so your first run is the first live check. These rows are in that group:

- The composite action in release mode (`eip-version`).
- Baseline publish and use (`publish-baseline`, `use-baseline`).
- Organisation policy from a private repository (`org-policy-token`) and the rollout kit.
- Fix suggestions as review comments, and the AI fix command (`/eip fix`).
- The AI providers `azure-openai`, `openai` and `openai-compatible` (and the `anthropic` client tests; the real Anthropic API was measured once).
- The merge queue (`merge_group`).
- Shallow checkout on private repositories, and the pull request state lookup for private repositories.
- The rule health section of the trend report, and the trend report and delivery metrics workflows as whole workflows (their scripts were checked live; the workflows themselves were not).
- GitHub Enterprise Server ([GitHub Enterprise Server](wiki/GitHub-Enterprise-Server.md)).

The ledger also lists rows that no test or workflow runs live (for example the release attestation and upload jobs, and the deprecated outcome recording workflow). Read the ledger itself before you rely on a row: it changes with each release, and each row gives a one-line live check you can run.

## 9. Support

Commercial support and rollout help: **contact the maintainers.** This page states no price, service level or response time.

Today, the public channels are the documentation in this repository, the issue tracker, and [SECURITY.md](../SECURITY.md) for private reports of security problems (it also states which versions are supported).
