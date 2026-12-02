#!/usr/bin/env bash
# Offline test for resolve-release.sh with a stub `gh`: the tag commit and the default policy at that commit
# are written; an unknown tag, a malformed commit, an unreadable, empty or oversize policy and a bad tag fail closed.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../resolve-release.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
sha40="$(printf 'b%.0s' $(seq 1 40))"

mkdir -p "${root}/bin"
cat > "${root}/bin/gh" <<'STUB'
#!/usr/bin/env bash
for arg in "$@"; do [[ "${arg}" == repos/* ]] && endpoint="${arg}"; done
echo "${endpoint} GH_HOST=${GH_HOST:-}" >> "${STUB_LOG:-/dev/null}"
case "${endpoint}" in
  */commits/refs/tags/*) [[ "${STUB_TAG_FAIL:-}" == "1" ]] && { echo "HTTP 404" >&2; exit 1; }; echo "${STUB_COMMIT}" ;;
  */contents/review-host/policy/policy.yml\?ref=*) [[ "${STUB_POLICY_FAIL:-}" == "1" ]] && { echo "HTTP 404" >&2; exit 1; }; if [[ -n "${STUB_POLICY_FILE:-}" ]]; then cat "${STUB_POLICY_FILE}"; else printf '%s' "${STUB_POLICY}"; fi ;;
  *) echo "unexpected endpoint ${endpoint}" >&2; exit 1 ;;
esac
STUB
chmod +x "${root}/bin/gh"

run() { # run VAR=value ...
  : > "${root}/gh-output"; rm -f "${root}/policy.yml"
  env -i PATH="${root}/bin:${PATH}" EIP_VERSION=v1.2.0 EIP_REPOSITORY=acme-co/eip GH_TOKEN=x EIP_POLICY_DEST="${root}/policy.yml" \
    GITHUB_OUTPUT="${root}/gh-output" STUB_COMMIT="${sha40}" STUB_POLICY='schemaVersion: "1.0"' "$@" bash "${script}" > "${root}/out.log" 2>&1
  rc=$?
}
check() { if [[ "$2" == "0" ]]; then echo "ok   - $1"; else echo "FAIL - $1"; cat "${root}/out.log" "${root}/gh-output"; failures=$((failures + 1)); fi; }
fails() { # fails <label> VAR=value ...
  local label="$1"; shift; run "$@"
  [[ ${rc} -ne 0 && ! -s "${root}/gh-output" && ! -e "${root}/policy.yml" ]] && grep -q '^::error' "${root}/out.log"
  check "${label}" $?
}

run
[[ ${rc} -eq 0 && "$(cat "${root}/policy.yml")" == 'schemaVersion: "1.0"' ]] && grep -qx "commit=${sha40}" "${root}/gh-output" && grep -qx "base-policy=${root}/policy.yml" "${root}/gh-output"
check "the tag commit and the default policy are written" $?
fails "an unknown tag fails" STUB_TAG_FAIL=1
fails "a commit that is not a SHA fails" STUB_COMMIT=main
fails "an unreadable policy fails" STUB_POLICY_FAIL=1
fails "an empty policy fails" STUB_POLICY=
head -c 300000 /dev/zero | tr '\0' 'a' > "${root}/big.yml"
fails "an oversize policy fails" STUB_POLICY_FILE="${root}/big.yml"
fails "a malformed tag fails" 'EIP_VERSION=v1.2'

fails "a repository that is not owner/name fails" 'EIP_REPOSITORY=acme-co/eip;id'
fails "a repository with .. fails" 'EIP_REPOSITORY=acme-co/..'
run EIP_REPOSITORY=acme-co/eip-mirror STUB_LOG="${root}/calls.log"
[[ ${rc} -eq 0 ]] && grep -q '^repos/acme-co/eip-mirror/commits/refs/tags/v1.2.0 GH_HOST=$' "${root}/calls.log" && grep -q '^repos/acme-co/eip-mirror/contents/review-host/policy/policy.yml?ref=' "${root}/calls.log"
check "a mirror: the tag and the policy are read from the mirror, with GH_HOST unset on github.com" $?
run EIP_REPOSITORY=acme-co/eip-mirror GITHUB_SERVER_URL=https://ghes.example.com STUB_LOG="${root}/calls2.log"
[[ ${rc} -eq 0 ]] && grep -q 'GH_HOST=ghes.example.com$' "${root}/calls2.log" && ! grep -q 'GH_HOST=$' "${root}/calls2.log"
check "a server other than github.com: gh is pointed at it" $?
fails "a malformed server URL fails" GITHUB_SERVER_URL='https://x.example.com/evil path'

if [[ ${failures} -ne 0 ]]; then echo "${failures} failure(s)"; exit 1; fi
echo "all passed"
