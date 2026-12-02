#!/usr/bin/env bash
# Checks that a release file is the file that was recorded: its SHA-256 equals the recorded digest and the content of its .sha256
# file. The default file is the release archive, whose digest the build job records after the smoke test; the SBOM is checked the same
# way with its own file name. release.yml runs it in the attest job before anything is signed and in the upload job before anything
# is published, with the digest that the build or sbom job passed on as a job output, so a file that changed in between is refused.
#
# Usage: check-archive-digest.sh <expected-sha256> <dir> [<asset>]
#   <asset>  the file name in <dir> (default: eip-review-host-linux-x64.tar.gz); <asset>.sha256 must exist beside it
set -euo pipefail

expected="${1:?usage: check-archive-digest.sh <expected-sha256> <dir> [<asset>]}"
dir="${2:?usage: check-archive-digest.sh <expected-sha256> <dir> [<asset>]}"
asset="${3:-eip-review-host-linux-x64.tar.gz}"
if [[ ! "${asset}" =~ ^[0-9A-Za-z][0-9A-Za-z._-]*$ ]]; then
  echo "::error::the asset name must be a plain file name"
  exit 1
fi

if [[ ! "${expected}" =~ ^[0-9a-f]{64}$ ]]; then
  echo "::error::the recorded digest must be 64 lower-case hexadecimal characters"
  exit 1
fi
if [[ ! -f "${dir}/${asset}" || ! -f "${dir}/${asset}.sha256" ]]; then
  echo "::error::${asset} or its .sha256 file is missing in ${dir}"
  exit 1
fi
actual="$(sha256sum -- "${dir}/${asset}" | cut -d' ' -f1)"
if [[ "${actual}" != "${expected}" ]]; then
  echo "::error::${asset} changed after its digest was recorded: recorded ${expected}, now ${actual}"
  exit 1
fi
if ! (cd -- "${dir}" && sha256sum -c -- "${asset}.sha256" >/dev/null 2>&1); then
  echo "::error::${asset}.sha256 does not match ${asset}"
  exit 1
fi
if [[ "$(cat -- "${dir}/${asset}.sha256")" != "${expected}  ${asset}" ]]; then
  echo "::error::${asset}.sha256 must hold exactly the recorded digest and the name ${asset}"
  exit 1
fi
echo "${asset} is unchanged (sha256 ${expected})"
