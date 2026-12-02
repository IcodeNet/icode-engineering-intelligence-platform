#!/usr/bin/env bash
# Build pr-comment.md from report.md: marker, title, one-line header (risk badge, review effort, active findings by
# severity, gate result, EIP version and short commit), run link, findings table (at most MAX_TABLE_ROWS rows), the collapsed risk
# rationale and "What is EIP?", then report.md.
# Requires report.md to exist. Reads GITHUB_RUN_URL and GITHUB_RUN_ID from env. When EIP_CALLER_BANNER_PATH names a
# regular file (written by caller-workflow-change.py outside the workspace), its text follows the marker.
set -euo pipefail
[[ -f report.md ]] || exit 0
marker='<!-- REVIEW_HOST_REPORT -->'
# Python helpers shared by the two summary steps below: escaping of untrusted text, a tolerant JSON reader and a
# one-line cut. Output errors are replaced, so a lone surrogate in an artefact cannot stop a step.
read -r -d '' py_common <<'PY' || true
import json
import os
import sys
import unicodedata

sys.stdout.reconfigure(encoding="utf-8", errors="replace")

def md_escape(text):
    # Untrusted text as literal Markdown: no links, images, HTML, table breaks or "@" mentions.
    out = []
    for ch in str(text):
        if ch in "\r\n\t":
            out.append(" ")
        elif ch == "&":
            out.append("&amp;")
        elif ch == "<":
            out.append("&lt;")
        elif ch == ">":
            out.append("&gt;")
        elif ch == "@":
            out.append("&#64;")
        elif ch in "\\`*_{}[]()#+!|~":
            out.append("\\" + ch)
        else:
            out.append(ch)
    return "".join(out)

def read_json(path):
    if not os.path.exists(path):
        return {}
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
        return data if isinstance(data, dict) else {}
    except Exception:
        return {}

def one_line(text, limit):
    # Control characters become spaces, runs of white space fold to one, and the text is cut to limit characters.
    text = "".join(" " if unicodedata.category(ch) == "Cc" else ch for ch in str(text or ""))
    text = " ".join(text.split())
    return text if len(text) <= limit else text[: limit - 1].rstrip() + "\u2026"
PY
py_run() { # py_run: run the Python program on stdin after the shared helpers
  { printf '%s\n' "$py_common"; cat; } | "$python_bin" -
}
{
  risk_tier="Low"
  risk_reasons="No elevated deterministic risk signals were detected above configured thresholds."
  python_bin=""
  if command -v python3 >/dev/null 2>&1; then
    python_bin="python3"
  elif command -v python >/dev/null 2>&1; then
    python_bin="python"
  fi
  if [[ -n "$python_bin" ]]; then
    risk_payload="$(py_run <<'PY'
run_summary = read_json("run-summary.json")
findings_doc = read_json("findings.json")
pr_metrics = run_summary.get("PrRiskMetrics") or {}

# Prefer computed risk tier and signals from run-summary.json when present
tier = (pr_metrics.get("RiskTier") or "").strip() or None
triggered = pr_metrics.get("TriggeredSignals") or []
reasons = []
if tier:
    if triggered:
        for sig in triggered:
            reasons.append(f"Triggered: {md_escape(sig)}.")
    if not reasons:
        score = pr_metrics.get("RiskScore")
        if score is not None:
            reasons.append(f"PR risk score: {md_escape(score)}/100.")
    if not reasons:
        reasons.append("Risk tier from EIP dimension aggregation.")

# Cross-repo / architecture drift summary (advisory)
raw_findings = findings_doc.get("findings") or []
cross_repo_findings = [
    f for f in raw_findings
    if (f.get("Rule") == "CrossRepo-BoundaryViolation" or f.get("rule") == "CrossRepo-BoundaryViolation")
    and not (f.get("IsSuppressed") or f.get("isSuppressed"))
]
if cross_repo_findings:
    reasons.append(f"Cross-repo/architecture drift: {len(cross_repo_findings)} boundary violation(s).")

# Fallback: derive tier and reasons from findings and counts when PrRiskMetrics missing
if not tier:
    active_prrisk = [
        f for f in raw_findings
        if (f.get("Rule") == "PrRisk" or f.get("rule") == "PrRisk")
        and not (f.get("IsSuppressed") or f.get("isSuppressed"))
    ]
    prrisk_ids = set((f.get("Id") or f.get("id") or "").strip() for f in active_prrisk)
    changed_file_count = run_summary.get("ChangedFileCount") or findings_doc.get("changedFileCount") or 0
    diff_line_count = run_summary.get("DiffLineCount") or findings_doc.get("diffLineCount") or 0

    if changed_file_count >= 80:
        reasons.append(f"Broad change scope ({changed_file_count} files touched).")
    elif changed_file_count >= 40:
        reasons.append(f"Medium-to-large scope ({changed_file_count} files touched).")
    if diff_line_count >= 2500:
        reasons.append(f"Very large diff volume ({diff_line_count} lines).")
    elif diff_line_count >= 1200:
        reasons.append(f"Elevated diff volume ({diff_line_count} lines).")
    if "PrRisk-DeletesUnderPath" in prrisk_ids:
        reasons.append("Deletes under sensitive paths were detected.")
    if "PrRisk-ChangedFilesOver" in prrisk_ids:
        reasons.append("Changed-file threshold was exceeded.")
    if "PrRisk-DiffLinesOver" in prrisk_ids:
        reasons.append("Diff-line threshold was exceeded.")

    if len(active_prrisk) >= 4 or changed_file_count >= 80 or diff_line_count >= 2500:
        tier = "High"
    elif len(active_prrisk) >= 2 or changed_file_count >= 40 or diff_line_count >= 1200:
        tier = "Medium"
    else:
        tier = "Low"
    if not reasons:
        reasons.append("No elevated deterministic risk signals were detected above configured thresholds.")

tier = tier or "Low"
if not reasons:
    reasons.append("No elevated deterministic risk signals were detected above configured thresholds.")

print("".join(ch for ch in tier if ch.isalpha()) or "Low")
for r in reasons:
    print(r.replace("\n", " "))
PY
)"
    if [[ -n "${risk_payload:-}" ]]; then
      risk_tier="$(printf '%s\n' "$risk_payload" | sed -n '1p')"
      risk_reasons="$(printf '%s\n' "$risk_payload" | sed -n '2,$p')"
    fi
  fi
  risk_label="eip-risk-${risk_tier,,}"
  # Write label for workflow step "Apply EIP risk label to PR" (visible in PR list)
  echo "$risk_label" > .eip-risk-label
  risk_badge_color="2ea043"
  risk_badge_message="${risk_tier,,}"
  case "${risk_tier,,}" in
    low)
      risk_badge_color="2ea043"   # green
      ;;
    medium)
      risk_badge_color="fb8c00"   # orange
      ;;
    high)
      risk_badge_color="d73a49"   # red
      ;;
  esac
  risk_badge_url="https://img.shields.io/badge/eip--risk-${risk_badge_message}-${risk_badge_color}?style=flat-square"

  echo "$marker"
  if [[ -n "${EIP_CALLER_BANNER_PATH:-}" && -f "${EIP_CALLER_BANNER_PATH}" && ! -L "${EIP_CALLER_BANNER_PATH}" ]]; then
    cat "${EIP_CALLER_BANNER_PATH}"
  fi
  echo "# iCode Engineering Intelligence Platform (EIP) Report"
  echo ""
  risk_badge="![${risk_label}](${risk_badge_url})"
  summary_md=""
  if [[ -n "$python_bin" ]]; then
    summary_md="$(EIP_RISK_BADGE="$risk_badge" EIP_RISK_TIER="$risk_tier" EIP_MAX_TABLE_ROWS=20 py_run <<'PY'
import re

SEVERITIES = ["Blocker", "Major", "Minor", "Info"]
MESSAGE_MAX = 120
PATH_MAX = 200

def field(obj, name):
    # findings.json writes some finding properties in PascalCase and the rest in lower camel case.
    if not isinstance(obj, dict):
        return None
    value = obj.get(name)
    if value is None:
        value = obj.get(name[:1].lower() + name[1:])
    if value is None:
        value = obj.get(name[:1].upper() + name[1:])
    return value


run_summary = read_json("run-summary.json")
findings_doc = read_json("findings.json")
raw = findings_doc.get("findings")
active = [f for f in (raw if isinstance(raw, list) else []) if isinstance(f, dict) and not field(f, "IsSuppressed")]

def severity_of(f):
    value = str(field(f, "severity") or "")
    return next((s for s in SEVERITIES if s.lower() == value.lower()), "Info")

counts = {s: 0 for s in SEVERITIES}
for f in active:
    counts[severity_of(f)] += 1
by_severity = ", ".join(f"{counts[s]} {s}" for s in SEVERITIES if counts[s])

parts = [f"**Risk:** {os.environ['EIP_RISK_BADGE']} {os.environ['EIP_RISK_TIER']}"]
# Review effort (run-summary.json 1.7): left out when the block is missing (an older summary, report.reviewEffort.enabled false) or not whole numbers in range.
effort = run_summary.get("ReviewEffort")
if isinstance(effort, dict):
    score, minutes = effort.get("Score"), effort.get("Minutes")
    if type(score) is int and 1 <= score <= 5 and type(minutes) is int and 0 < minutes <= 10000:
        parts.append(f"**Effort:** {score}/5 (~{minutes} min)")
parts.append(f"**Findings:** {by_severity or 'none'}")
gate = run_summary.get("GatePassed")
if isinstance(gate, bool):
    parts.append("**Gate:** " + ("passed" if gate else "failed"))
stamp = run_summary.get("Eip") or findings_doc.get("eip") or {}
version = str(field(stamp, "Version") or "").split("+", 1)[0]
commit = str(field(stamp, "Commit") or "")
if re.fullmatch(r"[0-9A-Za-z.-]{1,40}", version):
    label = f"EIP {version}"
    if re.fullmatch(r"[0-9a-f]{7,40}", commit):
        label += f" ({commit[:7]})"
    parts.append(label)
print(" · ".join(parts))

if active:
    try:
        max_rows = max(1, int(os.environ.get("EIP_MAX_TABLE_ROWS", "20")))
    except ValueError:
        max_rows = 20
    rank = {s: i for i, s in enumerate(SEVERITIES)}
    ordered = sorted(active, key=lambda f: (rank[severity_of(f)], str(field(f, "File") or ""), field(f, "Line") if type(field(f, "Line")) is int else 0))
    print("")
    print("| Severity | Rule | File:line | Message |")
    print("|----------|------|-----------|---------|")
    for f in ordered[:max_rows]:
        path = str(field(f, "File") or "")
        line = field(f, "Line")
        where = md_escape(one_line(path, PATH_MAX)) if path else "—"
        if path and type(line) is int and line > 0:
            where += f":{line}"
        rule = md_escape(one_line(field(f, "Rule"), MESSAGE_MAX))
        print(f"| {severity_of(f)} | {rule} | {where} | {md_escape(one_line(field(f, 'Message'), MESSAGE_MAX))} |")
    if len(ordered) > max_rows:
        print("")
        print(f"…and {len(ordered) - max_rows} more in `findings.json`.")
PY
)" || summary_md=""
  fi
  if [[ -n "$summary_md" ]]; then
    printf '%s\n' "$summary_md" | sed -n '1p'
  else
    echo "**Risk:** ${risk_badge} ${risk_tier}"
  fi
  echo ""
  # Explicit run link so the comment clearly reflects this run (avoids stale display).
  if [[ -n "${GITHUB_RUN_URL:-}" ]]; then
    if [[ -n "${GITHUB_RUN_ID:-}" ]]; then
      echo "**Run:** [\`${GITHUB_RUN_ID}\`](${GITHUB_RUN_URL}) (artifacts: \`findings.json\`, \`report.md\`)"
    else
      echo "**Run:** [View workflow run](${GITHUB_RUN_URL}) (artifacts: \`findings.json\`, \`report.md\`)"
    fi
    echo ""
  fi
  # Findings table (lines after the header line); empty when there is no active finding.
  summary_table="$(printf '%s\n' "$summary_md" | sed -n '2,$p')"
  if [[ -n "${summary_table//[[:space:]]/}" ]]; then
    printf '%s\n' "$summary_table" | sed '/./,$!d'
    echo ""
  fi
  echo "<details>"
  echo "<summary>Why EIP identified this PR as <strong>${risk_tier}</strong> risk</summary>"
  echo ""
  echo "This risk level is derived from deterministic PR signals (scope, diff volume, and policy-triggered PR risk findings)."
  echo ""
  while IFS= read -r line; do
    [[ -z "$line" ]] && continue
    echo "- $line"
  done <<< "${risk_reasons:-}"
  echo ""
  echo "These signals are advisory by default and help reviewers prioritize where to inspect and test first."
  echo "</details>"
  echo ""
  echo "<details>"
  echo "<summary>What is EIP?</summary>"
  echo ""
  echo "**Engineering Intelligence** = policy checks, heuristics (e.g. PR size), and expectations (e.g. test-with-source). Complementary to lint, tests, E2E, and security. Not a replacement."
  echo ""
  echo "EIP is an **inspection and policy** layer that runs alongside your existing CI. It does not run your app, linters, or tests. It adds:"
  echo ""
  echo "- **Policy:** e.g. policy file present, severity thresholds."
  echo "- **Heuristics:** e.g. PR size (file count), risk signals."
  echo "- **Expectations:** e.g. when UI source changes, a test file change is expected."
  echo "- **Secret-in-diff scan** and **architecture boundary** checks (e.g. no forbidden imports in app code)."
  echo ""
  echo "Findings are advisory by default. This check complements lint, unit tests, end-to-end tests, security scanners and your CI pipelines."
  echo "</details>"
  echo ""
  cat report.md
  echo ""
} > pr-comment.md
