#!/usr/bin/env bash
# Validates the inputs of the composite action (action.yml) before anything is downloaded or run, and
# writes the selected mode and the resolved optional paths to GITHUB_OUTPUT. Every value arrives through
# the environment; nothing is interpolated into a script. An invalid value fails the step.
#
# Environment (the action inputs, then the pull request context):
#   EIP_VERSION       release tag such as v1.2.0 or v1.2.0-rc.1 (release mode); exactly one of EIP_VERSION and EIP_REF is set
#   EIP_REF           full 40-character lower-case commit SHA to build from source (source mode)
#   EIP_REPOSITORY_INPUT, EIP_SIGNER_REPOSITORY_INPUT   <owner>/<name> of the repository that supplies EIP and of the signer of its release
#   POLICY_PATH       repository-relative path, no '..', no leading or trailing '/'
#   POLICY_SOURCE     base or head
#   ADVISORY_ONLY, UPLOAD_ARTIFACTS, BUILD_COMMENT   true or false
#   ARTIFACT_PREFIX   letters, digits, '.', '_' and '-', 1 to 64 characters
#   INGEST_DIR        optional absolute directory of scanner SARIF files; outside the checkout, under RUNNER_TEMP
#   BASELINE_PATH     optional absolute path of a baseline.json; outside the checkout, under RUNNER_TEMP
#   PR_NUMBER, BASE_SHA, HEAD_SHA   the pull request, or the merge group's base and head commits on a merge_group event
#   EVENT_NAME        the event name; with merge_group the pull request number is not required
#   GITHUB_WORKSPACE  the checkout (required)
#   RUNNER_TEMP       when set, INGEST_DIR and BASELINE_PATH must lie under it
#   GITHUB_OUTPUT     receives mode, ingest-dir and baseline-path
set -euo pipefail

out="${GITHUB_OUTPUT:-/dev/null}"
fail() { echo "::error title=EIP action input::$*"; exit 1; }

version="${EIP_VERSION-}"
ref="${EIP_REF-}"
policy_path="${POLICY_PATH-}"
policy_source="${POLICY_SOURCE-}"
prefix="${ARTIFACT_PREFIX-}"

# The repository that supplies EIP and the repository that must have signed its release.
repo_pattern='^[A-Za-z0-9][A-Za-z0-9_-]{0,38}/[A-Za-z0-9._-]{1,100}$'
for pair in "eip-repository:${EIP_REPOSITORY_INPUT-}" "eip-signer-repository:${EIP_SIGNER_REPOSITORY_INPUT-}"; do
  value="${pair#*:}"
  [[ "${value}" =~ ${repo_pattern} && "${value}" != */. && "${value}" != */.. ]] || fail "${pair%%:*} must look like owner/name (letters, digits, '.', '_' and '-')"
done

# Release or source mode.
if [[ -n "${version}" && -n "${ref}" ]]; then
  fail "set either eip-version (prebuilt release binary) or eip-ref (build from source), not both"
elif [[ -n "${version}" ]]; then
  [[ "${version}" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] || fail "eip-version must look like v1.2.3 or v1.2.3-rc.1"
  mode="release"
elif [[ -n "${ref}" ]]; then
  [[ "${ref}" =~ ^[0-9a-f]{40}$ ]] || fail "eip-ref must be a full 40-character lower-case commit SHA"
  mode="source"
else
  fail "set eip-version to a release tag such as v1.2.3"
fi

# Pull request context.
# A merge_group event has no pull request: the range is the merge group's base and head commits.
if [[ "${EVENT_NAME-}" != "merge_group" ]]; then
  [[ "${PR_NUMBER-}" =~ ^[0-9]+$ ]] || fail "the action runs on pull_request and merge_group events only; no pull request number in this event"
fi
[[ "${BASE_SHA-}" =~ ^[0-9a-f]{40}$ ]] || fail "the base SHA of the pull request or merge group is missing or malformed"
[[ "${HEAD_SHA-}" =~ ^[0-9a-f]{40}$ ]] || fail "the head SHA of the pull request or merge group is missing or malformed"

# Policy.
case "${policy_source}" in
  base|head) ;;
  *) fail "policy-source must be 'base' or 'head'" ;;
esac
if [[ -z "${policy_path}" || "${policy_path}" == /* || "${policy_path}" == */ || "${policy_path}" == *..* || "${policy_path}" == *$'\n'* || "${policy_path}" == *$'\r'* ]]; then
  fail "policy-path must be a relative file path without '..' or a trailing '/'"
fi

# Switches and names.
for pair in "advisory-only:${ADVISORY_ONLY-}" "allow-head-policy-gating:${ALLOW_HEAD_POLICY_GATING-false}" "upload-artifacts:${UPLOAD_ARTIFACTS-}" "build-comment:${BUILD_COMMENT-}"; do
  [[ "${pair#*:}" == "true" || "${pair#*:}" == "false" ]] || fail "${pair%%:*} must be 'true' or 'false'"
done
[[ "${prefix}" =~ ^[A-Za-z0-9._-]{1,64}$ ]] || fail "artifact-prefix must be 1 to 64 characters: letters, digits, '.', '_' and '-'"

# The Review Host refuses ingest and baseline paths inside the checkout, so they must be outside it.
workspace="${GITHUB_WORKSPACE:?GITHUB_WORKSPACE is required}"
ws="$(realpath -m -- "${workspace}")"
resolve_outside() { # resolve_outside <input name> <value> -> sets RESOLVED (not a subshell, so a failure ends the script)
  local name="$1" value="$2" resolved
  [[ "${value}" == /* ]] || fail "${name} must be an absolute path"
  [[ "${value}" != *$'\n'* && "${value}" != *$'\r'* ]] || fail "${name} must be one line"
  resolved="$(realpath -m -- "${value}")"
  if [[ -n "${RUNNER_TEMP:-}" && "${resolved}" != "$(realpath -m -- "${RUNNER_TEMP}")/"* ]]; then
    fail "${name} must be under the runner temporary directory"
  fi
  if [[ "${resolved}" == "${ws}" || "${resolved}" == "${ws}/"* || "${ws}" == "${resolved}/"* ]]; then
    fail "${name} must be outside the checkout"
  fi
  RESOLVED="${resolved}"
}

ingest_dir=""
if [[ -n "${INGEST_DIR-}" ]]; then
  resolve_outside ingest-dir "${INGEST_DIR}"; ingest_dir="${RESOLVED}"
  [[ -d "${ingest_dir}" && ! -L "${INGEST_DIR}" ]] || fail "ingest-dir must be an existing directory and not a symbolic link"
  if [[ -n "$(find "${ingest_dir}" -type l -print -quit)" ]]; then
    fail "ingest-dir must not contain symbolic links"
  fi
fi

baseline_path=""
if [[ -n "${BASELINE_PATH-}" ]]; then
  resolve_outside baseline-path "${BASELINE_PATH}"; baseline_path="${RESOLVED}"
  [[ -f "${baseline_path}" && ! -L "${BASELINE_PATH}" ]] || fail "baseline-path must be an existing regular file and not a symbolic link"
fi

{
  echo "mode=${mode}"
  echo "ingest-dir=${ingest_dir}"
  echo "baseline-path=${baseline_path}"
} >> "${out}"
echo "EIP action inputs valid: mode=${mode}"
