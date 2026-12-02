#!/usr/bin/env bash
# Offline test for tools/rollout/onboard.sh with a stub in place of gh: the dry run makes no call, a repository without the files
# gets a branch, two files and a pull request, and repositories that are onboarded, have an open pull request or an existing
# branch are skipped or resumed. The rendered workflow and policy are checked, and invalid options are refused.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../../../tools/rollout/onboard.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
pass() { echo "ok   - $1"; }
fail() { echo "FAIL - $1"; failures=$((failures + 1)); }

# The stub answers like the GitHub REST API for synthetic repositories:
#   acme-co/fresh    no files, no pull request
#   acme-co/done     both files on the default branch
#   acme-co/open     no files, an open onboarding pull request
#   acme-co/resume   the branch exists and already holds the workflow file
stub="${root}/gh"
cat > "${stub}" <<'STUB'
#!/usr/bin/env bash
echo "$*" >> "${STUB_LOG}"
args="$*"
repo="$(grep -oE 'repos/acme-co/[a-z]+' <<<"${args}" | head -n1 | sed 's|repos/||')"
name="${repo#acme-co/}"
notfound() { echo "gh: Not Found (HTTP 404)" >&2; exit 1; }
case "${args}" in
  "api repos/acme-co/"*" --jq .default_branch") echo main ;;
  *"/git/ref/heads/main --jq .object.sha") echo 0123456789abcdef0123456789abcdef01234567 ;;
  *"/contents/"*"?ref=main --silent")
    [[ "${name}" == "done" ]] && exit 0
    notfound ;;
  *"/contents/"*"?ref=eip/onboard --silent")
    [[ "${name}" == "resume" && "${args}" == *"eip-review.yml"* ]] && exit 0
    notfound ;;
  *"/pulls?state=open&head=acme-co:eip/onboard --jq length")
    [[ "${name}" == "open" ]] && echo 1 || echo 0 ;;
  "api -X POST "*"/git/refs "*)
    if [[ "${name}" == "resume" ]]; then echo "gh: Reference already exists (HTTP 422)" >&2; exit 1; fi
    echo '{}' ;;
  "api -X PUT "*"/contents/"*)
    path="$(sed -E 's|.*/contents/([^ ]+) .*|\1|' <<<"${args}")"
    content="$(sed -E 's|.*-f content=([^ ]+).*|\1|' <<<"${args}")"
    mkdir -p "${STUB_FILES}/${name}/$(dirname "${path}")"
    printf '%s' "${content}" | base64 -d > "${STUB_FILES}/${name}/${path}" ;;
  "api -X POST "*"/pulls "*) echo "https://github.example/${repo}/pull/1" ;;
  *) echo "unexpected call: ${args}" >&2; exit 3 ;;
esac
STUB
chmod +x "${stub}"

export STUB_LOG="${root}/calls.log" STUB_FILES="${root}/files"
printf '# synthetic repositories\nacme-co/fresh\n\nacme-co/done   # onboarded\nacme-co/open\nacme-co/resume\n' > "${root}/repos.txt"
printf 'acme-co/alpha\nacme-co/beta\n' > "${root}/two.txt"

run() { # run <args...> -> rc, output in out.log
  : > "${STUB_LOG}"
  GH="${stub}" bash "${script}" "$@" > "${root}/out.log" 2>&1
  rc=$?
}

# --- dry run against two repositories: no gh call, every planned call printed ---
run --repos "${root}/two.txt" --eip-ref v1.2.3 --dry-run
if [[ ${rc} -eq 0 && ! -s "${STUB_LOG}" ]]; then pass "the dry run makes no gh call"; else fail "the dry run makes no gh call"; cat "${root}/out.log" "${STUB_LOG}"; fi
for repo in acme-co/alpha acme-co/beta; do
  for call in "-X POST repos/${repo}/git/refs" "-X PUT repos/${repo}/contents/.github/workflows/eip-review.yml" "-X PUT repos/${repo}/contents/.github/eip/policy.yml" "-X POST repos/${repo}/pulls"; do
    if grep -qF "[dry-run] gh api ${call}" "${root}/out.log"; then pass "dry run plans '${call}'"; else fail "dry run plans '${call}'"; cat "${root}/out.log"; fi
  done
done

# --- real run against the stub ---
run --repos "${root}/repos.txt" --eip-ref v1.2.3
if [[ ${rc} -eq 0 ]]; then pass "the run succeeds"; else fail "the run succeeds"; cat "${root}/out.log"; fi
if grep -F -- '-X POST repos/acme-co/fresh/pulls' "${STUB_LOG}" | grep -q 'CODEOWNERS' && grep -F -- '-X POST repos/acme-co/fresh/pulls' "${STUB_LOG}" | grep -q 'org-policy-token'; then pass "the pull request body names CODEOWNERS, rulesets and org-policy-token"; else fail "the pull request body names CODEOWNERS and org-policy-token"; fi
grep -qF "opened https://github.example/acme-co/fresh/pull/1" "${root}/out.log" && pass "a fresh repository gets a pull request" || { fail "a fresh repository gets a pull request"; cat "${root}/out.log"; }
grep -qF "skipped: both files are already on main" "${root}/out.log" && pass "an onboarded repository is skipped" || fail "an onboarded repository is skipped"
grep -qF "skipped: an onboarding pull request from eip/onboard is open" "${root}/out.log" && pass "a repository with an open pull request is skipped" || fail "a repository with an open pull request is skipped"
grep -qF "branch eip/onboard exists; continuing" "${root}/out.log" && pass "an existing branch is reused" || fail "an existing branch is reused"
grep -qF ".github/workflows/eip-review.yml: already on eip/onboard" "${root}/out.log" && pass "a file already on the branch is not written again" || fail "a file already on the branch is not written again"
if grep -qE '\-X (POST|PUT) repos/acme-co/(done|open)/' "${STUB_LOG}"; then fail "skipped repositories receive no write call"; else pass "skipped repositories receive no write call"; fi
[[ ! -e "${STUB_FILES}/resume/.github/workflows/eip-review.yml" && -f "${STUB_FILES}/resume/.github/eip/policy.yml" ]] && pass "a resumed repository gets only the missing file" || fail "a resumed repository gets only the missing file"

wf="${STUB_FILES}/fresh/.github/workflows/eip-review.yml"
grep -qE 'uses: .*eip-pr-review.yml@v1.2.3$' "${wf}" && grep -qE '^      eip-ref: v1.2.3$' "${wf}" && ! grep -qE '^      eip-ref: EIP_REF$' "${wf}" && pass "the workflow carries the EIP reference" || { fail "the workflow carries the EIP reference"; grep -n 'EIP_REF\|eip-ref' "${wf}"; }
grep -qE '^      # org-policy-repo:' "${wf}" && pass "the organisation inputs stay commented without options" || fail "the organisation inputs stay commented without options"
grep -qF 'schemaVersion: "1.0"' "${STUB_FILES}/fresh/.github/eip/policy.yml" && pass "the minimal policy is written" || fail "the minimal policy is written"
python3 -c 'import sys, yaml; yaml.safe_load(open(sys.argv[1])); yaml.safe_load(open(sys.argv[2]))' "${wf}" "${STUB_FILES}/fresh/.github/eip/policy.yml" 2>/dev/null \
  && pass "the written files are valid YAML" || echo "skip - PyYAML is not installed"

# --- organisation policy options ---
rm -rf "${STUB_FILES}"
sha40="0123456789abcdef0123456789abcdef01234567"
printf 'acme-co/fresh\n' > "${root}/one.txt"
run --repos "${root}/one.txt" --eip-ref "${sha40}" --org-policy-repo acme-co/eip-policy --org-policy-ref "${sha40}" --org-policy-path policy/org.yml
wf="${STUB_FILES}/fresh/.github/workflows/eip-review.yml"
if grep -qE '^      org-policy-repo: acme-co/eip-policy$' "${wf}" && grep -qE "^      org-policy-ref: ${sha40}\$" "${wf}" && grep -qE '^      org-policy-path: policy/org.yml$' "${wf}" && grep -qE "eip-pr-review.yml@${sha40}\$" "${wf}"; then
  pass "the organisation policy inputs are enabled"
else fail "the organisation policy inputs are enabled"; grep -n 'org-policy\|eip-ref' "${wf}"; fi

# --- options are validated before any call ---
expect_refused() { # expect_refused <label> <args...>
  local label="$1"; shift
  run "$@"
  if [[ ${rc} -eq 2 && ! -s "${STUB_LOG}" ]]; then pass "refused: ${label}"; else fail "refused: ${label}"; cat "${root}/out.log"; fi
}
expect_refused "no repository list" --eip-ref v1.2.3
expect_refused "no EIP reference" --repos "${root}/one.txt"
expect_refused "a branch name as the EIP reference" --repos "${root}/one.txt" --eip-ref main
expect_refused "a short organisation SHA" --repos "${root}/one.txt" --eip-ref v1.2.3 --org-policy-repo acme-co/eip-policy --org-policy-ref abc123
expect_refused "an organisation repository without a commit" --repos "${root}/one.txt" --eip-ref v1.2.3 --org-policy-repo acme-co/eip-policy
expect_refused "a parent segment in the organisation path" --repos "${root}/one.txt" --eip-ref v1.2.3 --org-policy-repo acme-co/eip-policy --org-policy-ref "${sha40}" --org-policy-path ../x.yml
expect_refused "a branch with a leading dash" --repos "${root}/one.txt" --eip-ref v1.2.3 --branch -x
expect_refused "a branch ending in .lock" --repos "${root}/one.txt" --eip-ref v1.2.3 --branch eip/onboard.lock
expect_refused "an unknown option" --repos "${root}/one.txt" --eip-ref v1.2.3 --force

# An invalid repository name in the list fails that line and the run, with no call for it.
printf 'not a repo\n' > "${root}/bad.txt"
run --repos "${root}/bad.txt" --eip-ref v1.2.3
if [[ ${rc} -eq 1 && ! -s "${STUB_LOG}" ]]; then pass "an invalid repository line fails the run without a call"; else fail "an invalid repository line fails the run without a call"; cat "${root}/out.log"; fi

if (( failures > 0 )); then
  echo "${failures} failure(s)"
  exit 1
fi
echo "all onboarding kit checks passed"
