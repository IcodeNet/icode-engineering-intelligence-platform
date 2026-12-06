#!/usr/bin/env bash
# Offline test for cut-release-checks.sh with a stub `gh`: a release candidate and a release on a green commit of master pass; a bad
# tag or SHA, a run from another branch, a commit off master, an existing tag, a version not above the latest release tag, a release
# without a release candidate on the same commit (lightweight or annotated), a changelog without the version's section, a failed,
# pending or missing check run, and a required EIP CI check that is missing or skipped fail.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../cut-release-checks.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
sha="$(printf 'a%.0s' $(seq 1 40))"
other="$(printf 'c%.0s' $(seq 1 40))"
tagobj="$(printf 'd%.0s' $(seq 1 40))"

cat > "${root}/CHANGELOG.md" <<'MD'
# Changelog

## [Unreleased]

## [1.5.0]

### Added

- A synthetic feature.

## [1.4.0]

- Earlier.
MD
printf '# Changelog\n\n## [Unreleased]\n\n- Not released.\n' > "${root}/CHANGELOG-unreleased.md"

mkdir -p "${root}/bin"
cat > "${root}/bin/gh" <<'STUB'
#!/usr/bin/env bash
for arg in "$@"; do [[ "${arg}" == repos/* ]] && endpoint="${arg}"; done
echo "${endpoint}" >> "${STUB_LOG:-/dev/null}"
case "${endpoint}" in
  repos/acme-co/eip/compare/*) [[ "${STUB_COMPARE_FAIL:-}" == "1" ]] && { echo "HTTP 404" >&2; exit 1; }; echo "${STUB_COMPARE:-ahead}" ;;
  repos/acme-co/eip/git/matching-refs/tags/v) printf '%s\n' "${STUB_TAGS}" ;;
  repos/acme-co/eip/git/ref/tags/*) echo "${STUB_RC_OBJECT}" ;;
  repos/acme-co/eip/git/tags/*) echo "${STUB_TAG_TARGET}" ;;
  repos/acme-co/eip/contents/CHANGELOG.md\?ref=*) cat "${STUB_CHANGELOG}" ;;
  repos/acme-co/eip/commits/*/check-runs\?per_page=100) printf "${STUB_RUNS}" ;;
  *) echo "unexpected endpoint ${endpoint}" >&2; exit 1 ;;
esac
STUB
chmod +x "${root}/bin/gh"

ci='Build and test (.NET)\tcompleted\tsuccess\nReporting module tests (Python)\tcompleted\tsuccess\nScript tests (shell)\tcompleted\tsuccess\n'
green="${ci}"'Self-test\tcompleted\tskipped\nCut release tag\tin_progress\t\nCut release preflight\tcompleted\tfailure\n'
tags=$'refs/tags/v1.4.0-rc.1\nrefs/tags/v1.4.0\nrefs/tags/v1.5.0-rc.1\nrefs/tags/not-a-release'

run() { # run <tag> <sha> VAR=value ...
  local t="$1" s="$2"; shift 2
  env -i PATH="${root}/bin:${PATH}" GH_TOKEN=x GH_REPO=acme-co/eip GITHUB_REF=refs/heads/master \
    STUB_TAGS="${tags}" STUB_RC_OBJECT="commit ${sha}" STUB_TAG_TARGET="${sha}" \
    STUB_CHANGELOG="${root}/CHANGELOG.md" STUB_RUNS="${green}" "$@" bash "${script}" "${t}" "${s}" > "${root}/out.log" 2>&1
  rc=$?
}
check() { if [[ "$2" == "0" ]]; then echo "ok   - $1"; else echo "FAIL - $1"; cat "${root}/out.log"; failures=$((failures + 1)); fi; }
passes() { local label="$1"; shift; run "$@"; [[ ${rc} -eq 0 ]] && grep -q 'can be cut on' "${root}/out.log"; check "${label}" $?; }
fails() { # fails <label> <message fragment> <tag> <sha> VAR=value ...
  local label="$1" fragment="$2"; shift 2; run "$@"
  [[ ${rc} -eq 1 ]] && grep -q "^::error::.*${fragment}" "${root}/out.log" && ! grep -q 'can be cut on' "${root}/out.log"
  check "${label}" $?
}

passes "a release candidate on a green commit of master passes" v1.5.0-rc.2 "${sha}"
passes "a first release candidate of a new version passes" v1.6.0-rc.1 "${sha}"
passes "a release candidate on the branch head (identical) passes" v1.5.0-rc.2 "${sha}" STUB_COMPARE=identical
passes "a first tag in a repository without release tags passes" v0.1.0-rc.1 "${sha}" STUB_TAGS=
passes "a release with its release candidate on the same commit and a changelog section passes" v1.5.0 "${sha}"
passes "a release whose release candidate is an annotated tag passes" v1.5.0 "${sha}" STUB_RC_OBJECT="tag ${tagobj}"
run v1.5.0 "${sha}"
grep -q 'Release candidate v1.5.0-rc.1 is on' "${root}/out.log" && grep -q 'All 4 check runs' "${root}/out.log"
check "the runs of this workflow are not counted and the release candidate is named" $?
run v1.5.0-rc.2 "${sha}" STUB_LOG="${root}/calls.log"
[[ ${rc} -eq 0 ]] && ! grep -q 'CHANGELOG\|git/ref/' "${root}/calls.log"
check "a release candidate needs no release candidate and no changelog section" $?

fails "a malformed tag fails" "tag must look like" v1.5 "${sha}"
fails "a tag with a ref separator fails" "tag must look like" "v1.5.0/x" "${sha}"
fails "a short SHA fails" "sha must be" v1.5.0-rc.1 abc1234
fails "an upper-case SHA fails" "sha must be" v1.5.0-rc.1 "$(printf 'A%.0s' $(seq 1 40))"
fails "a run from another branch fails" "must run from refs/heads/master" v1.5.0-rc.1 "${sha}" GITHUB_REF=refs/heads/feature
fails "a run from a tag fails" "must run from refs/heads/master" v1.5.0-rc.1 "${sha}" GITHUB_REF=refs/tags/v1.4.0
fails "a commit ahead of master fails" "is not on master" v1.5.0-rc.1 "${sha}" STUB_COMPARE=behind
fails "a diverged commit fails" "is not on master" v1.5.0-rc.1 "${sha}" STUB_COMPARE=diverged
fails "an unknown commit fails" "cannot compare" v1.5.0-rc.1 "${sha}" STUB_COMPARE_FAIL=1
fails "an existing tag fails" "already exists" v1.5.0-rc.1 "${sha}"
passes "a ref that only starts with the tag name passes" v1.5.1-rc.1 "${sha}" STUB_TAGS=$'refs/tags/v1.5.0\nrefs/tags/v1.5.1-rc.1-old'
fails "a version below the latest release tag fails" "not greater than the latest release tag v1.5.0-rc.1" v1.4.1 "${sha}"
fails "a release candidate below the latest release candidate fails" "not greater than the latest release tag v1.5.0-rc.10" v1.5.0-rc.9 "${sha}" STUB_TAGS=$'refs/tags/v1.5.0-rc.10\nrefs/tags/v1.5.0-rc.2'
fails "a release candidate of a released version fails" "not greater than the latest release tag v1.5.0" v1.5.0-rc.3 "${sha}" STUB_TAGS=$'refs/tags/v1.5.0-rc.1\nrefs/tags/v1.5.0'
fails "an older minor after a newer one fails" "not greater than the latest release tag v1.10.0" v1.9.0-rc.1 "${sha}" STUB_TAGS=$'refs/tags/v1.9.0\nrefs/tags/v1.10.0'
passes "a higher major than every tag passes" v2.0.0-rc.1 "${sha}" STUB_TAGS=$'refs/tags/v1.10.0\nrefs/tags/v1.9.9'
passes "a release counts above its release candidates" v1.5.0 "${sha}" STUB_TAGS=$'refs/tags/v1.5.0-rc.1\nrefs/tags/v1.5.0-rc.2'
fails "a release without a release candidate fails" "no release candidate tag" v1.5.0 "${sha}" STUB_TAGS=refs/tags/v1.4.0
fails "a release whose release candidate is on another commit fails" "no release candidate tag" v1.5.0 "${sha}" STUB_RC_OBJECT="commit ${other}"
fails "a release whose annotated release candidate is on another commit fails" "no release candidate tag" v1.5.0 "${sha}" STUB_RC_OBJECT="tag ${tagobj}" STUB_TAG_TARGET="${other}"
fails "a release candidate ref that is not rc.N is not accepted" "no release candidate tag" v1.5.0 "${sha}" STUB_TAGS=refs/tags/v1.5.0-rc.x
fails "a release without its changelog section fails" "has no '## \[1.5.0\]' section" v1.5.0 "${sha}" STUB_CHANGELOG="${root}/CHANGELOG-unreleased.md"
printf '# Changelog\n\n## [1.5.0]\n\n## [1.4.0]\n\n- Earlier.\n' > "${root}/CHANGELOG-empty.md"
fails "a release with an empty changelog section fails" "is empty" v1.5.0 "${sha}" STUB_CHANGELOG="${root}/CHANGELOG-empty.md"
{ cat "${root}/CHANGELOG.md"; for _ in $(seq 1 3000); do printf -- '- An earlier change with a long line of padding text.\n'; done; } > "${root}/CHANGELOG-large.md"
passes "a release whose changelog is larger than the pipe buffer passes" v1.5.0 "${sha}" STUB_CHANGELOG="${root}/CHANGELOG-large.md"
fails "a failed check run fails" "EIP CI / dotnet (failure)" v1.5.0-rc.2 "${sha}" STUB_RUNS="${ci}"'EIP CI / dotnet\tcompleted\tfailure\n'
fails "a pending check run fails" "EIP CI / scripts (in_progress)" v1.5.0-rc.2 "${sha}" STUB_RUNS="${ci}"'EIP CI / scripts\tin_progress\t\n'
fails "a cancelled check run fails" "(cancelled)" v1.5.0-rc.2 "${sha}" STUB_RUNS="${ci}"'EIP CI / dotnet\tcompleted\tcancelled\n'
fails "a commit without check runs fails" "has no check runs" v1.5.0-rc.2 "${sha}" STUB_RUNS='Cut release tag\tin_progress\t\n'
fails "only CodeQL runs on the commit fails" "required checks did not succeed.*Build and test (.NET), Reporting module tests (Python), Script tests (shell)" v1.5.0-rc.2 "${sha}" STUB_RUNS='CodeQL\tcompleted\tsuccess\n'
fails "a required check that is skipped fails" "required checks did not succeed.*Script tests (shell)" v1.5.0-rc.2 "${sha}" STUB_RUNS='Build and test (.NET)\tcompleted\tsuccess\nReporting module tests (Python)\tcompleted\tsuccess\nScript tests (shell)\tcompleted\tskipped\n'
fails "a failed release run of the release candidate blocks the release" "Attach assets and publish the release (failure)" v1.5.0 "${sha}" STUB_RUNS="${ci}"'Attach assets and publish the release\tcompleted\tfailure\n'
fails "an unfinished release run of the release candidate blocks the release" "(in_progress)" v1.5.0 "${sha}" STUB_RUNS="${ci}"'Attest the archive and the SBOM (linux-x64)\tin_progress\t\n'
passes "an empty EIP_REQUIRED_CHECKS keeps the default" v1.5.0-rc.2 "${sha}" EIP_REQUIRED_CHECKS=
fails "the default still applies when EIP_REQUIRED_CHECKS is empty" "required checks did not succeed" v1.5.0-rc.2 "${sha}" EIP_REQUIRED_CHECKS= STUB_RUNS='CodeQL\tcompleted\tsuccess\n'

env -i PATH="${root}/bin:${PATH}" GH_REPO=acme-co/eip bash "${script}" > /dev/null 2>&1; [[ $? -eq 2 ]]
check "missing arguments are a usage error" $?
env -i PATH="${root}/bin:${PATH}" GH_REPO='acme-co/eip;id' bash "${script}" v1.5.0 "${sha}" > /dev/null 2>&1; [[ $? -eq 2 ]]
check "a repository that is not owner/name is a usage error" $?

if [[ ${failures} -ne 0 ]]; then echo "${failures} failure(s)"; exit 1; fi
echo "all passed"
