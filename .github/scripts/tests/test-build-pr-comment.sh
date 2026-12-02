#!/usr/bin/env bash
# Offline test for build-pr-comment.sh: the PR risk score in the comment is escaped, so a crafted run-summary.json
# cannot inject Markdown or HTML; the caller workflow banner follows the marker; the header line and the findings table
# match their snapshot, the table stops at 20 rows, and a run with no active finding has no table.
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

# Snapshot of the header line, run link and findings table: active findings only, ordered by severity, then file and
# line; untrusted text escaped (a pipe, a backtick and "@" cannot break the table or mention anyone).
snapshot_case() {
  local dir="${root}/snapshot"
  mkdir -p "${dir}"
  printf '# Report\n' > "${dir}/report.md"
  cat > "${dir}/run-summary.json" <<'JSON'
{"GatePassed":false,"PrRiskMetrics":{"RiskTier":"Medium","TriggeredSignals":[]},
 "Eip":{"Version":"1.4.0+aa5d082f0011223344556677889900aabbccddee","Commit":"aa5d082f0011223344556677889900aabbccddee"}}
JSON
  cat > "${dir}/findings.json" <<'JSON'
{"findings":[
 {"severity":"Info","Rule":"PrRisk-HotspotChurn","Message":"Hotspot: 20 commits | see @acme-co/web `x`","File":"src/orders/view.tsx","Line":12,"IsSuppressed":false},
 {"severity":"Blocker","Rule":"SecretScan","Message":"Secret-shaped value in the diff.","File":"src/config.ts","Line":4,"IsSuppressed":false},
 {"severity":"Minor","Rule":"PrRisk","Message":"Component complexity signal is 117;\nthreshold is 20.","File":"","Line":null,"IsSuppressed":false},
 {"severity":"Major","Rule":"Arch","Message":"Suppressed.","File":"src/a.ts","Line":1,"IsSuppressed":true}]}
JSON
  (cd "${dir}" && GITHUB_RUN_URL=https://github.com/acme-co/acme-orders-web/actions/runs/7 GITHUB_RUN_ID=7 bash "${script}" >/dev/null 2>&1)
  local expected
  expected="$(cat <<'MD'
<!-- REVIEW_HOST_REPORT -->
# iCode Engineering Intelligence Platform (EIP) Report

**Risk:** ![eip-risk-medium](https://img.shields.io/badge/eip--risk-medium-fb8c00?style=flat-square) Medium · **Findings:** 1 Blocker, 1 Minor, 1 Info · **Gate:** failed · EIP 1.4.0 (aa5d082)

**Run:** [`7`](https://github.com/acme-co/acme-orders-web/actions/runs/7) (artifacts: `findings.json`, `report.md`)

| Severity | Rule | File:line | Message |
|----------|------|-----------|---------|
| Blocker | SecretScan | src/config.ts:4 | Secret-shaped value in the diff. |
| Minor | PrRisk | — | Component complexity signal is 117; threshold is 20. |
| Info | PrRisk-HotspotChurn | src/orders/view.tsx:12 | Hotspot: 20 commits \| see &#64;acme-co/web \`x\` |

<details>
MD
)"
  if [[ "$(sed -n '1,14p' "${dir}/pr-comment.md")" == "${expected}" ]]; then
    echo "ok   - header-and-table-snapshot"
  else
    echo "FAIL - header-and-table-snapshot"
    diff <(printf '%s\n' "${expected}") <(sed -n '1,14p' "${dir}/pr-comment.md")
    failures=$((failures + 1))
  fi
}

# More than 20 active findings: 20 rows and a line that points to findings.json for the rest.
cap_case() {
  local dir="${root}/cap"
  mkdir -p "${dir}"
  printf '# Report\n' > "${dir}/report.md"
  python3 -c 'import json; print(json.dumps({"findings": [{"severity": "Minor", "Rule": "R", "Message": "m", "File": "f%02d.ts" % i, "Line": 1} for i in range(23)]}))' > "${dir}/findings.json"
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  local rows
  rows="$(grep -c '^| Minor | R | ' "${dir}/pr-comment.md")"
  if [[ "${rows}" == 20 ]] && grep -qF -- '…and 3 more in `findings.json`.' "${dir}/pr-comment.md" \
     && grep -qF -- '**Findings:** 23 Minor' "${dir}/pr-comment.md"; then
    echo "ok   - table-capped-at-20"
  else
    echo "FAIL - table-capped-at-20 (rows=${rows})"
    failures=$((failures + 1))
  fi
}

# No active finding and no run summary: "none", no gate or version part, no table, and the long sections stay collapsed.
empty_case() {
  local dir="${root}/empty"
  mkdir -p "${dir}"
  printf '# Report\n' > "${dir}/report.md"
  echo '{"findings":[]}' > "${dir}/findings.json"
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  if grep -qxF -- '**Risk:** ![eip-risk-low](https://img.shields.io/badge/eip--risk-low-2ea043?style=flat-square) Low · **Findings:** none' "${dir}/pr-comment.md" \
     && ! grep -qF -- '| Severity |' "${dir}/pr-comment.md" \
     && [[ "$(grep -A2 -F -- '<summary>What is EIP?</summary>' "${dir}/pr-comment.md" | sed -n 3p)" == '**Engineering Intelligence**'* ]]; then
    echo "ok   - no-findings-no-table"
  else
    echo "FAIL - no-findings-no-table"
    failures=$((failures + 1))
  fi
}

# Awkward values: a lone surrogate in a message still gives the header and table, a JSON true as the line prints no
# line number, a long path is cut to 200 characters before escaping, and control characters in a path or rule fold
# to one space.
hostile_case() {
  local dir="${root}/hostile"
  mkdir -p "${dir}"
  printf '# Report\n' > "${dir}/report.md"
  python3 -c '
import json
long_path = "src/" + "a" * 300 + ".ts"
print(json.dumps({"findings": [
    {"severity": "Major", "Rule": "R\u0001x", "Message": "bad \ud800 text", "File": "src/b\u0007c.ts", "Line": True},
    {"severity": "Minor", "Rule": "Long", "Message": "m", "File": long_path, "Line": 2}]}))' > "${dir}/findings.json"
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  local cut
  cut="$(python3 -c 'print("src/" + "a" * 195 + "\u2026")')"
  if grep -qF -- '**Findings:** 1 Major, 1 Minor' "${dir}/pr-comment.md" \
     && grep -qxF -- '| Major | R x | src/b c.ts | bad ? text |' "${dir}/pr-comment.md" \
     && grep -qxF -- "| Minor | Long | ${cut}:2 | m |" "${dir}/pr-comment.md"; then
    echo "ok   - hostile-values"
  else
    echo "FAIL - hostile-values"
    grep -F -- '| M' "${dir}/pr-comment.md" | cut -c1-120
    failures=$((failures + 1))
  fi
}

# Review effort (run-summary.json 1.7): after Risk as "Effort: N/5 (~M min)"; left out when the block is missing (the
# snapshot above), null, or holds anything but whole numbers in range, so no text from the file reaches the header.
effort_case() {
  local name="$1" effort="$2" expected="$3"
  local dir="${root}/effort-${name}"
  mkdir -p "${dir}"
  printf '# Report\n' > "${dir}/report.md"
  echo '{"findings":[]}' > "${dir}/findings.json"
  printf '{"GatePassed":true,"PrRiskMetrics":{"RiskTier":"Low","TriggeredSignals":[]},"ReviewEffort":%s}\n' "${effort}" > "${dir}/run-summary.json"
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  local line
  line="$(grep -F -- '**Risk:**' "${dir}/pr-comment.md")"
  if [[ "${line}" == "${expected}" ]]; then
    echo "ok   - effort-${name}"
  else
    echo "FAIL - effort-${name}: ${line}"
    failures=$((failures + 1))
  fi
}

low='**Risk:** ![eip-risk-low](https://img.shields.io/badge/eip--risk-low-2ea043?style=flat-square) Low'
effort_case shown '{"Score":2,"Minutes":15,"Drivers":[]}' "${low} · **Effort:** 2/5 (~15 min) · **Findings:** none · **Gate:** passed"
effort_case null 'null' "${low} · **Findings:** none · **Gate:** passed"
effort_case text-score '{"Score":"2/5 <b>[x](https://example.test)</b>","Minutes":15}' "${low} · **Findings:** none · **Gate:** passed"
effort_case out-of-range '{"Score":9,"Minutes":15}' "${low} · **Findings:** none · **Gate:** passed"
effort_case minutes-below-contract '{"Score":2,"Minutes":4}' "${low} · **Findings:** none · **Gate:** passed"
effort_case minutes-above-contract '{"Score":5,"Minutes":241}' "${low} · **Findings:** none · **Gate:** passed"
effort_case minutes-at-cap '{"Score":5,"Minutes":240}' "${low} · **Effort:** 5/5 (~240 min) · **Findings:** none · **Gate:** passed"
effort_case boolean-minutes '{"Score":3,"Minutes":true}' "${low} · **Findings:** none · **Gate:** passed"
effort_case float-score '{"Score":2.5,"Minutes":15}' "${low} · **Findings:** none · **Gate:** passed"

snapshot_case
cap_case
empty_case
hostile_case

exit "${failures}"
