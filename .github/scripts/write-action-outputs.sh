#!/usr/bin/env bash
# Writes the composite action's outputs from the Review Host's output directory: the gate result, risk tier and
# active finding count from run-summary.json (the same values as the reusable workflow's outputs) and the path of
# each artefact the host wrote. A missing or unreadable run-summary.json is a warning and leaves the values empty.
# jq's // operator treats false as missing, so values are converted with tostring instead.
# Each value is checked before it is written, because a newline in a value would add outputs: risk-tier must be Low,
# Medium or High, gate-passed true or false, and active-findings a non-negative integer. Any other value is a warning
# and the output stays empty.
#
# Environment:
#   EIP_OUTPUT     the Review Host output directory (required)
#   GITHUB_OUTPUT  receives the outputs
set -euo pipefail

dir="${EIP_OUTPUT:?EIP_OUTPUT is required}"
out="${GITHUB_OUTPUT:-/dev/null}"
summary="${dir}/run-summary.json"

gate="" tier="" active=""
if [[ -s "${summary}" ]] && jq -e . "${summary}" > /dev/null 2>&1; then
  gate="$(jq -r 'if .GatePassed == null then "" else (.GatePassed | tostring) end' "${summary}")"
  tier="$(jq -r '(.PrRiskMetrics.RiskTier // .Trend.RiskTier // "")' "${summary}")"
  active="$(jq -r 'if .ActiveFindings == null then "" else (.ActiveFindings | tostring) end' "${summary}")"
else
  echo "::warning::No readable run-summary.json; gate-passed, risk-tier and active-findings are empty."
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

path_of() { # path_of <file name> -> the path when the host wrote a non-empty regular file, else empty
  if [[ -f "${dir}/$1" && ! -L "${dir}/$1" && -s "${dir}/$1" ]]; then printf '%s' "${dir}/$1"
  else echo "::warning::${dir}/$1 was not written by the Review Host." >&2; fi
}

{
  echo "gate-passed=${gate}"
  echo "risk-tier=${tier}"
  echo "active-findings=${active}"
  echo "output-dir=${dir}"
  echo "findings-path=$(path_of findings.json)"
  echo "report-path=$(path_of report.md)"
  echo "sarif-path=$(path_of results.sarif)"
  echo "routing-path=$(path_of routing.json)"
  echo "run-summary-path=$(path_of run-summary.json)"
  echo "dashboard-record-path=$(path_of dashboard-record.json)"
} >> "${out}"
