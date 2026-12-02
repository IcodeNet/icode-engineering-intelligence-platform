#!/usr/bin/env bash
# Finds the newest unexpired baseline artefact that a run on the default branch uploaded, downloads it
# through the GitHub REST API and extracts baseline.json to EIP_DEST_DIR (outside the checkout).
# Every failure is a notice and the script exits 0 with no output, so the review runs without a baseline.
#
# Environment:
#   GH_TOKEN             token that can read Actions artefacts of the repository (gh reads it)
#   GITHUB_REPOSITORY    <owner>/<repo>
#   GITHUB_RUN_ID        id of the current run; its workflow must be the one that produced the artefact
#   EIP_DEFAULT_BRANCH   branch whose runs may supply the baseline
#   EIP_BASELINE_NAME    artefact name, for example eip-baseline
#   EIP_DEST_DIR         empty or new directory for baseline.json
#   GITHUB_OUTPUT        receives path=<file> on success
set -uo pipefail

repo="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required}"
branch="${EIP_DEFAULT_BRANCH:?EIP_DEFAULT_BRANCH is required}"
name="${EIP_BASELINE_NAME:?EIP_BASELINE_NAME is required}"
dest="${EIP_DEST_DIR:?EIP_DEST_DIR is required}"
run_id="${GITHUB_RUN_ID:?GITHUB_RUN_ID is required}"
max_bytes=5242880
max_zip_bytes=10485760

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
picked="$(jq -r --arg b "${branch}" '
  [ .artifacts[]?
    | select(.expired == false)
    | select(.workflow_run.head_branch == $b)
    | select(.workflow_run.repository_id != null and .workflow_run.repository_id == .workflow_run.head_repository_id) ]
  | sort_by(.created_at) | last | [(.id // ""), (.size_in_bytes // ""), (.workflow_run.id // "")] | map(tostring) | join(",")' \
  "${work}/list.json" 2> /dev/null)" || skip "The artefact list could not be parsed."
IFS=, read -r id zip_size producer_run extra <<< "${picked}"
[[ "${id}" =~ ^[0-9]+$ ]] || skip "No unexpired '${name}' artefact from the '${branch}' branch exists yet."
[[ -z "${extra:-}" && "${zip_size}" =~ ^[0-9]+$ && "${producer_run}" =~ ^[0-9]+$ ]] || skip "Artefact ${id} has no usable size or producing run."
[[ "${zip_size}" -le "${max_zip_bytes}" ]] || skip "Artefact ${id} is larger than 10 MB compressed."

# The producing run must belong to the same workflow file as this run, so another workflow on the default branch cannot supply a baseline.
workflow_of() { # workflow_of <run-id> -> prints the numeric workflow_id or nothing
  local out
  out="$(gh api -H "Accept: application/vnd.github+json" "repos/${repo}/actions/runs/$1" --jq '.workflow_id' 2> /dev/null)" || return 1
  [[ "${out}" =~ ^[0-9]+$ ]] || return 1
  printf '%s' "${out}"
}
current_wf="$(workflow_of "${run_id}")" || skip "The workflow of the current run could not be read."
producer_wf="$(workflow_of "${producer_run}")" || skip "The workflow of run ${producer_run} could not be read."
[[ "${current_wf}" == "${producer_wf}" ]] || skip "Artefact ${id} was uploaded by a different workflow."

if ! gh api -H "Accept: application/vnd.github+json" "repos/${repo}/actions/artifacts/${id}/zip" > "${work}/baseline.zip" 2> "${work}/zip.err"; then
  skip "Artefact ${id} could not be downloaded ($(head -c 200 "${work}/zip.err" | tr '\n' ' '))."
fi

# Exactly one member named baseline.json, and it must not be a symbolic link.
members="$(unzip -Z1 "${work}/baseline.zip" 2> /dev/null)" || skip "Artefact ${id} is not a readable archive."
[[ "$(printf '%s\n' "${members}" | grep -cx 'baseline.json')" -eq 1 ]] || skip "Artefact ${id} does not hold exactly one baseline.json."
if unzip -Z "${work}/baseline.zip" 2> /dev/null | awk '$NF == "baseline.json" && substr($1, 1, 1) == "l" { found = 1 } END { exit !found }'; then
  skip "baseline.json in artefact ${id} is a symbolic link."
fi

# Only the member baseline.json is read, to a path chosen here, so the archive cannot write anywhere else.
if ! unzip -p "${work}/baseline.zip" baseline.json 2> /dev/null | head -c $((max_bytes + 1)) > "${work}/baseline.json"; then
  skip "Artefact ${id} holds no baseline.json."
fi
size="$(wc -c < "${work}/baseline.json" | tr -d ' ')"
[[ "${size}" -gt 0 && "${size}" -le "${max_bytes}" ]] || skip "baseline.json in artefact ${id} is empty or larger than 5 MB."
jq -e '.kind == "eip-baseline" and (.fingerprints | type == "array")' "${work}/baseline.json" > /dev/null 2>&1 \
  || skip "baseline.json in artefact ${id} is not an EIP baseline."
# Only major version 1 is read; a baseline of another major version is not used (the run has no baseline).
jq -e '(.schemaVersion | type == "string") and (.schemaVersion | test("^1\\.[0-9]+"))' "${work}/baseline.json" > /dev/null 2>&1 \
  || skip "baseline.json in artefact ${id} has a schema version other than major 1."

mkdir -p "${dest}"
cp "${work}/baseline.json" "${dest}/baseline.json"
# headSha is logged only when it is plain hexadecimal.
head_sha="$(jq -r '.headSha // ""' "${dest}/baseline.json")"
sha_note=""
[[ "${head_sha}" =~ ^[0-9a-fA-F]{7,64}$ ]] && sha_note=", headSha ${head_sha}"
echo "EIP baseline: artefact ${id} from '${branch}' ($(jq '.fingerprints | length' "${dest}/baseline.json") fingerprints${sha_note}), extracted to ${dest}/baseline.json"
if [[ -n "${GITHUB_OUTPUT:-}" ]]; then
  echo "path=${dest}/baseline.json" >> "${GITHUB_OUTPUT}"
fi
