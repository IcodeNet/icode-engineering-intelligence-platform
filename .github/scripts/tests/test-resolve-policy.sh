#!/usr/bin/env bash
# Offline test for resolve-policy.sh against a synthetic repository: base policy read as data, head, the
# advisory fallback, the gating failure, a symbolic link and a directory on the base, and bad inputs.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../resolve-policy.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0

repo="${root}/repo"
mkdir -p "${repo}/.github/eip" && cd "${repo}"
git init -q . && git config user.email t@example.com && git config user.name t
echo "gate: base" > .github/eip/policy.yml
ln -s .github/eip/policy.yml link.yml
mkdir -p dir.yml && echo x > dir.yml/f
git add -A && git commit -qm base
base="$(git rev-parse HEAD)"
echo "gate: head" > .github/eip/policy.yml
git commit -qam head
head="$(git rev-parse HEAD)"
git checkout -q --orphan nopolicy && git rm -rqf . && echo x > readme && git add readme && git commit -qm nopolicy
nopolicy="$(git rev-parse HEAD)"
git checkout -q master 2>/dev/null || git checkout -q main

run() { # run VAR=value ...
  : > "${root}/gh-output"; rm -f "${root}/out.yml"
  env -i PATH="${PATH}" POLICY_SOURCE=base POLICY_PATH=.github/eip/policy.yml ADVISORY_ONLY=true BASE_SHA="${base}" HEAD_SHA="${head}" \
    OUT_FILE="${root}/out.yml" GITHUB_OUTPUT="${root}/gh-output" "$@" bash "${script}" > "${root}/out.log" 2>&1
  rc=$?
}
check() { # check <label> <condition result>
  if [[ "$2" == "0" ]]; then echo "ok   - $1"; else echo "FAIL - $1"; cat "${root}/out.log" "${root}/gh-output"; failures=$((failures + 1)); fi
}

run
[[ ${rc} -eq 0 && "$(cat "${root}/out.yml")" == "gate: base" ]] && grep -qx "path=${root}/out.yml" "${root}/gh-output" && grep -qx 'source-used=base' "${root}/gh-output"
check "base reads the base commit's copy, not the head copy" $?
grep -q 'notice title=EIP policy changed' "${root}/out.log"
check "a pull request that edits the policy logs a notice" $?

run POLICY_SOURCE=head
[[ ${rc} -eq 0 && ! -e "${root}/out.yml" ]] && grep -qx 'path=.github/eip/policy.yml' "${root}/gh-output" && grep -qx 'source-used=head' "${root}/gh-output"
check "head keeps the relative path and writes no copy" $?

run POLICY_SOURCE=head ADVISORY_ONLY=false
[[ ${rc} -ne 0 && ! -s "${root}/gh-output" ]] && grep -q '^::error.*allow-head-policy-gating' "${root}/out.log"
check "head with a gating run fails unless allow-head-policy-gating is true" $?

run POLICY_SOURCE=head ADVISORY_ONLY=false ALLOW_HEAD_POLICY_GATING=false
[[ ${rc} -ne 0 && ! -s "${root}/gh-output" ]]
check "head with a gating run fails when allow-head-policy-gating is false" $?

run POLICY_SOURCE=head ADVISORY_ONLY=false ALLOW_HEAD_POLICY_GATING=true
[[ ${rc} -eq 0 ]] && grep -qx 'source-used=head' "${root}/gh-output"
check "head with a gating run passes when allow-head-policy-gating is true" $?

run POLICY_SOURCE=head ADVISORY_ONLY=true
[[ ${rc} -eq 0 ]] && grep -qx 'source-used=head' "${root}/gh-output"
check "head with an advisory run needs no opt-in" $?

run ADVISORY_ONLY=false
[[ ${rc} -eq 0 ]] && grep -qx 'source-used=base' "${root}/gh-output"
check "base with a gating run needs no opt-in" $?

run BASE_SHA="${nopolicy}" HEAD_SHA="${nopolicy}"
[[ ${rc} -eq 0 ]] && grep -qx 'source-used=head-fallback' "${root}/gh-output" && grep -qx 'path=.github/eip/policy.yml' "${root}/gh-output"
check "an advisory run falls back to the pull request copy" $?

run BASE_SHA="${nopolicy}" HEAD_SHA="${nopolicy}" ADVISORY_ONLY=false
[[ ${rc} -ne 0 && ! -s "${root}/gh-output" ]] && grep -q '^::error' "${root}/out.log"
check "a gating run fails when the base has no policy" $?

run POLICY_PATH=link.yml
[[ ${rc} -ne 0 && ! -s "${root}/gh-output" ]] && grep -q 'not a regular file' "${root}/out.log"
check "a symbolic link on the base is refused" $?

run POLICY_PATH=dir.yml
[[ ${rc} -ne 0 && ! -s "${root}/gh-output" ]]
check "a directory on the base is refused" $?

for bad in /abs/policy.yml ../policy.yml .github/eip/; do
  run POLICY_PATH="${bad}"
  [[ ${rc} -ne 0 && ! -s "${root}/gh-output" ]]
  check "policy path '${bad}' is refused" $?
done
run POLICY_SOURCE=merge
[[ ${rc} -ne 0 ]]
check "an unknown policy source is refused" $?
run BASE_SHA=main
[[ ${rc} -ne 0 ]]
check "a base that is not a full SHA is refused" $?

if [[ ${failures} -ne 0 ]]; then echo "${failures} failure(s)"; exit 1; fi
echo "all passed"
