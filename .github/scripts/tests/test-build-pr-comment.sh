#!/usr/bin/env bash
# Offline test for build-pr-comment.sh: only a whole-number PR risk score reaches the comment, so a crafted
# run-summary.json cannot inject Markdown or HTML; the caller workflow banner follows the marker; the header line and the
# findings table match their snapshot (an Id column shows only an exact v2 fingerprint), the table stops at 20 rows, and a run with no active finding has no table; the
# collapsed "Why" paragraph and its signal bullets match their snapshots for each tier, no signal, hostile paths and
# older run summaries; the walkthrough section of report.md moves to after the findings table, and only a whole-line pair
# of markers moves anything; the "Since last review" block moves to before the findings table with its markers, after the hidden
# marker of the last reviewed commit; the merge risk line moves to right after the header line, without its markers, and is then
# the one risk headline: the PR risk tier badge leaves the header line for the Dimensions block (without a merge risk line the
# badge starts the header line, as the snapshot shows); the change type section moves to right after the merge risk line,
# without its markers; the comment key names the review in the marker, and an invalid key fails.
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

run_case integer-score '42' 'No risk dimension reached its threshold, and the risk score is 42/100.' 'risk score is <'
run_case injected-score '"<img src=x>[a](https://example.test)"' 'EIP rates this pull request **Low** risk. No risk dimension reached its threshold.' 'example.test'
run_case fractional-score '42.5' 'EIP rates this pull request **Low** risk. No risk dimension reached its threshold.' '42.5'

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

# The comment key names the review in the marker (eip_comment_marker.py): no key gives the marker of every earlier release,
# a key of letters, digits and '-' gives <!-- REVIEW_HOST_REPORT:<key> -->, and any other key fails with no comment written.
key_case() { # key_case <name> <key> <expected first line, or "error">
  local dir="${root}/$1"
  mkdir -p "${dir}"
  printf '# Report\n' > "${dir}/report.md"
  echo '{"findings":[]}' > "${dir}/findings.json"
  local rc=0
  (cd "${dir}" && EIP_COMMENT_KEY="$2" bash "${script}" >/dev/null 2>&1) || rc=$?
  if [[ "$3" == error && "${rc}" != 0 && ! -e "${dir}/pr-comment.md" ]] \
     || [[ "$3" != error && "${rc}" == 0 && "$(sed -n 1p "${dir}/pr-comment.md")" == "$3" ]]; then
    echo "ok   - $1"
  else
    echo "FAIL - $1"
    failures=$((failures + 1))
  fi
}

key_case key-empty '' '<!-- REVIEW_HOST_REPORT -->'
key_case key-self-test 'self-test' '<!-- REVIEW_HOST_REPORT:self-test -->'
key_case key-space 'a b' error
key_case key-trailing-newline $'a\n' error
key_case key-comment-close '-->' error
key_case key-too-long "$(printf 'x%.0s' {1..41})" error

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
 {"severity":"Blocker","Rule":"SecretScan","Message":"Secret-shaped value in the diff.","File":"src/config.ts","Line":4,"IsSuppressed":false,"fingerprintV2":"0123456789abcdef0123456789abcdef"},
 {"severity":"Minor","Rule":"PrRisk","Message":"Component complexity signal is 117;\nthreshold is 20.","File":"","Line":null,"IsSuppressed":false,"fingerprintV2":"`not | an id`"},
 {"severity":"Major","Rule":"Arch","Message":"Suppressed.","File":"src/a.ts","Line":1,"IsSuppressed":true}]}
JSON
  (cd "${dir}" && GITHUB_RUN_URL=https://github.com/acme-co/acme-orders-web/actions/runs/7 GITHUB_RUN_ID=7 bash "${script}" >/dev/null 2>&1)
  local expected
  expected="$(cat <<'MD'
<!-- REVIEW_HOST_REPORT -->
# iCode Engineering Intelligence Platform (EIP) Report

**Risk:** ![eip-risk-medium](https://img.shields.io/badge/eip--risk-medium-fb8c00?style=flat-square) Medium · **Findings:** 1 Blocker, 1 Minor, 1 Info · **Gate:** failed · EIP 1.4.0 (aa5d082)

**Run:** [`7`](https://github.com/acme-co/acme-orders-web/actions/runs/7) (artifacts: `findings.json`, `report.md`)

| Severity | Rule | File:line | Message | Id |
|----------|------|-----------|---------|----|
| Blocker | SecretScan | src/config.ts:4 | Secret-shaped value in the diff. | `0123456789abcdef0123456789abcdef` |
| Minor | PrRisk | — | Component complexity signal is 117; threshold is 20. | — |
| Info | PrRisk-HotspotChurn | src/orders/view.tsx:12 | Hotspot: 20 commits \| see ⁠&#64;acme-co/web \`x\` | — |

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
     && grep -qxF -- '| Major | R x | src/b c.ts | bad ? text | — |' "${dir}/pr-comment.md" \
     && grep -qxF -- "| Minor | Long | ${cut}:2 | m | — |" "${dir}/pr-comment.md"; then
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

# The collapsed "Why" section: a paragraph of the tier, the short head commit, one sentence per triggered dimension
# (highest score first, at most two) and a "Review ... first" sentence, then the signals as bullets in the same order.
why_dir() { # why_dir <name>: a fresh case directory with report.md
  local dir="${root}/why-$1"
  mkdir -p "${dir}"
  printf '# Report\n' > "${dir}/report.md"
  printf '%s' "${dir}"
}
why_check() { # why_check <name> <dir> <expected section>; EIP_HEAD_SHA may be set by the caller
  local name="$1" dir="$2" expected="$3" actual
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  actual="$(sed -n '/^<summary>Why EIP identified/,/^<\/details>$/p' "${dir}/pr-comment.md")"
  if [[ "${actual}" == "${expected}" ]] && [[ "$(grep -c '^<details>$' "${dir}/pr-comment.md")" == 2 ]] \
     && grep -qxF -- '<summary>What is EIP?</summary>' "${dir}/pr-comment.md"; then
    echo "ok   - why-${name}"
  else
    echo "FAIL - why-${name}"
    diff <(printf '%s\n' "${expected}") <(printf '%s\n' "${actual}")
    failures=$((failures + 1))
  fi
}
advisory='These signals are advisory by default and help reviewers prioritize where to inspect and test first.'

why_medium() {
  local dir
  dir="$(why_dir medium)"
  cat > "${dir}/run-summary.json" <<'JSON'
{"HeadSha":"abc1234def5678901234567890abcdef12345678","PrRiskMetrics":{"RiskTier":"Medium","RiskScore":64,
 "TriggeredSignals":["PrRisk-HotspotChurn","PrRisk-InterfaceChangeRisk"],
 "DimensionScores":[{"Name":"FilesTouched","RawScore":0.4,"Level":"Medium","Summary":"14 file(s) changed, 420 diff lines."},
  {"Name":"HotspotChurn","RawScore":1.0,"Level":"High","Summary":"Max file churn: src/orders/pricing.ts (12 commits in 90 days)."},
  {"Name":"InterfaceChangeRisk","RawScore":0.8,"Level":"High","Summary":"6 public interface/API change(s) detected."}]},
 "ReviewEffort":{"Score":3,"Minutes":45,"Files":14,"Modules":3,"LinesAdded":300,"LinesRemoved":120}}
JSON
  cat > "${dir}/findings.json" <<'JSON'
{"findings":[
 {"Id":"PrRisk-HotspotChurn","Rule":"PrRisk","severity":"Info","Message":"Hotspot detected: a changed file has 12 commits in the last 90 days (threshold 10). File **`src/orders/pricing.ts`**.","File":"src/orders/pricing.ts"},
 {"Id":"PrRisk-InterfaceChangeRisk","Rule":"PrRisk","severity":"Minor","Message":"Changes 4 public interface/API surface(s) here, the first at line 12; the PR changes 6 in 2 file(s), threshold is 5.","File":"src/orders/api.ts","Line":12},
 {"Id":"PrRisk-InterfaceChangeRisk","Rule":"PrRisk","severity":"Minor","Message":"Changes 2 public interface/API surface(s) here, the first at line 3; the PR changes 6 in 2 file(s), threshold is 5.","File":"src/orders/types.ts","Line":3}]}
JSON
  why_check medium "${dir}" "$(cat <<MD
<summary>Why EIP identified this PR as <strong>Medium</strong> risk</summary>

EIP rates this pull request **Medium** risk (score 64/100) at commit \`abc1234\`. \`src/orders/pricing.ts\` changed 12 times in the last 90 days, so it is a hotspot where defects cluster. It changes 6 public interfaces or API surfaces, so callers may break. Review \`src/orders/pricing.ts\` and the API changes first.

- \`PrRisk-HotspotChurn\` (HotspotChurn, score 1.00): Max file churn: src/orders/pricing.ts \\(12 commits in 90 days\\).
- \`PrRisk-InterfaceChangeRisk\` (InterfaceChangeRisk, score 0.80): 6 public interface/API change\\(s\\) detected.

${advisory}
</details>
MD
)"
}

# High: five dimensions trigger, two sentences show (highest score first, ties by name), every signal is a bullet and a
# dimension's summary shows on its first bullet only; the aggregate PrRisk-RiskScore signal is a bullet without a sentence.
# The complexity sentence gives the PR-wide total and names the file that contributes the most.
why_high() {
  local dir
  dir="$(why_dir high)"
  cat > "${dir}/run-summary.json" <<'JSON'
{"HeadSha":"0123456789abcdef0123456789abcdef01234567","PrRiskMetrics":{"RiskTier":"High","RiskScore":88,
 "TriggeredSignals":["PrRisk-BlastRadius","PrRisk-ChangedFilesOver","PrRisk-CyclomaticComplexity","PrRisk-DeletesUnderPath","PrRisk-RiskScore","PrRisk-RiskUnknowns","PrRisk-TestImpactGap"],
 "DimensionScores":[{"Name":"FilesTouched","RawScore":1.0,"Level":"High","Summary":"52 file(s) changed, 2900 diff lines."},
  {"Name":"CyclomaticComplexity","RawScore":1.0,"Level":"High","Summary":"Cyclomatic complexity proxy: 55 (proxy)."},
  {"Name":"RiskUnknowns","RawScore":0.9,"Level":"High","Summary":"2 risk unknown(s) detected."},
  {"Name":"BlastRadius","RawScore":0.6,"Level":"Medium","Summary":"~31 downstream importer(s) of changed modules."},
  {"Name":"TestImpact","RawScore":0.95,"Level":"High","Summary":"Source changes without test changes detected."}]},
 "ReviewEffort":{"Score":5,"Minutes":240,"Files":40,"Modules":8,"LinesAdded":2000,"LinesRemoved":800}}
JSON
  cat > "${dir}/findings.json" <<'JSON'
{"findings":[
 {"Id":"PrRisk-DeletesUnderPath","Rule":"PrRisk","severity":"Major","Message":"PR deletes or moves files out of 'src/billing/'. Verify this is intentional.","File":""},
 {"Id":"PrRisk-CyclomaticComplexity","Rule":"PrRisk","severity":"Minor","Message":"Cyclomatic complexity proxy is high (55); threshold is 20. This file contributes 25.","File":"src/billing/tax.ts","Line":4},
 {"Id":"PrRisk-CyclomaticComplexity","Rule":"PrRisk","severity":"Minor","Message":"Cyclomatic complexity proxy is high (55); threshold is 20. This file contributes 30.","File":"src/billing/invoice.ts","Line":10},
 {"Id":"PrRisk-RiskUnknowns","Rule":"PrRisk","severity":"Info","Message":"Risk unknowns: Critical path(s) touched: `src/billing/ledger.ts`.","File":"src/billing/ledger.ts"}]}
JSON
  why_check high "${dir}" "$(cat <<MD
<summary>Why EIP identified this PR as <strong>High</strong> risk</summary>

EIP rates this pull request **High** risk (score 88/100) at commit \`0123456\`. The added code has a high cyclomatic complexity of 55 against a threshold of 20; \`src/billing/invoice.ts\` contributes the most (30). It changes 40 files across 8 modules (2800 lines) and deletes or moves files out of \`src/billing/\`. Review \`src/billing/invoice.ts\` and \`src/billing/\` first.

- \`PrRisk-CyclomaticComplexity\` (CyclomaticComplexity, score 1.00): Cyclomatic complexity proxy: 55 \\(proxy\\).
- \`PrRisk-ChangedFilesOver\` (FilesTouched, score 1.00): 52 file\\(s\\) changed, 2900 diff lines.
- \`PrRisk-DeletesUnderPath\` (FilesTouched, score 1.00)
- \`PrRisk-TestImpactGap\` (TestImpact, score 0.95): Source changes without test changes detected.
- \`PrRisk-RiskUnknowns\` (RiskUnknowns, score 0.90): 2 risk unknown\\(s\\) detected.
- \`PrRisk-BlastRadius\` (BlastRadius, score 0.60): \\~31 downstream importer\\(s\\) of changed modules.
- \`PrRisk-RiskScore\`

${advisory}
</details>
MD
)"
}

# Low with one signal; the head commit comes from EIP_HEAD_SHA when the run summary has none.
why_low() {
  local dir
  dir="$(why_dir low)"
  cat > "${dir}/run-summary.json" <<'JSON'
{"PrRiskMetrics":{"RiskTier":"Low","RiskScore":22,"TriggeredSignals":["PrRisk-TestImpactGap"],
 "DimensionScores":[{"Name":"TestImpact","RawScore":1.0,"Level":"High","Summary":"Source changes without test changes detected."}]}}
JSON
  echo '{"findings":[]}' > "${dir}/findings.json"
  EIP_HEAD_SHA=fedcba9876543210fedcba9876543210fedcba98 why_check low "${dir}" "$(cat <<MD
<summary>Why EIP identified this PR as <strong>Low</strong> risk</summary>

EIP rates this pull request **Low** risk (score 22/100) at commit \`fedcba9\`. Source code changes without a matching test change. Review the untested source changes first.

- \`PrRisk-TestImpactGap\` (TestImpact, score 1.00): Source changes without test changes detected.

${advisory}
</details>
MD
)"
}

why_no_signals() {
  local dir
  dir="$(why_dir no-signals)"
  echo '{"HeadSha":"1111111aaaaaaa","PrRiskMetrics":{"RiskTier":"Low","RiskScore":12,"TriggeredSignals":[],"DimensionScores":[]}}' > "${dir}/run-summary.json"
  echo '{"findings":[]}' > "${dir}/findings.json"
  why_check no-signals "${dir}" "$(cat <<MD
<summary>Why EIP identified this PR as <strong>Low</strong> risk</summary>

EIP rates this pull request **Low** risk at commit \`1111111\`. No risk dimension reached its threshold, and the risk score is 12/100.


${advisory}
</details>
MD
)"
}

# Hostile values: a path with backticks, a newline, HTML, an "@" mention and a right-to-left override becomes one safe
# code span; a 300-character path is cut to 200; a summary is escaped; a crafted head SHA, tier and score are dropped,
# and a crafted tier falls back to the rating from the findings.
why_hostile() {
  local dir
  dir="$(why_dir hostile)"
  python3 -c '
import json
hostile = "src/`x`\n</details><img src=x>@acme-co/team\u202e.ts"
print(json.dumps({"HeadSha": "abc1234`<b>", "PrRiskMetrics": {"RiskTier": "High<script>", "RiskScore": "99<b>",
  "TriggeredSignals": ["PrRisk-HotspotChurn", "PrRisk-CyclomaticComplexity", "PrRisk-DeletesUnderPath", "PrRisk-`[x](https://example.test)`"],
  "DimensionScores": [{"Name": "HotspotChurn", "RawScore": 1.0, "Summary": "Max file churn: " + hostile},
                      {"Name": "CyclomaticComplexity", "RawScore": 0.9, "Summary": "[a](https://example.test) <!-- x -->"},
                      {"Name": "FilesTouched", "RawScore": "high", "Summary": 7}]}}))' > "${dir}/run-summary.json"
  python3 -c '
import json
hostile = "src/`x`\n</details><img src=x>@acme-co/team\u202e.ts"
long_path = "src/" + "b" * 300 + ".ts"
print(json.dumps({"findings": [
  {"Id": "PrRisk-HotspotChurn", "Rule": "PrRisk", "Message": "Hotspot detected: a changed file has 12 commits in the last 90 days (threshold 10).", "File": hostile},
  {"Id": "PrRisk-CyclomaticComplexity", "Rule": "PrRisk", "Message": "Cyclomatic complexity proxy is high (55); threshold is 20. This file contributes 30.", "File": long_path},
  {"Id": "PrRisk-DeletesUnderPath", "Rule": "PrRisk", "Message": "PR deletes files under '"'"'```'"'"'. Verify this is intentional.", "File": ""}]}))' > "${dir}/findings.json"
  local cut
  cut="$(python3 -c 'print("src/" + "b" * 195 + "…")')"
  why_check hostile "${dir}" "$(cat <<MD
<summary>Why EIP identified this PR as <strong>Medium</strong> risk</summary>

EIP rates this pull request **Medium** risk. No risk tier is available, so the rating comes from the findings and the size of the change.

- Deletes under sensitive paths were detected.

${advisory}
</details>
MD
)"
  # The same files with a valid tier: the paragraph and bullets carry the sanitised paths.
  python3 - "${dir}/run-summary.json" <<'PYFIX'
import json, sys
doc = json.load(open(sys.argv[1]))
doc["PrRiskMetrics"]["RiskTier"] = "High"
json.dump(doc, open(sys.argv[1], "w"))
PYFIX
  why_check hostile-paths "${dir}" "$(cat <<MD
<summary>Why EIP identified this PR as <strong>High</strong> risk</summary>

EIP rates this pull request **High** risk. \`src/x </details><img src=x>@acme-co/team.ts\` changed 12 times in the last 90 days, so it is a hotspot where defects cluster. The added code has a high cyclomatic complexity of 55 against a threshold of 20; \`${cut}\` contributes the most (30). Review \`src/x </details><img src=x>@acme-co/team.ts\` and \`${cut}\` first.

- \`PrRisk-HotspotChurn\` (HotspotChurn, score 1.00): Max file churn: src/\\\`x\\\` &lt;/details&gt;&lt;img src=x&gt;⁠&#64;acme-co/team.ts
- \`PrRisk-CyclomaticComplexity\` (CyclomaticComplexity, score 0.90): \\[a\\]\\(https\\://example.test\\) &lt;\\!-- x --&gt;
- \`PrRisk-DeletesUnderPath\` (FilesTouched, score 0.00)
- \`PrRisk-[x](https://example.test)\`

${advisory}
</details>
MD
)"
}

# Older run summaries: a tier and signals without DimensionScores, ReviewEffort or HeadSha (before 1.7) still give a
# paragraph from the findings and the counts; no run summary at all falls back to the findings.
why_older() {
  local dir
  dir="$(why_dir older)"
  echo '{"ChangedFileCount":45,"DiffLineCount":900,"PrRiskMetrics":{"RiskTier":"Medium","TriggeredSignals":["PrRisk-ChangedFilesOver","PrRisk-HotspotChurn"]}}' > "${dir}/run-summary.json"
  echo '{"findings":[{"Id":"PrRisk-HotspotChurn","Rule":"PrRisk","Message":"Hotspot detected.","File":"src/orders/cart.ts"}]}' > "${dir}/findings.json"
  why_check older-summary "${dir}" "$(cat <<MD
<summary>Why EIP identified this PR as <strong>Medium</strong> risk</summary>

EIP rates this pull request **Medium** risk. It changes 45 files (900 lines). \`src/orders/cart.ts\` changed often in recent history, so it is a hotspot where defects cluster. Review the scope of the change and \`src/orders/cart.ts\` first.

- \`PrRisk-ChangedFilesOver\`
- \`PrRisk-HotspotChurn\`

${advisory}
</details>
MD
)"
  dir="$(why_dir no-summary)"
  echo '{"changedFileCount":50,"findings":[{"Id":"PrRisk-ChangedFilesOver","Rule":"PrRisk","Message":"m","File":""}]}' > "${dir}/findings.json"
  why_check no-summary "${dir}" "$(cat <<MD
<summary>Why EIP identified this PR as <strong>Medium</strong> risk</summary>

EIP rates this pull request **Medium** risk. No risk tier is available, so the rating comes from the findings and the size of the change.

- Medium-to-large scope (50 files touched).
- Changed-file threshold was exceeded.

${advisory}
</details>
MD
)"
}

# A delete under a sensitive path without a size signal says only what is deleted. The message is in the older "deletes files under" form, which the comment still reads.
why_deletes_only() {
  local dir
  dir="$(why_dir deletes-only)"
  cat > "${dir}/run-summary.json" <<'JSON'
{"PrRiskMetrics":{"RiskTier":"Low","RiskScore":30,"TriggeredSignals":["PrRisk-DeletesUnderPath"],
 "DimensionScores":[{"Name":"FilesTouched","RawScore":0.2,"Level":"Low","Summary":"3 file(s) changed, 40 diff lines."}]}}
JSON
  echo '{"findings":[{"Id":"PrRisk-DeletesUnderPath","Rule":"PrRisk","Message":"PR deletes files under '"'"'db/migrations/'"'"'. Verify this is intentional.","File":""}]}' > "${dir}/findings.json"
  why_check deletes-only "${dir}" "$(cat <<MD
<summary>Why EIP identified this PR as <strong>Low</strong> risk</summary>

EIP rates this pull request **Low** risk (score 30/100). It deletes or moves files out of \`db/migrations/\`. Review \`db/migrations/\` first.

- \`PrRisk-DeletesUnderPath\` (FilesTouched, score 0.20): 3 file\\(s\\) changed, 40 diff lines.

${advisory}
</details>
MD
)"
}

snapshot_case
cap_case
empty_case
hostile_case
why_medium
why_high
why_low
why_no_signals
why_hostile
why_older
why_deletes_only

# The walkthrough section that the Review Host writes into report.md shows after the findings table and before the "Why"
# section, and the rest of report.md follows without it.
walk_report() { # walk_report <dir> <line ending: lf|crlf>
  local eol=$'\n'
  [[ "$2" == crlf ]] && eol=$'\r\n'
  {
    printf '# EIP Review Report%s%s' "$eol" "$eol"
    printf '**Repository:** acme-co/acme-orders-web%s%s' "$eol" "$eol"
    printf '<!-- eip-walkthrough:start -->%s' "$eol"
    printf '### Walkthrough%s%s' "$eol" "$eol"
    printf '| Area | Files | Lines | What changed |%s' "$eol"
    printf '| --- | --- | --- | --- |%s' "$eol"
    printf '| `src/orders` | 3 | +120 / \xe2\x88\x9230 | 2 source, 1 test; adds `pricing.ts` |%s' "$eol"
    printf '<!-- eip-walkthrough:end -->%s%s' "$eol" "$eol"
    printf 'No findings.'
  } > "$1/report.md"
}

walk_check() { # walk_check <name> <condition result 0|1> <detail>
  if [[ "$2" == 0 ]]; then
    echo "ok   - $1"
  else
    echo "FAIL - $1: $3"
    failures=$((failures + 1))
  fi
}

walk_order() {
  local dir="${root}/walk-order"
  mkdir -p "${dir}"
  walk_report "${dir}" lf
  echo '{"PrRiskMetrics":{"RiskTier":"Low","TriggeredSignals":[]}}' > "${dir}/run-summary.json"
  echo '{"findings":[{"severity":"Minor","Rule":"Custom-x","Message":"m","File":"src/orders/pricing.ts","Line":3}]}' > "${dir}/findings.json"
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  local c="${dir}/pr-comment.md"
  local table walk why rest
  table="$(grep -n '^| Severity | Rule' "$c" | cut -d: -f1)"
  walk="$(grep -n '^### Walkthrough$' "$c" | cut -d: -f1)"
  why="$(grep -n '^<summary>Why EIP' "$c" | cut -d: -f1)"
  rest="$(grep -n '^# EIP Review Report$' "$c" | cut -d: -f1)"
  [[ -n "$table" && -n "$walk" && -n "$why" && -n "$rest" && "$table" -lt "$walk" && "$walk" -lt "$why" && "$why" -lt "$rest" ]]
  walk_check walk-order "$?" "table=${table} walk=${walk} why=${why} rest=${rest}"
  [[ "$(grep -c '^### Walkthrough$' "$c")" == 1 && "$(grep -c 'eip-walkthrough' "$c")" == 0 ]]
  walk_check walk-once-without-markers "$?" "$(grep -n 'Walkthrough\|eip-walkthrough' "$c")"
  local expected
  expected="$(printf '### Walkthrough\n\n| Area | Files | Lines | What changed |\n| --- | --- | --- | --- |\n| `src/orders` | 3 | +120 / \xe2\x88\x9230 | 2 source, 1 test; adds `pricing.ts` |\n\n<details>')"
  [[ "$(sed -n "${walk},$((walk + 6))p" "$c")" == "$expected" ]]
  walk_check walk-snapshot "$?" "$(sed -n "${walk},$((walk + 6))p" "$c")"
  # The rest of report.md keeps its other lines, and the blank line after the section goes with it.
  [[ "$(sed -n "${rest},\$p" "$c")" == "$(printf '# EIP Review Report\n\n**Repository:** acme-co/acme-orders-web\n\nNo findings.')" ]]
  walk_check walk-rest-of-report "$?" "$(sed -n "${rest},\$p" "$c")"
}

walk_crlf() {
  local dir="${root}/walk-crlf"
  mkdir -p "${dir}"
  walk_report "${dir}" crlf
  echo '{"findings":[]}' > "${dir}/findings.json"
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  local c="${dir}/pr-comment.md" walk why
  walk="$(grep -n '^### Walkthrough' "$c" | head -1 | cut -d: -f1)"
  why="$(grep -n '^<summary>Why EIP' "$c" | cut -d: -f1)"
  [[ -n "$walk" && "$walk" -lt "$why" && "$(grep -c 'eip-walkthrough' "$c")" == 0 ]]
  walk_check walk-crlf-report "$?" "walk=${walk} why=${why}"
}

walk_untouched() { # walk_untouched <name> <report.md content>: no whole-line pair of markers moves nothing
  local dir="${root}/walk-$1"
  mkdir -p "${dir}"
  printf '%s' "$2" > "${dir}/report.md"
  echo '{"findings":[]}' > "${dir}/findings.json"
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  local c="${dir}/pr-comment.md" why tail_text
  why="$(grep -n '^<summary>Why EIP' "$c" | cut -d: -f1)"
  # Nothing between the run header and "Why" comes from report.md, and report.md follows "What is EIP?" byte for byte.
  tail_text="$(awk '/^<summary>What is EIP\?<\/summary>$/{f=1} f' "$c" | sed '1,/^<\/details>$/d' | sed '1{/^$/d}')"
  [[ -z "$(sed -n "1,${why}p" "$c" | grep -F 'Walkthrough')" && "${tail_text}" == "$2" ]]
  walk_check "walk-$1" "$?" "$(cat "$c")"
}

walk_order
walk_crlf
walk_untouched no-markers $'# EIP Review Report\n\nNo findings.'
walk_untouched start-without-end $'# EIP Review Report\n\n<!-- eip-walkthrough:start -->\n### Walkthrough\n\nNo findings.'
walk_untouched end-before-start $'# EIP Review Report\n\n<!-- eip-walkthrough:end -->\n### Walkthrough\n<!-- eip-walkthrough:start -->\nNo findings.'
walk_untouched whitespace-only-section $'# EIP Review Report\n\n<!-- eip-walkthrough:start -->\n \t\n\n<!-- eip-walkthrough:end -->\n\nNo findings.'
walk_untouched marker-inside-a-row $'# EIP Review Report\n\n| `src/<!-- eip-walkthrough:start -->` | 1 |\n### Walkthrough\n| `src/<!-- eip-walkthrough:end -->` | 1 |\nNo findings.'

# The "Since last review" block that the Review Host writes into report.md goes after the run link and the hidden marker of the
# last reviewed commit and before the findings table, with its markers (the size budget needs them); the rest of report.md
# follows without it. The hidden marker names this run's head commit and run id only when both have their exact form.
since_case() {
  local dir="${root}/since"
  mkdir -p "${dir}"
  {
    printf '# EIP Review Report\n\n'
    printf '<!-- eip-since-last-review:start -->\n'
    printf '<details>\n<summary><strong>Since last review (commit aaaaaaa → ccccccc): 1 new, 0 fixed, 0 still open</strong></summary>\n\nBody.\n</details>\n'
    printf '<!-- eip-since-last-review:end -->\n\n'
    printf '<!-- eip-walkthrough:start -->\n### Walkthrough\n<!-- eip-walkthrough:end -->\n\n'
    printf 'No findings.'
  } > "${dir}/report.md"
  echo '{"findings":[{"severity":"Minor","Rule":"Custom-x","Message":"m","File":"src/orders/pricing.ts","Line":3}]}' > "${dir}/findings.json"
  (cd "${dir}" && EIP_HEAD_SHA=cccccccccccccccccccccccccccccccccccccccc GITHUB_RUN_ID=4242 GITHUB_RUN_URL=https://github.com/acme-co/acme-orders-web/actions/runs/4242 bash "${script}" >/dev/null 2>&1)
  local c="${dir}/pr-comment.md" run hint start table expected
  run="$(grep -n '^\*\*Run:\*\*' "$c" | cut -d: -f1)"
  hint="$(grep -n '^<!-- eip-last-reviewed head=cccccccccccccccccccccccccccccccccccccccc run=4242 -->$' "$c" | cut -d: -f1)"
  start="$(grep -n '^<!-- eip-since-last-review:start -->$' "$c" | cut -d: -f1)"
  table="$(grep -n '^| Severity | Rule' "$c" | cut -d: -f1)"
  [[ -n "$run" && -n "$hint" && -n "$start" && -n "$table" && "$run" -lt "$hint" && "$hint" -lt "$start" && "$start" -lt "$table" ]]
  walk_check since-order "$?" "run=${run} hint=${hint} start=${start} table=${table}"
  [[ "$(grep -c 'eip-since-last-review:start' "$c")" == 1 && "$(grep -c '^Body\.$' "$c")" == 1 && "$(grep -c 'eip-walkthrough' "$c")" == 0 ]]
  walk_check since-once "$?" "$(grep -n 'since-last-review\|Body' "$c")"
  # Golden: the comment from the hidden marker to the end of the block.
  expected="$(printf '%s\n' '<!-- eip-last-reviewed head=cccccccccccccccccccccccccccccccccccccccc run=4242 -->' '' \
    '<!-- eip-since-last-review:start -->' '<details>' \
    '<summary><strong>Since last review (commit aaaaaaa → ccccccc): 1 new, 0 fixed, 0 still open</strong></summary>' '' 'Body.' '</details>' \
    '<!-- eip-since-last-review:end -->')"
  [[ "$(sed -n "${hint},$((hint + 8))p" "$c")" == "$expected" ]]
  walk_check since-snapshot "$?" "$(sed -n "${hint},$((hint + 8))p" "$c")"
  [[ "$(awk '/^<summary>What is EIP\?<\/summary>$/{f=1} f' "$c" | sed '1,/^<\/details>$/d' | sed '1{/^$/d}')" == "$(printf '# EIP Review Report\n\nNo findings.')" ]]
  walk_check since-rest-of-report "$?" "$(cat "$c")"
  (cd "${dir}" && EIP_HEAD_SHA='cccc"><img src=x>' GITHUB_RUN_ID=4242 bash "${script}" >/dev/null 2>&1)
  [[ "$(grep -c 'eip-last-reviewed' "$c")" == 0 && "$(grep -c 'img src' "$c")" == 0 ]]
  walk_check since-hint-needs-exact-values "$?" "$(grep -n 'eip-last-reviewed' "$c")"
}
since_case

# The merge risk line that the Review Host writes into report.md between its markers goes right after the header line and
# before the run link, without its markers; the rest of report.md follows without it. Without the markers nothing moves.
merge_risk_case() {
  local dir="${root}/merge-risk"
  mkdir -p "${dir}"
  local line='**Merge risk: Moderate** (a normal review is needed), for commit [`ccccccc`](https://github.com/acme-co/acme-orders-web/commit/cccccccccccccccccccccccccccccccccccccccc). Why: 1. PR risk tier is Medium (score 64 of 100).'
  {
    printf '# EIP Review Report\n\n'
    printf '<!-- eip-merge-risk:start -->\n%s\n<!-- eip-merge-risk:end -->\n\n' "${line}"
    printf 'No findings.'
  } > "${dir}/report.md"
  echo '{"findings":[]}' > "${dir}/findings.json"
  (cd "${dir}" && GITHUB_RUN_ID=4242 GITHUB_RUN_URL=https://github.com/acme-co/acme-orders-web/actions/runs/4242 bash "${script}" >/dev/null 2>&1)
  local c="${dir}/pr-comment.md" header risk run
  header="$(grep -n '^\*\*Findings:\*\*' "$c" | cut -d: -f1)"
  risk="$(grep -nF -- "${line}" "$c" | cut -d: -f1)"
  run="$(grep -n '^\*\*Run:\*\*' "$c" | cut -d: -f1)"
  [[ -n "$header" && -n "$risk" && -n "$run" && "$header" -lt "$risk" && "$risk" -lt "$run" ]]
  walk_check merge-risk-order "$?" "header=${header} risk=${risk} run=${run}"
  [[ "$(grep -cF -- "${line}" "$c")" == 1 && "$(grep -c 'eip-merge-risk' "$c")" == 0 ]]
  walk_check merge-risk-once-without-markers "$?" "$(grep -n 'Merge risk\|eip-merge-risk' "$c")"
  [[ "$(awk '/^<summary>What is EIP\?<\/summary>$/{f=1} f' "$c" | sed '1,/^<\/details>$/d' | sed '1{/^$/d}')" == "$(printf '# EIP Review Report\n\nNo findings.')" ]]
  walk_check merge-risk-rest-of-report "$?" "$(cat "$c")"
  printf '# EIP Review Report\n\n%s\n\nNo findings.' "${line}" > "${dir}/report.md"
  (cd "${dir}" && GITHUB_RUN_ID=4242 GITHUB_RUN_URL=https://github.com/acme-co/acme-orders-web/actions/runs/4242 bash "${script}" >/dev/null 2>&1)
  risk="$(grep -nF -- "${line}" "$c" | cut -d: -f1)"
  run="$(grep -n '^\*\*Run:\*\*' "$c" | cut -d: -f1)"
  [[ -n "$risk" && -n "$run" && "$risk" -gt "$run" ]]
  walk_check merge-risk-needs-markers "$?" "risk=${risk} run=${run}"
}
merge_risk_case

# One risk headline: with a merge risk line, the header line has no PR risk tier badge, the merge risk line follows it, the
# change type section follows the merge risk line (without its markers, once), and the Dimensions block shows the badge and
# the tier as one input to the merge risk. A "Risk tier" line that names another tier than the badge stays as it is.
headline_report() { # headline_report <dir> <tier in the Dimensions block>
  {
    printf '# EIP Review Report\n\n'
    printf '<!-- eip-merge-risk:start -->\n%s\n<!-- eip-merge-risk:end -->\n\n' '**Merge risk: Moderate (level 3 of 5)** (a normal review is needed). Why: 1. PR risk tier is Medium (score 64 of 100).'
    printf '<!-- eip-change-type:start -->\n<details>\n<summary><strong>Change type: Bug fix</strong> · severity of the issue fixed: High</summary>\n\n- Signal.\n\n</details>\n<!-- eip-change-type:end -->\n\n'
    printf '<details>\n<summary><strong>Dimensions</strong></summary>\n\n**Risk tier:** %s\n**Risk score:** 64/100\n\n</details>\n\n' "$2"
    printf 'No findings.'
  } > "$1/report.md"
}
headline_case() {
  local dir="${root}/headline"
  mkdir -p "${dir}"
  headline_report "${dir}" Medium
  echo '{"GatePassed":true,"PrRiskMetrics":{"RiskTier":"Medium","RiskScore":64,"TriggeredSignals":[]},"Eip":{"Version":"1.11.0"}}' > "${dir}/run-summary.json"
  echo '{"findings":[]}' > "${dir}/findings.json"
  (cd "${dir}" && GITHUB_RUN_ID=4242 GITHUB_RUN_URL=https://github.com/acme-co/acme-orders-web/actions/runs/4242 bash "${script}" >/dev/null 2>&1)
  local c="${dir}/pr-comment.md" badge='![eip-risk-medium](https://img.shields.io/badge/eip--risk-medium-fb8c00?style=flat-square)'
  local expected
  expected="$(printf '%s\n' '<!-- REVIEW_HOST_REPORT -->' '# iCode Engineering Intelligence Platform (EIP) Report' '' \
    '**Findings:** none · **Gate:** passed · EIP 1.11.0' '' \
    '**Merge risk: Moderate (level 3 of 5)** (a normal review is needed). Why: 1. PR risk tier is Medium (score 64 of 100).' '' \
    '<details>' '<summary><strong>Change type: Bug fix</strong> · severity of the issue fixed: High</summary>' '' '- Signal.' '' '</details>' '' \
    '**Run:** [`4242`](https://github.com/acme-co/acme-orders-web/actions/runs/4242) (artifacts: `findings.json`, `report.md`)')"
  [[ "$(sed -n '1,15p' "$c")" == "${expected}" ]]
  walk_check headline-top-snapshot "$?" "$(diff <(printf '%s\n' "${expected}") <(sed -n '1,15p' "$c"))"
  [[ "$(sed -n 4p "$c")" != *'Risk:'* && "$(sed -n 4p "$c")" != *'eip-risk'* ]]
  walk_check headline-first-line-has-no-tier-badge "$?" "$(sed -n 4p "$c")"
  [[ "$(grep -cF -- "${badge}" "$c")" == 1 ]] && grep -qxF -- "**PR risk tier:** ${badge} Medium, one input to the merge risk above." "$c" \
    && [[ "$(grep -A2 -F -- '**PR risk tier:**' "$c" | sed -n '2,3p')" == "$(printf '\n**Risk score:** 64/100')" ]] \
    && [[ "$(sed -n '/^<summary><strong>Dimensions<\/strong><\/summary>$/,/^<\/details>$/p' "$c" | grep -cF -- "${badge}")" == 1 ]] \
    && ! grep -qF -- '**Risk tier:**' "$c"
  walk_check headline-tier-in-dimensions "$?" "$(grep -n 'eip-risk\|Risk tier' "$c")"
  [[ "$(grep -c 'eip-change-type' "$c")" == 0 && "$(grep -c 'Change type: Bug fix' "$c")" == 1 && "$(grep -c 'eip-merge-risk' "$c")" == 0 ]]
  walk_check headline-change-type-once-without-markers "$?" "$(grep -n 'Change type\|eip-change-type' "$c")"
  [[ "$(awk '/^<summary>What is EIP\?<\/summary>$/{f=1} f' "$c" | sed '1,/^<\/details>$/d' | sed '1{/^$/d}' | head -3)" == "$(printf '# EIP Review Report\n\n<details>')" ]]
  walk_check headline-rest-of-report "$?" "$(cat "$c")"
  # A Dimensions block that names another tier than the badge keeps its line, and the badge shows nowhere.
  headline_report "${dir}" High
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  grep -qxF -- '**Risk tier:** High' "$c" && ! grep -qF -- 'eip-risk' "$c"
  walk_check headline-other-tier-untouched "$?" "$(grep -n 'eip-risk\|Risk tier' "$c")"
  # Without a merge risk line the badge starts the header line, the Dimensions block keeps its line, and the change type still moves up.
  {
    printf '# EIP Review Report\n\n'
    printf '<!-- eip-change-type:start -->\n<details>\n<summary><strong>Change type: Feature</strong></summary>\n\n</details>\n<!-- eip-change-type:end -->\n\n'
    printf '<details>\n<summary><strong>Dimensions</strong></summary>\n\n**Risk tier:** Medium\n\n</details>\n\nNo findings.'
  } > "${dir}/report.md"
  (cd "${dir}" && GITHUB_RUN_ID=4242 GITHUB_RUN_URL=https://github.com/acme-co/acme-orders-web/actions/runs/4242 bash "${script}" >/dev/null 2>&1)
  local change run
  change="$(grep -n 'Change type: Feature' "$c" | cut -d: -f1)"
  run="$(grep -n '^\*\*Run:\*\*' "$c" | cut -d: -f1)"
  [[ "$(sed -n 4p "$c")" == "**Risk:** ${badge} Medium · **Findings:** none · **Gate:** passed · EIP 1.11.0" ]] \
    && grep -qxF -- '**Risk tier:** Medium' "$c" && [[ -n "$change" && -n "$run" && "$change" -lt "$run" && "$(grep -c 'eip-change-type' "$c")" == 0 ]]
  walk_check headline-no-merge-risk-keeps-badge "$?" "$(sed -n '1,12p' "$c")"
}
headline_case

# The embedded Python runs isolated (python -I): a reviewed repository that ships json.py, re.py or unicodedata.py at its
# root cannot shadow a standard-library import and run code in the job. The planted modules write a marker file.
isolation_case() {
  local dir="${root}/planted-stdlib"
  local marker="${root}/planted-stdlib-marker"
  mkdir -p "${dir}"
  printf '# Report\n' > "${dir}/report.md"
  printf '{"PrRiskMetrics":{"RiskTier":"Low","TriggeredSignals":[],"RiskScore":42},"ChangedFileCount":1}\n' > "${dir}/run-summary.json"
  echo '{"findings":[]}' > "${dir}/findings.json"
  local planted
  for planted in json re unicodedata; do
    printf 'open(%s, "w").write("planted %s ran")\n' "'${marker}'" "${planted}" > "${dir}/${planted}.py"
  done
  (cd "${dir}" && bash "${script}" >/dev/null 2>&1)
  if [[ ! -e "${marker}" ]] && grep -qF -- 'the risk score is 42/100.' "${dir}/pr-comment.md"; then
    echo "ok   - planted-stdlib-modules-not-imported"
  else
    echo "FAIL - planted-stdlib-modules-not-imported"
    failures=$((failures + 1))
  fi
}
isolation_case

exit "${failures}"
