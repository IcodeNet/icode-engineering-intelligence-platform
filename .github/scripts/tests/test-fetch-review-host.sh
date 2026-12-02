#!/usr/bin/env bash
# Offline test for fetch-review-host.sh: a valid asset extracts and runs; a checksum mismatch, a
# malformed checksum file, a missing checksum file and an archive with the wrong shape all fail. The asset is chosen by
# RUNNER_ARCH: X64 reads the linux-x64 archive, ARM64 the linux-arm64 archive, anything else is an error.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../fetch-review-host.sh"
asset="eip-review-host-linux-x64.tar.gz"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0

make_good() { # make_good <dir> [<asset>] [<banner>]
  local name="${2:-${asset}}" banner="${3:-fake-review-host}"
  mkdir -p "$1/src"
  printf '#!/bin/sh\necho %s\n' "${banner}" > "$1/src/ReviewHost"
  chmod +x "$1/src/ReviewHost"
  tar -czf "$1/${name}" -C "$1/src" ReviewHost
  (cd "$1" && sha256sum "${name}" > "${name}.sha256")
}

run_fetch() { # run_fetch <assetdir> <destdir>
  RUNNER_ARCH="${RUNNER_ARCH_UNDER_TEST:-X64}" EIP_VERSION="${EIP_VERSION_UNDER_TEST:-v1.2.3}" EIP_LOCAL_ASSET_DIR="$1" EIP_DEST_DIR="$2" EIP_VERIFY_ATTESTATION="${verify:-false}" \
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
if RUNNER_ARCH=X64 EIP_VERSION='v1.2.3; rm -rf /' EIP_LOCAL_ASSET_DIR="${root}/good" EIP_DEST_DIR="${root}/dest-ver" bash "${script}" >/dev/null 2>&1; then
  echo "FAIL - invalid version accepted"; failures=$((failures + 1))
else
  echo "ok   - invalid version fails"
fi

# 10. the asset is chosen by RUNNER_ARCH
arm_asset="eip-review-host-linux-arm64.tar.gz"
make_good "${root}/both" "${asset}" "fake-x64-host"
make_good "${root}/bothb" "${arm_asset}" "fake-arm64-host"
cp "${root}/bothb/${arm_asset}" "${root}/bothb/${arm_asset}.sha256" "${root}/both/"
RUNNER_ARCH_UNDER_TEST=X64
run_fetch "${root}/both" "${root}/dest-pick-x64" && [[ "$("${root}/dest-pick-x64/ReviewHost")" == "fake-x64-host" ]] \
  && echo "ok   - X64 selects the linux-x64 archive" || { echo "FAIL - X64 selects the linux-x64 archive"; cat "${root}/out.log"; failures=$((failures + 1)); }
RUNNER_ARCH_UNDER_TEST=ARM64
run_fetch "${root}/both" "${root}/dest-pick-arm64" && [[ "$("${root}/dest-pick-arm64/ReviewHost")" == "fake-arm64-host" ]] \
  && echo "ok   - ARM64 selects the linux-arm64 archive" || { echo "FAIL - ARM64 selects the linux-arm64 archive"; cat "${root}/out.log"; failures=$((failures + 1)); }

# A directory with the x64 asset only: ARM64 fails with a message that names the source build, X64 still works.
RUNNER_ARCH_UNDER_TEST=ARM64
expect_fail "ARM64 without the linux-arm64 asset fails" "${root}/good" "${root}/dest-noarm"
grep -q "eip-review-host-linux-arm64.tar.gz" "${root}/out.log" && grep -q "eip-ref" "${root}/out.log" \
  && echo "ok   - the message names the missing asset and suggests an eip-ref source build" || { echo "FAIL - missing arm64 asset message"; cat "${root}/out.log"; failures=$((failures + 1)); }
# With a stub gh that fails the download, the same hint appears for ARM64 only.
mkdir -p "${root}/bin-nodl"
printf '#!/bin/sh\nexit 1\n' > "${root}/bin-nodl/gh"; chmod +x "${root}/bin-nodl/gh"
if RUNNER_ARCH=ARM64 EIP_VERSION=v1.2.3 EIP_REPOSITORY=acme-co/eip EIP_DEST_DIR="${root}/dest-dl" EIP_VERIFY_ATTESTATION=false PATH="${root}/bin-nodl:${PATH}" bash "${script}" >"${root}/out.log" 2>&1; then
  echo "FAIL - a failed ARM64 download passed"; failures=$((failures + 1))
elif grep -q "could not download eip-review-host-linux-arm64.tar.gz" "${root}/out.log" && grep -q "eip-ref" "${root}/out.log"; then
  echo "ok   - a release without the arm64 asset suggests an eip-ref source build"
else
  echo "FAIL - download failure message for ARM64"; cat "${root}/out.log"; failures=$((failures + 1))
fi
if RUNNER_ARCH=X64 EIP_VERSION=v1.2.3 EIP_REPOSITORY=acme-co/eip EIP_DEST_DIR="${root}/dest-dl2" EIP_VERIFY_ATTESTATION=false PATH="${root}/bin-nodl:${PATH}" bash "${script}" >"${root}/out.log" 2>&1; then
  echo "FAIL - a failed X64 download passed"; failures=$((failures + 1))
elif grep -q "could not download eip-review-host-linux-x64.tar.gz" "${root}/out.log" && ! grep -q "eip-ref" "${root}/out.log"; then
  echo "ok   - an X64 download failure names the x64 asset without the source-build hint"
else
  echo "FAIL - download failure message for X64"; cat "${root}/out.log"; failures=$((failures + 1))
fi

# Unknown architectures and an unset RUNNER_ARCH are clear errors, and nothing is extracted.
for arch in X86 ARM ppc64 "" "x64" "arm64"; do
  RUNNER_ARCH_UNDER_TEST="${arch}"
  if [[ -z "${arch}" ]]; then
    if env -u RUNNER_ARCH EIP_VERSION=v1.2.3 EIP_LOCAL_ASSET_DIR="${root}/both" EIP_DEST_DIR="${root}/dest-arch-unset" bash "${script}" >"${root}/out.log" 2>&1; then
      echo "FAIL - an unset RUNNER_ARCH passed"; failures=$((failures + 1))
    elif grep -q "RUNNER_ARCH is not set" "${root}/out.log" && [[ ! -e "${root}/dest-arch-unset/ReviewHost" ]]; then
      echo "ok   - an unset RUNNER_ARCH is a clear error"
    else
      echo "FAIL - unset RUNNER_ARCH message"; cat "${root}/out.log"; failures=$((failures + 1))
    fi
    continue
  fi
  if run_fetch "${root}/both" "${root}/dest-arch-${arch}"; then
    echo "FAIL - RUNNER_ARCH=${arch} passed"; failures=$((failures + 1))
  elif grep -q "RUNNER_ARCH is '${arch}'" "${root}/out.log" && grep -q "X64 and ARM64" "${root}/out.log" && [[ ! -e "${root}/dest-arch-${arch}/ReviewHost" ]]; then
    echo "ok   - RUNNER_ARCH=${arch} is a clear error"
  else
    echo "FAIL - RUNNER_ARCH=${arch} message"; cat "${root}/out.log"; failures=$((failures + 1))
  fi
done
unset RUNNER_ARCH_UNDER_TEST

if [[ "${failures}" -ne 0 ]]; then
  echo "${failures} check(s) failed"
  exit 1
fi
echo "all checks passed"
