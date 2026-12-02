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

# The caller workflow banner (written outside the workspace) follows the marker, before the title. A symbolic link or a
# missing file adds nothing.
banner_case() { # banner_case <name> <expect-banner: yes|no> <setup: file|link|none>
  local dir="${root}/$1"
  mkdir -p "${dir}"
  printf '# Report\n' > "${dir}/report.md"
  echo '{"findings":[]}' > "${dir}/findings.json"
  printf '> [!WARNING]\n> **This pull request changes the workflow that runs EIP (`.github/workflows/eip.yml`).**\n\n' > "${dir}/banner.md"
  case "$3" in
    file) export EIP_CALLER_BANNER_PATH="${dir}/banner.md" ;;
    link) ln -s "${dir}/banner.md" "${dir}/link.md"; export EIP_CALLER_BANNER_PATH="${dir}/link.md" ;;
    none) export EIP_CALLER_BANNER_PATH="${dir}/absent.md" ;;
  esac
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  unset EIP_CALLER_BANNER_PATH
  local first second
  first="$(sed -n 1p "${dir}/pr-comment.md")"
  second="$(sed -n 2p "${dir}/pr-comment.md")"
  if [[ "$2" == yes && "${first}" == '<!-- REVIEW_HOST_REPORT -->' && "${second}" == '> [!WARNING]' ]] \
     || [[ "$2" == no && "${second}" == '# iCode Engineering Intelligence Platform (EIP) Report' ]]; then
    echo "ok   - $1"
  else
    echo "FAIL - $1"
    failures=$((failures + 1))
  fi
}

banner_case banner-present yes file
banner_case banner-symlink-ignored no link
banner_case banner-absent no none

exit "${failures}"
