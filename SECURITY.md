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
