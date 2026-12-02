#!/usr/bin/env bash
# Helper for the org-policy-repo, org-policy-ref and org-policy-path inputs of the reusable review workflow.
#
#   prepare-org-policy.sh validate   checks the three inputs, empties the destination directory and writes
#                                    file=<path in the repository> to GITHUB_OUTPUT.
#   prepare-org-policy.sh finish     after the checkout of the organisation policy repository: confirms that the checkout is the
#                                    pinned commit, copies the policy file to <EIP_ORG_DEST_DIR>/policy.yml, removes the checkout from the
#                                    workspace and writes path=<copy> and source=<repository>@<commit>:<path> to GITHUB_OUTPUT.
#
# The values come from the caller's workflow configuration, not from the pull request. An invalid value fails the step.
# A policy that cannot be fetched or read fails a gating run (EIP_ORG_ADVISORY not true). An advisory run logs a warning and
# passes the Review Host a path that does not exist, so the host reports the refused organisation policy and continues without it.
#
# Environment:
#   EIP_ORG_REPO, EIP_ORG_REF, EIP_ORG_FILE   the inputs: owner/repository, a 40-character commit SHA, a path in that repository
#   EIP_REVIEW_REF             the eip-ref input; the organisation policy needs the Review Host path (validate)
#   EIP_ORG_DEST_DIR           directory for the copy; outside the checkout and under RUNNER_TEMP
#   EIP_ORG_CHECKOUT_DIR       where the checkout action placed the organisation policy repository (finish)
#   EIP_ORG_CHECKOUT_OUTCOME   outcome of the checkout step (finish)
#   EIP_ORG_ADVISORY           "true" for an advisory run (finish)
#   GITHUB_WORKSPACE           the pull request checkout (required)
#   RUNNER_TEMP                when set, EIP_ORG_DEST_DIR must lie under it
#   GITHUB_OUTPUT              receives the step outputs
set -euo pipefail

mode="${1:-}"
dest="${EIP_ORG_DEST_DIR:?EIP_ORG_DEST_DIR is required}"
out="${GITHUB_OUTPUT:-/dev/null}"
max_bytes=262144
default_file="eip/org-policy.yml"

fail_config() {
  echo "::error title=org-policy::$1"
  exit 1
}

check_outside_workspace() {
  if [[ -z "${dest}" || "${dest}" == "/" ]]; then
    fail_config "The organisation policy directory must not be empty or /"
  fi
  if [[ -z "${GITHUB_WORKSPACE:-}" ]]; then
    fail_config "GITHUB_WORKSPACE is required to check that the organisation policy directory is outside the checkout"
  fi
  if [[ -n "${RUNNER_TEMP:-}" && "$(realpath -m -- "${dest}")" != "$(realpath -m -- "${RUNNER_TEMP}")/"* ]]; then
    fail_config "The organisation policy directory ${dest} must be under RUNNER_TEMP"
  fi
  local ws resolved
  ws="$(realpath -m -- "${GITHUB_WORKSPACE}")"
  resolved="$(realpath -m -- "${dest}")"
  if [[ "${resolved}" == "${ws}" || "${resolved}" == "${ws}/"* || "${ws}" == "${resolved}/"* ]]; then
    fail_config "The organisation policy directory ${dest} must be outside the checkout"
  fi
}

case "${mode}" in
  validate)
    repo="${EIP_ORG_REPO-}"
    ref="${EIP_ORG_REF-}"
    file="${EIP_ORG_FILE-}"
    [[ -n "${file}" ]] || file="${default_file}"
    if [[ "${repo}${ref}${EIP_ORG_FILE-}" == *$'\n'* || "${repo}${ref}${EIP_ORG_FILE-}" == *$'\r'* ]]; then
      fail_config "org-policy-repo, org-policy-ref and org-policy-path must each be one line"
    fi
    if [[ -z "${EIP_REVIEW_REF-}" ]]; then
      fail_config "org-policy-repo needs eip-ref (the Review Host path)"
    fi
    if [[ -z "${repo}" ]]; then
      fail_config "org-policy-ref and org-policy-path need org-policy-repo"
    fi
    if [[ ! "${repo}" =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ || "${repo%%/*}" =~ ^\.+$ || "${repo##*/}" =~ ^\.+$ ]]; then
      fail_config "org-policy-repo must look like <owner>/<repository>, got '${repo}'"
    fi
    if [[ ! "${ref}" =~ ^[0-9a-f]{40}$ ]]; then
      fail_config "org-policy-ref must be a full 40-character lower-case commit SHA, so the organisation policy cannot change under the run; a branch or tag is not accepted"
    fi
    if (( ${#file} > 200 )) || [[ ! "${file}" =~ ^[A-Za-z0-9._/-]+$ || "${file}" == /* || "${file}" == */ || "${file}" == *//* ]]; then
      fail_config "org-policy-path must be a relative file path of letters, digits, '.', '_', '-' and '/', got '${file}'"
    fi
    IFS='/' read -r -a parts <<< "${file}"
    for part in "${parts[@]}"; do
      if [[ "${part}" == "." || "${part}" == ".." ]]; then
        fail_config "org-policy-path must not contain '.' or '..' segments"
      fi
    done
    check_outside_workspace
    rm -rf -- "${dest}"
    mkdir -p -- "${dest}"
    # Nothing a pull request put at the checkout path may remain: the checkout action must start from an empty path.
    if [[ -n "${EIP_ORG_CHECKOUT_DIR:-}" ]]; then
      checkout_resolved="$(realpath -m -- "${EIP_ORG_CHECKOUT_DIR}")"
      if [[ "${checkout_resolved}" != "$(realpath -m -- "${GITHUB_WORKSPACE}")/"* ]]; then
        fail_config "The organisation policy checkout directory must be inside the workspace"
      fi
      rm -rf -- "${EIP_ORG_CHECKOUT_DIR}"
    fi
    echo "file=${file}" >> "${out}"
    echo "Organisation policy: ${repo}@${ref}:${file}"
    ;;

  finish)
    repo="${EIP_ORG_REPO:?EIP_ORG_REPO is required}"
    ref="${EIP_ORG_REF:?EIP_ORG_REF is required}"
    file="${EIP_ORG_FILE:-${default_file}}"
    checkout="${EIP_ORG_CHECKOUT_DIR:?EIP_ORG_CHECKOUT_DIR is required}"
    outcome="${EIP_ORG_CHECKOUT_OUTCOME:-success}"
    check_outside_workspace
    mkdir -p -- "${dest}"
    source="${repo}@${ref}:${file}"

    # A problem fails a gating run; an advisory run passes the host a missing path, which the host reports and survives.
    problem() {
      rm -rf -- "${checkout}"
      if [[ "${EIP_ORG_ADVISORY:-}" == "true" ]]; then
        echo "::warning title=org-policy::$1; this advisory run continues without the organisation policy"
        {
          echo "path=${dest}/policy.yml"
          echo "source=${source}"
        } >> "${out}"
        exit 0
      fi
      echo "::error title=org-policy::$1; a gating run does not continue without the organisation policy"
      exit 1
    }

    [[ "${outcome}" == "success" ]] || problem "The checkout of ${repo} ended with '${outcome}'"
    [[ -d "${checkout}" ]] || problem "The checkout of ${repo} is missing"
    head="$(git -C "${checkout}" rev-parse HEAD 2>/dev/null || true)"
    [[ "${head}" == "${ref}" ]] || problem "The checkout of ${repo} is at '${head:-unknown}', not the pinned commit ${ref}"

    # No component of the path may be a symbolic link, so the file is read from inside the checkout.
    walk="${checkout}"
    IFS='/' read -r -a parts <<< "${file}"
    for part in "${parts[@]}"; do
      walk="${walk}/${part}"
      if [[ -L "${walk}" ]]; then
        problem "${file} in ${repo} is a symbolic link or under one"
      fi
    done
    [[ -f "${walk}" ]] || problem "${file} was not found in ${repo} at ${ref}, or is not a regular file"
    size="$(wc -c < "${walk}" | tr -d ' ')"
    if (( size > max_bytes )); then
      problem "${file} in ${repo} is larger than $(( max_bytes / 1024 )) KB"
    fi
    cp -- "${walk}" "${dest}/policy.yml"
    rm -rf -- "${checkout}"
    {
      echo "path=${dest}/policy.yml"
      echo "source=${source}"
    } >> "${out}"
    echo "Organisation policy ${source} copied to ${dest}/policy.yml (${size} bytes)"
    ;;

  *)
    echo "usage: prepare-org-policy.sh validate|finish" >&2
    exit 2
    ;;
esac
