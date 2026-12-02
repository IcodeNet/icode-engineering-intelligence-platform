#!/usr/bin/env bash
# Offline test for tools/integrations/findings-to-issues.sh and findings-to-boards.sh with a stubbed gh and az: the
# status, suppressed and severity filters, the fingerprint marker dedupe (open and closed issues, pagination, the page
# cap), the cap per run, dry run (no gh call), escaping, argument validation, a malformed findings file and failures.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
issues="${here}/../../../tools/integrations/findings-to-issues.sh"
boards="${here}/../../../tools/integrations/findings-to-boards.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
mkdir -p "${root}/bin"

# The stub gh logs each call. `gh api repos/<repo>/issues?...page=N` prints ${STUB_DIR}/page-N.json (or []). A POST logs
# its argument list and its stdin (one JSON object per line in payloads.log). GH_STUB_FAIL=read|create makes that call fail.
cat > "${root}/bin/gh" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "${STUB_DIR}/gh-calls.log"
if [[ "$*" == *"--method POST"* ]]; then
  [[ "${GH_STUB_FAIL:-}" == "create" ]] && exit 1
  tr -d '\n' >> "${STUB_DIR}/payloads.log"; echo >> "${STUB_DIR}/payloads.log"
  exit 0
fi
if [[ "$1" == "api" ]]; then
  [[ "${GH_STUB_FAIL:-}" == "read" ]] && exit 1
  page="${2##*page=}"
  if [[ -f "${STUB_DIR}/page-${page}.json" ]]; then cat "${STUB_DIR}/page-${page}.json"; else echo '[]'; fi
  exit 0
fi
exit 3
STUB
cat > "${root}/bin/az" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "${STUB_DIR}/az-calls.log"
[[ "$1 $2" == "boards query" ]] && exit 0
[[ "$1 $2 $3" == "boards work-item create" ]] && exit 0
exit 3
STUB
chmod +x "${root}/bin/gh" "${root}/bin/az"

cat > "${root}/findings.json" <<'JSON'
{
  "schemaVersion": "1.4",
  "findings": [
    {"Id": "a", "severity": "Blocker", "Rule": "SecretScan", "Message": "Key in <config> & more, ping @acme-bot and @&#111;name, [x](http://example.test) see #12", "File": "src/Orders.cs", "Line": 12, "Suggestion": "Use a vault -->", "Fingerprint": "aaaa1111", "FingerprintV2": "v2aaaa", "status": "new", "IsSuppressed": false},
    {"Id": "b", "severity": "Major", "Rule": "PrRisk-Hotspot", "Message": "Hotspot", "File": "src/Cart.cs", "Line": 0, "Suggestion": null, "Fingerprint": "bbbb2222", "status": "new", "IsSuppressed": false},
    {"Id": "c", "severity": "Major", "Rule": "Architecture", "Message": "Existing finding", "File": "src/Old.cs", "Line": 3, "Fingerprint": "cccc3333", "status": "existing", "IsSuppressed": false},
    {"Id": "d", "severity": "Blocker", "Rule": "SecretScan", "Message": "Suppressed", "File": "src/Fake.cs", "Line": 1, "Fingerprint": "dddd4444", "status": "new", "IsSuppressed": true},
    {"Id": "e", "severity": "Minor", "Rule": "Style", "Message": "Below the minimum", "File": "src/Ui.cs", "Line": 5, "Fingerprint": "eeee5555", "status": "new", "IsSuppressed": false},
    {"Id": "f", "severity": "Major", "Rule": "PrRisk-Hotspot", "Message": "Duplicate fingerprint", "File": "src/Cart.cs", "Line": 9, "Fingerprint": "bbbb2222", "status": "new", "IsSuppressed": false},
    {"Id": "g", "severity": "major", "Rule": "NoStatus", "Message": "Older file without status", "File": "", "Line": null, "Fingerprint": "gggg7777", "IsSuppressed": false},
    {"Id": "h", "severity": "Major", "Rule": "BadFp", "Message": "Marker in fingerprint", "File": "x", "Line": 1, "Fingerprint": "x --> <b>", "status": "new", "IsSuppressed": false},
    {"Id": "i", "severity": "Weird", "Rule": "Odd", "Message": "Unknown severity", "File": "x", "Line": 1, "Fingerprint": "iiii9999", "status": "new", "IsSuppressed": false}
  ]
}
JSON

reset() { rm -f "${root}"/gh-calls.log "${root}"/az-calls.log "${root}"/payloads.log "${root}"/page-*.json; }
# t <name> <command...> [&& <command...>]...: every segment must succeed; a segment may start with ! to negate it.
t() {
  local name="$1" ok=0 a seg=(); shift
  for a in "$@" '&&'; do
    if [[ "${a}" == '&&' ]]; then
      if [[ "${seg[0]}" == '!' ]]; then ! "${seg[@]:1}" || ok=1; else "${seg[@]}" || ok=1; fi
      seg=()
    else
      seg+=("${a}")
    fi
  done
  check "${name}" "${ok}"
}
run() { PATH="${root}/bin:${PATH}" STUB_DIR="${root}" bash "${issues}" "$@" > "${root}/out.log" 2>&1; rc=$?; }
posts() { grep -c -- '--method POST' "${root}/gh-calls.log" 2>/dev/null || true; }
check() { if [[ "$2" == "0" ]]; then echo "ok   - $1"; else echo "FAIL - $1"; cat "${root}/out.log"; cat "${root}/gh-calls.log" 2>/dev/null; failures=$((failures + 1)); fi; }

# Default run: new, active, Major or above, once per fingerprint. a (V2 key), b and g (lowercase severity) qualify.
reset
run --repo acme-co/acme-orders-web --findings "${root}/findings.json"
t "default run creates three issues" [ ${rc} -eq 0 ] '&&' [ "$(posts)" = "3" ]
t "the dedupe search reads open and closed issues with the label" grep -q 'api repos/acme-co/acme-orders-web/issues?labels=eip&state=all&per_page=100&page=1' "${root}/gh-calls.log"
t "existing, suppressed, below-minimum, duplicate and unusable findings are not created" bash -c "! grep -q 'cccc3333\|dddd4444\|eeee5555\|iiii9999\|BadFp' '${root}/payloads.log'"
t "the V2 fingerprint is the marker" grep -q '<!-- eip-fingerprint: v2aaaa -->' "${root}/payloads.log"
t "the unknown severity is reported" grep -q '1 new finding(s) with a missing or unknown severity' "${root}/out.log"
t "the unusable fingerprint is reported" grep -q 'without a usable fingerprint skipped: BadFp' "${root}/out.log"
t "the payload carries the label" jq -e -s 'all(.[]; .labels == ["eip"])' "${root}/payloads.log" > /dev/null

# Escaping: no live mention, no character reference that survives, no HTML, link, cross-reference or marker injection.
body="$(jq -r -s '.[0].body' "${root}/payloads.log")"
t "ampersands are escaped first" bash -c "grep -qF '&amp;&#35;111;name' <<< \"\$1\"" _ "${body}"
t "@ becomes a character reference" bash -c "grep -qF '&#64;acme-bot' <<< \"\$1\" && ! grep -q '@' <<< \"\$1\"" _ "${body}"
t "angle brackets are escaped" bash -c "grep -qF '&lt;config&gt;' <<< \"\$1\" && ! grep -q '<config>' <<< \"\$1\"" _ "${body}"
t "links and issue references are neutralised" bash -c "grep -qF '&#91;x&#93;(http' <<< \"\$1\" && grep -qF '&#35;12' <<< \"\$1\"" _ "${body}"
t "a closing comment in the text cannot end the marker" bash -c "[ \$(grep -o -- '-->' <<< \"\$1\" | wc -l) -eq 1 ]" _ "${body}"

# Dedupe: open and closed issues that carry the marker are skipped; a pull request item is ignored.
reset
cat > "${root}/page-1.json" <<'JSON'
[{"number": 1, "state": "open", "body": "text\n<!-- eip-fingerprint: v2aaaa -->"},
 {"number": 2, "state": "closed", "body": "<!-- eip-fingerprint: bbbb2222 -->"},
 {"number": 3, "state": "open", "body": "<!-- eip-fingerprint: gggg7777 -->", "pull_request": {"url": "x"}},
 {"number": 4, "state": "open", "body": null}]
JSON
run --repo acme-co/acme-orders-web --findings "${root}/findings.json"
t "an open and a closed issue suppress their findings" [ ${rc} -eq 0 ] '&&' [ "$(posts)" = "1" ] '&&' grep -q 'gggg7777\|NoStatus' "${root}/payloads.log"
reset
run --repo acme-co/acme-orders-web --findings "${root}/findings.json"
cp "${root}/payloads.log" "${root}/first.log"
reset
# Second run: the first run's issues now exist.
jq -s '[to_entries[] | {number: (.key + 1), state: "open", body: .value.body}]' "${root}/first.log" > "${root}/page-1.json"
run --repo acme-co/acme-orders-web --findings "${root}/findings.json"
t "a second run creates nothing" [ ${rc} -eq 0 ] '&&' [ "$(posts)" = "0" ] '&&' grep -q 'created 0, skipped' "${root}/out.log"

# Pagination and its cap.
reset
jq -n '[range(0;100) | {number: ., body: "x"}]' > "${root}/page-1.json"
jq -n '[{number: 200, body: "<!-- eip-fingerprint: v2aaaa -->"}]' > "${root}/page-2.json"
run --repo acme-co/acme-orders-web --findings "${root}/findings.json"
t "a full page leads to the next page" grep -q 'page=2' "${root}/gh-calls.log" '&&' [ "$(posts)" = "2" ]
reset
jq -n '[range(0;100) | {number: ., body: "x"}]' > "${root}/page-1.json"
jq -n '[range(0;100) | {number: ., body: "x"}]' > "${root}/page-2.json"
run --repo acme-co/acme-orders-web --findings "${root}/findings.json" --max-pages 2
t "the page cap stops the search with a warning" ! grep -q 'page=3' "${root}/gh-calls.log" '&&' grep -q 'read 2 page(s)' "${root}/out.log"

# Cap per run.
reset
run --repo acme-co/acme-orders-web --findings "${root}/findings.json" --max-issues 2
t "the cap creates two and warns about the third" [ ${rc} -eq 0 ] '&&' [ "$(posts)" = "2" ] '&&' grep -q 'cap of 2 issue(s) per run was reached; 1 more' "${root}/out.log"
reset
run --repo acme-co/acme-orders-web --findings "${root}/findings.json" --max-issues 0
t "a cap of 0 creates nothing" [ "$(posts)" = "0" ] '&&' grep -q 'cap of 0' "${root}/out.log"

# Severity threshold.
reset
run --repo acme-co/acme-orders-web --findings "${root}/findings.json" --min-severity blocker
t "min-severity Blocker keeps one finding" [ "$(posts)" = "1" ]
reset
run --repo acme-co/acme-orders-web --findings "${root}/findings.json" --min-severity Minor --max-issues 50
t "min-severity Minor adds the Minor finding" [ "$(posts)" = "4" ]

# Dry run: no gh call at all.
reset
run --repo acme-co/acme-orders-web --findings "${root}/findings.json" --dry-run
t "dry run prints the issues and calls no gh" [ ${rc} -eq 0 ] '&&' [ ! -e "${root}/gh-calls.log" ] '&&' grep -q 'would create issue: EIP: SecretScan in src/Orders.cs \[v2aaaa\]' "${root}/out.log" '&&' grep -q 'would create 3' "${root}/out.log"

# Failures.
reset
GH_STUB_FAIL=read run --repo acme-co/acme-orders-web --findings "${root}/findings.json"
t "a failed search creates nothing and exits 1" [ ${rc} -eq 1 ] '&&' [ "$(posts)" = "0" ]
reset
echo '{"message": "Bad credentials"}' > "${root}/page-1.json"
run --repo acme-co/acme-orders-web --findings "${root}/findings.json"
t "a search answer that is not a list creates nothing and exits 1" [ ${rc} -eq 1 ] '&&' [ "$(posts)" = "0" ]
reset
GH_STUB_FAIL=create run --repo acme-co/acme-orders-web --findings "${root}/findings.json"
t "a failed create exits 1 and counts" [ ${rc} -eq 1 ] '&&' grep -q '3 failed' "${root}/out.log"

# Usage errors and a malformed findings file: exit 2 and no gh call.
reset
for bad in "" "--repo acme-co" "--repo ../etc/passwd" "--repo acme-co/acme-orders-web/extra" "--repo 'a b/c'" \
  "--repo acme-co/x --min-severity High" "--repo acme-co/x --max-issues many" "--repo acme-co/x --label a/b" "--repo acme-co/x --bogus"; do
  eval "run ${bad} --findings '${root}/findings.json'"
  t "usage error exits 2: ${bad:-no repo}" [ ${rc} -eq 2 ]
done
echo '{ not json' > "${root}/bad.json"
run --repo acme-co/acme-orders-web --findings "${root}/bad.json"
t "malformed JSON exits 2" [ ${rc} -eq 2 ] '&&' grep -q 'is not a findings.json' "${root}/out.log"
echo '{"findings": {"a": 1}}' > "${root}/bad2.json"
run --repo acme-co/acme-orders-web --findings "${root}/bad2.json"
t "findings that is not an array exits 2" [ ${rc} -eq 2 ]
run --repo acme-co/acme-orders-web --findings "${root}/missing.json"
t "a missing file exits 2" [ ${rc} -eq 2 ]
echo '{"findings": [1, null, "x"]}' > "${root}/odd.json"
run --repo acme-co/acme-orders-web --findings "${root}/odd.json"
t "non-object findings are ignored" [ ${rc} -eq 0 ] '&&' [ ! -e "${root}/gh-calls.log" ]
t "no gh call after a usage error" [ ! -e "${root}/gh-calls.log" ]

# The boards entry point runs create-ado-work-items.sh with the arguments unchanged.
reset
PATH="${root}/bin:${PATH}" STUB_DIR="${root}" bash "${boards}" --findings "${root}/findings.json" --min-severity Blocker --project acme-orders > "${root}/out.log" 2>&1; rc=$?
t "boards: status, severity and fingerprint filters of the wrapped script, scope passed on" [ ${rc} -eq 0 ] '&&' [ "$(grep -c 'boards work-item create' "${root}/az-calls.log")" = "1" ] '&&' grep -q -- '--project acme-orders' "${root}/az-calls.log"
reset
PATH="${root}/bin:${PATH}" STUB_DIR="${root}" bash "${boards}" --findings "${root}/findings.json" --dry-run > "${root}/out.log" 2>&1; rc=$?
t "boards: dry run calls no az" [ ${rc} -eq 0 ] '&&' [ ! -e "${root}/az-calls.log" ] '&&' grep -q 'would create Bug' "${root}/out.log"
PATH="${root}/bin:${PATH}" bash "${boards}" --bogus > "${root}/out.log" 2>&1; rc=$?
t "boards: the exit code of the wrapped script is kept" [ ${rc} -eq 2 ]
mkdir -p "${root}/lonely/tools/integrations"; cp "${boards}" "${root}/lonely/tools/integrations/"
bash "${root}/lonely/tools/integrations/findings-to-boards.sh" > "${root}/out.log" 2>&1; rc=$?
t "boards: a copy without the wrapped script exits 2" [ ${rc} -eq 2 ] '&&' grep -q 'not found' "${root}/out.log"

[[ ${failures} -eq 0 ]] || { echo "${failures} check(s) failed"; exit 1; }
echo "all checks passed"
