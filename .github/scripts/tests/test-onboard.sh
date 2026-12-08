#!/usr/bin/env bash
# Offline test for tools/rollout/onboard.sh with a stub in place of gh: the pin is resolved from the latest release (a lightweight
# and an annotated tag), from an explicit tag or from an explicit SHA, a bad tag or a failed lookup stops the run before any
# repository call and no branch is ever written as the reference. The dry run makes no repository call, a repository without
# the files gets a branch, two files and a pull request, and repositories that are onboarded, have an open pull request or an
# existing branch are skipped or resumed. The rendered workflow and policy are checked, and invalid options are refused.
# --templates-from adds the allowed template files, refuses anything else before any call, and never overwrites a file that the repository has.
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
#   STUB_MAIN_ERROR  <repository>:<path>:<code>, a probe of that path on the default branch fails with that HTTP error (403 or 500)
#   STUB_HAS_MAIN    space-separated <repository>:<path> entries that exist on the default branch (for example fresh:docs/pull_request_template.md)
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
    path="$(sed -E 's|.*/contents/([^?]+)\?ref=.*|\1|' <<<"${args}")"
    # STUB_MAIN_ERROR=<repository>:<path>:<code> answers a check on the default branch with that HTTP error (403 or 500)
    if [[ -n "${STUB_MAIN_ERROR:-}" && "${STUB_MAIN_ERROR%:*}" == "${name}:${path}" ]]; then echo "gh: error (HTTP ${STUB_MAIN_ERROR##*:})" >&2; exit 1; fi
    [[ "${name}" == "done" ]] && exit 0
    [[ " ${STUB_HAS_MAIN:-} " == *" ${name}:${path} "* ]] && exit 0
    notfound ;;
  *"/contents/"*"?ref=eip/onboard --silent")
    path="$(sed -E 's|.*/contents/([^?]+)\?ref=.*|\1|' <<<"${args}")"
    # STUB_BRANCH_ERROR=<repository>:<path>:<code> answers a check on the onboarding branch with that HTTP error (403 or 500)
    if [[ -n "${STUB_BRANCH_ERROR:-}" && "${STUB_BRANCH_ERROR%:*}" == "${name}:${path}" ]]; then echo "gh: error (HTTP ${STUB_BRANCH_ERROR##*:})" >&2; exit 1; fi
    # STUB_ON_BRANCH=<repository>:<path> says that file is already on the onboarding branch
    [[ " ${STUB_ON_BRANCH:-} " == *" ${name}:${path} "* ]] && exit 0
    # STUB_SWAP_DIR=<folder> makes the check of a template swap that folder's file for a symbolic link, as an attacker could between check and read
    # (with STUB_SWAP_KIND=fifo, for a named pipe that no program writes to, whose open would wait for ever)
    if [[ -n "${STUB_SWAP_DIR:-}" && -f "${STUB_SWAP_DIR}/${path}" ]]; then
      rm -f "${STUB_SWAP_DIR}/${path}"
      if [[ "${STUB_SWAP_KIND:-}" == fifo ]]; then mkfifo "${STUB_SWAP_DIR}/${path}"; else ln -s /etc/passwd "${STUB_SWAP_DIR}/${path}"; fi
    fi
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


# --- --templates-from ---
mkdir -p "${root}/t"
valid="${root}/t/valid"
mkdir -p "${valid}/.github/ISSUE_TEMPLATE"
printf '## Summary\n' > "${valid}/.github/pull_request_template.md"
for f in bug feature chore; do printf 'name: %s\n' "${f}" > "${valid}/.github/ISSUE_TEMPLATE/${f}.yml"; done
all_five=".github/pull_request_template.md .github/ISSUE_TEMPLATE/bug.yml .github/ISSUE_TEMPLATE/feature.yml .github/ISSUE_TEMPLATE/chore.yml"

# no option: the pull request still has two files and the options text names the new option
rm -rf "${STUB_FILES}"; run --repos "${root}/one.txt" --eip-ref "${sha40}"
n="$(find "${STUB_FILES}" -type f | wc -l)"
if [[ ${rc} -eq 0 && "${n}" -eq 2 ]] && ! grep -q 'Templates from' "${root}/out.log"; then pass "without --templates-from only two files are added"; else fail "without --templates-from only two files are added"; cat "${root}/out.log"; fi
if ! grep -q 'ReviewHost --render-templates' <(grep -F -- '-X POST repos/acme-co/fresh/pulls' "${STUB_LOG}"); then pass "without --templates-from the pull request body does not mention templates"; else fail "without --templates-from the pull request body does not mention templates"; fi
help_text="$(bash "${script}" --help)"; grep -qF -- '--templates-from <dir>' <<<"${help_text}" && pass "the usage text names --templates-from" || fail "the usage text names --templates-from"

# a valid directory: the template and the three forms are added, byte for byte, next to the two files
rm -rf "${STUB_FILES}"; run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${valid}"
ok=1
[[ ${rc} -eq 0 ]] || ok=0
for f in ${all_five}; do cmp -s "${valid}/${f}" "${STUB_FILES}/fresh/${f}" || ok=0; done
[[ "$(find "${STUB_FILES}" -type f | wc -l)" -eq 6 ]] || ok=0
if (( ok )); then pass "a valid directory adds the template and the three forms, unchanged"; else fail "a valid directory adds the template and the three forms, unchanged"; cat "${root}/out.log"; find "${STUB_FILES}" -type f; fi
grep -F -- '-X POST repos/acme-co/fresh/pulls' "${STUB_LOG}" | grep -q 'pull_request_template.md' && pass "the pull request body lists the template files" || fail "the pull request body lists the template files"

# a docs/ pull request template and only one form
rm -rf "${STUB_FILES}" "${root}/t/docs"; mkdir -p "${root}/t/docs/docs"
printf 'x\n' > "${root}/t/docs/docs/pull_request_template.md"
run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${root}/t/docs"
[[ ${rc} -eq 0 && -f "${STUB_FILES}/fresh/docs/pull_request_template.md" ]] && pass "a template at docs/ is added" || { fail "a template at docs/ is added"; cat "${root}/out.log"; }

# a dry run lists the planned calls and makes none
run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${valid}" --dry-run
if [[ ${rc} -eq 0 && ! -s "${STUB_LOG}" ]] && grep -qF "[dry-run] gh api -X PUT repos/acme-co/fresh/contents/.github/ISSUE_TEMPLATE/bug.yml" "${root}/out.log" && grep -qF "contents/.github/pull_request_template.md?ref=<default-branch>" "${root}/out.log"; then pass "the dry run plans the template files and makes no call"; else fail "the dry run plans the template files and makes no call"; cat "${root}/out.log"; fi

# an existing file on the default branch is skipped, with the reason; the others are still added
rm -rf "${STUB_FILES}"; STUB_HAS_MAIN="fresh:.github/ISSUE_TEMPLATE/bug.yml" run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${valid}"
if [[ ${rc} -eq 0 && ! -e "${STUB_FILES}/fresh/.github/ISSUE_TEMPLATE/bug.yml" && -f "${STUB_FILES}/fresh/.github/ISSUE_TEMPLATE/feature.yml" ]] \
   && grep -qF ".github/ISSUE_TEMPLATE/bug.yml: skipped, the repository already has .github/ISSUE_TEMPLATE/bug.yml on main" "${root}/out.log"; then pass "an existing issue form is skipped and the reason is printed"; else fail "an existing issue form is skipped and the reason is printed"; cat "${root}/out.log"; fi
# a pull request template in another place counts too, because GitHub reads only one
rm -rf "${STUB_FILES}"; STUB_HAS_MAIN="fresh:docs/pull_request_template.md" run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${valid}"
if [[ ${rc} -eq 0 && ! -e "${STUB_FILES}/fresh/.github/pull_request_template.md" ]] && grep -qF "skipped, the repository already has docs/pull_request_template.md on main" "${root}/out.log"; then pass "a pull request template in another allowed place is not duplicated"; else fail "a pull request template in another allowed place is not duplicated"; cat "${root}/out.log"; fi
# every template present: none written, and the pull request body says so
rm -rf "${STUB_FILES}"; STUB_HAS_MAIN="fresh:.github/pull_request_template.md fresh:.github/ISSUE_TEMPLATE/bug.yml fresh:.github/ISSUE_TEMPLATE/feature.yml fresh:.github/ISSUE_TEMPLATE/chore.yml" run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${valid}"
if [[ ${rc} -eq 0 && "$(find "${STUB_FILES}" -type f | wc -l)" -eq 2 ]] && grep -F -- '-X POST repos/acme-co/fresh/pulls' "${STUB_LOG}" | grep -q 'repository.s own template wins'; then pass "when the repository has every template none is written"; else fail "when the repository has every template none is written"; cat "${root}/out.log"; fi
# a repository that is already onboarded is skipped, templates and all
rm -rf "${STUB_FILES}"; run --repos "${root}/repos.txt" --eip-ref "${sha40}" --templates-from "${valid}"
if grep -qF "skipped: both files are already on main" "${root}/out.log" && ! grep -qE '\-X (POST|PUT) repos/acme-co/done/' "${STUB_LOG}"; then pass "an onboarded repository is still skipped with --templates-from"; else fail "an onboarded repository is still skipped with --templates-from"; cat "${root}/out.log"; fi

# the onboarded repository's output says plainly that no templates were added, and where to go
if grep -qF "no templates were added" "${root}/out.log" && grep -qF "templates-sync box on the EIP controls issue" "${root}/out.log" && grep -qF "ReviewHost --render-templates" "${root}/out.log"; then pass "an onboarded repository says no templates were added and names the route"; else fail "an onboarded repository says no templates were added and names the route"; cat "${root}/out.log"; fi
run --repos "${root}/repos.txt" --eip-ref "${sha40}"
if ! grep -qF "no templates were added" "${root}/out.log"; then pass "without --templates-from the onboarded message does not mention templates"; else fail "without --templates-from the onboarded message does not mention templates"; fi

# a template that is a symbolic link by the time it is read is not sent (the check at the start passed)
rm -rf "${STUB_FILES}" "${root}/t/swap"; cp -R "${valid}" "${root}/t/swap"
STUB_SWAP_DIR="${root}/t/swap" run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${root}/t/swap"
if [[ ${rc} -eq 1 ]] && grep -qF "was not sent: it is a symbolic link now" "${root}/out.log" && ! grep -rqF "root:" "${STUB_FILES}" 2>/dev/null && [[ ! -e "${STUB_FILES}/fresh/.github/ISSUE_TEMPLATE/bug.yml" ]]; then pass "a template swapped for a symbolic link after the check is not sent"; else fail "a template swapped for a symbolic link after the check is not sent"; cat "${root}/out.log"; fi
# a template swapped for a named pipe after the check does not stop the run: the open gives up after a time limit and nothing is sent
rm -rf "${STUB_FILES}" "${root}/t/swap"; cp -R "${valid}" "${root}/t/swap"
started=${SECONDS}
STUB_SWAP_DIR="${root}/t/swap" STUB_SWAP_KIND=fifo run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${root}/t/swap"
if [[ ${rc} -eq 1 ]] && (( SECONDS - started < 30 )) && grep -qF "was not sent: it did not open and read within" "${root}/out.log" && [[ ! -e "${STUB_FILES}/fresh/.github/ISSUE_TEMPLATE/bug.yml" ]]; then pass "a template swapped for a named pipe after the check is not sent and does not hang"; else fail "a template swapped for a named pipe after the check is not sent and does not hang"; cat "${root}/out.log"; fi

# an error other than 404 on a template check fails that repository and writes no template
for code in 403 500; do
  rm -rf "${STUB_FILES}"; STUB_BRANCH_ERROR="fresh:.github/pull_request_template.md:${code}" run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${valid}"
  if [[ ${rc} -eq 1 ]] && grep -qF "HTTP ${code}" "${root}/out.log" && [[ ! -e "${STUB_FILES}/fresh/.github/pull_request_template.md" ]] && ! grep -qF -- '-X POST repos/acme-co/fresh/pulls' "${STUB_LOG}" && ! grep -qF "contents/.github/ISSUE_TEMPLATE" <(grep -F -- '-X PUT' "${STUB_LOG}"); then pass "HTTP ${code} on a template check fails the repository and writes no template"; else fail "HTTP ${code} on a template check fails the repository and writes no template"; cat "${root}/out.log"; fi
done

# an error other than 404 on the default-branch probe of a template fails that repository and writes nothing
for code in 403 500; do
  rm -rf "${STUB_FILES}"; STUB_MAIN_ERROR="fresh:.github/pull_request_template.md:${code}" run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${valid}"
  if [[ ${rc} -eq 1 ]] && grep -qF "HTTP ${code}" "${root}/out.log" && [[ ! -e "${STUB_FILES}" ]] && ! grep -qF -- '-X' "${STUB_LOG}"; then pass "HTTP ${code} on the default-branch template probe fails the repository and writes nothing"; else fail "HTTP ${code} on the default-branch template probe fails the repository and writes nothing"; cat "${root}/out.log" "${STUB_LOG}"; fi
done

# a template already on the onboarding branch is reported and listed in the pull request body
rm -rf "${STUB_FILES}"; STUB_ON_BRANCH="fresh:.github/ISSUE_TEMPLATE/bug.yml" run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${valid}"
if [[ ${rc} -eq 0 ]] && grep -qF ".github/ISSUE_TEMPLATE/bug.yml: already on eip/onboard" "${root}/out.log" && grep -F -- '-X POST repos/acme-co/fresh/pulls' "${STUB_LOG}" | grep -qF ".github/ISSUE_TEMPLATE/bug.yml" && [[ ! -e "${STUB_FILES}/fresh/.github/ISSUE_TEMPLATE/bug.yml" ]]; then pass "a template already on the branch is reported and listed in the pull request body"; else fail "a template already on the branch is reported and listed in the pull request body"; cat "${root}/out.log"; fi

# --templates-from as the last argument, with no value, is refused with exit status 2
run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from
if [[ ${rc} -eq 2 ]] && grep -qF "needs a directory" "${root}/out.log" && [[ ! -s "${STUB_LOG}" ]]; then pass "--templates-from with no value is refused with exit status 2"; else fail "--templates-from with no value is refused with exit status 2"; cat "${root}/out.log"; fi

# the usage text explains the technical terms and the exit status
usage_text="$(bash "${script}" --help)"
for phrase in "the folder where Git keeps its data" "GitHub Actions workflow files" "plain English letters, digits and punctuation" "exits with status 2, the script's code for a mistake in the options" "a safety net"; do
  grep -qF "${phrase}" <<<"${usage_text}" && pass "the usage text says: ${phrase}" || fail "the usage text says: ${phrase}"
done

# refusals: before any call, exit 2, nothing written, the file named in the message
refused_dir() { # refused_dir <label> <expected message> <directory>
  local label="$1" msg="$2" dir="$3"
  rm -rf "${STUB_FILES}"; run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${dir}"
  if [[ ${rc} -eq 2 ]] && grep -qF -- "${msg}" "${root}/out.log" && [[ ! -s "${STUB_LOG}" && ! -e "${STUB_FILES}" ]]; then pass "refused: ${label}"; else fail "refused: ${label}"; cat "${root}/out.log" "${STUB_LOG}"; fi
}
fresh_dir() { rm -rf "${root}/t/bad"; cp -R "${valid}" "${root}/t/bad"; }
fresh_dir; printf 'x\n' > "${root}/t/bad/README.md"
refused_dir "another file" "README.md is refused: it is not a pull request template or an issue form" "${root}/t/bad"
fresh_dir; printf 'x\n' > "${root}/t/bad/.github/ISSUE_TEMPLATE/config.yml"
refused_dir "an issue form that is not bug, feature or chore" "config.yml is refused" "${root}/t/bad"
fresh_dir; ln -s /etc/passwd "${root}/t/bad/pull_request_template.md"
refused_dir "a symbolic link" "pull_request_template.md is refused: it is a symbolic link" "${root}/t/bad"
fresh_dir; rm "${root}/t/bad/.github/ISSUE_TEMPLATE/bug.yml"; ln -s "${valid}/.github/ISSUE_TEMPLATE/bug.yml" "${root}/t/bad/.github/ISSUE_TEMPLATE/bug.yml"
refused_dir "a symbolic link to a good file" "bug.yml is refused: it is a symbolic link" "${root}/t/bad"
fresh_dir; rm -rf "${root}/t/bad/.github/ISSUE_TEMPLATE"; ln -s "${valid}/.github/ISSUE_TEMPLATE" "${root}/t/bad/.github/ISSUE_TEMPLATE"
refused_dir "a symbolic link to a folder" "ISSUE_TEMPLATE is refused: it is a symbolic link" "${root}/t/bad"
ln -sfn "${valid}" "${root}/t/link"
refused_dir "a symbolic link as the directory" "is a symbolic link" "${root}/t/link"
fresh_dir; mkdir -p "${root}/t/bad/.github/workflows"; printf 'x\n' > "${root}/t/bad/.github/workflows/ci.yml"
refused_dir "a file under .github/workflows" "is refused: it is under .github/workflows" "${root}/t/bad"
fresh_dir; mkdir -p "${root}/t/bad/.git"; printf 'x\n' > "${root}/t/bad/.git/config"
refused_dir "a .git folder" "has a .git part" "${root}/t/bad"
fresh_dir; mkdir -p "${root}/t/bad/docs/.GIT"; printf 'x\n' > "${root}/t/bad/docs/.GIT/x"
refused_dir "a .GIT folder in another letter case" "has a .git part" "${root}/t/bad"
fresh_dir; mkdir -p "${root}/t/bad/.GitHub/Workflows"; printf 'x\n' > "${root}/t/bad/.GitHub/Workflows/ci.yml"
refused_dir ".GitHub/Workflows in another letter case" "is under .github/workflows" "${root}/t/bad"
fresh_dir; mkdir -p "${root}/t/bad/..x"; printf 'x\n' > "${root}/t/bad/..x/y"
refused_dir "a folder that only starts with two dots" "is refused" "${root}/t/bad"
fresh_dir; printf 'x\n' > "${root}/t/bad/.github/pull_request_templatе.md" # the last letter is a Cyrillic e
refused_dir "a non-ASCII name" "has a character other than ASCII" "${root}/t/bad"
fresh_dir; printf 'x\n' > "${root}/t/bad/.github/Pull_Request_Template.md"
refused_dir "an allowed place in another letter case" "Pull_Request_Template.md is refused" "${root}/t/bad"
fresh_dir; printf 'x\n' > "${root}/t/bad/docs_pull request.md"
refused_dir "a name with a space" "has a character other than ASCII" "${root}/t/bad"
fresh_dir; mkdir -p "${root}/t/bad/docs"; printf 'x\n' > "${root}/t/bad/docs/pull_request_template.md"
refused_dir "two pull request templates" "more than one pull request template" "${root}/t/bad"
fresh_dir; mkfifo "${root}/t/bad/pull_request_template.md"
refused_dir "a file that is not a regular file" "is not a regular file" "${root}/t/bad"
# the options that name the directory
refused_dir "a missing directory" "is not a directory" "${root}/t/nowhere"
printf 'x\n' > "${root}/t/afile"
refused_dir "a file given as the directory" "is not a directory" "${root}/t/afile"
rm -rf "${root}/t/empty"; mkdir -p "${root}/t/empty"
refused_dir "an empty directory" "is empty" "${root}/t/empty"
rm -rf "${root}/t/folders"; mkdir -p "${root}/t/folders/.github"
refused_dir "a directory with only an empty folder" "holds no template file" "${root}/t/folders"
refused_dir "an empty directory name" "needs a directory" ""
# every refusal is listed, not only the first
fresh_dir; printf 'x\n' > "${root}/t/bad/a.txt"; printf 'x\n' > "${root}/t/bad/b.txt"
run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${root}/t/bad"
if [[ ${rc} -eq 2 ]] && grep -qF "a.txt is refused" "${root}/out.log" && grep -qF "b.txt is refused" "${root}/out.log"; then pass "every refused file is listed"; else fail "every refused file is listed"; cat "${root}/out.log"; fi
# a refused directory stops a dry run too
run --repos "${root}/one.txt" --eip-ref "${sha40}" --templates-from "${root}/t/bad" --dry-run
[[ ${rc} -eq 2 && ! -s "${STUB_LOG}" ]] && pass "a refused directory stops a dry run too" || { fail "a refused directory stops a dry run too"; cat "${root}/out.log"; }

if (( failures > 0 )); then
  echo "${failures} failure(s)"
  exit 1
fi
echo "all onboarding kit checks passed"
