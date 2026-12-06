#!/usr/bin/env bash
# Offline test for write-action-outputs.sh: values from run-summary.json (false is kept), artefact paths
# only for files the host wrote, and empty values with a warning when there is no readable summary.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../write-action-outputs.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0

run() { : > "${root}/gh-output"; EIP_OUTPUT="${root}/out" GITHUB_OUTPUT="${root}/gh-output" bash "${script}" > "${root}/out.log" 2>&1; rc=$?; }
check() { if [[ "$2" == "0" ]]; then echo "ok   - $1"; else echo "FAIL - $1"; cat "${root}/out.log" "${root}/gh-output"; failures=$((failures + 1)); fi; }

mkdir -p "${root}/out"
printf '{"GatePassed":false,"ActiveFindings":3,"PrRiskMetrics":{"RiskTier":"High"}}' > "${root}/out/run-summary.json"
echo '{}' > "${root}/out/findings.json"
echo '{"schemaVersion":"1.0"}' > "${root}/out/dashboard-record.json"
run
grep -qx 'gate-passed=false' "${root}/gh-output" && grep -qx 'risk-tier=High' "${root}/gh-output" && grep -qx 'active-findings=3' "${root}/gh-output" \
  && grep -qx "findings-path=${root}/out/findings.json" "${root}/gh-output" && grep -qx "run-summary-path=${root}/out/run-summary.json" "${root}/gh-output" \
  && grep -qx "dashboard-record-path=${root}/out/dashboard-record.json" "${root}/gh-output" \
  && grep -qx 'sarif-path=' "${root}/gh-output" && grep -qx 'report-path=' "${root}/gh-output"
check "values come from run-summary.json and missing artefacts have empty paths" $?
grep -q '^::warning::.*results.sarif' "${root}/out.log"
check "a missing artefact is a warning" $?

printf 'not json' > "${root}/out/run-summary.json"
run
[[ ${rc} -eq 0 ]] && grep -qx 'gate-passed=' "${root}/gh-output" && grep -qx 'active-findings=' "${root}/gh-output" && grep -q 'No readable run-summary.json' "${root}/out.log"
check "an unreadable summary leaves the values empty" $?

rm -rf "${root}/out"; mkdir "${root}/out"
run
[[ ${rc} -eq 0 ]] && grep -qx 'findings-path=' "${root}/gh-output" && grep -qx 'dashboard-record-path=' "${root}/gh-output" && grep -qx "output-dir=${root}/out" "${root}/gh-output"
check "an empty output directory gives empty paths" $?

# Invalid values are blanked with a warning and never reach GITHUB_OUTPUT as extra lines.
mkdir -p "${root}/out"
printf '{"GatePassed":"maybe","ActiveFindings":-1,"PrRiskMetrics":{"RiskTier":"Critical"}}' > "${root}/out/run-summary.json"
run
[[ ${rc} -eq 0 ]] && grep -qx 'gate-passed=' "${root}/gh-output" && grep -qx 'risk-tier=' "${root}/gh-output" && grep -qx 'active-findings=' "${root}/gh-output" \
  && [[ "$(grep -c '^::warning::run-summary.json has an unexpected' "${root}/out.log")" == "3" ]]
check "an unknown tier, gate value and a negative count are blanked with a warning each" $?

printf '{"GatePassed":true,"ActiveFindings":"1\\nrisk-tier=High","PrRiskMetrics":{"RiskTier":"Low\\ngate-passed=true"}}' > "${root}/out/run-summary.json"
run
[[ ${rc} -eq 0 ]] && [[ "$(grep -c '^risk-tier=' "${root}/gh-output")" == "1" ]] && [[ "$(grep -c '^gate-passed=' "${root}/gh-output")" == "1" ]] \
  && grep -qx 'risk-tier=' "${root}/gh-output" && grep -qx 'active-findings=' "${root}/gh-output" && grep -qx 'gate-passed=true' "${root}/gh-output"
check "a value with a line break cannot inject an output" $?

printf '{"GatePassed":true,"ActiveFindings":0,"Trend":{"RiskTier":"Medium"}}' > "${root}/out/run-summary.json"
run
grep -qx 'gate-passed=true' "${root}/gh-output" && grep -qx 'risk-tier=Medium' "${root}/gh-output" && grep -qx 'active-findings=0' "${root}/gh-output"
check "true, zero and the trend tier are accepted" $?

if [[ ${failures} -ne 0 ]]; then echo "${failures} failure(s)"; exit 1; fi
echo "all passed"
