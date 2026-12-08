#!/usr/bin/env bash
# Helper for the ingest-artifacts input of the reusable review workflow.
#
#   prepare-ingest.sh validate   checks the artefact names, empties EIP_INGEST_DIR and writes the
#                                names, and each name as name1 to name10, to GITHUB_OUTPUT. The workflow
#                                downloads every name on its own to <EIP_INGEST_DIR>/<name>.
#   prepare-ingest.sh finish     after the downloads: removes symbolic links, logs a notice for each
#                                artefact that was not found and writes dir=<EIP_INGEST_DIR> to GITHUB_OUTPUT.
#
# The names come from the caller's workflow configuration, not from the pull request. An invalid name
# fails the step; a missing artefact never does, because the Review Host fails closed for a gating
# source whose results were not read (<name>.ingest-incomplete).
#
# Environment:
#   EIP_INGEST_ARTIFACTS   comma-separated artefact names (validate)
#   EIP_INGEST_NAMES       the names written by validate (finish)
#   EIP_INGEST_OUTCOMES    the outcome of each download step, comma-separated in the order of the names (finish); a folder whose
#                          download did not end with "success" is removed, so a partial download is never read
#   EIP_INGEST_DIR         directory the artefacts are downloaded to; outside the checkout
#   GITHUB_WORKSPACE       the checkout (required); EIP_INGEST_DIR must not lie inside it
#   RUNNER_TEMP            when set, EIP_INGEST_DIR must lie under it
#   GITHUB_OUTPUT          receives the step outputs
set -euo pipefail

mode="${1:-}"
dir="${EIP_INGEST_DIR:?EIP_INGEST_DIR is required}"
out="${GITHUB_OUTPUT:-/dev/null}"
max_names=10
max_length=64

# The directory must be outside the checkout, as the Review Host requires.
check_outside_workspace() {
  local ws
  if [[ -z "${dir}" || "${dir}" == "/" ]]; then
    echo "::error::The ingest directory must not be empty or /"
    exit 1
  fi
  if [[ -z "${GITHUB_WORKSPACE:-}" ]]; then
    echo "::error::GITHUB_WORKSPACE is required to check that the ingest directory is outside the checkout"
    exit 1
  fi
  if [[ -n "${RUNNER_TEMP:-}" && "$(realpath -m -- "${dir}")" != "$(realpath -m -- "${RUNNER_TEMP}")/"* ]]; then
    echo "::error::The ingest directory ${dir} must be under RUNNER_TEMP"
    exit 1
  fi
  ws="$(realpath -m -- "${GITHUB_WORKSPACE}")"
  local resolved
  resolved="$(realpath -m -- "${dir}")"
  if [[ "${resolved}" == "${ws}" || "${resolved}" == "${ws}/"* || "${ws}" == "${resolved}/"* ]]; then
    echo "::error::The ingest directory ${dir} must be outside the checkout"
    exit 1
  fi
}

case "${mode}" in
  validate)
    raw="${EIP_INGEST_ARTIFACTS-}"
    names=()
    if [[ "${raw}" == *$'\n'* || "${raw}" == *$'\r'* ]]; then
      echo "::error title=ingest-artifacts::ingest-artifacts must be one line of comma-separated names"
      exit 1
    fi
    # Split on commas by hand: read would drop an empty last field.
    parts=()
    rest="${raw},"
    while [[ -n "${rest}" ]]; do
      parts+=("${rest%%,*}")
      rest="${rest#*,}"
    done
    for part in "${parts[@]}"; do
      name="${part#"${part%%[![:space:]]*}"}"
      name="${name%"${name##*[![:space:]]}"}"
      if [[ -z "${name}" ]]; then
        echo "::error title=ingest-artifacts::ingest-artifacts has an empty name; use a comma-separated list such as 'scan-deps,scan-secrets'"
        exit 1
      fi
      if (( ${#name} > max_length )); then
        echo "::error title=ingest-artifacts::An artefact name is longer than ${max_length} characters"
        exit 1
      fi
      if [[ ! "${name}" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]]; then
        echo "::error title=ingest-artifacts::Artefact name '${name}' is not valid: use letters, digits, '.', '_' and '-', starting with a letter or digit"
        exit 1
      fi
      dup=0
      for seen in "${names[@]+"${names[@]}"}"; do [[ "${seen}" == "${name}" ]] && dup=1; done
      (( dup == 1 )) || names+=("${name}")
    done
    if (( ${#names[@]} == 0 )); then
      echo "::error title=ingest-artifacts::ingest-artifacts names no artefact"
      exit 1
    fi
    if (( ${#names[@]} > max_names )); then
      echo "::error title=ingest-artifacts::ingest-artifacts names ${#names[@]} artefacts; the limit is ${max_names}"
      exit 1
    fi
    check_outside_workspace
    joined="$(IFS=','; echo "${names[*]}")"
    # Start from an empty directory so nothing else can be read as scanner output.
    rm -rf -- "${dir}"
    mkdir -p -- "${dir}"
    {
      echo "names=${joined}"
      # One output per name, so that each download step takes its own name and a missing artefact fails only that step.
      for i in $(seq 1 "${max_names}"); do echo "name${i}=${names[i-1]-}"; done
    } >> "${out}"
    echo "Ingest artefacts to download: ${joined}"
    ;;

  finish)
    joined="${EIP_INGEST_NAMES-}"
    check_outside_workspace
    mkdir -p -- "${dir}"
    # Symbolic links are removed as links (rm never follows them), so none can lead out of the directory.
    # The Review Host also refuses a link in the ingest directory.
    links="$(find "${dir}" -type l | wc -l | tr -d ' ')"
    if [[ "${links}" != "0" ]]; then
      echo "::warning title=ingest-artifacts::${links} symbolic link(s) in the downloaded artefacts were removed"
      find "${dir}" -type l -exec rm -f -- {} +
    fi
    IFS=',' read -r -a names <<< "${joined}"
    IFS=',' read -r -a outcomes <<< "${EIP_INGEST_OUTCOMES-}"
    index=0
    for name in "${names[@]+"${names[@]}"}"; do
      outcome="${outcomes[${index}]-}"
      index=$((index + 1))
      [[ -n "${name}" ]] || continue
      # Without EIP_INGEST_OUTCOMES (a run by hand) no outcome is checked.
      if [[ -n "${EIP_INGEST_OUTCOMES+set}" && "${outcome}" != "success" && -d "${dir}/${name}" ]]; then
        echo "::warning title=ingest artefact not used::The download of '${name}' did not succeed (${outcome:-no outcome}), so any files it left were removed and not read."
        rm -rf -- "${dir:?}/${name:?}"
      fi
      count=0
      [[ -d "${dir}/${name}" ]] && count="$(find "${dir}/${name}" -type f | wc -l | tr -d ' ')"
      if [[ "${count}" != "0" ]]; then
        echo "Ingest artefact ${name}: ${count} file(s) in ${dir}/${name}"
      else
        echo "::notice title=ingest artefact not found::The artefact '${name}' was not found in this run, or held no file. A gating ingest source that reads it reports <source>.ingest-incomplete; an advisory source reports an Info note. Check that the scanner job uploaded it and that the review job lists it in needs."
      fi
    done
    echo "dir=${dir}" >> "${out}"
    ;;

  *)
    echo "usage: prepare-ingest.sh validate|finish" >&2
    exit 2
    ;;
esac
