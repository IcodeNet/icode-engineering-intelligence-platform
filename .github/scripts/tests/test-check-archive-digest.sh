#!/usr/bin/env bash
# Offline test for check-archive-digest.sh: an unchanged archive passes; a changed archive, a rewritten archive with a matching
# .sha256 file, a checksum file with another digest, a missing file and a malformed digest fail.
set -uo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../check-archive-digest.sh"
asset="eip-review-host-linux-x64.tar.gz"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
pass() { echo "ok   - $1"; }
fail() { echo "FAIL - $1"; failures=$((failures + 1)); }

fresh() { rm -rf "${root}/d"; mkdir -p "${root}/d"; printf 'archive' > "${root}/d/${asset}"; (cd "${root}/d" && sha256sum "${asset}" > "${asset}.sha256"); }
digest() { sha256sum "${root}/d/${asset}" | cut -d' ' -f1; }
check() { bash "${script}" "$1" "${root}/d" > "${root}/log.txt" 2>&1; }

fresh; good="$(digest)"
check "${good}" && pass "an unchanged archive passes" || { fail "an unchanged archive passes"; cat "${root}/log.txt"; }

fresh; good="$(digest)"; printf 'tampered' > "${root}/d/${asset}"
check "${good}" && fail "a changed archive fails" || { grep -q "changed after the smoke test" "${root}/log.txt" && pass "a changed archive fails" || fail "a changed archive fails (message)"; }

fresh; good="$(digest)"; printf 'tampered' > "${root}/d/${asset}"; (cd "${root}/d" && sha256sum "${asset}" > "${asset}.sha256")
check "${good}" && fail "a rewritten archive with a rewritten checksum fails" || pass "a rewritten archive with a rewritten checksum fails"

fresh; good="$(digest)"; printf '%s  %s\n' "$(printf 'other' | sha256sum | cut -d' ' -f1)" "${asset}" > "${root}/d/${asset}.sha256"
check "${good}" && fail "a checksum file with another digest fails" || pass "a checksum file with another digest fails"

fresh; good="$(digest)"; rm "${root}/d/${asset}.sha256"
check "${good}" && fail "a missing checksum file fails" || pass "a missing checksum file fails"

fresh
check "nothex" && fail "a malformed digest fails" || pass "a malformed digest fails"
check "" && fail "an empty digest fails" || pass "an empty digest fails"

[[ "${failures}" -eq 0 ]] && { echo "all checks passed"; exit 0; }
echo "${failures} check(s) failed"; exit 1
