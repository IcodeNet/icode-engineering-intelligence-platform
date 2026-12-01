#!/usr/bin/env bash
# Finds the newest unexpired baseline artefact that a run on the default branch uploaded, downloads it
# through the GitHub REST API and extracts baseline.json to EIP_DEST_DIR (outside the checkout).
# Every failure is a notice and the script exits 0 with no output, so the review runs without a baseline.
#
# Environment:
#   GH_TOKEN             token that can read Actions artefacts of the repository (gh reads it)
#   GITHUB_REPOSITORY    <owner>/<repo>
#   EIP_DEFAULT_BRANCH   branch whose runs may supply the baseline
#   EIP_BASELINE_NAME    artefact name, for example eip-baseline
#   EIP_DEST_DIR         empty or new directory for baseline.json
#   GITHUB_OUTPUT        receives path=<file> on success
set -uo pipefail

repo="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required}"
branch="${EIP_DEFAULT_BRANCH:?EIP_DEFAULT_BRANCH is required}"
name="${EIP_BASELINE_NAME:?EIP_BASELINE_NAME is required}"
dest="${EIP_DEST_DIR:?EIP_DEST_DIR is required}"
max_bytes=5242880

skip() {
  echo "::notice title=EIP baseline not used::$1 Continuing without a baseline, so every finding is new."
  exit 0
}

work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT

# Newest first. The first page holds up to 100 artefacts with this name, which is more than the retention window keeps.
if ! gh api -H "Accept: application/vnd.github+json" \
    "repos/${repo}/actions/artifacts?name=${name}&per_page=100" > "${work}/list.json" 2> "${work}/list.err"; then
  skip "The artefact list for '${name}' could not be read ($(head -c 200 "${work}/list.err" | tr '\n' ' ')); the token needs read access to Actions artefacts (the baseline-token secret)."
fi

# Same repository (not a fork's branch of the same name), default branch, not expired.
id="$(jq -r --arg b "${branch}" '
  [ .artifacts[]?
    | select(.expired == false)
    | select(.workflow_run.head_branch == $b)
    | select(.workflow_run.repository_id != null and .workflow_run.repository_id == .workflow_run.head_repository_id) ]
  | sort_by(.created_at) | last | .id // empty' "${work}/list.json" 2> /dev/null)" || skip "The artefact list could not be parsed."
[[ "${id}" =~ ^[0-9]+$ ]] || skip "No unexpired '${name}' artefact from the '${branch}' branch exists yet."

if ! gh api -H "Accept: application/vnd.github+json" "repos/${repo}/actions/artifacts/${id}/zip" > "${work}/baseline.zip" 2> "${work}/zip.err"; then
  skip "Artefact ${id} could not be downloaded ($(head -c 200 "${work}/zip.err" | tr '\n' ' '))."
fi

# Only the member baseline.json is read, to a path chosen here, so the archive cannot write anywhere else.
if ! unzip -p "${work}/baseline.zip" baseline.json 2> /dev/null | head -c $((max_bytes + 1)) > "${work}/baseline.json"; then
  skip "Artefact ${id} holds no baseline.json."
fi
size="$(wc -c < "${work}/baseline.json" | tr -d ' ')"
[[ "${size}" -gt 0 && "${size}" -le "${max_bytes}" ]] || skip "baseline.json in artefact ${id} is empty or larger than 5 MB."
jq -e '.kind == "eip-baseline" and (.fingerprints | type == "array")' "${work}/baseline.json" > /dev/null 2>&1 \
  || skip "baseline.json in artefact ${id} is not an EIP baseline."

mkdir -p "${dest}"
cp "${work}/baseline.json" "${dest}/baseline.json"
echo "EIP baseline: artefact ${id} from '${branch}' ($(jq '.fingerprints | length' "${dest}/baseline.json") fingerprints, headSha $(jq -r '.headSha // "unknown"' "${dest}/baseline.json")), extracted to ${dest}/baseline.json"
if [[ -n "${GITHUB_OUTPUT:-}" ]]; then
  echo "path=${dest}/baseline.json" >> "${GITHUB_OUTPUT}"
fi
