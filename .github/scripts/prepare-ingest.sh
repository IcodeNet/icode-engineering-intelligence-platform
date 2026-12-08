#!/usr/bin/env bash
# Helper for the ingest-artifacts input of the reusable review workflow.
#
#   prepare-ingest.sh validate   checks the artefact names, empties EIP_INGEST_DIR and writes the
#                                names and the download-artifact pattern to GITHUB_OUTPUT.
#   prepare-ingest.sh finish     after the download: removes symbolic links, logs a notice for each
#                                artefact that was not found and writes dir=<EIP_INGEST_DIR> to GITHUB_OUTPUT.
#
# The names come from the caller's workflow configuration, not from the pull request. An invalid name
# fails the step; a missing artefact never does, because the Review Host fails closed for a gating
# source whose results were not read (<name>.ingest-incomplete).
#
# Environment:
#   EIP_INGEST_ARTIFACTS   comma-separated artefact names (validate)
#   EIP_INGEST_NAMES       the names written by validate (finish)
#   EIP_INGEST_DIR         directory the artefacts are downloaded to; outside the checkout
#   EIP_INGEST_DOWNLOAD_OUTCOME  outcome of the download step (finish); anything but success is a warning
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
    # An exact name is a plain glob; two or more names become one brace pattern. Every character of a
    # validated name is a literal in a glob, so the pattern matches those names and nothing else.
    joined="$(IFS=','; echo "${names[*]}")"
    if (( ${#names[@]} == 1 )); then pattern="${names[0]}"; else pattern="{${joined}}"; fi
    # Start from an empty directory so nothing else can be read as scanner output.
    rm -rf -- "${dir}"
    mkdir -p -- "${dir}"
    {
      echo "names=${joined}"
      echo "pattern=${pattern}"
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
    outcome="${EIP_INGEST_DOWNLOAD_OUTCOME:-success}"
    if [[ "${outcome}" != "success" ]]; then
      echo "::warning title=ingest-artifacts::The artefact download step ended with '${outcome}'. This is a download failure, not only a missing artefact; the artefacts below may be incomplete."
    fi
    IFS=',' read -r -a names <<< "${joined}"
    # The download action unpacks into <dir>/<artefact name>/ when the pattern matches two or more artefacts, but straight
    # into <dir> when it matches exactly one. Both layouts end as <dir>/<artefact name>/.
    top="$(find "${dir}" -mindepth 1 -maxdepth 1 | wc -l | tr -d ' ')"
    if [[ "${top}" != "0" ]]; then
      nested=1
      while IFS= read -r -d '' entry; do
        known=0
        for name in "${names[@]+"${names[@]}"}"; do
          [[ -d "${entry}" && ! -L "${entry}" && "$(basename -- "${entry}")" == "${name}" ]] && known=1
        done
        (( known == 1 )) || nested=0
      done < <(find "${dir}" -mindepth 1 -maxdepth 1 -print0)
      if (( ${#names[@]} == 1 )) && [[ "${names[0]}" != "" ]]; then
        # One name can match only that artefact, so everything in the directory belongs to it. A directory of that
        # name inside it is the artefact's own content, which an artefact of two or more matches cannot be told from.
        stage="$(mktemp -d "${dir}/.eip-stage.XXXXXX")"
        find "${dir}" -mindepth 1 -maxdepth 1 ! -path "${stage}" -exec mv -t "${stage}" -- {} +
        mv -- "${stage}" "${dir}/${names[0]}"
      elif (( nested == 0 )); then
        # Two or more names and one artefact found: its files cannot be assigned to a name, so none is read and
        # every gating source reports <source>.ingest-incomplete.
        echo "::warning title=ingest-artifacts::Only one of the ${#names[@]} named artefacts was found, and the download does not say which. Its files are not read. List only the artefacts that this run uploads, or make sure that every named artefact is uploaded."
        find "${dir}" -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +
      fi
    fi
    for name in "${names[@]+"${names[@]}"}"; do
      [[ -n "${name}" ]] || continue
      if [[ -d "${dir}/${name}" ]]; then
        count="$(find "${dir}/${name}" -type f | wc -l | tr -d ' ')"
        echo "Ingest artefact ${name}: ${count} file(s) in ${dir}/${name}"
      else
        echo "::notice title=ingest artefact not found::The artefact '${name}' was not found in this run (download step: ${outcome}). A gating ingest source that reads it reports <source>.ingest-incomplete; an advisory source reports an Info note. Check that the scanner job uploaded it and that the review job lists it in needs."
      fi
    done
    echo "dir=${dir}" >> "${out}"
    ;;

  *)
    echo "usage: prepare-ingest.sh validate|finish" >&2
    exit 2
    ;;
esac
