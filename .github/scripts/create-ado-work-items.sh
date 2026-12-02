#!/usr/bin/env bash
# Opens one Azure Boards work item per new, active finding of a findings.json at or above a severity.
#
# A finding qualifies when it is not suppressed, its status is "new" (an absent status counts as new) and its severity
# is at or above --min-severity. A finding with a missing or unknown severity is counted and reported, not created.
# The work item carries the tag eip-fp-<FingerprintV2> (the line-independent fingerprint; Fingerprint when a file has
# no FingerprintV2). A finding whose tag already exists on a work item (found with a WIQL query) is skipped, so a second
# run, or the next push to the same pull request, creates nothing even when the code moved to another line. A
# fingerprint that appears twice in the file is created once. `az boards query` prints an empty string or None when
# nothing matches; both mean "no existing work item". Control characters (CR, LF) in a finding's text are replaced by
# a space before they reach a title, a description or a log line.
#
# This script is an optional step of the caller's own workflow. EIP's workflows do not run it and need no permission
# for it. It needs the Azure CLI with the azure-devops extension and a credential for az (AZURE_DEVOPS_EXT_PAT set from
# a secret, or az login). The PAT needs the scope Work Items: Read & write.
#
# Usage:
#   create-ado-work-items.sh [--findings findings.json] [--min-severity Major] [--type Bug]
#                            [--org-url https://dev.azure.com/<org>] [--project <project>] [--pr-url <url>] [--dry-run]
#
# --dry-run prints each work item that would be created and calls no az command, so it needs no credential; it does not
# look for existing work items. Severities, lowest first: Info, Minor, Major, Blocker.
#
# Exit codes: 0 done (including nothing to do), 1 an az command failed for at least one finding, 2 usage error or
# unreadable findings file.
set -uo pipefail

findings="findings.json"
min_severity="Major"
work_item_type="Bug"
org_url=""
project=""
pr_url=""
dry_run=false

usage() { sed -n '2,/^set -uo/p' "$0" | sed '$d' | sed 's/^# \{0,1\}//'; }
die() { echo "create-ado-work-items: $1" >&2; exit 2; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    --findings) [[ $# -ge 2 ]] || die "--findings needs a value"; findings="$2"; shift 2 ;;
    --min-severity) [[ $# -ge 2 ]] || die "--min-severity needs a value"; min_severity="$2"; shift 2 ;;
    --type) [[ $# -ge 2 ]] || die "--type needs a value"; work_item_type="$2"; shift 2 ;;
    --org-url) [[ $# -ge 2 ]] || die "--org-url needs a value"; org_url="$2"; shift 2 ;;
    --project) [[ $# -ge 2 ]] || die "--project needs a value"; project="$2"; shift 2 ;;
    --pr-url) [[ $# -ge 2 ]] || die "--pr-url needs a value"; pr_url="$2"; shift 2 ;;
    --dry-run) dry_run=true; shift ;;
    -h|--help) usage; exit 0 ;;
    *) die "unknown argument: $1" ;;
  esac
done

case "${min_severity}" in
  Info|Minor|Major|Blocker) ;;
  *) die "--min-severity must be Info, Minor, Major or Blocker" ;;
esac
command -v jq > /dev/null || die "jq is required"
[[ -f "${findings}" ]] || die "findings file not found: ${findings}"
jq -e '.findings | type == "array"' "${findings}" > /dev/null 2>&1 || die "${findings} is not a findings.json (no findings array)"

az_scope=()
[[ -n "${org_url}" ]] && az_scope+=(--org "${org_url}")
[[ -n "${project}" ]] && az_scope+=(--project "${project}")

candidates="$(jq -c --arg min "${min_severity}" '
  def rank: {"Info":0,"Minor":1,"Major":2,"Blocker":3}[.] // -1;
  .findings[]
  | select((.IsSuppressed // false) | not)
  | select((.status // "new") == "new")
  | select(((.severity // "") | tostring | rank) >= ($min | rank))' "${findings}")" || die "could not read ${findings}"

unknown_severity="$(jq -r '
  def rank: {"Info":0,"Minor":1,"Major":2,"Blocker":3}[.] // -1;
  [.findings[] | select((.IsSuppressed // false) | not) | select((.status // "new") == "new")
   | select(((.severity // "") | tostring | rank) < 0)] | length' "${findings}")" || die "could not read ${findings}"
if [[ "${unknown_severity}" -gt 0 ]]; then
  echo "::warning::${unknown_severity} new finding(s) with a missing or unknown severity were not turned into work items."
fi

created=0
skipped_existing=0
skipped_invalid=0
failed=0
seen=" "

while IFS= read -r finding; do
  [[ -n "${finding}" ]] || continue
  fp="$(jq -r 'if (.FingerprintV2 // "") != "" then .FingerprintV2 else (.Fingerprint // "") end' <<< "${finding}")"
  # The fingerprint goes into a WIQL string and a tag, so only plain characters are accepted.
  if [[ ! "${fp}" =~ ^[A-Za-z0-9_-]+$ ]]; then
    echo "::warning::EIP finding without a usable fingerprint skipped: $(jq -r '(.Rule // "?") | tostring | gsub("[\u0001-\u001f\u007f]"; " ")' <<< "${finding}")"
    skipped_invalid=$((skipped_invalid + 1))
    continue
  fi
  if [[ "${seen}" == *" ${fp} "* ]]; then
    skipped_existing=$((skipped_existing + 1))
    continue
  fi
  seen="${seen}${fp} "

  title="$(jq -r 'def clean: tostring | gsub("[\u0001-\u001f\u007f]"; " ");
    "EIP: \((.Rule // "finding") | clean) in \(if (.File // "") == "" then "PR" else (.File | clean) end)" | .[0:255]' <<< "${finding}")"
  # The description is HTML: escape the text of the finding.
  description="$(jq -r --arg pr "${pr_url}" '
    def esc: tostring | gsub("[\u0001-\u001f\u007f]"; " ") | gsub("&"; "&amp;") | gsub("<"; "&lt;") | gsub(">"; "&gt;");
    ((.Message // "") | esc)
    + "<br/>Severity: " + ((.severity // "") | esc)
    + "<br/>Suggestion: " + ((.Suggestion // "n/a") | esc)
    + "<br/>File: " + ((.File // "-") | esc) + " line " + ((.Line // "-") | tostring | esc)
    + (if $pr == "" then "" else "<br/>PR: " + ($pr | esc) end)' <<< "${finding}")"
  tags="eip; eip-fp-${fp}"

  if [[ "${dry_run}" == true ]]; then
    echo "would create ${work_item_type}: ${title} [eip-fp-${fp}]"
    created=$((created + 1))
    continue
  fi

  existing="$(az boards query ${az_scope[@]+"${az_scope[@]}"} --wiql "SELECT [System.Id] FROM WorkItems WHERE [System.Tags] CONTAINS 'eip-fp-${fp}'" --query '[0].id' -o tsv)"
  rc=$?
  # An empty result prints an empty string or None, depending on the az version.
  case "${existing}" in None|none|null) existing="" ;; esac
  if [[ ${rc} -ne 0 ]]; then
    echo "::error::az boards query failed for eip-fp-${fp} (exit ${rc})"
    failed=$((failed + 1))
    continue
  fi
  if [[ -n "${existing}" ]]; then
    echo "exists: work item ${existing} carries eip-fp-${fp}"
    skipped_existing=$((skipped_existing + 1))
    continue
  fi

  if az boards work-item create ${az_scope[@]+"${az_scope[@]}"} --type "${work_item_type}" --title "${title}" --description "${description}" --fields "System.Tags=${tags}" --output none; then
    echo "created ${work_item_type}: ${title} [eip-fp-${fp}]"
    created=$((created + 1))
  else
    echo "::error::az boards work-item create failed for eip-fp-${fp}"
    failed=$((failed + 1))
  fi
done <<< "${candidates}"

verb="created"
[[ "${dry_run}" == true ]] && verb="would create"
echo "EIP work items: ${verb} ${created}, skipped ${skipped_existing} existing or duplicate, skipped ${skipped_invalid} without a usable fingerprint, ${unknown_severity} with an unknown severity, ${failed} failed."
[[ ${failed} -eq 0 ]] || exit 1
exit 0
