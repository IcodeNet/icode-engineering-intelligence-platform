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
trap 'rm -f "${tmp}"' EXIT

# The awk program reads to the end of its input (no early exit) so the upstream tr never meets a closed pipe.
tr -d '\r' < "${changelog}" | awk -v want="${version}" '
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
' > "${tmp}"

# Drop leading and trailing blank lines.
awk '
  NF { if (!started) started = 1; for (i = 0; i < blank; i++) print ""; blank = 0; print; next }
  started { blank++ }
' "${tmp}" > "${tmp}.trim"
mv "${tmp}.trim" "${tmp}"

if [[ ! -s "${tmp}" ]]; then
  echo "no notes for ${version} in ${changelog}; release notes are generated" >&2
  exit 1
fi

mkdir -p "$(dirname -- "${out}")"
cp -- "${tmp}" "${out}"
echo "Release notes for ${version} taken from ${changelog} ($(wc -l < "${out}") lines)"
