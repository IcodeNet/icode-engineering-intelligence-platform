#!/usr/bin/env bash
# Publishes a weekly repo health report for eip-repo-health.yml.
#
# Reads everything from the environment, so no value is ever part of the script text:
#   REPORT_FILE      the Markdown report; line 1 (without a leading "# ") is the issue title
#   DETAILS_DIR      folder of per-category detail files; each *.md file becomes one comment, in name order
#   ISSUE_LABEL      label put on the issue; created when the repository does not have it
#   CLOSE_PREVIOUS   true: close the open issues with the label that the github-actions app opened, with a link
#   DRY_RUN          true: write the report to the job summary and make no gh call
#   EVENT_NAME       the event of the calling run; only schedule and workflow_dispatch publish, every other
#                    event (pull_request, merge_group, workflow_run, push, ...) is a dry run
#   DETAILS_ROOT     optional; when set, DETAILS_DIR must be inside it and no folder from DETAILS_ROOT down to
#                    DETAILS_DIR may be a symbolic link
#   EIP_REPO         <owner>/<repo> the issue is opened in (not needed with DRY_RUN true)
#   GITHUB_OUTPUT, GITHUB_STEP_SUMMARY   set by the runner; outputs title, dry-run and issue-url
#
# The title and the file contents are data: they reach gh as arguments and files, never as shell text.
set -euo pipefail

MAX_BYTES=60000      # GitHub refuses an issue body or comment above 65536 characters
MAX_COMMENTS=20
FALLBACK_TITLE="Repo health report"

: "${REPORT_FILE:?REPORT_FILE is required}"
: "${ISSUE_LABEL:?ISSUE_LABEL is required}"
DETAILS_DIR="${DETAILS_DIR:-}"
CLOSE_PREVIOUS="${CLOSE_PREVIOUS:-true}"
DRY_RUN="${DRY_RUN:-false}"
EVENT_NAME="${EVENT_NAME:-}"
DETAILS_ROOT="${DETAILS_ROOT:-}"
GITHUB_OUTPUT="${GITHUB_OUTPUT:-/dev/null}"
GITHUB_STEP_SUMMARY="${GITHUB_STEP_SUMMARY:-/dev/null}"

# Publishing needs a scheduled or manual run; any other event, including one a fork can start, is a dry run.
if [[ "${DRY_RUN}" != "true" && "${EVENT_NAME}" != "schedule" && "${EVENT_NAME}" != "workflow_dispatch" ]]; then
  echo "::notice title=Repo health dry run::issues are opened only by scheduled or manual runs; this run's event is '${EVENT_NAME:-unknown}', so the report is built without opening an issue"
  DRY_RUN=true
fi
echo "dry-run=${DRY_RUN}" >> "${GITHUB_OUTPUT}"

# The details folder: inside DETAILS_ROOT, with no symbolic link on the way down, so a link committed to the
# repository cannot point the comments at files elsewhere on the runner.
if [[ -n "${DETAILS_ROOT}" && -n "${DETAILS_DIR}" ]]; then
  case "${DETAILS_DIR}/" in
    "${DETAILS_ROOT%/}/"*) ;;
    *) echo "::error::the details folder is outside ${DETAILS_ROOT}"; exit 1 ;;
  esac
  walk="${DETAILS_ROOT%/}"
  rest="${DETAILS_DIR#"${DETAILS_ROOT%/}"}"
  IFS='/' read -r -a parts <<< "${rest#/}"
  for part in "${parts[@]}"; do
    [[ -n "${part}" ]] || continue
    if [[ "${part}" == ".." ]]; then echo "::error::the details folder must not contain '..'"; exit 1; fi
    walk="${walk}/${part}"
    if [[ -L "${walk}" ]]; then
      echo "::error title=Details folder is a link::a folder on the details path is a symbolic link; refusing to post its files"
      exit 1
    fi
  done
fi

if [[ ! -f "${REPORT_FILE}" || -L "${REPORT_FILE}" ]]; then
  echo "::error title=Repo health report missing::the report generator wrote no report file"
  exit 1
fi
if [[ ! -s "${REPORT_FILE}" ]]; then
  echo "::error title=Repo health report empty::the report generator printed nothing; it must print the report with the title on line 1"
  exit 1
fi
if [[ "$(wc -c < "${REPORT_FILE}")" -gt "${MAX_BYTES}" ]]; then
  echo "::error title=Repo health report too large::the report is larger than ${MAX_BYTES} bytes; move detail into the detail files"
  exit 1
fi

# Title: line 1 without "# ", carriage returns and control characters, at most 200 characters.
title="$(head -n 1 "${REPORT_FILE}" | tr -d '\r' | tr -d '[:cntrl:]' | sed -e 's/^#[[:space:]]*//' -e 's/[[:space:]]*$//')"
title="${title:0:200}"
[[ -n "${title}" ]] || title="${FALLBACK_TITLE}"

# Detail files: regular *.md files only (no links), in name order, at most MAX_COMMENTS.
details=()
if [[ -n "${DETAILS_DIR}" && -d "${DETAILS_DIR}" && ! -L "${DETAILS_DIR}" ]]; then
  while IFS= read -r -d '' file; do
    if [[ -L "${file}" || ! -f "${file}" ]]; then
      echo "::warning::skipped a detail file that is not a regular file: $(basename -- "${file}")"
    elif [[ "$(wc -c < "${file}")" -gt "${MAX_BYTES}" ]]; then
      echo "::warning::skipped a detail file larger than ${MAX_BYTES} bytes: $(basename -- "${file}")"
    elif [[ "${#details[@]}" -ge "${MAX_COMMENTS}" ]]; then
      echo "::warning::posted the first ${MAX_COMMENTS} detail files only"
      break
    else
      details+=("${file}")
    fi
  done < <(find "${DETAILS_DIR}" -maxdepth 1 -name '*.md' -print0 | LC_ALL=C sort -z)
fi

{
  echo "title<<EIP_REPO_HEALTH_EOF"
  echo "${title}"
  echo "EIP_REPO_HEALTH_EOF"
} >> "${GITHUB_OUTPUT}"

if [[ "${DRY_RUN}" == "true" ]]; then
  {
    echo "## Repo health report (dry run, no issue opened)"
    echo
    echo "Issue title: ${title}"
    echo
    cat "${REPORT_FILE}"
    echo
    for file in "${details[@]+"${details[@]}"}"; do
      cat "${file}"
      echo
    done
  } >> "${GITHUB_STEP_SUMMARY}"
  echo "Dry run: built the report \"${title}\" with ${#details[@]} detail file(s); no issue opened."
  exit 0
fi

: "${EIP_REPO:?EIP_REPO is required}"

# The label: created when missing, so no manual step is needed. An existing label keeps its colour and description.
if ! gh label list --repo "${EIP_REPO}" --limit 1000 --json name --jq '.[].name' | grep -Fxq -- "${ISSUE_LABEL}"; then
  gh label create "${ISSUE_LABEL}" --repo "${EIP_REPO}" --color 0e8a16 \
    --description "Weekly repo health report from EIP" > /dev/null \
    || echo "::warning::could not create the label (another run may have created it); continuing"
fi

# Last week's issues, read before the new one exists: open, labelled, and opened by the github-actions app.
previous=""
if [[ "${CLOSE_PREVIOUS}" == "true" ]]; then
  previous="$(gh issue list --repo "${EIP_REPO}" --state open --author "app/github-actions" \
    --label "${ISSUE_LABEL}" --limit 100 --json number --jq '.[].number')"
fi

issue_url="$(gh issue create --repo "${EIP_REPO}" --title "${title}" --label "${ISSUE_LABEL}" --body-file "${REPORT_FILE}")"
echo "Opened ${issue_url}"
echo "issue-url=${issue_url}" >> "${GITHUB_OUTPUT}"

for file in "${details[@]+"${details[@]}"}"; do
  gh issue comment "${issue_url}" --repo "${EIP_REPO}" --body-file "${file}" > /dev/null
done

new_number="${issue_url##*/}"
for number in ${previous}; do
  [[ "${number}" =~ ^[0-9]+$ && "${number}" != "${new_number}" ]] || continue
  gh issue close "${number}" --repo "${EIP_REPO}" --comment "Superseded by ${issue_url}" > /dev/null \
    || echo "::warning::could not close issue #${number}"
done

{
  echo "## Repo health report"
  echo
  echo "Opened [${title}](${issue_url}) with ${#details[@]} detail comment(s)."
} >> "${GITHUB_STEP_SUMMARY}"
