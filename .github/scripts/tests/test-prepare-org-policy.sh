#!/usr/bin/env bash
# Offline test for prepare-org-policy.sh: input validation (repository, commit SHA, path), the destination directory,
# the pinned-commit check, symbolic links, size, and the gating and advisory outcomes of a failed fetch.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../prepare-org-policy.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
mkdir -p "${root}/ws"
sha40="0123456789abcdef0123456789abcdef01234567"

pass() { echo "ok   - $1"; }
fail() { echo "FAIL - $1"; failures=$((failures + 1)); }

validate() { # validate <repo> <ref> <file> [review-ref] [dest]
  : > "${root}/gh-output"
  EIP_ORG_REPO="$1" EIP_ORG_REF="$2" EIP_ORG_FILE="$3" EIP_REVIEW_REF="${4-v1.0.0}" EIP_ORG_DEST_DIR="${5:-${root}/org}" \
    GITHUB_WORKSPACE="${root}/ws" RUNNER_TEMP="${root}" GITHUB_OUTPUT="${root}/gh-output" bash "${script}" validate > "${root}/out.log" 2>&1
  rc=$?
}
expect_ok() { # expect_ok <label> <repo> <ref> <file> <expected file output>
  validate "$2" "$3" "$4"
  if [[ ${rc} -eq 0 ]] && grep -qxF "file=$5" "${root}/gh-output" && [[ -d "${root}/org" ]]; then pass "$1"
  else fail "$1"; cat "${root}/out.log" "${root}/gh-output"; fi
}
expect_error() { # expect_error <label> <repo> <ref> <file> [review-ref] [dest]
  validate "$2" "$3" "$4" "${5-v1.0.0}" "${6:-${root}/org}"
  if [[ ${rc} -ne 0 ]] && grep -q '^::error' "${root}/out.log" && [[ ! -s "${root}/gh-output" ]]; then pass "$1"
  else fail "$1 (expected an error and no output)"; cat "${root}/out.log"; fi
}

expect_ok "a repository, commit and path are accepted" "acme-co/eip-policy" "${sha40}" "policy/org.yml" "policy/org.yml"
expect_ok "an empty path takes the default" "acme-co/eip-policy" "${sha40}" "" "eip/org-policy.yml"
expect_ok "dots, dashes and underscores are accepted" "acme.co/eip_policy-1" "${sha40}" "a/b.c_d-e.yml" "a/b.c_d-e.yml"

expect_error "a missing repository fails" "" "${sha40}" "p.yml"
expect_error "a repository without an owner fails" "eip-policy" "${sha40}" "p.yml"
expect_error "a repository with three parts fails" "a/b/c" "${sha40}" "p.yml"
expect_error "a dot dot owner fails" "../eip-policy" "${sha40}" "p.yml"
expect_error "a repository with a space fails" "acme co/eip" "${sha40}" "p.yml"
expect_error "a branch name is not a commit" "acme-co/eip-policy" "main" "p.yml"
expect_error "a short SHA fails" "acme-co/eip-policy" "0123456" "p.yml"
expect_error "an upper-case SHA fails" "acme-co/eip-policy" "0123456789ABCDEF0123456789ABCDEF01234567" "p.yml"
expect_error "a SHA of 41 characters fails" "acme-co/eip-policy" "${sha40}0" "p.yml"
expect_error "an empty ref fails" "acme-co/eip-policy" "" "p.yml"
expect_error "an absolute path fails" "acme-co/eip-policy" "${sha40}" "/etc/passwd"
expect_error "a parent segment fails" "acme-co/eip-policy" "${sha40}" "a/../b.yml"
expect_error "a dot segment fails" "acme-co/eip-policy" "${sha40}" "a/./b.yml"
expect_error "a trailing slash fails" "acme-co/eip-policy" "${sha40}" "a/"
expect_error "a double slash fails" "acme-co/eip-policy" "${sha40}" "a//b.yml"
expect_error "a space in the path fails" "acme-co/eip-policy" "${sha40}" "a b.yml"
expect_error "a dollar sign in the path fails" "acme-co/eip-policy" "${sha40}" 'a$(id).yml'
expect_error "a newline in the path fails" "acme-co/eip-policy" "${sha40}" $'a\nb.yml'
expect_error "a path over 200 characters fails" "acme-co/eip-policy" "${sha40}" "$(printf 'a%.0s' $(seq 1 201))"
expect_error "no eip-ref fails" "acme-co/eip-policy" "${sha40}" "p.yml" ""
expect_error "a destination inside the checkout fails" "acme-co/eip-policy" "${sha40}" "p.yml" "v1.0.0" "${root}/ws/org"
expect_error "a destination that contains the checkout fails" "acme-co/eip-policy" "${sha40}" "p.yml" "v1.0.0" "${root}"

# validate empties the checkout path so nothing a pull request put there is used; the path must be inside the workspace.
mkdir -p "${root}/ws/.eip-org-policy/sub"
echo planted > "${root}/ws/.eip-org-policy/sub/file"
ln -s "${root}" "${root}/ws/.eip-org-policy/link"
: > "${root}/gh-output"
if EIP_ORG_REPO="acme-co/eip-policy" EIP_ORG_REF="${sha40}" EIP_ORG_FILE="" EIP_REVIEW_REF=v1.0.0 EIP_ORG_DEST_DIR="${root}/org" \
   EIP_ORG_CHECKOUT_DIR="${root}/ws/.eip-org-policy" GITHUB_WORKSPACE="${root}/ws" RUNNER_TEMP="${root}" GITHUB_OUTPUT="${root}/gh-output" \
   bash "${script}" validate > "${root}/out.log" 2>&1 && [[ ! -e "${root}/ws/.eip-org-policy" && -d "${root}" ]]; then
  pass "validate removes a planted checkout path and does not follow its links"
else fail "validate removes a planted checkout path"; cat "${root}/out.log"; fi
if EIP_ORG_REPO="acme-co/eip-policy" EIP_ORG_REF="${sha40}" EIP_ORG_FILE="" EIP_REVIEW_REF=v1.0.0 EIP_ORG_DEST_DIR="${root}/org" \
   EIP_ORG_CHECKOUT_DIR="${root}/elsewhere" GITHUB_WORKSPACE="${root}/ws" RUNNER_TEMP="${root}" GITHUB_OUTPUT="${root}/gh-output" \
   bash "${script}" validate > "${root}/out.log" 2>&1; then
  fail "a checkout directory outside the workspace fails"
else pass "a checkout directory outside the workspace fails"; fi

# --- finish: a synthetic policy repository ---
repo_dir="${root}/policy-repo"
mkdir -p "${repo_dir}/eip" "${repo_dir}/big"
git -C "${repo_dir}" init -q
git -C "${repo_dir}" config user.email "test@example.invalid"
git -C "${repo_dir}" config user.name "Test"
printf 'locked:\n  - ai.allowedProviders\n' > "${repo_dir}/eip/org-policy.yml"
head -c 300000 /dev/zero | tr '\0' 'a' > "${repo_dir}/big/large.yml"
ln -s eip/org-policy.yml "${repo_dir}/link.yml"
ln -s eip "${repo_dir}/linkdir"
git -C "${repo_dir}" add -A
git -C "${repo_dir}" commit -q -m "policy"
good_sha="$(git -C "${repo_dir}" rev-parse HEAD)"

finish() { # finish <file> <sha> <outcome> <advisory>  -> rc; checkout is a fresh copy
  rm -rf "${root}/co" "${root}/org"
  cp -a "${repo_dir}" "${root}/co"
  : > "${root}/gh-output"
  EIP_ORG_REPO="acme-co/eip-policy" EIP_ORG_REF="$2" EIP_ORG_FILE="$1" EIP_ORG_DEST_DIR="${root}/org" EIP_ORG_CHECKOUT_DIR="${root}/co" \
    EIP_ORG_CHECKOUT_OUTCOME="$3" EIP_ORG_ADVISORY="$4" GITHUB_WORKSPACE="${root}/ws" RUNNER_TEMP="${root}" GITHUB_OUTPUT="${root}/gh-output" \
    bash "${script}" finish > "${root}/out.log" 2>&1
  rc=$?
}
expect_copied() {
  finish "eip/org-policy.yml" "${good_sha}" success false
  if [[ ${rc} -eq 0 ]] && cmp -s "${repo_dir}/eip/org-policy.yml" "${root}/org/policy.yml" && [[ ! -e "${root}/co" ]] \
     && grep -qxF "path=${root}/org/policy.yml" "${root}/gh-output" && grep -qxF "source=acme-co/eip-policy@${good_sha}:eip/org-policy.yml" "${root}/gh-output"; then
    pass "the policy is copied, the checkout is removed and the source is recorded"
  else fail "the policy is copied"; cat "${root}/out.log" "${root}/gh-output"; fi
}
expect_gating_failure() { # <label> <file> <sha> <outcome>
  finish "$2" "$3" "$4" false
  if [[ ${rc} -ne 0 ]] && grep -q '^::error' "${root}/out.log" && [[ ! -e "${root}/co" ]] && [[ ! -s "${root}/gh-output" ]]; then pass "gating: $1"
  else fail "gating: $1"; cat "${root}/out.log"; fi
  finish "$2" "$3" "$4" true
  if [[ ${rc} -eq 0 ]] && grep -q '^::warning' "${root}/out.log" && [[ ! -e "${root}/org/policy.yml" ]] && grep -qxF "path=${root}/org/policy.yml" "${root}/gh-output"; then pass "advisory: $1"
  else fail "advisory: $1"; cat "${root}/out.log" "${root}/gh-output"; fi
}

expect_copied
expect_gating_failure "a checkout that is not the pinned commit" "eip/org-policy.yml" "${sha40}" success
expect_gating_failure "a failed checkout step" "eip/org-policy.yml" "${good_sha}" failure
expect_gating_failure "a missing file" "eip/missing.yml" "${good_sha}" success
expect_gating_failure "a directory" "eip" "${good_sha}" success
expect_gating_failure "a symbolic link file" "link.yml" "${good_sha}" success
expect_gating_failure "a path under a symbolic link directory" "linkdir/org-policy.yml" "${good_sha}" success
expect_gating_failure "a file over 256 KB" "big/large.yml" "${good_sha}" success

if (( failures > 0 )); then
  echo "${failures} failure(s)"
  exit 1
fi
echo "all org-policy script checks passed"
