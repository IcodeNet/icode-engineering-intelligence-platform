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
      if [[ "${seg[0]}" == '!' ]]; then ! "${seg[@]:1}" > /dev/null || ok=1; else "${seg[@]}" > /dev/null || ok=1; fi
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
t "the page cap stops the search with a warning" ! grep -q 'page=3' "${root}/gh-calls.log" '&&' grep -q 'read 2 page(s)' "${root}/out.log" '&&' grep -q 'duplicate issue is possible' "${root}/out.log"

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

# Titles, long messages, bidi controls and trusted authors.
reset
long="$(head -c 70000 /dev/zero | tr '\0' 'x')"
tl="$(head -c 400 /dev/zero | tr '\0' 'T')"
jq -n --arg long "${long}" --arg tl "${tl}" '{findings: [
  {severity: "Major", Rule: "Long", Message: $long, File: "src/A.cs", Line: 1, Fingerprint: "long0001", status: "new"},
  {severity: "Major", Rule: "Amp", Message: ($long | gsub("x"; "&")), File: "src/B.cs", Line: 1, Fingerprint: "long0002", status: "new"},
  {severity: "Major", Rule: "Multi\nLine", Message: "m", File: "src/@C.cs\u2028x\u202ey", Line: 1, Fingerprint: "title001", status: "new"},
  {severity: "Major", Rule: $tl, Message: "m![img](http://example.test/i.png)", File: "src/D.cs", Line: 1, Fingerprint: "title002", status: "new"}]}' > "${root}/long.json"
run --repo acme-co/acme-orders-web --findings "${root}/long.json"
t "a long message keeps every body under 60,000 characters and says it was cut" [ ${rc} -eq 0 ] '&&' [ "$(jq -s '[.[] | select(.title | startswith("EIP: Long") or startswith("EIP: Amp")) | .body | length] | max' "${root}/payloads.log")" -lt 60000 ] '&&' jq -e -s '.[0].body | contains("[message cut]")' "${root}/payloads.log"
t "a title has no newline, is at most 256 characters and is escaped" jq -e -s 'all(.[]; (.title | length) <= 256 and (.title | test("[\n\r\u2028\u2029\u202e]") | not)) and ([.[] | select(.title | contains("Multi"))][0].title | contains("&#64;C.cs") and contains("Multi Line"))' "${root}/payloads.log"
t "a title over 250 characters is cut" jq -e -s '[.[] | select(.title | startswith("EIP: TTT"))][0].title | length == 250' "${root}/payloads.log"
t "a bidi control is removed from the body" bash -c "! grep -q \$'\xe2\x80\xae' '${root}/payloads.log'"
t "an image is neutralised" jq -e -s '[.[] | select(.title | startswith("EIP: TTT"))][0].body | contains("&#91;img&#93;") and (contains("![") | not)' "${root}/payloads.log"

reset
cat > "${root}/page-1.json" <<'JSON'
[{"number": 1, "user": {"login": "someone-else"}, "body": "<!-- eip-fingerprint: bbbb2222 -->"},
 {"number": 2, "user": {"login": "Github-Actions[bot]"}, "body": "<!-- eip-fingerprint: v2aaaa -->"}]
JSON
run --repo acme-co/acme-orders-web --findings "${root}/findings.json" --trusted-author 'github-actions[bot]'
t "trusted author: a marker from another author does not suppress, one from the author does" [ ${rc} -eq 0 ] '&&' [ "$(posts)" = "2" ] '&&' grep -q 'bbbb2222' "${root}/payloads.log" '&&' ! grep -q 'v2aaaa' "${root}/payloads.log"
reset
cat > "${root}/page-1.json" <<'JSON'
[{"number": 1, "user": {"login": "someone-else"}, "body": "<!-- eip-fingerprint: bbbb2222 -->"}]
JSON
run --repo acme-co/acme-orders-web --findings "${root}/findings.json"
t "no trusted author: any author's marker counts" [ "$(posts)" = "2" ]
reset
echo '[1, 2]' > "${root}/page-1.json"
run --repo acme-co/acme-orders-web --findings "${root}/findings.json"
t "an entry that is not an issue prints a message, exits 1 and creates nothing" [ ${rc} -eq 1 ] '&&' [ "$(posts)" = "0" ] '&&' grep -q 'not an issue' "${root}/out.log"

# The fingerprint is at most 128 characters: 128 is created, 129 is skipped with a warning, and a 128-character marker in an existing issue dedupes.
reset
fp128="$(printf 'a%.0s' $(seq 1 128))"
fp129="${fp128}a"
jq -n --arg a "${fp128}" --arg b "${fp129}" '{findings: [
  {severity: "Major", Rule: "Edge", Message: "128", File: "src/A.cs", Line: 1, Fingerprint: $a, status: "new"},
  {severity: "Major", Rule: "TooLong", Message: "129", File: "src/B.cs", Line: 1, Fingerprint: $b, status: "new"}]}' > "${root}/fplen.json"
run --repo acme-co/acme-orders-web --findings "${root}/fplen.json"
t "a 128-character fingerprint is created and a 129-character one is skipped with a warning" [ ${rc} -eq 0 ] '&&' [ "$(posts)" = "1" ] '&&' grep -q "eip-fingerprint: ${fp128} -->" "${root}/payloads.log" '&&' grep -q 'without a usable fingerprint skipped: TooLong' "${root}/out.log"
reset
jq -n --arg a "${fp128}" '[{number: 1, body: ("<!-- eip-fingerprint: " + $a + " -->")}]' > "${root}/page-1.json"
run --repo acme-co/acme-orders-web --findings "${root}/fplen.json"
t "an existing issue with a 128-character marker suppresses the finding" [ ${rc} -eq 0 ] '&&' [ "$(posts)" = "0" ]

# Usage errors and a malformed findings file: exit 2 and no gh call.
reset
bad_cases=(
  "no repo|"
  "repo without name|--repo acme-co"
  "repo with dots|--repo ../etc/passwd"
  "repo with extra part|--repo acme-co/acme-orders-web/extra"
  "repo with space|--repo a b/c"
  "unknown severity|--repo acme-co/x --min-severity High"
  "cap not a number|--repo acme-co/x --max-issues many"
  "label with slash|--repo acme-co/x --label a/b"
  "label with ampersand|--repo acme-co/x --label a&state=open"
  "label with hash|--repo acme-co/x --label a#b"
  "label with space|--repo acme-co/x --label a b"
  "label with percent|--repo acme-co/x --label a%20b"
  "author with slash|--repo acme-co/x --trusted-author a/b"
  "unknown option|--repo acme-co/x --bogus"
)
for case in "${bad_cases[@]}"; do
  IFS='|' read -r -a parts <<< "${case}"
  IFS=' ' read -r -a args <<< "${parts[1]:-}"
  # "repo with space" keeps the space inside one argument.
  [[ "${parts[0]}" == "repo with space" ]] && args=(--repo "a b/c")
  [[ "${parts[0]}" == "label with space" ]] && args=(--repo acme-co/x --label "a b")
  run "${args[@]}" --findings "${root}/findings.json"
  t "usage error exits 2: ${parts[0]}" [ ${rc} -eq 2 ]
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
