#!/usr/bin/env bash
# Checks that a downloaded artefact directory holds exactly the expected files: each a regular file (no symbolic link, no directory)
# with a plain name, and nothing else. release.yml runs it in the attest and upload jobs on each artefact, which is downloaded into a
# directory of its own, so a job that wrote an extra file cannot add or replace a file of another artefact.
#
# Usage: check-artefact-files.sh <dir> <file-name>...
set -euo pipefail

dir="${1:?usage: check-artefact-files.sh <dir> <file-name>...}"
shift
if [[ $# -eq 0 ]]; then
  echo "::error::name at least one expected file"
  exit 1
fi
if [[ ! -d "${dir}" ]]; then
  echo "::error::${dir} is not a directory"
  exit 1
fi

for name in "$@"; do
  if [[ ! "${name}" =~ ^[0-9A-Za-z][0-9A-Za-z._-]*$ ]]; then
    echo "::error::expected file names must be plain file names, got '${name}'"
    exit 1
  fi
  if [[ -L "${dir}/${name}" || ! -f "${dir}/${name}" ]]; then
    echo "::error::${dir} must hold the regular file ${name}"
    exit 1
  fi
done

expected="$(printf '%s\n' "$@" | LC_ALL=C sort)"
actual="$(cd -- "${dir}" && find . -mindepth 1 -printf '%P\n' | LC_ALL=C sort)"
if [[ "${actual}" != "${expected}" ]]; then
  echo "::error::${dir} must hold exactly: $(printf '%s ' "$@")"
  echo "found:"
  echo "${actual}"
  exit 1
fi
echo "${dir} holds exactly the expected files"
