#!/usr/bin/env bash
# Offline test for fetch-review-host.sh: a valid asset extracts and runs; a checksum mismatch, a
# malformed checksum file, a missing checksum file and an archive with the wrong shape all fail.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../fetch-review-host.sh"
asset="eip-review-host-linux-x64.tar.gz"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0

make_good() { # make_good <dir>
  mkdir -p "$1/src"
  printf '#!/bin/sh\necho fake-review-host\n' > "$1/src/ReviewHost"
  chmod +x "$1/src/ReviewHost"
  tar -czf "$1/${asset}" -C "$1/src" ReviewHost
  (cd "$1" && sha256sum "${asset}" > "${asset}.sha256")
}

run_fetch() { # run_fetch <assetdir> <destdir>
  EIP_VERSION="${EIP_VERSION_UNDER_TEST:-v1.2.3}" EIP_LOCAL_ASSET_DIR="$1" EIP_DEST_DIR="$2" EIP_VERIFY_ATTESTATION="${verify:-false}" \
    EIP_REPOSITORY=acme-co/eip EIP_EXPECTED_COMMIT="${commit:-}" PATH="${stubpath:-${PATH}}" \
    bash "${script}" >"${root}/out.log" 2>&1
}

expect_pass() {
  if run_fetch "$2" "$3" && [[ "$("$3/ReviewHost")" == "fake-review-host" ]]; then
    echo "ok   - $1"
  else
    echo "FAIL - $1 (expected success)"; cat "${root}/out.log"; failures=$((failures + 1))
  fi
}

expect_fail() {
  if run_fetch "$2" "$3"; then
    echo "FAIL - $1 (expected failure)"; failures=$((failures + 1))
  elif [[ -e "$3/ReviewHost" ]]; then
    echo "FAIL - $1 (failed but left an executable behind)"; failures=$((failures + 1))
  else
    echo "ok   - $1"
  fi
}

# 1. valid asset
make_good "${root}/good"
expect_pass "valid asset extracts and runs" "${root}/good" "${root}/dest-good"
version_before="${EIP_VERSION_UNDER_TEST:-}"
EIP_VERSION_UNDER_TEST=v1.2.3-rc.1
expect_pass "a pre-release tag is accepted" "${root}/good" "${root}/dest-rc"
EIP_VERSION_UNDER_TEST=v1.2.3-rc.1/x
expect_fail "a malformed pre-release tag is refused" "${root}/good" "${root}/dest-rcbad"
EIP_VERSION_UNDER_TEST="${version_before}"

# 2. archive changed after the checksum was made
make_good "${root}/tampered"
printf '#!/bin/sh\necho evil\n' > "${root}/tampered/src/ReviewHost"
tar -czf "${root}/tampered/${asset}" -C "${root}/tampered/src" ReviewHost
expect_fail "checksum mismatch fails" "${root}/tampered" "${root}/dest-tampered"
grep -q "checksum mismatch" "${root}/out.log" || { echo "FAIL - mismatch message missing"; failures=$((failures + 1)); }

# 3. checksum file holds a different valid-looking hash
make_good "${root}/wronghash"
printf '%064d  %s\n' 0 "${asset}" > "${root}/wronghash/${asset}.sha256"
expect_fail "wrong hash fails" "${root}/wronghash" "${root}/dest-wronghash"

# 4. checksum file is not a hash
make_good "${root}/malformed"
echo "not a hash" > "${root}/malformed/${asset}.sha256"
expect_fail "malformed checksum file fails" "${root}/malformed" "${root}/dest-malformed"

# 5. checksum file missing
make_good "${root}/nosum"
rm "${root}/nosum/${asset}.sha256"
expect_fail "missing checksum file fails" "${root}/nosum" "${root}/dest-nosum"

# 6. archive with an extra entry (checksum matches, shape is wrong)
make_good "${root}/extra"
echo x > "${root}/extra/src/extra.txt"
tar -czf "${root}/extra/${asset}" -C "${root}/extra/src" ReviewHost extra.txt
(cd "${root}/extra" && sha256sum "${asset}" > "${asset}.sha256")
expect_fail "archive with an extra entry fails" "${root}/extra" "${root}/dest-extra"

# 7. ReviewHost entry is a symlink, a hardlink or a directory
mkdir -p "${root}/sym/src"; ln -s /bin/sh "${root}/sym/src/ReviewHost"
tar -czf "${root}/sym/${asset}" -C "${root}/sym/src" ReviewHost
(cd "${root}/sym" && sha256sum "${asset}" > "${asset}.sha256")
expect_fail "symlink entry fails" "${root}/sym" "${root}/dest-sym"
grep -q "not a regular file" "${root}/out.log" || { echo "FAIL - symlink message missing"; failures=$((failures + 1)); }

mkdir -p "${root}/hard/src"; printf 'x' > "${root}/hard/src/other"; ln "${root}/hard/src/other" "${root}/hard/src/ReviewHost"
tar -czf "${root}/hard/${asset}" -C "${root}/hard/src" other ReviewHost
(cd "${root}/hard" && sha256sum "${asset}" > "${asset}.sha256")
expect_fail "hardlink archive fails" "${root}/hard" "${root}/dest-hard"

mkdir -p "${root}/dir/src/ReviewHost"
tar -czf "${root}/dir/${asset}" -C "${root}/dir/src" ReviewHost
(cd "${root}/dir" && sha256sum "${asset}" > "${asset}.sha256")
expect_fail "directory entry fails" "${root}/dir" "${root}/dest-dir"

# 8. attestation checks, with a stub gh on PATH
sha40=$(printf 'a%.0s' $(seq 40))
mkdir -p "${root}/bin-ok" "${root}/bin-noattest" "${root}/bin-fail"
cat > "${root}/bin-ok/gh" <<STUB
#!/bin/sh
[ "\$2" = "--help" ] && exit 0
echo "\$@" > "${root}/gh-args.txt"
exit 0
STUB
cat > "${root}/bin-noattest/gh" <<'STUB'
#!/bin/sh
exit 1
STUB
cat > "${root}/bin-fail/gh" <<'STUB'
#!/bin/sh
[ "$2" = "--help" ] && exit 0
exit 1
STUB
chmod +x "${root}"/bin-*/gh
make_good "${root}/att"

verify=true commit="${sha40}" stubpath="${root}/bin-ok:${PATH}"
expect_pass "attestation verified with source ref, digest and hosted runners" "${root}/att" "${root}/dest-att"
for want in "--source-ref refs/tags/v1.2.3" "--source-digest ${sha40}" "--deny-self-hosted-runners" "--signer-workflow acme-co/eip/.github/workflows/release.yml" "--repo acme-co/eip"; do
  grep -q -- "${want}" "${root}/gh-args.txt" || { echo "FAIL - gh verify missing: ${want}"; failures=$((failures + 1)); }
done

stubpath="${root}/bin-noattest:${PATH}"
expect_fail "missing gh attestation command fails" "${root}/att" "${root}/dest-att2"
grep -q "gh attestation is not available" "${root}/out.log" || { echo "FAIL - missing-command message absent"; failures=$((failures + 1)); }

stubpath="${root}/bin-fail:${PATH}"
expect_fail "failed attestation verify fails" "${root}/att" "${root}/dest-att3"

stubpath="${root}/bin-ok:${PATH}" commit=""
expect_fail "missing expected commit fails" "${root}/att" "${root}/dest-att4"
commit="not-a-sha"
expect_fail "malformed expected commit fails" "${root}/att" "${root}/dest-att5"
unset verify commit stubpath

# 9. invalid version string
if EIP_VERSION='v1.2.3; rm -rf /' EIP_LOCAL_ASSET_DIR="${root}/good" EIP_DEST_DIR="${root}/dest-ver" bash "${script}" >/dev/null 2>&1; then
  echo "FAIL - invalid version accepted"; failures=$((failures + 1))
else
  echo "ok   - invalid version fails"
fi

if [[ "${failures}" -ne 0 ]]; then
  echo "${failures} check(s) failed"
  exit 1
fi
echo "all checks passed"
