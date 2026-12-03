#!/usr/bin/env bash
# Build eip-outcome.json for dismiss/accept tracking.
# Reads run-summary.json and MERGED (true|false) from env; writes eip-outcome.json.
# Use when a PR is closed: download the last EIP run's run-summary artifact, set MERGED, run this script, then upload eip-outcome.json.
set -euo pipefail
RUN_SUMMARY_PATH="${EIP_RUN_SUMMARY_PATH:-run-summary.json}"
MERGED="${MERGED:-false}"
OUTPUT_PATH="${EIP_OUTCOME_OUTPUT:-eip-outcome.json}"

if [[ ! -f "$RUN_SUMMARY_PATH" ]]; then
  echo "::warning::run-summary not found at $RUN_SUMMARY_PATH; skipping outcome payload."
  exit 0
fi

python_bin=""
command -v python3 >/dev/null 2>&1 && python_bin="python3"
[[ -z "$python_bin" ]] && command -v python >/dev/null 2>&1 && python_bin="python"
if [[ -z "$python_bin" ]]; then
  echo "::warning::python not found; skipping outcome payload."
  exit 0
fi

export EIP_RUN_SUMMARY_PATH="$RUN_SUMMARY_PATH" MERGED EIP_OUTCOME_OUTPUT="$OUTPUT_PATH"
"$python_bin" -I -c "
import json
import os
from datetime import datetime, timezone

path = os.environ.get('EIP_RUN_SUMMARY_PATH', 'run-summary.json')
merged = os.environ.get('MERGED', 'false').lower() in ('1', 'true', 'yes')
out_path = os.environ.get('EIP_OUTCOME_OUTPUT', 'eip-outcome.json')

with open(path, 'r', encoding='utf-8') as f:
    run = json.load(f)

outcome = {
    'schemaVersion': '1.0',
    'repository': run.get('Repository'),
    'pullRequestNumber': run.get('PullRequestNumber'),
    'merged': merged,
    'headSha': run.get('HeadSha'),
    'runId': run.get('RunId'),
    'timestamp': run.get('Timestamp', datetime.now(timezone.utc).isoformat()),
    'recordedAt': datetime.now(timezone.utc).isoformat(),
    'activeFindings': run.get('ActiveFindings', 0),
    'gatePassed': run.get('GatePassed', True),
    'countsBySeverity': run.get('CountsBySeverity') or {},
    'countsByRule': run.get('CountsByRule') or {},
}
with open(out_path, 'w', encoding='utf-8') as f:
    json.dump(outcome, f, indent=2)
print('Wrote', out_path)
"
