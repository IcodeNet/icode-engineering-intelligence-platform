#!/usr/bin/env bash
# Writes the release notes for one version from CHANGELOG.md.
#
# Usage: extract-release-notes.sh <changelog> <version> <out-file>
#   <version>  with or without a leading v (1.2.0 or v1.2.0, 1.2.0-rc.1)
#
# The section starts at a level-two heading whose first token is the version, in any of these forms:
#   ## [1.2.0]   ## [1.2.0] - 2026-01-31   ## 1.2.0   ## v1.2.0   ## [v1.2.0]
# and ends at the next level-two heading. Level-three headings belong to the section. Link reference definitions
# (lines such as `[1.2.0]: https://...`) and surrounding blank lines are dropped.
#
# When the changelog has no section for the version, its [Unreleased] section is used if it says it becomes the version
# (a sentence such as "This section becomes 1.2.0."; the sentence is dropped from the notes). A pre-release tag
# (1.2.0-rc.1) matches only its own section or an [Unreleased] section that names that exact version.
#
# Exit status: 0 and the notes in <out-file>; 1 and no file when the changelog is missing, has no section for the
# version, or the section is empty (the caller falls back to generated notes); 2 for a usage error.
set -euo pipefail

changelog="${1:-}"
version="${2:-}"
out="${3:-}"
if [[ -z "${changelog}" || -z "${version}" || -z "${out}" ]]; then
  echo "usage: extract-release-notes.sh <changelog> <version> <out-file>" >&2
  exit 2
fi
version="${version#v}"
if [[ ! "${version}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
  echo "version must look like 1.2.3 or 1.2.3-rc.1, got '${version}'" >&2
  exit 2
fi

if [[ ! -f "${changelog}" ]]; then
  echo "no ${changelog}; release notes are generated" >&2
  exit 1
fi

tmp="$(mktemp)"
trap 'rm -f "${tmp}" "${tmp}.trim"' EXIT

# section <heading-token>: prints the section whose heading starts with the token. The awk program reads to the end of its
# input (no early exit) so the upstream tr never meets a closed pipe.
section() {
  tr -d '\r' < "${changelog}" | awk -v want="$1" '
    /^## / {
      if (found) { found = 0; finished = 1 }
      if (!finished) {
        heading = $0
        sub(/^##[ \t]+/, "", heading)
        sub(/^\[/, "", heading)
        sub(/^[vV]/, "", heading)
        sub(/[] \t].*$/, "", heading)
        if (heading == want) { found = 1 }
      }
      next
    }
    found && !/^\[[^]]+\]:[ \t]/ { print }
  '
}

trim() { # drop leading and trailing blank lines
  awk '
    NF { if (!started) started = 1; for (i = 0; i < blank; i++) print ""; blank = 0; print; next }
    started { blank++ }
  '
}

section "${version}" | trim > "${tmp}"

# No section for the version: the [Unreleased] section is the notes only when it says it becomes this version
# ("This section becomes 1.2.0."). That sentence is dropped from the notes.
if [[ ! -s "${tmp}" ]]; then
  pattern="becomes[[:space:]]+v?${version//./\\.}(\.?($|[^0-9A-Za-z.-]))"
  unreleased="$(section Unreleased | trim)"
  if grep -Eiq -- "${pattern}" <<< "${unreleased}"; then
    grep -Eiv -- "^[[:space:]]*(this section )?${pattern}" <<< "${unreleased}" | trim > "${tmp}" || true
  fi
fi

if [[ ! -s "${tmp}" ]]; then
  echo "no notes for ${version} in ${changelog}; release notes are generated" >&2
  exit 1
fi

mkdir -p "$(dirname -- "${out}")"
cp -- "${tmp}" "${out}"
echo "Release notes for ${version} taken from ${changelog} ($(wc -l < "${out}") lines)"
