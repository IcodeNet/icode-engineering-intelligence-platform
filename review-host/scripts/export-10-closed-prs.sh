#!/usr/bin/env bash
# Export 10 closed PRs from a GitHub repo into the Golden test set.
# Uses existing review comments / closed PRs as a testing ground for EIP.
# Usage: ./export-10-closed-prs.sh [REPO] [OUTPUT_DIR]
#   REPO       - Optional: owner/repo (e.g. acme-co/acme-orders-web). Default: current repo from gh.
#   OUTPUT_DIR - Optional: path to Golden/Cases. Default: ../src/ReviewHost.Tests/Golden/Cases
#
# Requires: gh, jq. Uses export-pr-to-golden.sh for each PR.
# After running: use bootstrap tool or run EIP on each case and fill expected_findings.json, then run GoldenSetTests.

set -e

REPO="${1:-}"
CASES_DIR="${2:-}"
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
EXPORT_SCRIPT="$SCRIPT_DIR/export-pr-to-golden.sh"

if [[ ! -x "$EXPORT_SCRIPT" ]]; then
  echo "Missing or not executable: $EXPORT_SCRIPT"
  exit 1
fi

GH_ARGS=()
[[ -n "$REPO" ]] && GH_ARGS=(-R "$REPO")

echo "Listing 10 closed PRs..."
PR_LIST=$(gh pr list --state closed --limit 10 --json number "${GH_ARGS[@]}" 2>/dev/null) || { echo "Failed to list PRs (gh pr list). Check repo and gh auth."; exit 1; }
PR_NUMBERS=$(echo "$PR_LIST" | jq -r '.[].number')
COUNT=$(echo "$PR_NUMBERS" | wc -l | tr -d ' ')
if [[ "$COUNT" -eq 0 ]]; then
  echo "No closed PRs found."
  exit 0
fi

echo "Found $COUNT closed PR(s). Exporting..."
EXPORTED=0
for N in $PR_NUMBERS; do
  if "$EXPORT_SCRIPT" "$N" "$REPO" "$CASES_DIR"; then
    ((EXPORTED+=1))
  else
    echo "  (Skipped PR #$N)"
  fi
done

echo ""
echo "Exported $EXPORTED case(s)."
echo "Next: bootstrap expected findings from current EIP output, then run GoldenSetTests:"
echo "  cd review-host && dotnet run --project tools/BootstrapGolden -- --cases src/ReviewHost.Tests/Golden/Cases"
echo "  dotnet test src/ReviewHost.Tests/ReviewHost.Tests.csproj --filter GoldenSetTests"
