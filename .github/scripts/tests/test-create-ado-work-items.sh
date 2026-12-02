#!/usr/bin/env bash
# Offline test for create-ado-work-items.sh with a stubbed az: the status and severity filters, suppressed findings,
# the fingerprint tag, idempotency, dry run (no az call), HTML escaping, scope flags, failures and usage errors.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../create-ado-work-items.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
mkdir -p "${root}/bin"

# The stub records every call (one line per argument list) and answers `az boards query` from ${root}/existing:
# a line "<fingerprint> <id>" makes the query for that tag return the id. EIP_STUB_FAIL=create|query makes that command fail.
cat > "${root}/bin/az" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "${STUB_DIR}/az-calls.log"
if [[ "$1 $2" == "boards query" ]]; then
  [[ "${EIP_STUB_FAIL:-}" == "query" ]] && exit 1
  none() { [[ -n "${EIP_STUB_NONE:-}" ]] && echo None; }
  while read -r fp id; do
    [[ -n "${fp}" && "$*" == *"eip-fp-${fp}'"* ]] && { echo "${id}"; exit 0; }
  done < "${STUB_DIR}/existing"
  none
  exit 0
fi
if [[ "$1 $2 $3" == "boards work-item create" ]]; then
  [[ "${EIP_STUB_FAIL:-}" == "create" ]] && exit 1
  exit 0
fi
exit 3
STUB
chmod +x "${root}/bin/az"

cat > "${root}/findings.json" <<'JSON'
{
  "schemaVersion": "1.4",
  "findings": [
    {"Id": "a", "severity": "Blocker", "Rule": "SecretScan", "Message": "Key in <config> & more", "File": "src/Orders.cs", "Line": 12, "Suggestion": "Use a vault", "Fingerprint": "aaaa1111", "status": "new", "IsSuppressed": false},
    {"Id": "b", "severity": "Major", "Rule": "PrRisk-Hotspot", "Message": "Hotspot", "File": "src/Cart.cs", "Line": 0, "Suggestion": null, "Fingerprint": "bbbb2222", "status": "new", "IsSuppressed": false},
    {"Id": "c", "severity": "Major", "Rule": "Architecture", "Message": "Existing finding", "File": "src/Old.cs", "Line": 3, "Fingerprint": "cccc3333", "status": "existing", "IsSuppressed": false},
    {"Id": "d", "severity": "Blocker", "Rule": "SecretScan", "Message": "Suppressed", "File": "src/Fake.cs", "Line": 1, "Fingerprint": "dddd4444", "status": "new", "IsSuppressed": true},
    {"Id": "e", "severity": "Minor", "Rule": "Style", "Message": "Below the minimum", "File": "src/Ui.cs", "Line": 5, "Fingerprint": "eeee5555", "status": "new", "IsSuppressed": false},
    {"Id": "f", "severity": "Major", "Rule": "PrRisk-Hotspot", "Message": "Duplicate fingerprint", "File": "src/Cart.cs", "Line": 9, "Fingerprint": "bbbb2222", "status": "new", "IsSuppressed": false},
    {"Id": "g", "severity": "Major", "Rule": "NoStatus", "Message": "Older file without status", "File": "", "Line": null, "Fingerprint": "gggg7777", "IsSuppressed": false},
    {"Id": "h", "severity": "Major", "Rule": "BadFp", "Message": "Quote in fingerprint", "File": "x", "Line": 1, "Fingerprint": "x' OR 1=1 --", "status": "new", "IsSuppressed": false}
  ]
}
JSON

reset() { rm -f "${root}/az-calls.log"; : > "${root}/existing"; }
run() { PATH="${root}/bin:${PATH}" STUB_DIR="${root}" bash "${script}" "$@" > "${root}/out.log" 2>&1; rc=$?; }
calls() { grep -c "$1" "${root}/az-calls.log" 2>/dev/null || true; }
check() { if [[ "$2" == "0" ]]; then echo "ok   - $1"; else echo "FAIL - $1"; cat "${root}/out.log"; cat "${root}/az-calls.log" 2>/dev/null; failures=$((failures + 1)); fi; }

# Default run: new, active, Major or above, once per fingerprint. a, b and g qualify; c (existing), d (suppressed),
# e (Minor), f (duplicate fingerprint) and h (unusable fingerprint) do not.
reset
run --findings "${root}/findings.json"
[[ ${rc} -eq 0 && "$(calls 'boards work-item create')" == "3" && "$(calls 'boards query')" == "3" ]]
check "creates one work item for each new, active finding at or above Major" $?
grep -q 'eip-fp-aaaa1111' "${root}/az-calls.log" && grep -q 'eip-fp-bbbb2222' "${root}/az-calls.log" && grep -q 'eip-fp-gggg7777' "${root}/az-calls.log" \
  && ! grep -q 'cccc3333\|dddd4444\|eeee5555' "${root}/az-calls.log"
check "existing, suppressed and below-minimum findings create nothing; a missing status counts as new" $?
grep -q 'System.Tags=eip; eip-fp-aaaa1111' "${root}/az-calls.log" && grep -q -- '--type Bug' "${root}/az-calls.log" && grep -q -- '--title EIP: SecretScan in src/Orders.cs' "${root}/az-calls.log"
check "the work item has the eip tags, the type and a title with rule and file" $?
grep -q 'Key in &lt;config&gt; &amp; more' "${root}/az-calls.log" && grep -q 'Suggestion: Use a vault' "${root}/az-calls.log" && grep -q 'Suggestion: n/a' "${root}/az-calls.log"
check "the description is HTML-escaped and carries the suggestion" $?
grep -q 'EIP: NoStatus in PR' "${root}/az-calls.log"
check "a finding without a file is titled with PR" $?
grep -q '::warning::.*BadFp' "${root}/out.log" && ! grep -q "OR 1=1" "${root}/az-calls.log"
check "a fingerprint with other characters is skipped with a warning and never reaches az" $?
grep -q 'created 3, skipped 1 existing or duplicate, skipped 1 without a usable fingerprint, 0 with an unknown severity, 0 failed' "${root}/out.log"
check "the summary line counts created, duplicate and unusable fingerprints" $?

# Idempotent: every tag exists, so a second run creates nothing.
reset
printf 'aaaa1111 101\nbbbb2222 102\ngggg7777 103\n' > "${root}/existing"
run --findings "${root}/findings.json"
[[ ${rc} -eq 0 && "$(calls 'boards work-item create')" == "0" ]] && grep -q 'work item 101 carries eip-fp-aaaa1111' "${root}/out.log"
check "a finding whose fingerprint tag exists creates nothing (idempotent)" $?

# One tag exists: only the other two are created.
reset
printf 'bbbb2222 102\n' > "${root}/existing"
run --findings "${root}/findings.json"
[[ ${rc} -eq 0 && "$(calls 'boards work-item create')" == "2" ]]
check "only findings without an existing tag are created" $?

# Minimum severity.
reset
run --findings "${root}/findings.json" --min-severity Blocker
[[ ${rc} -eq 0 && "$(calls 'boards work-item create')" == "1" ]] && grep -q 'eip-fp-aaaa1111' "${root}/az-calls.log"
check "--min-severity Blocker creates only the Blocker" $?
reset
run --findings "${root}/findings.json" --min-severity Minor
[[ ${rc} -eq 0 && "$(calls 'boards work-item create')" == "4" ]]
check "--min-severity Minor adds the Minor finding" $?

# Dry run: nothing is sent to az and the candidates are listed.
reset
run --findings "${root}/findings.json" --dry-run
[[ ${rc} -eq 0 && ! -f "${root}/az-calls.log" ]] && grep -q 'would create Bug: EIP: SecretScan in src/Orders.cs \[eip-fp-aaaa1111\]' "${root}/out.log" && grep -q 'would create 3' "${root}/out.log"
check "--dry-run lists the work items and calls no az command" $?

# Scope flags and type.
reset
run --findings "${root}/findings.json" --min-severity Blocker --org-url https://dev.azure.com/acme-co --project acme-orders --type Issue --pr-url 'https://example.invalid/acme-co/acme-orders-web/pull/7'
grep -q 'boards query --org https://dev.azure.com/acme-co --project acme-orders' "${root}/az-calls.log" \
  && grep -q 'boards work-item create --org https://dev.azure.com/acme-co --project acme-orders --type Issue' "${root}/az-calls.log" \
  && grep -q 'PR: https://example.invalid/acme-co/acme-orders-web/pull/7' "${root}/az-calls.log"
check "--org-url, --project, --type and --pr-url reach az" $?

# Failures: a failing create is counted, the run goes on and the exit code is 1.
reset
EIP_STUB_FAIL=create run --findings "${root}/findings.json"
[[ ${rc} -eq 1 && "$(calls 'boards work-item create')" == "3" ]] && grep -q '3 failed' "${root}/out.log"
check "a failing az create exits 1 after trying every finding" $?
reset
EIP_STUB_FAIL=query run --findings "${root}/findings.json"
[[ ${rc} -eq 1 && "$(calls 'boards work-item create')" == "0" ]]
check "a failing az query creates nothing (no duplicate on doubt) and exits 1" $?


# FingerprintV2 is the dedupe key: a second run whose finding moved to another line (a new Fingerprint, the same
# FingerprintV2) creates nothing.
reset
cat > "${root}/run1.json" <<'JSON'
{"findings":[{"severity":"Major","Rule":"Architecture","Message":"m","File":"src/A.cs","Line":10,"Fingerprint":"v1line10","FingerprintV2":"v2stable1","status":"new","IsSuppressed":false}]}
JSON
sed 's/"Line":10/"Line":14/; s/v1line10/v1line14/' "${root}/run1.json" > "${root}/run2.json"
run --findings "${root}/run1.json"
grep -q 'System.Tags=eip; eip-fp-v2stable1' "${root}/az-calls.log" && ! grep -q 'v1line' "${root}/az-calls.log" && [[ "$(calls 'boards work-item create')" == "1" ]]
check "the tag and the query use FingerprintV2, not the line-dependent Fingerprint" $?
printf 'v2stable1 201\n' > "${root}/existing"
run --findings "${root}/run2.json"
[[ ${rc} -eq 0 && "$(calls 'boards work-item create')" == "1" ]] && grep -q 'work item 201 carries eip-fp-v2stable1' "${root}/out.log"
check "a second run that differs only in Line creates nothing" $?

# A file without FingerprintV2 falls back to Fingerprint.
reset
sed 's/"FingerprintV2":"v2stable1",//' "${root}/run1.json" > "${root}/v1only.json"
run --findings "${root}/v1only.json"
grep -q 'eip-fp-v1line10' "${root}/az-calls.log"
check "without FingerprintV2 the Fingerprint is the key" $?

# Control characters in Rule and File never start a workflow command or break a title.
reset
printf '%s' '{"findings":[{"severity":"Major","Rule":"Evil\n::error::injected","Message":"line1\nline2","File":"a\r\n::add-mask::x.cs","Line":1,"Fingerprint":"ctrl0001","status":"new","IsSuppressed":false},{"severity":"Major","Rule":"Bad\n::error::injected2","Message":"m","File":"f","Fingerprint":"bad fp","status":"new","IsSuppressed":false}]}' > "${root}/ctrl.json"
run --findings "${root}/ctrl.json"
! grep -q '^::error::injected\|^::add-mask::\|^::error::injected2' "${root}/out.log" && [[ "$(wc -l < "${root}/az-calls.log")" == "2" ]] \
  && grep -q -- '--title EIP: Evil ::error::injected in a  ::add-mask::x.cs' "${root}/az-calls.log" && grep -q '::warning::.*Bad ::error::injected2' "${root}/out.log"
check "a newline in Rule or File is replaced by a space in the title and in log lines" $?

# Missing or unknown severity is counted and reported.
reset
printf '%s' '{"findings":[{"Rule":"NoSev","Message":"m","File":"f","Fingerprint":"nosev001","status":"new","IsSuppressed":false},{"severity":"Critical","Rule":"Odd","Message":"m","File":"f","Fingerprint":"odd00001","status":"new","IsSuppressed":false}]}' > "${root}/sev.json"
run --findings "${root}/sev.json"
[[ ${rc} -eq 0 && ! -f "${root}/az-calls.log" ]] && grep -q '::warning::2 new finding(s) with a missing or unknown severity' "${root}/out.log" && grep -q '2 with an unknown severity' "${root}/out.log"
check "findings with a missing or unknown severity are counted and reported" $?

# az prints None for an empty query result in some versions: no existing item.
reset
EIP_STUB_NONE=1 run --findings "${root}/run1.json"
[[ ${rc} -eq 0 && "$(calls 'boards work-item create')" == "1" ]]
check "a query result of None means no existing work item" $?

# Nothing to do and usage errors.
reset
printf '{"findings":[]}' > "${root}/empty.json"
run --findings "${root}/empty.json"
[[ ${rc} -eq 0 && ! -f "${root}/az-calls.log" ]] && grep -q 'created 0' "${root}/out.log"
check "an empty findings array is a no-op" $?
run --findings "${root}/missing.json"
[[ ${rc} -eq 2 ]]
check "a missing findings file exits 2" $?
printf 'not json' > "${root}/bad.json"
run --findings "${root}/bad.json"
[[ ${rc} -eq 2 ]]
check "an unreadable findings file exits 2" $?
run --findings "${root}/findings.json" --min-severity Critical
[[ ${rc} -eq 2 ]]
check "an unknown severity exits 2" $?
run --nope
[[ ${rc} -eq 2 ]]
check "an unknown argument exits 2" $?
run --help
[[ ${rc} -eq 0 ]] && grep -q 'Usage:' "${root}/out.log"
check "--help prints the usage" $?

if [[ ${failures} -ne 0 ]]; then echo "${failures} check(s) failed"; exit 1; fi
echo "all checks passed"
