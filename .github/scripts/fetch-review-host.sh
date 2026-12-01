#!/usr/bin/env bash
# Downloads the prebuilt Review Host for a release tag, verifies it and extracts the executable.
# Fails closed: any checksum, archive-shape or attestation problem stops the run before anything
# from the archive executes.
#
# Environment:
#   EIP_VERSION            release tag, for example v1.1.0 (required)
#   EIP_REPOSITORY         <owner>/<repo> that publishes the release (required unless EIP_LOCAL_ASSET_DIR)
#   EIP_DEST_DIR           directory that receives the ReviewHost executable (required)
#   GH_TOKEN               token for gh (required unless EIP_LOCAL_ASSET_DIR)
#   EIP_VERIFY_ATTESTATION true (default) verifies build provenance with `gh attestation verify`;
#                          false skips it. When true and gh has no attestation command, a warning is logged.
#   EIP_LOCAL_ASSET_DIR    test hook: read the two assets from this directory instead of the release
set -euo pipefail

asset="eip-review-host-linux-x64.tar.gz"
version="${EIP_VERSION:?EIP_VERSION is required}"
dest="${EIP_DEST_DIR:?EIP_DEST_DIR is required}"
verify_attestation="${EIP_VERIFY_ATTESTATION:-true}"

if [[ ! "${version}" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
  echo "::error::eip-version must look like v1.2.3, got '${version}'"
  exit 1
fi

work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT

if [[ -n "${EIP_LOCAL_ASSET_DIR:-}" ]]; then
  cp -- "${EIP_LOCAL_ASSET_DIR}/${asset}" "${EIP_LOCAL_ASSET_DIR}/${asset}.sha256" "${work}/" \
    || { echo "::error::assets not found in ${EIP_LOCAL_ASSET_DIR}"; exit 1; }
else
  repo="${EIP_REPOSITORY:?EIP_REPOSITORY is required}"
  gh release download "${version}" --repo "${repo}" \
    --pattern "${asset}" --pattern "${asset}.sha256" --dir "${work}" \
    || { echo "::error::could not download ${asset} and its checksum from release ${version} of ${repo}. Check that the release exists and has binaries attached."; exit 1; }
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

# Provenance: proves the archive came from this repository's release workflow.
if [[ "${verify_attestation}" == "true" && -z "${EIP_LOCAL_ASSET_DIR:-}" ]]; then
  if gh attestation verify --help >/dev/null 2>&1; then
    gh attestation verify "${work}/${asset}" --repo "${EIP_REPOSITORY}" \
      --signer-workflow "${EIP_REPOSITORY}/.github/workflows/release.yml" \
      || { echo "::error::build provenance verification failed for ${asset}"; exit 1; }
    echo "Build provenance verified"
  else
    echo "::warning::gh attestation is not available on this runner; build provenance was not verified (the checksum was)"
  fi
fi

# The archive holds exactly one entry, ReviewHost. Anything else is refused before extraction.
entries="$(tar -tzf "${work}/${asset}")"
if [[ "${entries}" != "ReviewHost" ]]; then
  echo "::error::${asset} must contain exactly one entry named ReviewHost"
  exit 1
fi

mkdir -p -- "${dest}"
tar -xzf "${work}/${asset}" -C "${dest}" ReviewHost
chmod 0755 "${dest}/ReviewHost"
echo "Review Host ${version} extracted to ${dest}/ReviewHost"
