#!/usr/bin/env bash
# Downloads the prebuilt Review Host for a release tag, verifies it and extracts the executable. The asset is chosen by the
# architecture of the runner (RUNNER_ARCH, set by GitHub Actions): X64 selects eip-review-host-linux-x64.tar.gz and ARM64 selects
# eip-review-host-linux-arm64.tar.gz. Any other value is an error.
# Fails closed: any checksum, archive-shape or attestation problem stops the run before anything
# from the archive executes.
#
# Environment:
#   EIP_VERSION            release tag, for example v1.2.0 or the pre-release v1.2.0-rc.1 (required)
#   EIP_REPOSITORY         <owner>/<repo> that publishes the release: the assets are downloaded from it (required unless EIP_LOCAL_ASSET_DIR)
#   EIP_SIGNER_REPOSITORY  <owner>/<repo> whose .github/workflows/release.yml must have built and attested the archive (default
#                          IcodeNet/icode-engineering-intelligence-platform). It is passed to `gh attestation verify` as --repo and
#                          as the signer workflow's repository. A mirror that re-hosts the upstream assets unmodified keeps the
#                          default, so the upstream attestations still verify; a fork that builds its own releases sets its own
#                          repository. It never defaults to EIP_REPOSITORY: a repository does not vouch for its own releases.
#   EIP_DEST_DIR           directory that receives the ReviewHost executable (required)
#   GH_TOKEN               token for gh (required unless EIP_LOCAL_ASSET_DIR)
#   EIP_EXPECTED_COMMIT    full commit SHA of the release tag; the attestation must be bound to it
#                          (required while attestation verification is on)
#   EIP_VERIFY_ATTESTATION true (default) verifies build provenance with `gh attestation verify`
#                          (source ref, source commit, hosted runner); false skips it (tests only).
#                          A missing `gh attestation` command is an error.
#   RUNNER_ARCH            X64 or ARM64 (required; GitHub Actions sets it on every runner)
#   GITHUB_SERVER_URL, GH_HOST   on a server other than github.com, `gh` is pointed at it (eip-gh-host.sh); see
#                          docs/wiki/GitHub-Enterprise-Server.md, which says what is and is not verified there
#   EIP_LOCAL_ASSET_DIR    test hook: read the two assets from this directory instead of the release
set -euo pipefail

case "${RUNNER_ARCH:-}" in
  X64) rid="linux-x64" ;;
  ARM64) rid="linux-arm64" ;;
  "") echo "::error::RUNNER_ARCH is not set. The prebuilt Review Host is chosen by the runner architecture: X64 selects linux-x64 and ARM64 selects linux-arm64."; exit 1 ;;
  *) echo "::error::the prebuilt Review Host exists for X64 and ARM64 Linux runners, but RUNNER_ARCH is '${RUNNER_ARCH}'. Use an X64 or ARM64 Linux runner, or build the Review Host from source with eip-ref (leave eip-version empty)."; exit 1 ;;
esac
asset="eip-review-host-${rid}.tar.gz"
version="${EIP_VERSION:?EIP_VERSION is required}"
dest="${EIP_DEST_DIR:?EIP_DEST_DIR is required}"
verify_attestation="${EIP_VERIFY_ATTESTATION:-true}"
upstream="IcodeNet/icode-engineering-intelligence-platform"
signer="${EIP_SIGNER_REPOSITORY:-${upstream}}"

# <owner>/<name> as GitHub allows it; the value is never echoed, so a malformed one cannot inject a workflow command.
repo_pattern='^[A-Za-z0-9][A-Za-z0-9_-]*/[A-Za-z0-9._-]+$'
check_repo() { # check_repo <variable name> <value>
  if [[ ! "$2" =~ ${repo_pattern} || "$2" == */. || "$2" == */.. ]]; then
    echo "::error::$1 must look like owner/name (letters, digits, '.', '_' and '-')"
    exit 1
  fi
}

if [[ ! "${version}" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
  echo "::error::eip-version must look like v1.2.3 or v1.2.3-rc.1, got '${version}'"
  exit 1
fi

# A release can carry the linux-x64 asset only; the message for a missing arm64 asset names the source build as the way out.
missing_hint=""
if [[ "${rid}" == "linux-arm64" ]]; then
  missing_hint=" A release without ${asset} has no arm64 binary: build from source instead (leave eip-version empty and set eip-ref), or use an X64 runner."
fi

# On a server other than github.com `gh` is pointed at that server for the download and for the attestation lookup.
# shellcheck source=eip-gh-host.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/eip-gh-host.sh"
eip_gh_host_setup || exit 1

work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT

if [[ -n "${EIP_LOCAL_ASSET_DIR:-}" ]]; then
  cp -- "${EIP_LOCAL_ASSET_DIR}/${asset}" "${EIP_LOCAL_ASSET_DIR}/${asset}.sha256" "${work}/" \
    || { echo "::error::${asset} and its checksum were not found in ${EIP_LOCAL_ASSET_DIR}.${missing_hint}"; exit 1; }
else
  repo="${EIP_REPOSITORY:?EIP_REPOSITORY is required}"
  check_repo EIP_REPOSITORY "${repo}"
  gh release download "${version}" --repo "${repo}" \
    --pattern "${asset}" --pattern "${asset}.sha256" --dir "${work}" \
    || { echo "::error::could not download ${asset} and its checksum from release ${version} of ${repo}. Check that the release exists and has binaries attached.${missing_hint}"; exit 1; }
fi

# Checksum: the .sha256 file holds "<64 hex>  <name>"; compare the hash to the archive's own.
expected="$(awk 'NR==1 {print tolower($1)}' "${work}/${asset}.sha256")"
if [[ ! "${expected}" =~ ^[0-9a-f]{64}$ ]]; then
  echo "::error::${asset}.sha256 does not start with a SHA-256 hash"
  exit 1
fi
actual="$(sha256sum "${work}/${asset}" | awk '{print $1}')"
if [[ "${expected}" != "${actual}" ]]; then
  echo "::error::checksum mismatch for ${asset}: expected ${expected}, got ${actual}"
  exit 1
fi
echo "Checksum verified: ${actual}"

# Provenance: proves the archive was built by this repository's release workflow, run from the
# release tag, at the tag's commit, on a GitHub-hosted runner. Fails closed.
# The repository that must have signed it is EIP_SIGNER_REPOSITORY: the upstream repository unless the caller names a fork that
# builds its own releases. Verification cannot be switched off for a real run.
if [[ "${verify_attestation}" == "true" ]]; then
  check_repo EIP_SIGNER_REPOSITORY "${signer}"
  commit="${EIP_EXPECTED_COMMIT:-}"
  if [[ ! "${commit}" =~ ^[0-9a-f]{40}$ ]]; then
    echo "::error::EIP_EXPECTED_COMMIT must be the full 40-character commit SHA of ${version}"
    exit 1
  fi
  if ! gh attestation verify --help >/dev/null 2>&1; then
    echo "::error::gh attestation is not available; cannot verify build provenance"
    exit 1
  fi
  gh attestation verify "${work}/${asset}" --repo "${signer}" \
    --signer-workflow "${signer}/.github/workflows/release.yml" \
    --source-ref "refs/tags/${version}" \
    --source-digest "${commit}" \
    --deny-self-hosted-runners \
    || {
      echo "::error::build provenance verification failed for ${asset}: it must have been built and attested by the release workflow of ${signer}"
      if [[ "${EIP_GH_HOST_NON_DEFAULT:-false}" == "true" ]]; then
        echo "::error::the GitHub CLI is pointed at ${GH_HOST:-a server other than github.com}, so the attestation was looked up there. Attestation verification needs the attestation service of the server that holds the attestations; if that server does not offer it, the run stops here and does not skip the check. See docs/wiki/GitHub-Enterprise-Server.md"
      fi
      exit 1
    }
  echo "Build provenance verified"
fi

# The archive holds exactly one entry, ReviewHost. Anything else is refused before extraction.
entries="$(tar -tzf "${work}/${asset}")"
if [[ "${entries}" != "ReviewHost" ]]; then
  echo "::error::${asset} must contain exactly one entry named ReviewHost"
  exit 1
fi

# The entry must be a regular file: a symlink, hardlink or directory is refused.
kind="$(tar -tvzf "${work}/${asset}" | cut -c1)"
if [[ "${kind}" != "-" ]]; then
  echo "::error::the ReviewHost entry in ${asset} is not a regular file"
  exit 1
fi

mkdir -p -- "${dest}"
tar -xzf "${work}/${asset}" -C "${dest}" --no-same-owner --no-same-permissions ReviewHost
chmod 0755 "${dest}/ReviewHost"
echo "Review Host ${version} extracted to ${dest}/ReviewHost"
