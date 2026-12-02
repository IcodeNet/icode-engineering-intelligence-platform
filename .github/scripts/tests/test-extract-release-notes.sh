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

# The real changelog format: an [Unreleased] section that says which version it becomes
cat > "${root}/real.md" <<'MD'
# Changelog

Intro paragraph with a [link](docs/upgrade-to-1.2.md).

## [Unreleased]

This section becomes 1.2.0.

### Added

- **Feature.** Text with `code`.

### Security

- A fix.

## [1.1.0] - 2026-01-01

- Old.

[1.1.0]: https://example.invalid/releases/tag/v1.1.0
MD
bash "${script}" "${root}/real.md" 1.2.0 "${root}/notes.md" > "${root}/run.log" 2>&1
expected=$'### Added\n\n- **Feature.** Text with `code`.\n\n### Security\n\n- A fix.'
[[ "$(cat "${root}/notes.md" 2>/dev/null)" == "${expected}" ]] && pass "[Unreleased] that becomes the version is the notes, without the sentence" || { fail "[Unreleased] that becomes the version is the notes"; cat "${root}/notes.md"; }
for other in 1.2.1 1.3.0 1.2.0-rc.1 v1.2.0-rc.1; do
  rm -f "${root}/notes.md"
  if bash "${script}" "${root}/real.md" "${other}" "${root}/notes.md" > /dev/null 2>&1 || [[ -e "${root}/notes.md" ]]; then
    fail "[Unreleased] is not used for ${other}"
  else
    pass "[Unreleased] is not used for ${other}"
  fi
done
# a dated section wins over [Unreleased]
printf '## [Unreleased]\n\nThis section becomes 1.1.0.\n\n- Unreleased text.\n\n## [1.1.0]\n\n- Dated text.\n' > "${root}/both.md"
bash "${script}" "${root}/both.md" 1.1.0 "${root}/notes.md" > /dev/null 2>&1
[[ "$(cat "${root}/notes.md")" == "- Dated text." ]] && pass "a dated section wins over [Unreleased]" || fail "a dated section wins over [Unreleased]"
# "becomes 1.2.01" or "becomes 1.2.0.1" is not 1.2.0
printf '## [Unreleased]\n\nThis section becomes 1.2.0.1.\n\n- Text.\n' > "${root}/near.md"
bash "${script}" "${root}/near.md" 1.2.0 "${root}/notes2.md" > /dev/null 2>&1
[[ ! -e "${root}/notes2.md" ]] && pass "a longer version in the sentence does not match" || fail "a longer version in the sentence does not match"

# The changelog of this repository: when [Unreleased] names its version, that version's notes exist.
repo_changelog="${here}/../../../CHANGELOG.md"
if [[ -f "${repo_changelog}" ]]; then
  named="$(awk '/^## \[Unreleased\]/ {f=1; next} /^## / {f=0} f' "${repo_changelog}" | grep -Eio 'becomes v?[0-9]+\.[0-9]+\.[0-9]+' | head -1 | sed -E 's/^becomes v?//I')"
  if [[ -n "${named}" ]]; then
    rm -f "${root}/notes.md"
    bash "${script}" "${repo_changelog}" "${named}" "${root}/notes.md" > "${root}/run.log" 2>&1 && [[ -s "${root}/notes.md" ]] && ! grep -qi "becomes ${named}" "${root}/notes.md" \
      && pass "the repository changelog gives notes for ${named}" || { fail "the repository changelog gives notes for ${named}"; cat "${root}/run.log"; }
  else
    pass "the repository changelog has dated sections only (nothing to check)"
  fi
fi

# The repository changelog: the newest versioned section (the one the release commit carries) gives notes without a date or a "becomes" sentence.
if [[ -f "${repo_changelog}" ]]; then
  newest="$(grep -Eo -m1 '^## \[[0-9]+\.[0-9]+\.[0-9]+\]' "${repo_changelog}" | grep -Eo '[0-9]+\.[0-9]+\.[0-9]+')"
  if [[ -n "${newest}" ]]; then
    rm -f "${root}/notes.md"
    bash "${script}" "${repo_changelog}" "${newest}" "${root}/notes.md" > "${root}/run.log" 2>&1 && [[ -s "${root}/notes.md" ]] \
      && pass "the repository changelog has notes for ${newest}" || { fail "the repository changelog has notes for ${newest}"; cat "${root}/run.log"; }
  fi
fi

# relative links become absolute with a base URL; absolute URLs, anchors and root-relative links stay
printf '## [3.0.0]\n\nSee [guide](docs/guide.md#top), [dot](./docs/x.md), [site](https://example.invalid/a), [anchor](#here), [root](/abs/path), [two](docs/a.md) and [three](docs/b.md "title").\n' > "${root}/links.md"
bash "${script}" "${root}/links.md" 3.0.0 "${root}/notes.md" "https://example.invalid/o/r/blob/v3.0.0/" > /dev/null 2>&1
expected='See [guide](https://example.invalid/o/r/blob/v3.0.0/docs/guide.md#top), [dot](https://example.invalid/o/r/blob/v3.0.0/docs/x.md), [site](https://example.invalid/a), [anchor](#here), [root](/abs/path), [two](https://example.invalid/o/r/blob/v3.0.0/docs/a.md) and [three](docs/b.md "title").'
[[ "$(cat "${root}/notes.md")" == "${expected}" ]] && pass "relative links are rewritten to the base URL" || { fail "relative links are rewritten to the base URL"; cat "${root}/notes.md"; }
bash "${script}" "${root}/links.md" 3.0.0 "${root}/notes.md" > /dev/null 2>&1
grep -q '](docs/guide.md#top)' "${root}/notes.md" && pass "without a base URL the links are unchanged" || fail "without a base URL the links are unchanged"
if [[ -f "${here}/../../../CHANGELOG.md" ]]; then
  named="$(grep -Eo -m1 '^## \[[0-9]+\.[0-9]+\.[0-9]+\]' "${here}/../../../CHANGELOG.md" | grep -Eo '[0-9]+\.[0-9]+\.[0-9]+')"
  if [[ -n "${named}" ]]; then
    bash "${script}" "${here}/../../../CHANGELOG.md" "${named}" "${root}/notes.md" "https://example.invalid/o/r/blob/v${named}" > /dev/null 2>&1
    ! grep -Eq '\]\((\./)?docs/' "${root}/notes.md" && grep -q 'blob/v' "${root}/notes.md" && pass "the repository changelog has no relative docs links left" || fail "the repository changelog has no relative docs links left"
  fi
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
