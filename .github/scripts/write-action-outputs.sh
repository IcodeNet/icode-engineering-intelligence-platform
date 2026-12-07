#!/usr/bin/env bash
# Writes the composite action's outputs from the Review Host's output directory: the gate result, risk tier,
# active finding count, merge risk level and the commit it covers from run-summary.json (the same values as the reusable workflow's outputs) and the path of
# each artefact the host wrote. A missing or unreadable run-summary.json is a warning and leaves the values empty.
# jq's // operator treats false as missing, so values are converted with tostring instead.
# Each value is checked before it is written, because a newline in a value would add outputs: risk-tier must be Low,
# Medium or High, gate-passed true or false, active-findings a non-negative integer, merge-risk Critical, High, Moderate,
# Low or Minimal, and merge-risk-sha a 40-character lower-case SHA (written only with a merge-risk). Any other value is a
# warning and the output stays empty. A missing MergeRisk (report.mergeRisk.enabled false) leaves both empty without a warning.
#
# Environment:
#   EIP_OUTPUT     the Review Host output directory (required)
#   GITHUB_OUTPUT  receives the outputs
set -euo pipefail

dir="${EIP_OUTPUT:?EIP_OUTPUT is required}"
out="${GITHUB_OUTPUT:-/dev/null}"
summary="${dir}/run-summary.json"

gate="" tier="" active="" merge_risk="" merge_risk_sha=""
if [[ -s "${summary}" ]] && jq -e . "${summary}" > /dev/null 2>&1; then
  gate="$(jq -r 'if .GatePassed == null then "" else (.GatePassed | tostring) end' "${summary}")"
  tier="$(jq -r '(.PrRiskMetrics.RiskTier // .Trend.RiskTier // "")' "${summary}")"
  active="$(jq -r 'if .ActiveFindings == null then "" else (.ActiveFindings | tostring) end' "${summary}")"
  merge_risk="$(jq -r '(.MergeRisk | if type == "object" then (.Level // "") else "" end) | tostring' "${summary}")"
  merge_risk_sha="$(jq -r '(.MergeRisk | if type == "object" then (.Sha // "") else "" end) | tostring' "${summary}")"
else
  echo "::warning::No readable run-summary.json; gate-passed, risk-tier, active-findings, merge-risk and merge-risk-sha are empty."
fi

if [[ -n "${tier}" && ! "${tier}" =~ ^(Low|Medium|High)$ ]]; then
  echo "::warning::run-summary.json has an unexpected risk tier; risk-tier is empty."
  tier=""
fi
if [[ -n "${gate}" && ! "${gate}" =~ ^(true|false)$ ]]; then
  echo "::warning::run-summary.json has an unexpected GatePassed value; gate-passed is empty."
  gate=""
fi
if [[ -n "${active}" && ! "${active}" =~ ^[0-9]+$ ]]; then
  echo "::warning::run-summary.json has an unexpected ActiveFindings value; active-findings is empty."
  active=""
fi

if [[ -n "${merge_risk}" && ! "${merge_risk}" =~ ^(Critical|High|Moderate|Low|Minimal)$ ]]; then
  echo "::warning::run-summary.json has an unexpected merge risk level; merge-risk and merge-risk-sha are empty."
  merge_risk=""
fi
if [[ -z "${merge_risk}" ]]; then
  merge_risk_sha=""
elif [[ -n "${merge_risk_sha}" && ! "${merge_risk_sha}" =~ ^[0-9a-f]{40}$ ]]; then
  echo "::warning::run-summary.json has an unexpected merge risk commit; merge-risk-sha is empty."
  merge_risk_sha=""
fi

path_of() { # path_of <file name> -> the path when the host wrote a non-empty regular file, else empty
  if [[ -f "${dir}/$1" && ! -L "${dir}/$1" && -s "${dir}/$1" ]]; then printf '%s' "${dir}/$1"
  else echo "::warning::${dir}/$1 was not written by the Review Host." >&2; fi
}

{
  echo "gate-passed=${gate}"
  echo "risk-tier=${tier}"
  echo "active-findings=${active}"
  echo "merge-risk=${merge_risk}"
  echo "merge-risk-sha=${merge_risk_sha}"
  echo "output-dir=${dir}"
  echo "findings-path=$(path_of findings.json)"
  echo "report-path=$(path_of report.md)"
  echo "sarif-path=$(path_of results.sarif)"
  echo "routing-path=$(path_of routing.json)"
  echo "run-summary-path=$(path_of run-summary.json)"
  echo "dashboard-record-path=$(path_of dashboard-record.json)"
} >> "${out}"
