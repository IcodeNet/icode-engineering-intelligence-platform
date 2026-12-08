# GitHub Enterprise Server

[Wiki home](Home.md)

EIP has not been run on a GitHub Enterprise Server (GHES) instance. This page says what the workflow and the scripts do on a server other than github.com, which parts are tested only with stand-ins, and what is not confirmed. It uses the invented organisation `acme-co` and the invented instance `ghes.example.com`.

## What is in place

- The review workflow and the composite action take the repository that supplies EIP from the `eip-repository` input, so a copy of EIP on your instance can be named instead of the upstream repository on github.com. See [Mirrors and forks](../cross-repo-consumption.md#mirrors-and-forks).
- `actions/checkout` reads the server from the run (`github.server_url`), so the checkout of `eip-repository` for `eip-ref` goes to your instance.
- The scripts that call `gh` (`fetch-review-host.sh`, `resolve-release.sh`) read `GITHUB_SERVER_URL`, which GitHub Actions sets on every runner. When it names a host other than `github.com` and `GH_HOST` is unset, they export `GH_HOST` for that host. They also copy `GH_TOKEN` to `GH_ENTERPRISE_TOKEN` when that is unset, because the GitHub CLI reads the token of an enterprise host from that variable. A `GH_HOST` or `GH_ENTERPRISE_TOKEN` that the job sets is kept. Without this, `gh release download` and `gh api` would address github.com.
- The git fetch of the release tag sends its credential to `github.server_url`, not to a fixed host.
- Verification of a prebuilt binary never falls back to a skip, and the download step fixes `EIP_VERIFY_ATTESTATION` to `true` in its own environment. When the attestation cannot be verified the run stops, and the error says which signer repository was required and, on a server other than github.com, that the lookup went to that server.

## Status

| Capability on GHES | Status |
|--------------------|--------|
| Build from source from a mirror (`eip-repository`, `eip-ref`, `eip-version` empty) | Designed to work. The workflow structure, the input checks and the scripts are tested in CI; no run on a GHES instance has happened. |
| Download of a prebuilt binary from a mirror (`gh release download` against the instance) | Tested with a stub `gh` that records `GH_HOST` and `--repo`. Not run against a real instance. |
| Build provenance of a prebuilt binary | Not available: `gh` 2.89.0 refuses GHES for attestation verification, so the run stops. See the next section. |
| Sticky comment, risk label, reviewer requests | Not verified. They use the run's token against the API of the instance. |
| SARIF upload to Code Scanning | Not verified. The step continues on error when Code Scanning is unavailable, and the review itself is not affected. |
| Third-party actions the workflow uses (checkout, artefact upload and download, .NET setup, SARIF upload) | Not verified. The workflow pins them by commit SHA. On GHES they must be available on the instance at those SHAs, for example in a synchronised copy of the actions. The pinned `actions/setup-dotnet`, `actions/upload-artifact`, `actions/download-artifact` and `actions/github-script` run on Node.js 24, so the runner must be Actions Runner [v2.327.1](https://github.com/actions/runner/releases/tag/v2.327.1) or later. The upstream pages of `actions/upload-artifact` and `actions/download-artifact` say that their version 4 and later are not supported on GHES, so the artefact steps may fail there. |
| Calling the workflow from a repository on the instance | Not verified. The workflow file must be on the instance (the mirror), and your organisation's policy must allow the reusable workflow and the actions it uses. |

## Build provenance on GHES

The prebuilt binary is verified with `gh attestation verify`. The GitHub CLI at version 2.89.0 refuses an enterprise host before any lookup: with `GH_HOST` set to a GHES host, `gh attestation verify` exits with "An unsupported host was detected. Note that gh attestation does not currently support GHES". The run therefore stops at the verification step, and does not skip it. Other CLI versions have not been checked here; a version that supports GHES would still need the instance to hold the attestations.

The scripts do not download from the instance and verify against github.com in the same run: the `gh` host is one value for the whole script, and that combination is not supported.

On GHES, build from source:

1. Mirror the repository with its full git history and review the commit you want.
2. Set `eip-repository` to the mirror, `eip-ref` to the full commit SHA (required for any repository other than upstream) and leave `eip-version` empty.

No attestation applies to a source build; the reviewed commit is the trust. The prebuilt binary path is not available on GHES, and there is no input that skips verification.

A caller for the recommended path:

```yaml
name: EIP review
on:
  pull_request:
    types: [opened, synchronize, reopened]
permissions:
  contents: read
  pull-requests: write
  issues: write
  security-events: write
jobs:
  eip:
    uses: acme-co/eip-mirror/.github/workflows/eip-pr-review.yml@0123456789abcdef0123456789abcdef01234567
    with:
      eip-repository: acme-co/eip-mirror
      eip-ref: 0123456789abcdef0123456789abcdef01234567
    secrets:
      eip-repo-token: ${{ secrets.EIP_REPO_READ_TOKEN }}
```

Pass `eip-repo-token` only when the run's own token cannot read the mirror. Use the same full commit SHA in `uses:` and in `eip-ref`.

## Runner requirements

The runner needs `bash`, `git`, `jq`, `python3`, `tar` and `curl`, a Linux operating system, and for a source build access to the .NET download host or a runner image with .NET 10. A prebuilt binary also needs the GitHub CLI (`gh`). The pinned `actions/checkout` runs on Node.js 24, the JavaScript runtime of GitHub Actions, so the runner must be Actions Runner [v2.327.1](https://github.com/actions/runner/releases/tag/v2.327.1) or later. See [Self-hosted runners](../cross-repo-consumption.md#self-hosted-runners).

## Other EIP workflows

The outcome, trend, delivery metrics, work item and fork comment workflows check out the upstream repository by name and have no `eip-repository` input. On GHES, copy the workflow into your mirror and change the `repository:` of its EIP checkout. They have not been run on a GHES instance.

## If a run fails

| Message | Cause | Fix |
|---------|-------|-----|
| `eip-repository must look like owner/name` | The value is not `owner/name`. | Use letters, digits, `.`, `_` and `-` on both sides of one `/`. |
| `could not download ... from release` | The release or its assets are missing in `eip-repository`, or the token cannot read it. | Check the release on the instance and `eip-repo-token`. |
| `build provenance verification failed ... release workflow of <signer>` | No matching attestation was found for the signer, or the attestation service is not available. | See [Build provenance on GHES](#build-provenance-on-ghes). Build from source, or name the fork that built the release in `eip-signer-repository`. |
| `GITHUB_SERVER_URL is not a plain http(s) server address without a port` | The base URL of the instance carries a path or other characters that a host name does not. | Check the base URL that the instance is configured with; the scripts accept `http(s)://host`, without a port, a path or credentials. |
