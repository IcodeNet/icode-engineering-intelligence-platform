#!/usr/bin/env bash
# Offline test for check-artefact-files.sh and check-notes-digest.sh: the exact file set passes; an extra file, a missing file, a
# directory, a symbolic link and a bad expected name fail; the notes digest is checked, and none requires the file to be absent.
set -uo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
files="${here}/../check-artefact-files.sh"
notes="${here}/../check-notes-digest.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
pass() { echo "ok   - $1"; }
fail() { echo "FAIL - $1"; failures=$((failures + 1)); }
fresh() { rm -rf "${root}/d"; mkdir -p "${root}/d"; printf 'a' > "${root}/d/one.txt"; printf 'b' > "${root}/d/two.txt"; }
ok() { "$@" > "${root}/log.txt" 2>&1; }

fresh; ok bash "${files}" "${root}/d" one.txt two.txt && pass "the exact set passes" || fail "the exact set passes"
fresh; ok bash "${files}" "${root}/d" two.txt one.txt && pass "the order of names does not matter" || fail "the order of names does not matter"
fresh; printf 'x' > "${root}/d/release-notes.md"; ok bash "${files}" "${root}/d" one.txt two.txt && fail "an extra file fails" || pass "an extra file fails"
fresh; rm "${root}/d/two.txt"; ok bash "${files}" "${root}/d" one.txt two.txt && fail "a missing file fails" || pass "a missing file fails"
fresh; mkdir "${root}/d/sub"; ok bash "${files}" "${root}/d" one.txt two.txt && fail "a directory fails" || pass "a directory fails"
fresh; mkdir "${root}/d/sub"; printf 'x' > "${root}/d/sub/f"; rm "${root}/d/two.txt"; ln -s one.txt "${root}/d/two.txt"; ok bash "${files}" "${root}/d" one.txt two.txt && fail "a symbolic link fails" || pass "a symbolic link fails"
fresh; ok bash "${files}" "${root}/d" one.txt "../two.txt" && fail "a name with .. fails" || pass "a name with .. fails"
fresh; ok bash "${files}" "${root}/d" && fail "no expected names fails" || pass "no expected names fails"
ok bash "${files}" "${root}/none" one.txt && fail "a missing directory fails" || pass "a missing directory fails"

fresh; printf 'notes' > "${root}/d/release-notes.md"; good="$(sha256sum "${root}/d/release-notes.md" | cut -d' ' -f1)"
ok bash "${notes}" "${good}" "${root}/d" && pass "unchanged notes pass" || fail "unchanged notes pass"
printf 'other' > "${root}/d/release-notes.md"
ok bash "${notes}" "${good}" "${root}/d" && fail "changed notes fail" || pass "changed notes fail"
rm "${root}/d/release-notes.md"
ok bash "${notes}" "${good}" "${root}/d" && fail "missing notes fail" || pass "missing notes fail"
ok bash "${notes}" none "${root}/d" && pass "none with no notes passes" || fail "none with no notes passes"
printf 'x' > "${root}/d/release-notes.md"
ok bash "${notes}" none "${root}/d" && fail "none with a notes file fails" || pass "none with a notes file fails"
ok bash "${notes}" nothex "${root}/d" && fail "a malformed digest fails" || pass "a malformed digest fails"
rm "${root}/d/release-notes.md"; ln -s one.txt "${root}/d/release-notes.md"
ok bash "${notes}" "$(sha256sum "${root}/d/one.txt" | cut -d' ' -f1)" "${root}/d" && fail "notes that are a symbolic link fail" || pass "notes that are a symbolic link fail"

[[ "${failures}" -eq 0 ]] && { echo "all checks passed"; exit 0; }
echo "${failures} check(s) failed"; exit 1
