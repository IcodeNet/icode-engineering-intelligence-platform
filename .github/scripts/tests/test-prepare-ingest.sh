#!/usr/bin/env bash
# Offline test for prepare-ingest.sh: name validation (characters, length, count, empty and duplicate
# names), the download pattern, an ingest directory inside the checkout, symbolic link removal,
# notice for a missing artefact, and the folder layout of one or several downloaded artefacts.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../prepare-ingest.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
mkdir -p "${root}/ws"

validate() { # validate <names> [dir]  -> sets rc; output in out.log and gh-output
  : > "${root}/gh-output"
  EIP_INGEST_ARTIFACTS="$1" EIP_INGEST_DIR="${2:-${root}/ingest}" GITHUB_WORKSPACE="${root}/ws" RUNNER_TEMP="${root}" \
    GITHUB_OUTPUT="${root}/gh-output" bash "${script}" validate > "${root}/out.log" 2>&1
  rc=$?
}
expect_ok() { # expect_ok <label> <names> <expected pattern>
  validate "$2"
  if [[ ${rc} -eq 0 ]] && grep -qxF "pattern=$3" "${root}/gh-output" && [[ -d "${root}/ingest" ]]; then echo "ok   - $1"
  else echo "FAIL - $1"; cat "${root}/out.log" "${root}/gh-output"; failures=$((failures + 1)); fi
}
expect_error() { # expect_error <label> <names> [dir]
  validate "$2" "${3-}"
  if [[ ${rc} -ne 0 ]] && grep -q '^::error' "${root}/out.log" && [[ ! -s "${root}/gh-output" ]]; then echo "ok   - $1"
  else echo "FAIL - $1 (expected an error and no output)"; cat "${root}/out.log"; failures=$((failures + 1)); fi
}

expect_ok "one name is an exact pattern" "scan-deps" "scan-deps"
expect_ok "two names make a brace pattern" "scan-deps,scan.secrets_1" "{scan-deps,scan.secrets_1}"
expect_ok "spaces around names are trimmed" " a1 , b2 " "{a1,b2}"
expect_ok "a duplicate name is listed once" "a1,a1" "a1"
expect_ok "ten names are accepted" "a1,a2,a3,a4,a5,a6,a7,a8,a9,a10" "{a1,a2,a3,a4,a5,a6,a7,a8,a9,a10}"
long64="$(printf 'a%.0s' $(seq 1 64))"
expect_ok "a name of 64 characters is accepted" "${long64}" "${long64}"

expect_error "eleven names fail" "a1,a2,a3,a4,a5,a6,a7,a8,a9,a10,a11"
expect_error "a name of 65 characters fails" "${long64}a"
expect_error "an empty name fails" "a1,,b2"
expect_error "a trailing comma fails" "a1,"
expect_error "an empty list fails" ""
expect_error "a slash fails" "../x"
expect_error "two dots fail" ".."
expect_error "a dot dot name with letters fails" "a/../b"
expect_error "a glob character fails" "scan*"
expect_error "a brace fails" "{a,b}"
expect_error "a space inside a name fails" "scan deps"
expect_error "a leading dot fails" ".hidden"
expect_error "a leading dash fails" "-n"
expect_error "a newline fails" $'a1\nb2'
expect_error "a dollar sign fails" 'a$(id)'
expect_error "a directory inside the checkout fails" "a1" "${root}/ws/ingest"
expect_error "a directory that contains the checkout fails" "a1" "${root}"
expect_error "the root directory fails" "a1" "/"
mkdir -p "${root}/tmp"
if RUNNER_TEMP="${root}/tmp" EIP_INGEST_ARTIFACTS=a1 EIP_INGEST_DIR="${root}/elsewhere" GITHUB_WORKSPACE="${root}/ws" bash "${script}" validate > "${root}/out.log" 2>&1; then
  echo "FAIL - a directory outside RUNNER_TEMP fails"; failures=$((failures + 1))
else echo "ok   - a directory outside RUNNER_TEMP fails"; fi

# validate empties a directory that already holds files.
mkdir -p "${root}/ingest/old"; echo x > "${root}/ingest/old/file.sarif"
validate "a1"
if [[ ${rc} -eq 0 && ! -e "${root}/ingest/old" ]]; then echo "ok   - validate empties the directory"
else echo "FAIL - validate empties the directory"; failures=$((failures + 1)); fi

finish() { # finish <names> [download outcome]
  : > "${root}/gh-output"
  EIP_INGEST_DOWNLOAD_OUTCOME="${2:-success}" EIP_INGEST_NAMES="$1" EIP_INGEST_DIR="${root}/ingest" GITHUB_WORKSPACE="${root}/ws" RUNNER_TEMP="${root}" \
    GITHUB_OUTPUT="${root}/gh-output" bash "${script}" finish > "${root}/out.log" 2>&1
  rc=$?
}

rm -rf "${root}/ingest"; mkdir -p "${root}/ingest/scan-deps" "${root}/outside"
echo '{}' > "${root}/ingest/scan-deps/deps.sarif"
echo secret > "${root}/outside/target.txt"
ln -s "${root}/outside/target.txt" "${root}/ingest/scan-deps/link.sarif"
ln -s "${root}/outside" "${root}/ingest/scan-secrets"
finish "scan-deps,scan-secrets,scan-iac"
if [[ ${rc} -eq 0 ]] \
    && grep -qxF "dir=${root}/ingest" "${root}/gh-output" \
    && [[ -f "${root}/ingest/scan-deps/deps.sarif" && ! -e "${root}/ingest/scan-deps/link.sarif" && ! -L "${root}/ingest/scan-secrets" ]] \
    && [[ -f "${root}/outside/target.txt" ]] \
    && grep -q "::warning title=ingest-artifacts::2 symbolic link" "${root}/out.log" \
    && grep -q "::notice title=ingest artefact not found::The artefact 'scan-secrets'" "${root}/out.log" \
    && grep -q "::notice title=ingest artefact not found::The artefact 'scan-iac'" "${root}/out.log" \
    && ! grep -q "'scan-deps' was not found" "${root}/out.log" \
    && grep -q "Ingest artefact scan-deps: 1 file(s)" "${root}/out.log"; then
  echo "ok   - finish removes links, keeps targets, notes missing artefacts and exits 0"
else
  echo "FAIL - finish"; cat "${root}/out.log"; failures=$((failures + 1))
fi

# All artefacts missing still exits 0 and gives the directory.
rm -rf "${root}/ingest"
finish "scan-deps"
if [[ ${rc} -eq 0 && -d "${root}/ingest" ]] && grep -qxF "dir=${root}/ingest" "${root}/gh-output" && grep -q "::notice" "${root}/out.log"; then
  echo "ok   - finish with no artefact still succeeds"
else
  echo "FAIL - finish with no artefact"; cat "${root}/out.log"; failures=$((failures + 1))
fi

# A failed download step is a warning that says so, and the script still exits 0.
finish "scan-deps" failure
if [[ ${rc} -eq 0 ]] && grep -q "::warning title=ingest-artifacts::The artefact download step ended with 'failure'" "${root}/out.log"; then
  echo "ok   - finish reports a download failure"
else
  echo "FAIL - finish reports a download failure"; cat "${root}/out.log"; failures=$((failures + 1))
fi

# One artefact found: the download action unpacks it straight into the directory, and finish moves it into <dir>/<name>/.
rm -rf "${root}/ingest"; mkdir -p "${root}/ingest/sub"
echo '{}' > "${root}/ingest/deps.sarif"; echo '{}' > "${root}/ingest/sub/more.sarif"; echo '{}' > "${root}/ingest/.hidden.sarif"
finish "scan-deps"
if [[ ${rc} -eq 0 && -f "${root}/ingest/scan-deps/deps.sarif" && -f "${root}/ingest/scan-deps/sub/more.sarif" && -f "${root}/ingest/scan-deps/.hidden.sarif" ]] \
    && [[ ! -e "${root}/ingest/deps.sarif" && ! -e "${root}/ingest/sub" ]] \
    && grep -q "Ingest artefact scan-deps: 3 file(s)" "${root}/out.log" && ! grep -q "::notice" "${root}/out.log"; then
  echo "ok   - finish moves a single downloaded artefact into its folder"
else
  echo "FAIL - finish with a flat single artefact"; cat "${root}/out.log"; find "${root}/ingest"; failures=$((failures + 1))
fi

# Two or more artefacts found: each is already in its own folder and stays there.
rm -rf "${root}/ingest"; mkdir -p "${root}/ingest/scan-deps" "${root}/ingest/scan-iac"
echo '{}' > "${root}/ingest/scan-deps/deps.sarif"; echo '{}' > "${root}/ingest/scan-iac/iac.sarif"
finish "scan-deps,scan-iac,scan-secrets"
if [[ ${rc} -eq 0 && -f "${root}/ingest/scan-deps/deps.sarif" && -f "${root}/ingest/scan-iac/iac.sarif" ]] \
    && grep -q "'scan-secrets'" "${root}/out.log" && ! grep -q "::warning title=ingest-artifacts::Only one" "${root}/out.log"; then
  echo "ok   - finish keeps artefacts that are already in their folders"
else
  echo "FAIL - finish with nested artefacts"; cat "${root}/out.log"; find "${root}/ingest"; failures=$((failures + 1))
fi

# Several names and one artefact found: its files cannot be assigned to a name, so none is kept.
rm -rf "${root}/ingest"; mkdir -p "${root}/ingest"
echo '{}' > "${root}/ingest/deps.sarif"
finish "scan-deps,scan-iac"
if [[ ${rc} -eq 0 && ! -e "${root}/ingest/deps.sarif" && -z "$(ls -A "${root}/ingest")" ]] \
    && grep -q "::warning title=ingest-artifacts::Only one of the 2 named artefacts" "${root}/out.log" \
    && grep -q "'scan-deps'" "${root}/out.log" && grep -q "'scan-iac'" "${root}/out.log"; then
  echo "ok   - finish drops files that cannot be assigned to an artefact name"
else
  echo "FAIL - finish with an ambiguous single artefact"; cat "${root}/out.log"; find "${root}/ingest"; failures=$((failures + 1))
fi

# GITHUB_WORKSPACE unset is refused and nothing is deleted.
mkdir -p "${root}/keep"; echo x > "${root}/keep/f"
if env -u GITHUB_WORKSPACE EIP_INGEST_ARTIFACTS=a1 EIP_INGEST_DIR="${root}/keep" bash "${script}" validate > "${root}/out.log" 2>&1; then
  echo "FAIL - unset GITHUB_WORKSPACE is refused"; failures=$((failures + 1))
elif [[ -f "${root}/keep/f" ]]; then echo "ok   - unset GITHUB_WORKSPACE is refused and nothing is deleted"
else echo "FAIL - directory was deleted"; failures=$((failures + 1)); fi

if [[ ${failures} -ne 0 ]]; then echo "${failures} failure(s)"; exit 1; fi
echo "all prepare-ingest tests passed"
