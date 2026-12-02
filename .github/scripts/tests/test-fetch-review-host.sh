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
upstream=IcodeNet/icode-engineering-intelligence-platform
for want in "--source-ref refs/tags/v1.2.3" "--source-digest ${sha40}" "--deny-self-hosted-runners" "--signer-workflow ${upstream}/.github/workflows/release.yml" "--repo ${upstream}"; do
  grep -q -- "${want}" "${root}/gh-args.txt" || { echo "FAIL - gh verify missing: ${want}"; failures=$((failures + 1)); }
done
if grep -q -- "acme-co/eip" "${root}/gh-args.txt"; then echo "FAIL - the signer defaults to the repository that hosts the release"; failures=$((failures + 1)); else echo "ok   - the signer defaults to upstream, not to the repository that hosts the release"; fi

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

# 8b. a custom repository and signer, with a stub gh that serves the download from a directory and records every call
mkdir -p "${root}/bin-rec"
cat > "${root}/bin-rec/gh" <<STUB
#!/bin/sh
echo "\$@" >> "${root}/gh-calls.txt"
echo "GH_HOST=\${GH_HOST:-} GH_ENTERPRISE_TOKEN=\${GH_ENTERPRISE_TOKEN:-} GH_TOKEN=\${GH_TOKEN:-}" >> "${root}/gh-env.txt"
[ "\$1 \$2" = "attestation verify" ] && [ "\$3" = "--help" ] && exit 0
if [ "\$1 \$2" = "release download" ]; then
  dir=""; prev=""
  for a in "\$@"; do [ "\$prev" = "--dir" ] && dir="\$a"; prev="\$a"; done
  cp "${root}/dl/"* "\$dir/"
  exit 0
fi
[ "\$1 \$2" = "attestation verify" ] && exit "\${STUB_VERIFY_RC:-0}"
exit 0
STUB
chmod +x "${root}/bin-rec/gh"
make_good "${root}/dl"

run_dl() { # run_dl <dest> VAR=value ...  (download through the stub gh, attestation on)
  local dest="$1"; shift
  rm -f "${root}/gh-calls.txt" "${root}/gh-env.txt"
  env -i PATH="${root}/bin-rec:${PATH}" RUNNER_ARCH=X64 EIP_VERSION=v1.2.3 EIP_DEST_DIR="${dest}" EIP_EXPECTED_COMMIT="${sha40}" GH_TOKEN=tok \
    "$@" bash "${script}" >"${root}/out.log" 2>&1
}
want_call() { # want_call <label> <fragment> <file>
  if grep -q -- "$2" "$3"; then echo "ok   - $1"; else echo "FAIL - $1 (missing: $2)"; cat "$3"; failures=$((failures + 1)); fi
}

# exact_calls <label> <repository the release comes from> <repository that must have signed it>: the recorded gh calls, with the temporary directory
# normalised, equal the expected lines, argument for argument (the order and every flag).
exact_calls() {
  local label="$1" from="$2" signer_repo="$3" expected actual
  expected="release download v1.2.3 --repo ${from} --pattern ${asset} --pattern ${asset}.sha256 --dir WORK
attestation verify --help
attestation verify WORK/${asset} --repo ${signer_repo} --signer-workflow ${signer_repo}/.github/workflows/release.yml --source-ref refs/tags/v1.2.3 --source-digest ${sha40} --deny-self-hosted-runners"
  actual="$(sed -E 's#(--dir |verify )[^ ]*/(tmp\.[A-Za-z0-9]+)#\1WORK#; s#verify /[^ ]*/('"${asset}"')#verify WORK/\1#' "${root}/gh-calls.txt")"
  if [[ "${actual}" == "${expected}" ]]; then echo "ok   - ${label}"; else echo "FAIL - ${label}"; echo "expected:"; echo "${expected}"; echo "actual:"; echo "${actual}"; failures=$((failures + 1)); fi
}

# (a) a mirror that re-hosts the upstream assets: the download is from the mirror, the attestation is the upstream one
if run_dl "${root}/dest-mirror" EIP_REPOSITORY=acme-co/eip-mirror; then
  exact_calls "mirror: download from the mirror, upstream --repo and --signer-workflow, tag, commit and hosted runners" acme-co/eip-mirror "${upstream}"
  [[ "$("${root}/dest-mirror/ReviewHost")" == "fake-review-host" ]] && echo "ok   - mirror: the binary extracts" || { echo "FAIL - mirror: no binary"; failures=$((failures + 1)); }
else echo "FAIL - mirror run"; cat "${root}/out.log"; failures=$((failures + 1)); fi

# (b) a fork that builds its own releases: the signer is the fork
if run_dl "${root}/dest-fork" EIP_REPOSITORY=acme-co/eip-fork EIP_SIGNER_REPOSITORY=acme-co/eip-fork; then
  exact_calls "fork: download from the fork, the fork as --repo and signer workflow, tag, commit and hosted runners" acme-co/eip-fork acme-co/eip-fork
else echo "FAIL - fork run"; cat "${root}/out.log"; failures=$((failures + 1)); fi

# a failed verification stops the run and names the signer; it is never skipped
if run_dl "${root}/dest-vfail" EIP_REPOSITORY=acme-co/eip-mirror STUB_VERIFY_RC=1; then
  echo "FAIL - a failed verification passed"; failures=$((failures + 1))
elif [[ -e "${root}/dest-vfail/ReviewHost" ]]; then echo "FAIL - a failed verification left an executable"; failures=$((failures + 1))
else grep -q "must have been built and attested by the release workflow of ${upstream}" "${root}/out.log" && echo "ok   - a failed verification fails closed and names the signer" || { echo "FAIL - signer not named"; cat "${root}/out.log"; failures=$((failures + 1)); }; fi

# repository values are validated and never echoed
for bad_repo in "eip" "acme-co/" "acme-co/eip extra" 'acme-co/$(id)' "acme-co/eip;id" "acme-co/.." "https://x/acme-co/eip" ""; do
  if run_dl "${root}/dest-badrepo" "EIP_REPOSITORY=${bad_repo}"; then echo "FAIL - repository '${bad_repo}' accepted"; failures=$((failures + 1))
  elif grep -q "EIP_REPOSITORY must look like owner/name" "${root}/out.log" || [[ -z "${bad_repo}" ]]; then echo "ok   - repository '${bad_repo}' is refused"
  else echo "FAIL - repository '${bad_repo}' refused without the right message"; cat "${root}/out.log"; failures=$((failures + 1)); fi
  if [[ -n "${bad_repo}" ]] && grep -qF -- "${bad_repo}" "${root}/out.log"; then echo "FAIL - the refused value '${bad_repo}' is echoed"; failures=$((failures + 1)); fi
  if run_dl "${root}/dest-badsigner" EIP_REPOSITORY=acme-co/eip-mirror "EIP_SIGNER_REPOSITORY=${bad_repo}" && [[ -n "${bad_repo}" ]]; then echo "FAIL - signer '${bad_repo}' accepted"; failures=$((failures + 1))
  elif [[ -n "${bad_repo}" ]]; then grep -q "EIP_SIGNER_REPOSITORY must look like owner/name" "${root}/out.log" && echo "ok   - signer '${bad_repo}' is refused" || { echo "FAIL - signer '${bad_repo}' refused without the right message"; failures=$((failures + 1)); }; fi
  [[ -n "${bad_repo}" && ( -e "${root}/dest-badrepo/ReviewHost" || -e "${root}/dest-badsigner/ReviewHost" ) ]] && { echo "FAIL - an executable was left behind"; failures=$((failures + 1)); }
done

# the server URL: GH_HOST is set for a server other than github.com and for none other
run_dl "${root}/dest-ghes" EIP_REPOSITORY=acme-co/eip-mirror GITHUB_SERVER_URL=https://ghes.example.com
want_call "GHES: gh is pointed at the server of the job" "GH_HOST=ghes.example.com GH_ENTERPRISE_TOKEN=tok" "${root}/gh-env.txt"
run_dl "${root}/dest-ghes2" EIP_REPOSITORY=acme-co/eip-mirror GITHUB_SERVER_URL=https://ghes.example.com/
want_call "GHES: a trailing slash is accepted" "GH_HOST=ghes.example.com GH_ENTERPRISE_TOKEN=tok" "${root}/gh-env.txt"
run_dl "${root}/dest-ghes-case" EIP_REPOSITORY=acme-co/eip-mirror GITHUB_SERVER_URL=https://GHES.Example.COM
want_call "GHES: the host is lower-cased" "GH_HOST=ghes.example.com GH_ENTERPRISE_TOKEN=tok" "${root}/gh-env.txt"
run_dl "${root}/dest-gh-case" EIP_REPOSITORY=acme-co/eip-mirror GITHUB_SERVER_URL=https://GitHub.com
want_call "GitHub.com in any case leaves GH_HOST unset and the token on GH_TOKEN" "GH_HOST= GH_ENTERPRISE_TOKEN= GH_TOKEN=tok" "${root}/gh-env.txt"
for bad_url in "https://ghes.example.com:8443" "https://ghes.example.com:8443/" "https://user@ghes.example.com" "https://ghes.example.com/path" "https://a..b" "https://-a.example.com" "https://a.example.com." "ftp://ghes.example.com" "https://[::1]" "https://ghes.example.com?x=1"; do
  if run_dl "${root}/dest-badurl2" EIP_REPOSITORY=acme-co/eip-mirror "GITHUB_SERVER_URL=${bad_url}"; then echo "FAIL - server URL '${bad_url}' accepted"; failures=$((failures + 1))
  else grep -q "GITHUB_SERVER_URL is not a plain http(s) server address" "${root}/out.log" && echo "ok   - server URL '${bad_url}' is refused" || { echo "FAIL - server URL '${bad_url}' refused without the right message"; failures=$((failures + 1)); }; fi
done
for bad_host in "a..b" "ghes.example.com:8443" "evil host" 'x;id' "-a"; do
  if run_dl "${root}/dest-badhost" EIP_REPOSITORY=acme-co/eip-mirror "GH_HOST=${bad_host}"; then echo "FAIL - GH_HOST '${bad_host}' accepted"; failures=$((failures + 1))
  elif grep -q "GH_HOST is not a plain host name" "${root}/out.log" && ! grep -qF -- "${bad_host}" "${root}/out.log"; then echo "ok   - GH_HOST '${bad_host}' is refused and not echoed"
  else echo "FAIL - GH_HOST '${bad_host}'"; cat "${root}/out.log"; failures=$((failures + 1)); fi
done
# length caps: an owner of at most 39 characters and a name of at most 100
long_owner="$(printf 'a%.0s' $(seq 1 40))"; long_name="$(printf 'b%.0s' $(seq 1 101))"
run_dl "${root}/dest-cap1" "EIP_REPOSITORY=${long_owner}/eip" && { echo "FAIL - a 40-character owner accepted"; failures=$((failures + 1)); } || echo "ok   - a 40-character owner is refused"
run_dl "${root}/dest-cap2" "EIP_REPOSITORY=acme-co/${long_name}" && { echo "FAIL - a 101-character name accepted"; failures=$((failures + 1)); } || echo "ok   - a 101-character name is refused"
run_dl "${root}/dest-cap3" "EIP_REPOSITORY=${long_owner%a}/${long_name%b}" && echo "ok   - 39 and 100 characters are accepted" || { echo "FAIL - the longest names are refused"; failures=$((failures + 1)); }
run_dl "${root}/dest-ghes3" EIP_REPOSITORY=acme-co/eip-mirror GITHUB_SERVER_URL=https://ghes.example.com GH_HOST=other.example.com GH_ENTERPRISE_TOKEN=ent
want_call "GHES: a GH_HOST and a token that the caller sets are kept" "GH_HOST=other.example.com GH_ENTERPRISE_TOKEN=ent" "${root}/gh-env.txt"
run_dl "${root}/dest-gh" EIP_REPOSITORY=acme-co/eip-mirror GITHUB_SERVER_URL=https://github.com
want_call "GitHub.com: GH_HOST stays unset" "GH_HOST= GH_ENTERPRISE_TOKEN= GH_TOKEN=tok" "${root}/gh-env.txt"
if run_dl "${root}/dest-badurl" EIP_REPOSITORY=acme-co/eip-mirror 'GITHUB_SERVER_URL=https://x.example.com/evil path'; then echo "FAIL - a malformed server URL accepted"; failures=$((failures + 1)); else grep -q "GITHUB_SERVER_URL is not a plain" "${root}/out.log" && echo "ok   - a malformed server URL is refused" || { echo "FAIL - malformed URL message"; failures=$((failures + 1)); }; fi
if run_dl "${root}/dest-ghesfail" EIP_REPOSITORY=acme-co/eip-mirror GITHUB_SERVER_URL=https://ghes.example.com STUB_VERIFY_RC=1; then echo "FAIL - GHES failed verification passed"; failures=$((failures + 1))
else grep -q "GitHub-Enterprise-Server.md" "${root}/out.log" && grep -q "does not skip the check" "${root}/out.log" && echo "ok   - on a server other than github.com a failed verification says so and stops" || { echo "FAIL - GHES hint"; cat "${root}/out.log"; failures=$((failures + 1)); }; fi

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
