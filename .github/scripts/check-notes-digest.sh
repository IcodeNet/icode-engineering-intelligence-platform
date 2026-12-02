#!/usr/bin/env bash
# Checks the release notes file against the digest the build job recorded. The recorded value is the SHA-256 of release-notes.md or
# the word none when the tag has no CHANGELOG.md section. The upload job runs it before it uses the notes for the release, so a file
# that another job or a replaced artefact supplied is refused.
#
# Usage: check-notes-digest.sh <sha256-or-none> <dir>
set -euo pipefail

expected="${1:?usage: check-notes-digest.sh <sha256-or-none> <dir>}"
dir="${2:?usage: check-notes-digest.sh <sha256-or-none> <dir>}"
notes="${dir}/release-notes.md"

if [[ "${expected}" == "none" ]]; then
  if [[ -e "${notes}" || -L "${notes}" ]]; then
    echo "::error::release-notes.md exists but the build recorded no release notes"
    exit 1
  fi
  echo "no release notes recorded and none present"
  exit 0
fi
if [[ ! "${expected}" =~ ^[0-9a-f]{64}$ ]]; then
  echo "::error::the recorded notes digest must be 64 lower-case hexadecimal characters or none"
  exit 1
fi
if [[ -L "${notes}" || ! -f "${notes}" ]]; then
  echo "::error::release-notes.md is missing or not a regular file"
  exit 1
fi
actual="$(sha256sum -- "${notes}" | cut -d' ' -f1)"
if [[ "${actual}" != "${expected}" ]]; then
  echo "::error::release-notes.md changed after its digest was recorded: recorded ${expected}, now ${actual}"
  exit 1
fi
echo "release-notes.md is unchanged (sha256 ${expected})"
