#!/usr/bin/env bash
# Resolves the baseline decisions file for the Review Host (EIP_DECISIONS_PATH). Used by the reusable workflow
# (.github/workflows/eip-pr-review.yml) and the composite action (action.yml).
#
# The file is read the way the policy is read with policy-source base: as data from the base commit of the pull
# request (git cat-file blob), written outside the workspace and passed to the Review Host by absolute path. The
# copy in the pull request is never read, so a pull request cannot dismiss its own findings. Nothing is executed.
# The Review Host validates the file against schemas/baseline-decisions.schema.json, and under a policy read from
# the pull request (policy-source head) it does not read the file at all. A missing or unusable file is a log line
# or a notice: this script fails only on an invalid decisions-path input.
#
# Environment:
#   DECISIONS_PATH  repository-relative path of the decisions file; empty reads no decisions
#   BASE_SHA        base commit of the pull request (40 lower-case hexadecimal characters)
#   OUT_FILE        where the base copy is written (outside the workspace)
#   GITHUB_OUTPUT   receives path=<absolute path of the copy> when a copy is written
set -euo pipefail

decisions_path="${DECISIONS_PATH:-}"
base_sha="${BASE_SHA:-}"
out="${GITHUB_OUTPUT:-/dev/null}"
max_bytes=1048576

if [[ -z "${decisions_path}" ]]; then
  echo "EIP baseline decisions: decisions-path is empty; no decisions are read"
  exit 0
fi
if [[ "${decisions_path}" == /* || "${decisions_path}" == */ || "${decisions_path}" == *..* || "${decisions_path}" == *$'\n'* \
      || "${decisions_path}" != *.json || ! "${decisions_path}" =~ ^[A-Za-z0-9._/-]+$ ]]; then
  echo "::error::decisions-path must be a relative path of a .json file (letters, digits, '.', '_', '-' and '/'), without '..' or a trailing '/'"
  exit 1
fi
if [[ ! "${base_sha}" =~ ^[0-9a-f]{40}$ ]]; then
  echo "::notice title=EIP baseline decisions not read::The run has no base commit, so no baseline decisions are read."
  exit 0
fi
dest="${OUT_FILE:?OUT_FILE is required}"

# The base commit is in the checkout: the workflow and the action fetch it before this step (a shallow checkout included).
if ! git cat-file -e "${base_sha}^{commit}" 2>/dev/null; then
  echo "::notice title=EIP baseline decisions not read::The base commit ${base_sha} is not in the checkout, so no baseline decisions are read."
  exit 0
fi
mode="$(git ls-tree "${base_sha}" -- "${decisions_path}" 2>/dev/null | awk '{print $1}')"
if [[ -z "${mode}" ]]; then
  echo "EIP baseline decisions: no ${decisions_path} on base ${base_sha}; no decisions are read"
  exit 0
fi
if [[ "${mode}" != "100644" && "${mode}" != "100755" ]]; then
  echo "::warning title=EIP baseline decisions not read::${decisions_path} on the base commit is not a regular file (mode ${mode}), so no baseline decisions are read."
  exit 0
fi
size="$(git cat-file -s "${base_sha}:${decisions_path}")"
if (( size > max_bytes )); then
  echo "::warning title=EIP baseline decisions not read::${decisions_path} on the base commit is larger than 1 MB, so no baseline decisions are read."
  exit 0
fi
mkdir -p -- "$(dirname -- "${dest}")"
git cat-file blob "${base_sha}:${decisions_path}" > "${dest}"
echo "path=${dest}" >> "${out}"
echo "EIP baseline decisions: ${decisions_path} at ${base_sha}, written to ${dest}"
