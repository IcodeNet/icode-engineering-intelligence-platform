#!/usr/bin/env bash
# Opens one Azure Boards work item per new, active finding of a findings.json at or above a severity.
#
#   findings-to-boards.sh [--findings findings.json] [--min-severity Major] [--type Bug]
#                         [--org-url https://dev.azure.com/<org>] [--project <project>] [--pr-url <url>] [--dry-run]
#
# This is the boards entry point next to findings-to-issues.sh. It adds no logic of its own: it runs
# .github/scripts/create-ado-work-items.sh of the same checkout with every argument unchanged, so the filters (status
# "new", not suppressed, at or above --min-severity), the fingerprint tag eip-fp-<FingerprintV2> that prevents a second
# work item, the escaping, --dry-run and the exit codes are those of that script (run it with --help for the details).
# Use it from a checkout of this repository; a copy of this file alone has no script to call.
#
# The credential is AZURE_DEVOPS_EXT_PAT set from a secret (scope Work Items: Read & write) or `az login`.
set -euo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
target="${here}/../../.github/scripts/create-ado-work-items.sh"
if [[ ! -f "${target}" ]]; then
  echo "findings-to-boards: ${target} not found; run this script from a checkout of the EIP repository." >&2
  exit 2
fi
exec bash "${target}" "$@"
