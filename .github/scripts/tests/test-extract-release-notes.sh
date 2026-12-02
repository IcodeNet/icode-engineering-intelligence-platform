#!/usr/bin/env bash
# Offline test for extract-release-notes.sh against a synthetic changelog: heading forms, section boundaries,
# pre-release versions, link reference definitions, CRLF files, and the fallback exits (no file, no section, empty section).
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../extract-release-notes.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0

pass() { echo "ok   - $1"; }
fail() { echo "FAIL - $1"; failures=$((failures + 1)); }

cat > "${root}/CHANGELOG.md" <<'MD'
# Changelog

## [Unreleased]

- Not released yet.

## [1.2.0] - 2026-01-31

Summary of the release.

### Added

- A new input.

### Changed

- A default.


## [1.2.0-rc.1] - 2026-01-20

- Candidate notes.

## v1.1.0

- Notes under a bare v heading.

## 1.0.1 - 2025-12-01

- Notes under a bare heading.

## [1.0.0]

## [0.9.0] - 2025-01-01

- First.

[Unreleased]: https://example.invalid/compare/v1.2.0...HEAD
[0.9.0]: https://example.invalid/releases/tag/v0.9.0
MD

extract() { # extract <version> -> notes in ${root}/notes.md, status returned
  rm -f "${root}/notes.md"
  bash "${script}" "${root}/CHANGELOG.md" "$1" "${root}/notes.md" > "${root}/run.log" 2>&1
}

# a released version: its section only, with sub-headings, without the blank edges
if extract 1.2.0; then
  expected=$'Summary of the release.\n\n### Added\n\n- A new input.\n\n### Changed\n\n- A default.'
  [[ "$(cat "${root}/notes.md")" == "${expected}" ]] && pass "the 1.2.0 section is extracted whole" || { fail "the 1.2.0 section is extracted whole"; cat "${root}/notes.md"; }
else
  fail "the 1.2.0 section is found"; cat "${root}/run.log"
fi

# a leading v on the argument is accepted
extract v1.2.0 && grep -q "Summary of the release" "${root}/notes.md" && pass "a leading v on the version is accepted" || fail "a leading v on the version is accepted"

# a pre-release has its own section and does not pick up the release section
if extract 1.2.0-rc.1; then
  [[ "$(cat "${root}/notes.md")" == "- Candidate notes." ]] && pass "the pre-release section is separate" || fail "the pre-release section is separate"
else
  fail "the 1.2.0-rc.1 section is found"
fi

# other heading forms
extract 1.1.0 && [[ "$(cat "${root}/notes.md")" == "- Notes under a bare v heading." ]] && pass "## v1.1.0 is found" || fail "## v1.1.0 is found"
extract 1.0.1 && [[ "$(cat "${root}/notes.md")" == "- Notes under a bare heading." ]] && pass "## 1.0.1 - date is found" || fail "## 1.0.1 - date is found"

# the last section drops the link reference definitions
if extract 0.9.0; then
  [[ "$(cat "${root}/notes.md")" == "- First." ]] && pass "link reference definitions are dropped" || { fail "link reference definitions are dropped"; cat "${root}/notes.md"; }
else
  fail "the 0.9.0 section is found"
fi

# fallbacks: the caller generates notes (exit 1, no file)
check_fallback() { # check_fallback <label> <version>
  if extract "$2"; then
    fail "$1 (expected exit 1)"
  elif [[ -e "${root}/notes.md" ]]; then
    fail "$1 (left a notes file)"
  else
    pass "$1"
  fi
}
check_fallback "a version with no section falls back" 1.3.0
check_fallback "a pre-release with no section falls back (no match on the release section)" 1.2.0-rc.2
check_fallback "an empty section falls back" 1.0.0
check_fallback "an unreleased heading is not a version" 0.0.0

rm -f "${root}/notes.md"
if bash "${script}" "${root}/absent.md" 1.2.0 "${root}/notes.md" > "${root}/run.log" 2>&1; then
  fail "a missing changelog falls back (expected exit 1)"
elif [[ -e "${root}/notes.md" ]]; then
  fail "a missing changelog leaves no file"
else
  pass "a missing changelog falls back"
fi

# CRLF line endings
printf '## [2.0.0] - 2026-02-01\r\n\r\n- Windows line endings.\r\n\r\n## [1.9.0]\r\n\r\n- Older.\r\n' > "${root}/crlf.md"
bash "${script}" "${root}/crlf.md" 2.0.0 "${root}/notes.md" > "${root}/run.log" 2>&1
[[ "$(cat "${root}/notes.md")" == "- Windows line endings." ]] && pass "CRLF line endings are handled" || fail "CRLF line endings are handled"

# a bad version or missing arguments is a usage error (exit 2), not a fallback
bash "${script}" "${root}/CHANGELOG.md" "1.2.0; rm" "${root}/notes.md" > /dev/null 2>&1
[[ "$?" -eq 2 ]] && pass "a malformed version is a usage error" || fail "a malformed version is a usage error"
bash "${script}" > /dev/null 2>&1
[[ "$?" -eq 2 ]] && pass "missing arguments are a usage error" || fail "missing arguments are a usage error"

# the output directory is created
bash "${script}" "${root}/CHANGELOG.md" 1.2.0 "${root}/new/dir/notes.md" > /dev/null 2>&1 && [[ -s "${root}/new/dir/notes.md" ]] && pass "the output directory is created" || fail "the output directory is created"

if [[ "${failures}" -ne 0 ]]; then
  echo "${failures} check(s) failed"
  exit 1
fi
echo "all checks passed"
