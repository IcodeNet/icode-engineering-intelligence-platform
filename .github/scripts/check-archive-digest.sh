#!/usr/bin/env bash
# Checks that the release archive is the archive that was smoke-tested: its SHA-256 equals the digest recorded before the SBOM step
# and the content of its .sha256 file. release.yml runs it between the SBOM step and the attestations, so nothing that ran in between
# can change what is signed.
#
# Usage: check-archive-digest.sh <expected-sha256> <dist-dir>
set -euo pipefail

expected="${1:?usage: check-archive-digest.sh <expected-sha256> <dist-dir>}"
dir="${2:?usage: check-archive-digest.sh <expected-sha256> <dist-dir>}"
asset="eip-review-host-linux-x64.tar.gz"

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
  echo "::error::${asset} changed after the smoke test: recorded ${expected}, now ${actual}"
  exit 1
fi
if ! (cd -- "${dir}" && sha256sum -c -- "${asset}.sha256" >/dev/null 2>&1); then
  echo "::error::${asset}.sha256 does not match ${asset}"
  exit 1
fi
recorded="$(cut -d' ' -f1 < "${dir}/${asset}.sha256")"
if [[ "${recorded}" != "${expected}" ]]; then
  echo "::error::${asset}.sha256 does not hold the recorded digest"
  exit 1
fi
echo "${asset} is unchanged (sha256 ${expected})"
