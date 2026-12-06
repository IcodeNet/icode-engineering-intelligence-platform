#!/usr/bin/env bash
# Offline test for .github/scripts/publish-repo-health.sh with a stubbed gh: the title from line 1, label creation only
# when missing, one comment per detail file in name order, closing last week's issues (and not the new one, and not
# with close-previous false), dry run (job summary, no gh call), publishing only for schedule and workflow_dispatch
# events, the details folder checks (outside the root, a symbolic link on the path) and the report checks.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../publish-repo-health.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
mkdir -p "${root}/bin"

# The stub gh logs each call, one per line. `label list` prints ${STUB_DIR}/labels.txt; `issue list` prints
# ${STUB_DIR}/open.txt; `issue create` prints a URL for issue 42.
cat > "${root}/bin/gh" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "${STUB_DIR}/gh-calls.log"
case "$1 $2" in
  "label list") cat "${STUB_DIR}/labels.txt" 2>/dev/null; exit 0 ;;
  "label create") exit 0 ;;
  "issue list") cat "${STUB_DIR}/open.txt" 2>/dev/null; exit 0 ;;
  "issue create") echo "https://github.com/acme-co/acme-orders-web/issues/42"; exit 0 ;;
  "issue comment"|"issue close") exit 0 ;;
esac
exit 3
STUB
chmod +x "${root}/bin/gh"

reset() {
  rm -rf "${root}"/gh-calls.log "${root}"/labels.txt "${root}"/open.txt "${root}"/out "${root}"/summary.md "${root}"/details "${root}"/run.log
  mkdir -p "${root}/details"
  printf '# Repo health: acme-orders-web (69/100)\n\nOverall score: 69/100\n' > "${root}/report.md"
  printf '## Documentation\n' > "${root}/details/01-documentation.md"
  printf '## CI\n' > "${root}/details/02-ci.md"
  printf 'not a detail\n' > "${root}/details/notes.txt"
}
run() {
  PATH="${root}/bin:${PATH}" STUB_DIR="${root}" REPORT_FILE="${root}/report.md" DETAILS_DIR="${root}/details" \
    ISSUE_LABEL="repo-health" EIP_REPO="acme-co/acme-orders-web" GITHUB_OUTPUT="${root}/out" EVENT_NAME="schedule" \
    GITHUB_STEP_SUMMARY="${root}/summary.md" "$@" bash "${script}" > "${root}/run.log" 2>&1
  rc=$?
}
calls() { grep -c -- "^$1" "${root}/gh-calls.log" 2>/dev/null || true; }
check() {
  if [[ "$2" == "0" ]]; then echo "ok   - $1"; else
    echo "FAIL - $1"; cat "${root}/run.log"; cat "${root}/gh-calls.log" 2>/dev/null; failures=$((failures + 1)); fi
}
t() { local name="$1"; shift; if "$@"; then check "${name}" 0; else check "${name}" 1; fi; }

# Publish: label missing, two older issues open; the label is created and both are closed with a link.
reset
printf 'bug\n' > "${root}/labels.txt"
printf '40\n41\n' > "${root}/open.txt"
run env
t "publish exits 0" [ "${rc}" -eq 0 ]
t "label created when missing" [ "$(calls 'label create repo-health')" = "1" ]
t "issue opened with the title from line 1 and the label" grep -qF -- "issue create --repo acme-co/acme-orders-web --title Repo health: acme-orders-web (69/100) --label repo-health --body-file ${root}/report.md" "${root}/gh-calls.log"
t "one comment per .md detail file" [ "$(calls 'issue comment')" = "2" ]
t "comments in file-name order" bash -c "grep '^issue comment' '${root}/gh-calls.log' | head -n 1 | grep -q 01-documentation.md"
t "previous issues listed by the github-actions app and the label" grep -qF -- "issue list --repo acme-co/acme-orders-web --state open --author app/github-actions --label repo-health" "${root}/gh-calls.log"
t "both previous issues closed" [ "$(calls 'issue close')" = "2" ]
t "close comment links the new issue" grep -qF -- "issue close 40 --repo acme-co/acme-orders-web --comment Superseded by https://github.com/acme-co/acme-orders-web/issues/42" "${root}/gh-calls.log"
t "close happens after the comments" bash -c "[ \$(grep -n '^issue close' '${root}/gh-calls.log' | head -n1 | cut -d: -f1) -gt \$(grep -n '^issue comment' '${root}/gh-calls.log' | tail -n1 | cut -d: -f1) ]"
t "outputs title and issue-url" bash -c "grep -qx 'Repo health: acme-orders-web (69/100)' '${root}/out' && grep -qx 'issue-url=https://github.com/acme-co/acme-orders-web/issues/42' '${root}/out'"

# Label present: not created again. The new issue in the open list is never closed.
reset
printf 'bug\nrepo-health\n' > "${root}/labels.txt"
printf '42\n' > "${root}/open.txt"
run env
t "existing label is not recreated" [ "$(calls 'label create')" = "0" ]
t "the new issue is not closed" [ "$(calls 'issue close')" = "0" ]

# close-previous false: no list, no close.
reset
printf 'repo-health\n' > "${root}/labels.txt"
printf '40\n' > "${root}/open.txt"
run env CLOSE_PREVIOUS=false
t "close-previous false lists and closes nothing" bash -c "[ \$(grep -c '^issue list' '${root}/gh-calls.log') = 0 ] && [ \$(grep -c '^issue close' '${root}/gh-calls.log') = 0 ]"

# Dry run: the report and details go to the job summary; gh is never called.
reset
run env DRY_RUN=true
t "dry run exits 0" [ "${rc}" -eq 0 ]
t "dry run calls no gh" [ ! -e "${root}/gh-calls.log" ]
t "dry run writes the report and details to the summary" bash -c "grep -q 'Overall score: 69/100' '${root}/summary.md' && grep -q '^## CI' '${root}/summary.md'"
t "dry run outputs the title" grep -qx 'Repo health: acme-orders-web (69/100)' "${root}/out"

# Only scheduled and manual runs publish; every other event is a dry run with no gh call.
for event in schedule workflow_dispatch; do
  reset; printf 'repo-health\n' > "${root}/labels.txt"
  run env EVENT_NAME="${event}"
  t "${event} publishes" bash -c "[ ${rc} -eq 0 ] && [ \$(grep -c '^issue create' '${root}/gh-calls.log') = 1 ] && grep -qx 'dry-run=false' '${root}/out'"
done
for event in pull_request pull_request_target merge_group workflow_run push issue_comment release ""; do
  reset
  run env EVENT_NAME="${event}"
  t "event '${event}' is a dry run with no gh call" bash -c "[ ${rc} -eq 0 ] && [ ! -e '${root}/gh-calls.log' ] && grep -qx 'dry-run=true' '${root}/out' && grep -q 'Overall score' '${root}/summary.md'"
done

# Details folder: inside DETAILS_ROOT, no symbolic link on any folder of the path.
reset; printf 'repo-health\n' > "${root}/labels.txt"
mkdir -p "${root}/ws/a/b"; printf '## A\n' > "${root}/ws/a/b/01-a.md"
run env DETAILS_ROOT="${root}/ws" DETAILS_DIR="${root}/ws/a/b"
t "a real nested details folder is posted" bash -c "[ ${rc} -eq 0 ] && [ \$(grep -c '^issue comment' '${root}/gh-calls.log') = 1 ]"
reset; rm -rf "${root}/ws" "${root}/elsewhere"; mkdir -p "${root}/ws" "${root}/elsewhere/b"; printf 'secret\n' > "${root}/elsewhere/b/01-x.md"
ln -s "${root}/elsewhere" "${root}/ws/a"
run env DETAILS_ROOT="${root}/ws" DETAILS_DIR="${root}/ws/a/b"
t "a symbolic link in a middle folder is refused before any gh call" bash -c "[ ${rc} -ne 0 ] && [ ! -e '${root}/gh-calls.log' ]"
reset; rm -rf "${root}/ws"; mkdir -p "${root}/ws"; ln -s "${root}/elsewhere/b" "${root}/ws/d"
run env DETAILS_ROOT="${root}/ws" DETAILS_DIR="${root}/ws/d"
t "a symbolic link as the last folder is refused" [ "${rc}" -ne 0 ]
reset
run env DETAILS_ROOT="${root}/ws" DETAILS_DIR="${root}/elsewhere/b"
t "a details folder outside the root is refused" [ "${rc}" -ne 0 ]
reset
run env DETAILS_ROOT="${root}/ws" DETAILS_DIR="${root}/ws/../elsewhere/b"
t "a details folder with .. is refused" [ "${rc}" -ne 0 ]

# The title is data: shell syntax in line 1 reaches gh as one argument and runs nothing.
reset
printf '# $(touch %s/pwned) `id` "x"\n' "${root}" > "${root}/report.md"
printf 'repo-health\n' > "${root}/labels.txt"
run env
t "shell syntax in the title is not run" [ ! -e "${root}/pwned" ]
t "shell syntax in the title is passed literally" grep -qF -- "--title \$(touch ${root}/pwned) \`id\` \"x\" --label" "${root}/gh-calls.log"

# A title line without text falls back to a fixed title; missing details folder means no comments.
reset
printf '#\n\nbody\n' > "${root}/report.md"
rm -rf "${root}/details"
printf 'repo-health\n' > "${root}/labels.txt"
run env
t "empty title falls back" grep -qF -- "--title Repo health report --label" "${root}/gh-calls.log"
t "no details folder means no comments" [ "$(calls 'issue comment')" = "0" ]

# Report checks: missing, empty and too large fail before any gh call.
reset; rm -f "${root}/report.md"; run env
t "missing report fails" [ "${rc}" -ne 0 ]
reset; : > "${root}/report.md"; run env
t "empty report fails" [ "${rc}" -ne 0 ]
reset; head -c 60001 /dev/zero | tr '\0' 'a' > "${root}/report.md"; run env
t "report over 60000 bytes fails without a gh call" bash -c "[ ${rc} -ne 0 ] && [ ! -e '${root}/gh-calls.log' ]"

if [[ "${failures}" -ne 0 ]]; then echo "${failures} failure(s)"; exit 1; fi
echo "all publish-repo-health.sh tests passed"
