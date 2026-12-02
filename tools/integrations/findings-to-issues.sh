#!/usr/bin/env bash
# Opens one GitHub issue per new, active finding of a findings.json (schema 1.x) at or above a severity.
#
#   findings-to-issues.sh --repo <owner>/<name> [options]
#
# Options:
#   --repo <owner>/<name>   repository that receives the issues (required; validated)
#   --findings <file>       findings.json to read (default findings.json)
#   --min-severity <level>  Info, Minor, Major or Blocker, in any letter case (default Major)
#   --label <name>          label that marks the issues of this tool (default eip); the dedupe search reads this label
#   --max-issues <n>        most issues created in one run (default 20); the rest is reported in a warning
#   --max-pages <n>         most pages of 100 issues read for the dedupe search (default 10)
#   --pr-url <url>          pull request URL to mention in each issue body
#   --trusted-author <login> only issues created by this login count for the dedupe search (default: any author)
#   --dry-run               print each issue that would be created and make no gh call (no dedupe search either)
#   -h, --help              this text
#
# A finding qualifies when it is not suppressed, its status is "new" (an absent status counts as new) and its severity is
# at or above --min-severity. A finding with a missing or unknown severity is counted and reported, not created.
# The issue body ends with the marker <!-- eip-fingerprint: <FingerprintV2> --> (Fingerprint when a finding has no
# FingerprintV2). Before the first create the script reads the open and closed issues that carry --label with
# `gh api repos/<repo>/issues?labels=<label>&state=all` and skips each finding whose marker it finds; a second run
# creates nothing. A fingerprint that appears twice in the file is created once. A search that fails stops the run before
# any issue is created, so a failure never produces duplicates. Pull requests in the search result are ignored.
#
# Escaping: the text of a finding is untrusted. Control characters, line and paragraph separators and bidirectional
# controls become a space, a title is escaped like a body, a body is kept under 60,000 characters (a long message is cut
# with a note), and `&`, `<`, `>`, `@`, `[`, `]` and `#`
# before a digit become character references, with every `&` escaped first, so a reference written in the finding stays
# literal text and no @-mention, markdown link or image, HTML tag or issue cross-reference is created.
#
# Authentication is whatever `gh` uses (GH_TOKEN or `gh auth login`). The token needs only the issues: write permission
# of the repository; in GitHub Actions set `permissions: issues: write` and `GH_TOKEN: ${{ github.token }}`. The
# environment variable GH names the gh executable (default gh); the tests set it to a stub.
#
# Exit codes: 0 done (including nothing to do), 1 a gh call failed, 2 usage error or unreadable findings file.
set -euo pipefail

gh_bin="${GH:-gh}"
findings="findings.json"
repo=""
min_severity="Major"
label="eip"
max_issues=20
max_pages=10
pr_url=""
trusted_author=""
dry_run=false

usage() { sed -n '2,/^set -euo/p' "$0" | sed '$d' | sed 's/^# \{0,1\}//'; }
die() { echo "findings-to-issues: $1" >&2; exit 2; }
need() { [[ $# -ge 2 ]] || die "$1 needs a value"; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    --repo) need "$@"; repo="$2"; shift 2 ;;
    --findings) need "$@"; findings="$2"; shift 2 ;;
    --min-severity) need "$@"; min_severity="$2"; shift 2 ;;
    --label) need "$@"; label="$2"; shift 2 ;;
    --max-issues) need "$@"; max_issues="$2"; shift 2 ;;
    --max-pages) need "$@"; max_pages="$2"; shift 2 ;;
    --pr-url) need "$@"; pr_url="$2"; shift 2 ;;
    --trusted-author) need "$@"; trusted_author="$2"; shift 2 ;;
    --dry-run) dry_run=true; shift ;;
    -h|--help) usage; exit 0 ;;
    *) die "unknown argument: $1" ;;
  esac
done

[[ -n "${repo}" ]] || die "--repo <owner>/<name> is required"
[[ "${repo}" =~ ^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$ ]] || die "--repo must look like owner/name"
min_severity="$(tr '[:upper:]' '[:lower:]' <<< "${min_severity}")"
case "${min_severity}" in
  info|minor|major|blocker) ;;
  *) die "--min-severity must be Info, Minor, Major or Blocker" ;;
esac
[[ "${label}" =~ ^[A-Za-z0-9][A-Za-z0-9._:-]{0,49}$ ]] || die "--label must be 1 to 50 letters, digits, '.', '_', ':' or '-'"
[[ "${max_issues}" =~ ^[0-9]+$ ]] || die "--max-issues must be a whole number"
[[ "${max_pages}" =~ ^[1-9][0-9]*$ ]] || die "--max-pages must be a whole number of at least 1"
[[ -z "${trusted_author}" || "${trusted_author}" =~ ^[A-Za-z0-9][A-Za-z0-9-]{0,38}(\[bot\])?$ ]] || die "--trusted-author must be a GitHub login"
command -v jq > /dev/null || die "jq is required"
[[ -f "${findings}" ]] || die "findings file not found: ${findings}"
jq -e '.findings | type == "array"' "${findings}" > /dev/null 2>&1 || die "${findings} is not a findings.json (no findings array)"

rank_def='def rank: ascii_downcase | {"info":0,"minor":1,"major":2,"blocker":3}[.] // -1;'

candidates="$(jq -c --arg min "${min_severity}" "${rank_def}"'
  .findings[]
  | select(type == "object")
  | select((.IsSuppressed // false) | not)
  | select((.status // "new") == "new")
  | select(((.severity // "") | tostring | rank) >= ($min | rank))' "${findings}")" || die "could not read ${findings}"

unknown_severity="$(jq -r "${rank_def}"'
  [.findings[] | select(type == "object") | select((.IsSuppressed // false) | not) | select((.status // "new") == "new")
   | select(((.severity // "") | tostring | rank) < 0)] | length' "${findings}")" || die "could not read ${findings}"
if [[ "${unknown_severity}" -gt 0 ]]; then
  echo "::warning::${unknown_severity} new finding(s) with a missing or unknown severity were not turned into issues."
fi

# Fingerprints that already have an issue (open or closed) with the label.
known=""
if [[ "${dry_run}" != true && -n "${candidates}" ]]; then
  for ((page = 1; page <= max_pages; page++)); do
    if ! response="$("${gh_bin}" api "repos/${repo}/issues?labels=${label}&state=all&per_page=100&page=${page}")"; then
      echo "::error::could not read the existing issues of ${repo}; no issue was created."
      exit 1
    fi
    if ! jq -e 'type == "array"' <<< "${response}" > /dev/null 2>&1; then
      echo "::error::the issue search of ${repo} returned something other than a list; no issue was created."
      exit 1
    fi
    if ! ids="$(jq -r --arg a "${trusted_author}" '.[] | select(has("pull_request") | not)
      | select($a == "" or ((.user.login // "") | ascii_downcase) == ($a | ascii_downcase))
      | (.body // "") | scan("<!-- eip-fingerprint: ([A-Za-z0-9_-]{1,128}) -->") | .[0]' <<< "${response}")"; then
      echo "::error::the issue search of ${repo} holds an entry that is not an issue; no issue was created."
      exit 1
    fi
    known+="${ids}"$'\n'
    [[ "$(jq 'length' <<< "${response}")" -ge 100 ]] || break
    if [[ ${page} -eq ${max_pages} ]]; then
      echo "::warning::the dedupe search read ${max_pages} page(s) of 100 issues and stopped; older issues were not checked, so a duplicate issue is possible."
    fi
  done
fi

created=0
skipped_existing=0
skipped_invalid=0
over_cap=0
failed=0
seen=" "

while IFS= read -r finding; do
  [[ -n "${finding}" ]] || continue
  fp="$(jq -r 'if (.FingerprintV2 // "") != "" then .FingerprintV2 else (.Fingerprint // "") end | tostring' <<< "${finding}")"
  # The fingerprint goes into the body marker unescaped, so only plain characters are accepted.
  if [[ ! "${fp}" =~ ^[A-Za-z0-9_-]{1,128}$ ]]; then
    echo "::warning::EIP finding without a usable fingerprint skipped: $(jq -r '(.Rule // "?") | tostring | gsub("[\u0001-\u001f\u007f]"; " ")' <<< "${finding}")"
    skipped_invalid=$((skipped_invalid + 1))
    continue
  fi
  if [[ "${seen}" == *" ${fp} "* ]] || grep -Fxq -- "${fp}" <<< "${known}"; then
    skipped_existing=$((skipped_existing + 1))
    continue
  fi
  seen="${seen}${fp} "

  if [[ ${created} -ge ${max_issues} ]]; then
    over_cap=$((over_cap + 1))
    continue
  fi

  payload="$(jq -c --arg pr "${pr_url}" --arg fp "${fp}" --arg label "${label}" '
    def plain: tostring | gsub("[\u0001-\u001f\u007f\u0085\u061c\u200e\u200f\u2028\u2029\u202a-\u202e\u2066-\u2069]"; " ");
    def esc: plain | gsub("&"; "&amp;") | gsub("<"; "&lt;") | gsub(">"; "&gt;")
      | gsub("#(?<d>[0-9])"; "&#35;\(.d)") | gsub("@"; "&#64;") | gsub("\\["; "&#91;") | gsub("\\]"; "&#93;");
    def cut($n): if length > $n then .[0:$n] | sub("&[#A-Za-z0-9]*$"; "") else . end;
    {
      title: (("EIP: \((.Rule // "finding") | plain) in \(if (.File // "") == "" then "PR" else (.File | plain) end)" | esc) | cut(250)),
      body: ((((.Message // "") | esc) as $m | if ($m | length) > 50000 then ($m | cut(50000)) + " [message cut]" else $m end)
        + "\n\nSeverity: " + ((.severity // "") | esc | cut(100))
        + "\nSuggestion: " + ((.Suggestion // "n/a") | esc | cut(5000))
        + "\nFile: " + ((.File // "-") | esc | cut(1000)) + " line " + ((.Line // "-") | esc | cut(20))
        + (if $pr == "" then "" else "\nPR: " + ($pr | esc | cut(1000)) end)
        + "\n\n<!-- eip-fingerprint: " + $fp + " -->"),
      labels: [$label]
    }' <<< "${finding}")" || die "could not build an issue from a finding"
  title="$(jq -r '.title' <<< "${payload}")"

  if [[ "${dry_run}" == true ]]; then
    echo "would create issue: ${title} [${fp}]"
    created=$((created + 1))
    continue
  fi

  if "${gh_bin}" api --method POST "repos/${repo}/issues" --input - <<< "${payload}" > /dev/null; then
    echo "created issue: ${title} [${fp}]"
    created=$((created + 1))
  else
    echo "::error::creating the issue for ${fp} failed"
    failed=$((failed + 1))
  fi
done <<< "${candidates}"

if [[ ${over_cap} -gt 0 ]]; then
  echo "::warning::the cap of ${max_issues} issue(s) per run was reached; ${over_cap} more finding(s) qualify and are not created."
fi
verb="created"
[[ "${dry_run}" == true ]] && verb="would create"
echo "EIP issues: ${verb} ${created}, skipped ${skipped_existing} existing or duplicate, skipped ${skipped_invalid} without a usable fingerprint, ${over_cap} over the cap, ${unknown_severity} with an unknown severity, ${failed} failed."
[[ ${failed} -eq 0 ]] || exit 1
exit 0
