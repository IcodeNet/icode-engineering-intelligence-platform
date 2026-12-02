#!/usr/bin/env bash
# Resolves the repository policy for the composite action (action.yml). The same rules as the
# "Resolve repository policy" step of .github/workflows/eip-pr-review.yml; keep the two in step.
# The workflow keeps its own copy because it runs before the EIP checkout and a pinned eip-ref can
# predate this script.
#
# With policy-source base the file is read as data from the base commit (git cat-file blob), written
# outside the workspace and passed to the Review Host by absolute path. Nothing from the pull request
# is executed. With head the Review Host reads the file from the checkout.
#
# Environment:
#   POLICY_SOURCE   base or head (required)
#   POLICY_PATH     repository-relative path of the policy file (required)
#   ADVISORY_ONLY   true or false; a gating run (false) fails when the base commit has no policy file
#   ALLOW_HEAD_POLICY_GATING   true or false (default false); a gating run with POLICY_SOURCE head fails unless true
#   BASE_SHA        base commit of the pull request (required for base, and for the changed-file notice)
#   HEAD_SHA        head commit of the pull request (optional; enables the changed-file notice)
#   OUT_FILE        where the base copy is written (required for base)
#   EIP_FETCH_TOKEN, EIP_SERVER_URL   token and server URL for fetching a missing base or head commit in a shallow checkout
#   GITHUB_OUTPUT   receives path=<policy path> and source-used=base|head|head-fallback
set -euo pipefail

source_kind="${POLICY_SOURCE:?POLICY_SOURCE is required}"
policy_path="${POLICY_PATH:?POLICY_PATH is required}"
advisory="${ADVISORY_ONLY:-true}"
allow_head_gating="${ALLOW_HEAD_POLICY_GATING:-false}"
base_sha="${BASE_SHA:-}"
head_sha="${HEAD_SHA:-}"
out="${GITHUB_OUTPUT:-/dev/null}"

# A shallow checkout holds neither parent of the merge commit. Each missing commit is fetched one commit deep with the
# token scoped to that one git command (the checkout keeps no credential, so a private repository needs it). A commit that
# cannot be fetched stops the run with a message that says so.
fetch_shallow_commit() {
  local sha auth
  auth="$(printf 'x-access-token:%s' "${EIP_FETCH_TOKEN:-}" | base64 | tr -d '\n')"
  echo "::add-mask::${auth}"
  for sha in "$@"; do
    if ! git cat-file -e "${sha}^{commit}" 2>/dev/null; then
      GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0="http.${EIP_SERVER_URL:-https://github.com}/.extraheader" GIT_CONFIG_VALUE_0="AUTHORIZATION: basic ${auth}" \
        git fetch --no-tags --depth=1 origin "${sha}" >/dev/null 2>&1 || {
          echo "::error::The base or head commit ${sha} of the pull request could not be fetched into the shallow checkout. The token needs read access to this repository's contents; use a fetch-depth of 0 in the checkout step if it does not have it."
          exit 1
        }
    fi
  done
}

case "${source_kind}" in
  base|head) ;;
  *) echo "::error::policy-source must be 'base' or 'head', got '${source_kind}'"; exit 1 ;;
esac

# A gating run that reads the policy from the pull request lets the pull request judge itself.
if [[ "${source_kind}" == "head" && "${advisory}" != "true" && "${allow_head_gating}" != "true" ]]; then
  echo "::error::policy-source 'head' with advisory-only false lets a pull request loosen the policy that gates it. Use policy-source 'base', or set allow-head-policy-gating to true to accept that."
  exit 1
fi

if [[ "${policy_path}" == /* || "${policy_path}" == */ || "${policy_path}" == *..* || "${policy_path}" == *$'\n'* ]]; then
  echo "::error::policy-path must be a relative file path without '..' or a trailing '/'"
  exit 1
fi

# Notice when the pull request edits the policy file itself.
if [[ -n "${base_sha}" && -n "${head_sha}" ]]; then
  if [[ "$(git rev-parse --is-shallow-repository 2>/dev/null)" == "true" ]]; then
    fetch_shallow_commit "${base_sha}" "${head_sha}"
  else
    git fetch --no-tags origin "${base_sha}" "${head_sha}" >/dev/null 2>&1 || true
  fi
  if git diff --name-only "${base_sha}" "${head_sha}" 2>/dev/null | grep -Fxq -- "${policy_path}"; then
    if [[ "${source_kind}" == "base" ]]; then
      echo "::notice title=EIP policy changed::This pull request changes ${policy_path}. Policy changes take effect after merge; this run uses the policy from the base branch."
    else
      echo "::notice title=EIP policy changed::This pull request changes ${policy_path} and policy-source is 'head', so this run uses the edited policy."
    fi
  fi
fi

if [[ "${source_kind}" == "head" ]]; then
  echo "path=${policy_path}" >> "${out}"
  echo "source-used=head" >> "${out}"
  echo "EIP policy source: head (${policy_path} from the pull request checkout)"
  exit 0
fi

: "${base_sha:?BASE_SHA is required when policy-source is base}"
dest="${OUT_FILE:?OUT_FILE is required when policy-source is base}"
if [[ ! "${base_sha}" =~ ^[0-9a-f]{40}$ ]]; then
  echo "::error::BASE_SHA must be a full 40-character commit SHA"
  exit 1
fi

if [[ "$(git rev-parse --is-shallow-repository 2>/dev/null)" == "true" ]]; then
  fetch_shallow_commit "${base_sha}"
else
  git fetch --no-tags origin "${base_sha}" >/dev/null 2>&1 || true
fi
mode="$(git ls-tree "${base_sha}" -- "${policy_path}" 2>/dev/null | awk '{print $1}')"
if [[ -z "${mode}" ]]; then
  if [[ "${advisory}" != "true" ]]; then
    echo "::error::${policy_path} is not a regular file on the base commit; gating runs do not use the pull request's copy. Merge the policy with an advisory run first."
    exit 1
  fi
  echo "::notice title=EIP policy not on base::${policy_path} does not exist on the base commit, so this run uses the copy from the pull request. After this pull request merges, later runs read the policy from the base branch."
  echo "path=${policy_path}" >> "${out}"
  echo "source-used=head-fallback" >> "${out}"
  echo "EIP policy source: head-fallback (no ${policy_path} on base ${base_sha})"
  exit 0
fi
if [[ "${mode}" != "100644" && "${mode}" != "100755" ]]; then
  echo "::error::${policy_path} on the base commit is not a regular file (mode ${mode})"
  exit 1
fi
mkdir -p -- "$(dirname -- "${dest}")"
git cat-file blob "${base_sha}:${policy_path}" > "${dest}"
echo "path=${dest}" >> "${out}"
echo "source-used=base" >> "${out}"
echo "EIP policy source: base (${policy_path} at ${base_sha}, written to ${dest})"
