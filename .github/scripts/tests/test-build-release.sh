#!/usr/bin/env bash
# Offline test for build-release.sh with a stub dotnet: the publish command carries the version and the informational
# version, the archive holds one executable entry, the checksum verifies, the archive extracts through fetch-review-host.sh,
# and bad input fails before anything is built.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../build-release.sh"
fetch="${here}/../fetch-review-host.sh"
asset="eip-review-host-linux-x64.tar.gz"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0

# A stub dotnet: records its arguments and writes an executable ReviewHost into the -o directory. STUB_MODE=nobinary writes none.
mkdir -p "${root}/bin"
cat > "${root}/bin/dotnet" <<'STUB'
#!/usr/bin/env bash
echo "$@" > "${STUB_ARGS_FILE}"
out=""
while [[ $# -gt 0 ]]; do
  if [[ "$1" == "-o" ]]; then out="$2"; fi
  shift
done
mkdir -p "${out}"
[[ "${STUB_MODE:-}" == "nobinary" ]] && exit 0
printf '#!/bin/sh\necho fake-review-host\n' > "${out}/ReviewHost"
chmod +x "${out}/ReviewHost"
printf 'symbols' > "${out}/ReviewHost.pdb"
STUB
chmod +x "${root}/bin/dotnet"

pass() { echo "ok   - $1"; }
fail() { echo "FAIL - $1"; failures=$((failures + 1)); }

run_build() { # run_build <version> <outdir> ; environment is inherited
  EIP_DOTNET="${root}/bin/dotnet" STUB_ARGS_FILE="${root}/args.txt" bash "${script}" "$1" "$2" > "${root}/build.log" 2>&1
}

# 1. a release version with a full commit (upper case): version, informational version and the publish shape
rm -f "${root}/args.txt"
if EIP_SOURCE_COMMIT=0123456789ABCDEF0123456789abcdef01234567 run_build 1.2.0-rc.1 "${root}/out1"; then
  pass "a release build succeeds"
else
  fail "a release build succeeds"; cat "${root}/build.log"
fi
args="$(cat "${root}/args.txt" 2>/dev/null || true)"
for want in "-c Release" "-r linux-x64" "--self-contained" "-p:RestoreLockedMode=true" "-p:EnableSingleFileAnalyzer=false" "-p:PublishSingleFile=true" "-p:IncludeNativeLibrariesForSelfExtract=true" \
  "-p:Version=1.2.0-rc.1" "-p:InformationalVersion=1.2.0-rc.1+0123456789ab" "-p:IncludeSourceRevisionInInformationalVersion=false" "review-host/src/ReviewHost/ReviewHost.csproj"; do
  [[ "${args}" == *"${want}"* ]] && pass "publish argument: ${want}" || { fail "publish argument missing: ${want}"; echo "  args: ${args}"; }
done

# 2. archive: exactly one regular executable entry, checksum verifies, nothing else in the output directory
[[ "$(tar -tzf "${root}/out1/${asset}")" == "ReviewHost" ]] && pass "the archive has one entry, ReviewHost" || fail "the archive has one entry, ReviewHost"
[[ "$(tar -tvzf "${root}/out1/${asset}" | cut -c1-4)" == "-rwx" ]] && pass "the entry is a regular executable file" || fail "the entry is a regular executable file"
(cd "${root}/out1" && sha256sum -c "${asset}.sha256" >/dev/null 2>&1) && pass "the checksum file verifies" || fail "the checksum file verifies"
[[ "$(ls "${root}/out1" | sort | tr '\n' ' ')" == "${asset} ${asset}.sha256 " ]] && pass "the output directory holds the two assets only" || fail "the output directory holds the two assets only"

# 3. the archive passes the consumer's extraction logic
if EIP_VERSION=v1.2.0-rc.1 EIP_LOCAL_ASSET_DIR="${root}/out1" EIP_DEST_DIR="${root}/dest1" EIP_VERIFY_ATTESTATION=false bash "${fetch}" > "${root}/fetch.log" 2>&1 \
  && [[ "$("${root}/dest1/ReviewHost")" == "fake-review-host" ]]; then
  pass "fetch-review-host.sh extracts the archive"
else
  fail "fetch-review-host.sh extracts the archive"; cat "${root}/fetch.log"
fi

# 4. without a commit the informational version is the version
if run_build 1.2.0 "${root}/out2" && grep -q -- "-p:InformationalVersion=1.2.0 " <(cat "${root}/args.txt"; echo " ") ; then
  pass "without a commit the informational version is the version"
else
  fail "without a commit the informational version is the version"; cat "${root}/args.txt"
fi

# 5. a short commit is accepted as it is
EIP_SOURCE_COMMIT=abcdef1 run_build 1.2.0-dryrun "${root}/out3"
grep -q -- "-p:InformationalVersion=1.2.0-dryrun+abcdef1" "${root}/args.txt" && pass "a short commit is stamped as it is" || fail "a short commit is stamped as it is"

# 6. an existing publish directory and a nested output directory are used
mkdir -p "${root}/pub"
if EIP_PUBLISH_DIR="${root}/pub" run_build 1.2.0 "${root}/deep/er/out" && [[ -x "${root}/pub/ReviewHost" && -f "${root}/deep/er/out/${asset}" ]]; then
  pass "EIP_PUBLISH_DIR and a nested output directory work"
else
  fail "EIP_PUBLISH_DIR and a nested output directory work"
fi

# 7. bad input fails before dotnet runs
expect_fail() { # expect_fail <label> <version> <outdir>
  rm -f "${root}/args.txt"
  if run_build "$2" "$3"; then
    fail "$1 (expected failure)"
  elif [[ -e "${root}/args.txt" ]]; then
    fail "$1 (dotnet ran)"
  else
    pass "$1"
  fi
}
expect_fail "a leading v is refused" v1.2.0 "${root}/bad1"
expect_fail "a two-part version is refused" 1.2 "${root}/bad2"
expect_fail "a version with a space is refused" "1.2.0 rc" "${root}/bad3"
expect_fail "a version that tries to add a property is refused" '1.2.0;Foo=bar' "${root}/bad4"
EIP_SOURCE_COMMIT='abc;rm' expect_fail "a malformed commit is refused" 1.2.0 "${root}/bad5"
EIP_SOURCE_COMMIT='abc' expect_fail "a commit shorter than seven characters is refused" 1.2.0 "${root}/bad6"

# 8. a publish that writes no executable fails
if STUB_MODE=nobinary run_build 1.2.0 "${root}/bad7"; then
  fail "a missing binary fails"
else
  grep -q "did not produce an executable" "${root}/build.log" && pass "a missing binary fails" || fail "a missing binary fails (message)"
fi

if [[ "${failures}" -ne 0 ]]; then
  echo "${failures} check(s) failed"
  exit 1
fi
echo "all checks passed"
