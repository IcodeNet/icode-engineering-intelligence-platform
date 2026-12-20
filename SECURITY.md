# Security policy

This policy covers the iCode Engineering Intelligence Platform (EIP) in this repository.

## Supported versions

| Version | Supported |
|---------|-----------|
| The latest minor release | Yes: fixes ship in the next release after the latest minor release: a patch, or a new minor release. A new minor release can include breaking changes; its upgrade page says what to change. |
| `master` | Yes: fixes land here first |
| Older minor releases | No: upgrade to the latest minor release |

Pin to a release tag and its commit SHA as described in [Pin a release and run the prebuilt binary](docs/cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary).

## Report a vulnerability

Use GitHub private vulnerability reporting. Open the **Security** tab of this repository and choose **Report a vulnerability**. The report is visible only to the maintainers until a fix is published.

Private vulnerability reporting is a repository setting that the repository owner enables. If the button is missing, the setting is off: open a public issue that asks for a private channel and contains no detail of the vulnerability.

Do not report a vulnerability in a public issue, a pull request or a discussion.

A useful report names the affected version or commit, the component, the steps to reproduce on a synthetic repository, and the impact. Do not include real secrets or customer data.

## Scope

In scope:

- The Review Host (`review-host/`), including its plugins, policy loading, redaction and the AI client guards.
- The reusable workflows in `.github/workflows/` and their permissions.
- The composite action (`action.yml`) and the helper scripts in `.github/scripts/`.
- Release assets and their attestations: the `linux-x64` and `linux-arm64` archives, their checksums, their build provenance, and the CycloneDX SBOM of each with its attestation.
- The rollout kit in `tools/rollout/` and the reporting module in `reporting/`.

Out of scope:

- An adopter's own policy choices, branch protection, rulesets, secrets handling and scanners, including a policy that an adopter sets to be permissive.
- Third-party AI providers, gateways and models, and the scanners whose SARIF output is ingested.
- GitHub, GitHub Actions and other platform behaviour that the platform's own security process covers.
- Findings that need an attacker to already hold write access to the adopter's default branch or its secrets.

## How a report is handled

The maintainers acknowledge a report, assess it and agree a fix and a disclosure plan with the reporter. A confirmed vulnerability is fixed on `master`, shipped in the next release after the latest minor release: a patch, or a new minor release. A new minor release can include breaking changes; its upgrade page says what to change. The fix is described under Security in [CHANGELOG.md](CHANGELOG.md). The reporter is credited on request. A report that is not a vulnerability is closed with an explanation.

Verify a release before you use it: check the SHA-256 of the archive and its build provenance with `gh attestation verify`. The SBOM lists the NuGet packages of the Review Host for your own vulnerability scanning; it does not list the .NET runtime that the self-contained binary bundles, so track runtime advisories separately. `gh attestation verify --predicate-type https://cyclonedx.org/bom` verifies it, as [Releasing](docs/releasing.md) describes.

## Supply-chain checks

This repository scores itself with [OpenSSF Scorecard](https://scorecard.dev/). The OpenSSF (Open Source Security Foundation) is a Linux Foundation project, and Scorecard is its free, open source tool that checks a public repository against a list of supply-chain security practices and gives each a score from 0 to 10. The practices include pinned workflow actions, least-privilege workflow tokens, branch protection, code review, dependency update tooling, signed releases, a security policy and a licence. It reads only the repository's settings and history; it does not scan the Review Host's code for vulnerabilities.

The workflow `.github/workflows/scorecard.yml` runs on every push to `master`, weekly, on a manual run, and when a branch protection rule changes. Its job holds two extra permissions: `security-events: write` to upload the results to Code Scanning, and `id-token: write` to publish them to the public Scorecard service (OIDC, no secret). Publishing is free for a public repository.

Results appear in three places:

- **Security tab, Code scanning**: findings that break the Scorecard policy bundled with the action, under the category `openssf-scorecard`. That policy leaves some checks out (for example signed releases and contributors) and uses its own threshold for each check, and one check can raise several alerts, so the alerts are not one per low score.
- **The public report**: <https://scorecard.dev/viewer/?uri=github.com/IcodeNet/icode-engineering-intelligence-platform>, which the badge at the top of the [README](README.md) links to.
- **The run's artefacts**: the `scorecard-sarif` file, kept for 5 days.

A low score is a prompt to improve, not a vulnerability: report real vulnerabilities as described above.
