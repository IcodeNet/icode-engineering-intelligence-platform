#!/usr/bin/env bash
# Offline test for build-pr-comment.sh: the PR risk score in the comment is escaped, so a crafted run-summary.json
# cannot inject Markdown or HTML.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../build-pr-comment.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0

run_case() { # run_case <name> <score-json> <expected-substring> <forbidden-substring>
  local dir="${root}/$1"
  mkdir -p "${dir}"
  printf '# Report\n' > "${dir}/report.md"
  printf '{"PrRiskMetrics":{"RiskTier":"Low","TriggeredSignals":[],"RiskScore":%s},"ChangedFileCount":1}\n' "$2" > "${dir}/run-summary.json"
  echo '{"findings":[]}' > "${dir}/findings.json"
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  if grep -qF -- "$3" "${dir}/pr-comment.md" && ! grep -qF -- "$4" "${dir}/pr-comment.md"; then
    echo "ok   - $1"
  else
    echo "FAIL - $1"
    failures=$((failures + 1))
  fi
}

run_case integer-score '42' 'PR risk score: 42/100.' 'PR risk score: <'
run_case injected-score '"<img src=x>[a](https://example.test)"' 'PR risk score: &lt;img src=x&gt;\[a\]\(https://example.test\)/100.' '<img'

exit "${failures}"
