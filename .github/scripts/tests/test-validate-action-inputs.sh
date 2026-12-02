#!/usr/bin/env bash
# Offline test for validate-action-inputs.sh: release and source mode, mutual exclusion, version and SHA
# shapes, policy path, switches, artifact prefix, pull request context and the ingest and baseline paths.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../validate-action-inputs.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
sha40="$(printf 'a%.0s' $(seq 1 40))"
mkdir -p "${root}/ws" "${root}/tmp/ingest" "${root}/tmp/ingest-link-dir"
printf '{}' > "${root}/tmp/baseline.json"
printf '{}' > "${root}/ws/in-ws.json"

run() { # run VAR=value ... -> sets rc; output in out.log and gh-output
  : > "${root}/gh-output"
  env -i PATH="${PATH}" \
    EIP_REPOSITORY_INPUT=IcodeNet/icode-engineering-intelligence-platform EIP_SIGNER_REPOSITORY_INPUT=IcodeNet/icode-engineering-intelligence-platform \
    EIP_VERSION=v1.2.0 EIP_REF= POLICY_PATH=.github/eip/policy.yml POLICY_SOURCE=base ADVISORY_ONLY=true \
    UPLOAD_ARTIFACTS=true BUILD_COMMENT=false ARTIFACT_PREFIX=eip INGEST_DIR= BASELINE_PATH= \
    PR_NUMBER=7 BASE_SHA="${sha40}" HEAD_SHA="${sha40}" GITHUB_WORKSPACE="${root}/ws" RUNNER_TEMP="${root}/tmp" \
    GITHUB_OUTPUT="${root}/gh-output" "$@" bash "${script}" > "${root}/out.log" 2>&1
  rc=$?
}
ok() { # ok <label> [VAR=value ...]
  local label="$1"; shift; run "$@"
  if [[ ${rc} -eq 0 ]]; then echo "ok   - ${label}"; else echo "FAIL - ${label}"; cat "${root}/out.log"; failures=$((failures + 1)); fi
}
bad() { # bad <label> [VAR=value ...]
  local label="$1"; shift; run "$@"
  if [[ ${rc} -ne 0 ]] && grep -q '^::error' "${root}/out.log" && [[ ! -s "${root}/gh-output" ]]; then echo "ok   - ${label}"
  else echo "FAIL - ${label} (expected an error and no output)"; cat "${root}/out.log"; failures=$((failures + 1)); fi
}

ok "release mode with a release tag"
grep -qx 'mode=release' "${root}/gh-output" || { echo "FAIL - mode=release not written"; failures=$((failures + 1)); }
ok "release mode with a pre-release tag" EIP_VERSION=v1.2.0-rc.1
ok "source mode with a full SHA" EIP_VERSION= EIP_REF="${sha40}"
grep -qx 'mode=source' "${root}/gh-output" || { echo "FAIL - mode=source not written"; failures=$((failures + 1)); }
bad "both eip-version and eip-ref" EIP_REF="${sha40}"
bad "neither eip-version nor eip-ref" EIP_VERSION=
bad "version without the v" EIP_VERSION=1.2.0
bad "version with a branch-like suffix" EIP_VERSION=v1.2.0/main
bad "version with an empty suffix" EIP_VERSION=v1.2.0-
bad "version with a four-part number" EIP_VERSION=v1.2.0.1
bad "version with a shell fragment" 'EIP_VERSION=v1.2.0; id'
bad "a branch name as eip-ref" EIP_VERSION= EIP_REF=main
bad "a short SHA as eip-ref" EIP_VERSION= EIP_REF=abc1234
bad "an upper-case SHA as eip-ref" EIP_VERSION= EIP_REF="$(printf 'A%.0s' $(seq 1 40))"
bad "no pull request number" PR_NUMBER=

ok "a mirror as eip-repository" EIP_REPOSITORY_INPUT=acme-co/eip-mirror
ok "a fork as signer" EIP_SIGNER_REPOSITORY_INPUT=acme-co/eip-fork
ok "a repository name that starts with a dot" EIP_REPOSITORY_INPUT=acme-co/.github
for value in "" "eip" "acme-co/" "/eip" "acme-co/eip/extra" "acme co/eip" "acme-co/eip;id" 'acme-co/$(id)' "acme-co/.." "acme-co/." "-acme/eip" "https://github.com/acme-co/eip" "acme-co/eip
x"; do
  bad "eip-repository '${value//$'\n'/\\n}' is refused" EIP_REPOSITORY_INPUT="${value}"
  bad "eip-signer-repository '${value//$'\n'/\\n}' is refused" EIP_SIGNER_REPOSITORY_INPUT="${value}"
done
bad "an owner longer than 39 characters" EIP_REPOSITORY_INPUT="$(printf 'a%.0s' $(seq 1 40))/eip"
bad "a name longer than 100 characters" EIP_SIGNER_REPOSITORY_INPUT="acme-co/$(printf 'b%.0s' $(seq 1 101))"
ok "an owner of 39 and a name of 100 characters" EIP_REPOSITORY_INPUT="$(printf 'a%.0s' $(seq 1 39))/$(printf 'b%.0s' $(seq 1 100))"
run EIP_REPOSITORY_INPUT='acme-co/eip;id'
if grep -q 'eip;id' "${root}/out.log"; then echo "FAIL - the refused value is echoed"; failures=$((failures + 1)); else echo "ok   - the refused value is not echoed"; fi
ok "merge_group event without a pull request number" PR_NUMBER= EVENT_NAME=merge_group
bad "merge_group event without a base SHA" PR_NUMBER= EVENT_NAME=merge_group BASE_SHA=
bad "merge_group event without a head SHA" PR_NUMBER= EVENT_NAME=merge_group HEAD_SHA=
bad "a malformed base SHA" BASE_SHA=main
bad "a malformed head SHA" HEAD_SHA=
bad "policy-source other than base or head" POLICY_SOURCE=merge
bad "an absolute policy path" POLICY_PATH=/etc/policy.yml
bad "a policy path with .." POLICY_PATH=../policy.yml
bad "a policy path with a trailing slash" POLICY_PATH=.github/eip/
bad "an empty policy path" POLICY_PATH=
ok "policy-source head" POLICY_SOURCE=head
bad "advisory-only that is not a boolean" ADVISORY_ONLY=yes
bad "allow-head-policy-gating that is not a boolean" ALLOW_HEAD_POLICY_GATING=yes
ok "allow-head-policy-gating true" ALLOW_HEAD_POLICY_GATING=true
bad "upload-artifacts that is not a boolean" UPLOAD_ARTIFACTS=1
bad "build-comment that is not a boolean" BUILD_COMMENT=True
bad "an artifact prefix with a slash" ARTIFACT_PREFIX=a/b
bad "an empty artifact prefix" ARTIFACT_PREFIX=
bad "an artifact prefix of 65 characters" ARTIFACT_PREFIX="$(printf 'a%.0s' $(seq 1 65))"
ok "an artifact prefix with dots, underscores and dashes" ARTIFACT_PREFIX=eip_1.x-y

ok "ingest-dir under the temporary directory" INGEST_DIR="${root}/tmp/ingest"
grep -qx "ingest-dir=${root}/tmp/ingest" "${root}/gh-output" || { echo "FAIL - ingest-dir not written"; failures=$((failures + 1)); }
bad "ingest-dir that is relative" INGEST_DIR=ingest
bad "ingest-dir inside the checkout" INGEST_DIR="${root}/ws"
bad "ingest-dir outside the temporary directory" INGEST_DIR="${root}"
bad "ingest-dir that does not exist" INGEST_DIR="${root}/tmp/nope"
ln -s "${root}/ws" "${root}/tmp/ingest/link"
bad "ingest-dir holding a symbolic link" INGEST_DIR="${root}/tmp/ingest"
rm "${root}/tmp/ingest/link"
ln -s "${root}/tmp/ingest" "${root}/tmp/ingest-link"
bad "ingest-dir that is a symbolic link" INGEST_DIR="${root}/tmp/ingest-link"
ok "baseline-path to a file under the temporary directory" BASELINE_PATH="${root}/tmp/baseline.json"
bad "baseline-path inside the checkout" BASELINE_PATH="${root}/ws/in-ws.json"
bad "baseline-path that does not exist" BASELINE_PATH="${root}/tmp/missing.json"
bad "baseline-path that is a directory" BASELINE_PATH="${root}/tmp/ingest"
bad "baseline-path with .. out of the temporary directory" BASELINE_PATH="${root}/tmp/../ws/in-ws.json"

if [[ ${failures} -ne 0 ]]; then echo "${failures} failure(s)"; exit 1; fi
echo "all passed"
