#!/usr/bin/env bash
# Build trend-report.md from run-summary.json (trend aggregates for dashboards / weekly digest).
# Reads EIP_RUN_SUMMARY_PATH or ./run-summary.json. When persistence is used, a caller can pass a path
# to a fetched run-summary or aggregate multiple summaries externally and pass the result.
set -euo pipefail
OUTPUT_DIR="${EIP_OUTPUT:-.}"
SUMMARY_PATH="${EIP_RUN_SUMMARY_PATH:-$OUTPUT_DIR/run-summary.json}"
REPORT_MD="$OUTPUT_DIR/trend-report.md"
REPORT_JSON="$OUTPUT_DIR/trend-report.json"

if [[ ! -f "$SUMMARY_PATH" ]]; then
  echo "No run-summary.json at $SUMMARY_PATH; writing placeholder trend-report."
  echo "# EIP Trend Report" > "$REPORT_MD"
  echo "" >> "$REPORT_MD"
  echo "No run-summary data available for this period. Run the EIP Review workflow to produce run-summary.json (with trend aggregates)." >> "$REPORT_MD"
  echo '{"schemaVersion":"1.0","riskTier":null,"topRecurringRules":[],"topFilesByFindings":[],"message":"no run-summary"}' > "$REPORT_JSON"
  exit 0
fi

python_bin=""
if command -v python3 >/dev/null 2>&1; then
  python_bin="python3"
elif command -v python >/dev/null 2>&1; then
  python_bin="python"
fi

if [[ -z "$python_bin" ]]; then
  echo "Python not found; writing minimal trend-report from jq if available."
  if command -v jq >/dev/null 2>&1; then
    jq -r '.Trend // empty | "Risk tier: \(.RiskTier)\nRisk score: \(.RiskScore)\n"' "$SUMMARY_PATH" > "$REPORT_MD" 2>/dev/null || true
    [[ -s "$REPORT_MD" ]] || echo "# EIP Trend Report\n\nNo Trend block in run-summary." > "$REPORT_MD"
  else
    echo "# EIP Trend Report" > "$REPORT_MD"
    echo "" >> "$REPORT_MD"
    echo "run-summary.json present but no python/jq to generate report." >> "$REPORT_MD"
  fi
  exit 0
fi

"$python_bin" - "$SUMMARY_PATH" "$REPORT_MD" "$REPORT_JSON" <<'PY'
import json
import sys
from pathlib import Path

summary_path = sys.argv[1]
report_md = sys.argv[2]
report_json = sys.argv[3]

with open(summary_path, "r", encoding="utf-8") as f:
    data = json.load(f)

trend = data.get("Trend") or {}
tier = trend.get("RiskTier") or "Low"
score = trend.get("RiskScore")
top_rules = trend.get("TopRecurringRules") or []
top_files = trend.get("TopFilesByFindings") or []

lines = [
    "# EIP Trend Report",
    "",
    f"**Risk tier:** {tier}",
]
if score is not None:
    lines.append(f"**Risk score:** {score}/100")
lines.append("")
if top_rules:
    lines.append("## Top recurring rules")
    lines.append("")
    for r in top_rules[:10]:
        lines.append(f"- {r.get('Rule', '')}: {r.get('Count', 0)}")
    lines.append("")
if top_files:
    lines.append("## Top files by finding count")
    lines.append("")
    for f in top_files[:10]:
        lines.append(f"- `{f.get('File', '')}`: {f.get('Count', 0)}")
    lines.append("")

Path(report_md).write_text("\n".join(lines), encoding="utf-8")

out = {"schemaVersion": "1.0", "riskTier": tier, "riskScore": score,
       "topRecurringRules": top_rules, "topFilesByFindings": top_files}
Path(report_json).write_text(json.dumps(out, indent=2), encoding="utf-8")
PY

echo "Wrote $REPORT_MD and $REPORT_JSON"
