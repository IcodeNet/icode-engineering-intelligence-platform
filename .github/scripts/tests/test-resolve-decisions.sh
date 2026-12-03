#!/usr/bin/env bash
# Offline test for resolve-decisions.sh against a synthetic repository: the base copy is read as data (never the
# head copy), a missing file, a symbolic link and a directory on the base, an oversized file, and bad inputs.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../resolve-decisions.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0

repo="${root}/repo"
mkdir -p "${repo}/.github/eip" && cd "${repo}"
git init -q . && git config user.email t@example.com && git config user.name t
echo '{"from":"base"}' > .github/eip/baseline-decisions.json
ln -s .github/eip/baseline-decisions.json link.json
mkdir -p dir.json && echo x > dir.json/f
head -c 1048577 /dev/zero | tr '\0' ' ' > big.json
git add -A && git commit -qm base
base="$(git rev-parse HEAD)"
echo '{"from":"head"}' > .github/eip/baseline-decisions.json
git commit -qam head
git checkout -q --orphan nodecisions && git rm -rqf . && echo x > readme && git add readme && git commit -qm nodecisions
nodecisions="$(git rev-parse HEAD)"

run() { # run VAR=value ...
  : > "${root}/gh-output"; rm -f "${root}/out.json"
  env -i PATH="${PATH}" DECISIONS_PATH=.github/eip/baseline-decisions.json BASE_SHA="${base}" \
    OUT_FILE="${root}/out.json" GITHUB_OUTPUT="${root}/gh-output" "$@" bash "${script}" > "${root}/out.log" 2>&1
  rc=$?
}
check() { # check <label> <condition result>
  if [[ "$2" == "0" ]]; then echo "ok   - $1"; else echo "FAIL - $1"; cat "${root}/out.log" "${root}/gh-output"; failures=$((failures + 1)); fi
}

run
[[ ${rc} -eq 0 && "$(cat "${root}/out.json")" == '{"from":"base"}' ]] && grep -qx "path=${root}/out.json" "${root}/gh-output"
check "the base commit's copy is written outside the checkout, not the head copy" $?

run DECISIONS_PATH=
[[ ${rc} -eq 0 && ! -s "${root}/gh-output" && ! -e "${root}/out.json" ]]
check "an empty decisions-path reads nothing" $?

run BASE_SHA="${nodecisions}"
[[ ${rc} -eq 0 && ! -s "${root}/gh-output" && ! -e "${root}/out.json" ]] && grep -q 'no .github/eip/baseline-decisions.json on base' "${root}/out.log"
check "a base without the file gives no path and does not fail" $?

run DECISIONS_PATH=link.json
[[ ${rc} -eq 0 && ! -s "${root}/gh-output" ]] && grep -q '^::warning.*not a regular file (mode 120000)' "${root}/out.log"
check "a symbolic link on the base is not followed" $?

run DECISIONS_PATH=dir.json
[[ ${rc} -eq 0 && ! -s "${root}/gh-output" ]] && grep -q '^::warning.*not a regular file' "${root}/out.log"
check "a directory on the base is not read" $?

run DECISIONS_PATH=big.json
[[ ${rc} -eq 0 && ! -s "${root}/gh-output" && ! -e "${root}/out.json" ]] && grep -q '^::warning.*larger than 1 MB' "${root}/out.log"
check "a file over 1 MB is not copied" $?

run BASE_SHA=main
[[ ${rc} -eq 0 && ! -s "${root}/gh-output" ]] && grep -q '^::notice.*no base commit' "${root}/out.log"
check "a base that is not a full commit SHA reads nothing" $?

run BASE_SHA=0000000000000000000000000000000000000000
[[ ${rc} -eq 0 && ! -s "${root}/gh-output" ]] && grep -q '^::notice.*not in the checkout' "${root}/out.log"
check "a base commit that is not in the checkout reads nothing" $?

for bad in /etc/passwd ../x.json .github/eip/ .github/eip/decisions.yml 'a b.json' $'x\n.json' 'a/../b.json'; do
  run DECISIONS_PATH="${bad}"
  [[ ${rc} -ne 0 && ! -s "${root}/gh-output" ]] && grep -q '^::error::decisions-path must be' "${root}/out.log"
  check "decisions-path '${bad//$'\n'/\\n}' is refused" $?
done

if (( failures > 0 )); then
  echo "${failures} check(s) failed"
  exit 1
fi
echo "All resolve-decisions checks passed"
