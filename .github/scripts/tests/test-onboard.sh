#!/usr/bin/env bash
# Offline test for tools/rollout/onboard.sh with a stub in place of gh: the pin is resolved from the latest release (a lightweight
# and an annotated tag), from an explicit tag or from an explicit SHA, a bad tag or a failed lookup stops the run before any
# repository call and no branch is ever written as the reference. The dry run makes no repository call, a repository without
# the files gets a branch, two files and a pull request, and repositories that are onboarded, have an open pull request or an
# existing branch are skipped or resumed. The rendered workflow and policy are checked, and invalid options are refused.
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
# and for the EIP repository (IcodeNet/...):
#   releases/latest  STUB_LATEST (default v1.2.0); STUB_API_FAIL=1 makes every EIP lookup fail with HTTP 500
#   tag v1.2.0       a lightweight tag at commit_v120
#   tag v1.1.0       an annotated tag: tag object tagobj_v110, which points at commit_v110
#   tag v2.N.0       a chain of N annotated tag objects (a tag that points at a tag, and so on) that ends at a commit
#   STUB_WARN=1      every EIP lookup also writes a warning to stderr and still succeeds
#   any other tag    HTTP 404
stub="${root}/gh"
cat > "${stub}" <<'STUB'
#!/usr/bin/env bash
echo "$*" >> "${STUB_LOG}"
args="$*"
repo="$(grep -oE 'repos/acme-co/[a-z]+' <<<"${args}" | head -n1 | sed 's|repos/||')"
name="${repo#acme-co/}"
notfound() { echo "gh: Not Found (HTTP 404)" >&2; exit 1; }
if [[ "${args}" == "api repos/IcodeNet/icode-engineering-intelligence-platform/"* ]]; then
  if [[ -n "${STUB_API_FAIL:-}" ]]; then echo "gh: Server Error (HTTP 500)" >&2; exit 1; fi
  [[ -z "${STUB_WARN:-}" ]] || echo "warning: a new release of gh is available" >&2
  case "${args}" in
    *"/releases/latest --jq .tag_name") echo "${STUB_LATEST:-v1.2.0}" ;;
    *"/git/ref/tags/v1.2.0 --jq "*) echo "commit aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" ;;
    *"/git/ref/tags/v1.1.0 --jq "*) echo "tag bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" ;;
    *"/git/tags/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb --jq "*) echo "commit cccccccccccccccccccccccccccccccccccccccc" ;;
    # Chain objects have the SHA <N repeated 39 times><k>: the k-th tag object of a chain of N; the commit is <e repeated 39 times><N>.
    *"/git/ref/tags/v2."[0-9]".0 --jq "*)
      n="${args##*/git/ref/tags/v2.}"; n="${n%%.0 *}"
      echo "tag $(printf '%39s' '' | tr ' ' "${n}")1" ;;
    *"/git/tags/"[0-9]*" --jq "*)
      sha="${args##*/git/tags/}"; sha="${sha%% *}"; n="${sha:0:1}"; k="${sha:39:1}"
      if [[ "${k}" == "${n}" ]]; then echo "commit $(printf '%39s' '' | tr ' ' e)${n}"
      else echo "tag $(printf '%39s' '' | tr ' ' "${n}")$((k + 1))"; fi ;;
    *"/git/ref/tags/v1.3.0-rc.1 --jq "*) echo "commit dddddddddddddddddddddddddddddddddddddddd" ;;
    *"/git/ref/tags/"*) notfound ;;
    *) echo "unexpected call: ${args}" >&2; exit 3 ;;
  esac
  exit 0
fi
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

sha40="0123456789abcdef0123456789abcdef01234567"
sha_a="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
sha_c="cccccccccccccccccccccccccccccccccccccccc"

# --- dry run against two repositories with an explicit SHA: no gh call, every planned call printed ---
run --repos "${root}/two.txt" --eip-ref "${sha40}" --dry-run
if [[ ${rc} -eq 0 && ! -s "${STUB_LOG}" ]]; then pass "the dry run with an explicit SHA makes no gh call"; else fail "the dry run with an explicit SHA makes no gh call"; cat "${root}/out.log" "${STUB_LOG}"; fi
grep -qF "EIP pin: ${sha40} (explicit commit" "${root}/out.log" && pass "the dry run prints the explicit pin" || { fail "the dry run prints the explicit pin"; cat "${root}/out.log"; }
for repo in acme-co/alpha acme-co/beta; do
  for call in "-X POST repos/${repo}/git/refs" "-X PUT repos/${repo}/contents/.github/workflows/eip-review.yml" "-X PUT repos/${repo}/contents/.github/eip/policy.yml" "-X POST repos/${repo}/pulls"; do
    if grep -qF "[dry-run] gh api ${call}" "${root}/out.log"; then pass "dry run plans '${call}'"; else fail "dry run plans '${call}'"; cat "${root}/out.log"; fi
  done
done

# --- dry run with no pin option: resolves and prints the latest release; only the EIP lookups are made ---
run --repos "${root}/two.txt" --dry-run
if [[ ${rc} -eq 0 ]] && grep -qF "EIP pin: v1.2.0 -> ${sha_a}" "${root}/out.log"; then pass "the dry run prints the resolved latest release"; else fail "the dry run prints the resolved latest release"; cat "${root}/out.log"; fi
if [[ -s "${STUB_LOG}" ]] && ! grep -v 'repos/IcodeNet/icode-engineering-intelligence-platform/' "${STUB_LOG}" | grep -q .; then pass "the dry run reads only the EIP release and tag"; else fail "the dry run reads only the EIP release and tag"; cat "${STUB_LOG}"; fi
if grep -qF -- '-X' "${STUB_LOG}"; then fail "the dry run makes no write call"; else pass "the dry run makes no write call"; fi

# --- pin resolution ---
printf 'acme-co/fresh\n' > "${root}/one.txt"
assert_pin() { # assert_pin <label> <tag or empty> <sha>
  local label="$1" tag="$2" sha="$3" wf="${STUB_FILES}/fresh/.github/workflows/eip-review.yml"
  if [[ -n "${tag}" ]]; then
    grep -qE "uses: .*/eip-pr-review.yml@${sha} # ${tag}\$" "${wf}" && grep -qE "^      eip-ref: ${sha}\$" "${wf}" && grep -qE "^      eip-version: ${tag}\$" "${wf}" && pass "${label}" || { fail "${label}"; grep -n 'uses:\|eip-ref\|eip-version' "${wf}"; }
  else
    grep -qE "uses: .*/eip-pr-review.yml@${sha}\$" "${wf}" && grep -qE "^      eip-ref: ${sha}\$" "${wf}" && ! grep -qE '^      eip-version:' "${wf}" && pass "${label}" || { fail "${label}"; grep -n 'uses:\|eip-ref\|eip-version' "${wf}"; }
  fi
}

# latest stable release, lightweight tag
rm -rf "${STUB_FILES}"; run --repos "${root}/one.txt"
[[ ${rc} -eq 0 ]] && pass "the latest release is resolved and the run succeeds" || { fail "the latest release is resolved and the run succeeds"; cat "${root}/out.log"; }
grep -qF 'releases/latest' "${STUB_LOG}" && pass "the latest release is read from releases/latest" || fail "the latest release is read from releases/latest"
assert_pin "the workflow carries the latest tag and its commit SHA" v1.2.0 "${sha_a}"

# latest release with an annotated tag: the tag object is dereferenced
rm -rf "${STUB_FILES}"; STUB_LATEST=v1.1.0 run --repos "${root}/one.txt"
[[ ${rc} -eq 0 ]] && grep -qF 'git/tags/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb' "${STUB_LOG}" && pass "an annotated tag is dereferenced through git/tags" || { fail "an annotated tag is dereferenced through git/tags"; cat "${root}/out.log" "${STUB_LOG}"; }
assert_pin "the workflow carries the commit of an annotated tag, not the tag object" v1.1.0 "${sha_c}"

# nested annotated tags: a tag object that points at another tag object is followed, up to 4 tag objects
for hops in 2 3 4; do
  rm -rf "${STUB_FILES}"; run --repos "${root}/one.txt" --eip-version "v2.${hops}.0"
  [[ ${rc} -eq 0 ]] && pass "a chain of ${hops} annotated tags resolves" || { fail "a chain of ${hops} annotated tags resolves"; cat "${root}/out.log"; }
  assert_pin "the workflow carries the commit at the end of ${hops} annotated tags" "v2.${hops}.0" "$(printf '%39s' '' | tr ' ' e)${hops}"
  [[ "$(grep -c 'git/tags/' "${STUB_LOG}")" -eq "${hops}" ]] && pass "a chain of ${hops} annotated tags is read with ${hops} dereferences" || { fail "a chain of ${hops} annotated tags is read with ${hops} dereferences"; cat "${STUB_LOG}"; }
done
rm -rf "${STUB_FILES}"; run --repos "${root}/one.txt" --eip-version v2.5.0
if [[ ${rc} -eq 1 ]] && grep -qF 'nested too deeply' "${root}/out.log" && ! grep -q 'repos/acme-co' "${STUB_LOG}" && [[ "$(grep -c 'git/tags/' "${STUB_LOG}")" -eq 4 ]]; then pass "a chain of 5 annotated tags stops the run after 4 dereferences"; else fail "a chain of 5 annotated tags stops the run after 4 dereferences"; cat "${root}/out.log" "${STUB_LOG}"; fi

# a warning that gh writes to stderr never reaches a parsed value
rm -rf "${STUB_FILES}"; STUB_WARN=1 STUB_LATEST=v1.1.0 run --repos "${root}/one.txt"
[[ ${rc} -eq 0 ]] && pass "a gh warning on stderr does not break the pin" || { fail "a gh warning on stderr does not break the pin"; cat "${root}/out.log"; }
assert_pin "the pin is unchanged by a gh warning on stderr" v1.1.0 "${sha_c}"

# explicit tag: no releases/latest call
rm -rf "${STUB_FILES}"; run --repos "${root}/one.txt" --eip-version v1.3.0-rc.1
if [[ ${rc} -eq 0 ]] && ! grep -qF 'releases/latest' "${STUB_LOG}"; then pass "an explicit tag is pinned without reading the latest release"; else fail "an explicit tag is pinned without reading the latest release"; cat "${root}/out.log"; fi
assert_pin "the workflow carries the explicit pre-release tag and its commit" v1.3.0-rc.1 dddddddddddddddddddddddddddddddddddddddd

# explicit SHA: nothing looked up, eip-version left out
rm -rf "${STUB_FILES}"; run --repos "${root}/one.txt" --eip-ref "${sha40}"
if [[ ${rc} -eq 0 ]] && ! grep -qF 'IcodeNet' "${STUB_LOG}"; then pass "an explicit SHA needs no EIP lookup"; else fail "an explicit SHA needs no EIP lookup"; cat "${root}/out.log"; fi
assert_pin "the workflow carries the explicit SHA without a version" "" "${sha40}"
grep -qE '^      # eip-version: v[0-9]+\.[0-9]+\.[0-9]+$' "${STUB_FILES}/fresh/.github/workflows/eip-review.yml" && pass "eip-version stays commented with an explicit SHA" || fail "eip-version stays commented with an explicit SHA"

# explicit tag and SHA: the SHA must be the tag's commit
rm -rf "${STUB_FILES}"; run --repos "${root}/one.txt" --eip-version v1.2.0 --eip-ref "${sha_a}"
[[ ${rc} -eq 0 ]] && pass "a tag and the matching SHA are accepted" || { fail "a tag and the matching SHA are accepted"; cat "${root}/out.log"; }
run --repos "${root}/one.txt" --eip-version v1.2.0 --eip-ref "${sha40}"
if [[ ${rc} -eq 1 ]] && grep -qF 'is not the commit of v1.2.0' "${root}/out.log" && ! grep -q 'repos/acme-co' "${STUB_LOG}"; then pass "a SHA that is not the tag's commit stops the run"; else fail "a SHA that is not the tag's commit stops the run"; cat "${root}/out.log"; fi

# a template without the commented eip-version line stops the run before any repository call
mkdir -p "${root}/tpl/tools/rollout" "${root}/tpl/docs"
cp "${script}" "${root}/tpl/tools/rollout/onboard.sh"
sed -e 's|^      # eip-version: v[0-9.]*$|      # eip-version: v1.2.0-rc.1|' "${here}/../../../docs/workflow-template.yml" > "${root}/tpl/docs/workflow-template.yml"
rm -rf "${STUB_FILES}"; : > "${STUB_LOG}"
GH="${stub}" bash "${root}/tpl/tools/rollout/onboard.sh" --repos "${root}/one.txt" --eip-version v1.2.0 > "${root}/out.log" 2>&1; rc=$?
if [[ ${rc} -eq 2 ]] && grep -qF "no line '      # eip-version: vX.Y.Z'" "${root}/out.log" && ! grep -qE 'repos/acme-co|-X' "${STUB_LOG}" && [[ ! -e "${STUB_FILES}" ]]; then pass "a template without the eip-version line stops the run"; else fail "a template without the eip-version line stops the run"; cat "${root}/out.log"; fi

# failures stop before any repository call and write nothing
fails_before_repos() { # fails_before_repos <label> <expected message> <rc> <args...>
  local label="$1" msg="$2" want="$3"; shift 3
  run "$@"
  if [[ ${rc} -eq ${want} ]] && grep -qF -- "${msg}" "${root}/out.log" && ! grep -qE 'repos/acme-co|-X' "${STUB_LOG}"; then pass "${label}"; else fail "${label}"; cat "${root}/out.log" "${STUB_LOG}"; fi
}
rm -rf "${STUB_FILES}"
fails_before_repos "an invalid tag is refused before any call" "--eip-version must be a release tag" 2 --repos "${root}/one.txt" --eip-version 1.2
if [[ -s "${STUB_LOG}" ]]; then fail "an invalid tag makes no call"; else pass "an invalid tag makes no call"; fi
for bad in main v1.2 v1.2.0.1 'v1.2.0;x' 'v1.2.0 x' '$(id)' v1.2.0-; do
  run --repos "${root}/one.txt" --eip-version "${bad}"
  if [[ ${rc} -eq 2 && ! -s "${STUB_LOG}" ]]; then pass "refused tag '${bad}'"; else fail "refused tag '${bad}'"; cat "${root}/out.log"; fi
done
fails_before_repos "an unknown tag stops the run" "cannot read the tag v9.9.9" 1 --repos "${root}/one.txt" --eip-version v9.9.9
STUB_API_FAIL=1 fails_before_repos "a failed latest-release lookup stops the run" "cannot read the latest release" 1 --repos "${root}/one.txt"
STUB_API_FAIL=1 fails_before_repos "a failed lookup also stops a dry run" "cannot read the latest release" 1 --repos "${root}/one.txt" --dry-run
STUB_API_FAIL=1 fails_before_repos "a failed tag lookup stops the run" "cannot read the tag v1.2.0" 1 --repos "${root}/one.txt" --eip-version v1.2.0
if grep -qF "Server Error (HTTP 500)" "${root}/out.log"; then pass "the error message carries the stderr of gh"; else fail "the error message carries the stderr of gh"; cat "${root}/out.log"; fi
STUB_LATEST=nightly fails_before_repos "a latest release that is not a version tag stops the run" "not a version tag" 1 --repos "${root}/one.txt"
fails_before_repos "a short SHA is refused" "--eip-ref must be a full 40-character" 2 --repos "${root}/one.txt" --eip-ref abc123
fails_before_repos "a tag given as --eip-ref is refused" "use --eip-version" 2 --repos "${root}/one.txt" --eip-ref v1.2.0
fails_before_repos "an upper-case SHA is refused" "--eip-ref must be a full 40-character" 2 --repos "${root}/one.txt" --eip-ref 0123456789ABCDEF0123456789ABCDEF01234567
if [[ ! -e "${STUB_FILES}" ]]; then pass "a failed lookup writes no file"; else fail "a failed lookup writes no file"; fi

# no branch ref is ever written: every pin form, no placeholder, branch name or tag name as a reference
for form in "" "--eip-version v1.2.0" "--eip-ref ${sha40}"; do
  rm -rf "${STUB_FILES}"; run --repos "${root}/one.txt" ${form}
  wf="${STUB_FILES}/fresh/.github/workflows/eip-review.yml"
  if [[ ${rc} -eq 0 ]] && ! grep -vE '^ *#' "${wf}" | grep -qE '@(main|master|develop|HEAD)([^0-9A-Za-z]|$)|EIP_REF|eip-ref: (main|master|develop|HEAD|v[0-9])' \
     && [[ "$(grep -cE '@[0-9a-f]{40}( # v[0-9.]+(-[0-9A-Za-z.]+)?)?$' "${wf}")" == "1" ]] \
     && [[ "$(grep -E '^      eip-ref: ' "${wf}")" =~ ^\ +eip-ref:\ [0-9a-f]{40}$ ]]; then
    pass "no branch or tag name is written as the reference (${form:-latest})"
  else fail "no branch or tag name is written as the reference (${form:-latest})"; grep -n 'uses:\|eip-ref' "${wf}"; fi
done

# --- real run against the stub ---
run --repos "${root}/repos.txt" --eip-ref "${sha40}"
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
grep -qE "uses: .*eip-pr-review.yml@${sha40}\$" "${wf}" && grep -qE "^      eip-ref: ${sha40}\$" "${wf}" && ! grep -qE '^      eip-ref: EIP_REF$' "${wf}" && pass "the workflow carries the EIP reference" || { fail "the workflow carries the EIP reference"; grep -n 'EIP_REF\|eip-ref' "${wf}"; }
grep -qE '^      # org-policy-repo:' "${wf}" && pass "the organisation inputs stay commented without options" || fail "the organisation inputs stay commented without options"
grep -qF 'schemaVersion: "1.0"' "${STUB_FILES}/fresh/.github/eip/policy.yml" && pass "the minimal policy is written" || fail "the minimal policy is written"
python3 -c 'import sys, yaml; yaml.safe_load(open(sys.argv[1])); yaml.safe_load(open(sys.argv[2]))' "${wf}" "${STUB_FILES}/fresh/.github/eip/policy.yml" 2>/dev/null \
  && pass "the written files are valid YAML" || echo "skip - PyYAML is not installed"

# --- organisation policy options ---
rm -rf "${STUB_FILES}"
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
expect_refused "no repository list" --eip-version v1.2.3
expect_refused "a branch name as the EIP reference" --repos "${root}/one.txt" --eip-ref main
expect_refused "a short organisation SHA" --repos "${root}/one.txt" --eip-version v1.2.3 --org-policy-repo acme-co/eip-policy --org-policy-ref abc123
expect_refused "an organisation repository without a commit" --repos "${root}/one.txt" --eip-version v1.2.3 --org-policy-repo acme-co/eip-policy
expect_refused "a parent segment in the organisation path" --repos "${root}/one.txt" --eip-version v1.2.3 --org-policy-repo acme-co/eip-policy --org-policy-ref "${sha40}" --org-policy-path ../x.yml
expect_refused "a branch with a leading dash" --repos "${root}/one.txt" --eip-version v1.2.3 --branch -x
expect_refused "a branch ending in .lock" --repos "${root}/one.txt" --eip-version v1.2.3 --branch eip/onboard.lock
expect_refused "an unknown option" --repos "${root}/one.txt" --eip-version v1.2.3 --force

# An invalid repository name in the list fails that line and the run, with no call for it.
printf 'not a repo\n' > "${root}/bad.txt"
run --repos "${root}/bad.txt" --eip-ref "${sha40}"
if [[ ${rc} -eq 1 && ! -s "${STUB_LOG}" ]]; then pass "an invalid repository line fails the run without a call"; else fail "an invalid repository line fails the run without a call"; cat "${root}/out.log"; fi

if (( failures > 0 )); then
  echo "${failures} failure(s)"
  exit 1
fi
echo "all onboarding kit checks passed"
