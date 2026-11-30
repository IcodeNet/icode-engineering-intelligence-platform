#!/usr/bin/env bash
# Export a GitHub PR to the Golden test set format using gh CLI.
# Usage: ./export-pr-to-golden.sh <PR_NUMBER> [REPO] [OUTPUT_DIR]
#   PR_NUMBER  - Pull request number (e.g. 42)
#   REPO       - Optional: owner/repo (e.g. acme-co/acme-orders-web). Default: current repo from gh.
#   OUTPUT_DIR - Optional: path to Golden/Cases. Default: ../src/ReviewHost.Tests/Golden/Cases (relative to scripts dir)
#
# Requires: gh (GitHub CLI), jq
# After export: run EIP against the PR, then manually curate expected_findings.json (remove false positives, add missing true positives).

set -e

PR_NUMBER="$1"
REPO="${2:-}"
CASES_DIR="${3:-}"

if [[ -z "$PR_NUMBER" ]]; then
  echo "Usage: $0 <PR_NUMBER> [REPO] [OUTPUT_DIR]"
  echo "  Example: $0 42 acme-co/acme-orders-web"
  exit 1
fi

GH_ARGS=()
[[ -n "$REPO" ]] && GH_ARGS+=(-R "$REPO")

# Resolve cases dir: default to script dir -> review-host/src/ReviewHost.Tests/Golden/Cases
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
DEFAULT_CASES="$(cd "$SCRIPT_DIR/../src/ReviewHost.Tests/Golden/Cases" 2>/dev/null && pwd)"
CASES_DIR="${CASES_DIR:-$DEFAULT_CASES}"
if [[ ! -d "$CASES_DIR" ]]; then
  echo "Cases directory not found: $CASES_DIR"
  exit 1
fi

echo "Fetching PR #$PR_NUMBER..."
DIFF="$(gh pr diff "$PR_NUMBER" "${GH_ARGS[@]}" 2>/dev/null)" || { echo "Failed to get diff (gh pr diff $PR_NUMBER). Check PR number and repo."; exit 1; }
FILES_JSON="$(gh pr view "$PR_NUMBER" "${GH_ARGS[@]}" --json files -q '.files[].path' 2>/dev/null)" || { echo "Failed to get files (gh pr view $PR_NUMBER --json files)."; exit 1; }

# Build changedFiles array: one line per path from jq -r output
CHANGED_FILES=$(echo "$FILES_JSON" | jq -R -s -c 'split("\n") | map(select(length>0))')
if [[ "$CHANGED_FILES" == "[]" ]]; then
  echo "No changed files returned for PR #$PR_NUMBER"
  exit 1
fi

# Default policy (permissive so we get a variety of findings; tune as needed)
POLICY_YAML="prRisk:
  enabled: true
  warnIfChangedFilesOver: 100
  warnIfDiffLinesOver: 5000
  warnIfDeletesUnderPaths: []
  warnIfComponentComplexityOver: 5
  warnIfConditionalLogicOver: 5
  warnIfBranchingLogicOver: 5
  warnIfCyclomaticComplexityOver: 10
  warnIfDataApiDependencyFilesOver: 2
  warnIfRiskScoreOver: 50
"

CASE_NAME="pr-${PR_NUMBER}-$(echo "$REPO" | tr '/' '-' 2>/dev/null || echo "local")"
CASE_DIR="$CASES_DIR/$CASE_NAME"
mkdir -p "$CASE_DIR"

# Build case.json with jq (proper escaping)
jq -n \
  --arg repoRoot "." \
  --argjson changedFiles "$CHANGED_FILES" \
  --arg unifiedDiff "$DIFF" \
  --arg policyYaml "$POLICY_YAML" \
  '{repoRoot: $repoRoot, changedFiles: $changedFiles, unifiedDiff: $unifiedDiff, policyYaml: $policyYaml}' \
  > "$CASE_DIR/case.json"

echo '[]' > "$CASE_DIR/expected_findings.json"

echo "Exported to $CASE_DIR"
echo "  - case.json (diff + changed files + policy)"
echo "  - expected_findings.json (empty; add expected finding IDs after manual review)"
echo ""
echo "Next steps:"
echo "  1. Run EIP on this PR (or use the exported diff) and note which findings are true positives."
echo "  2. Edit expected_findings.json and add entries like: {\"id\": \"PrRisk-CyclomaticComplexity\"} for each verified finding."
echo "  3. Run tests: dotnet test --filter GoldenSetTests"
