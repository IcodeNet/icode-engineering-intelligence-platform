#!/usr/bin/env bash
# Runs a built Review Host binary and checks that its version is the build version, that it reviews a small fixture
# repository, and that the AST path works from the single-file binary (the tree-sitter native libraries load).
# Used by the release dry run (eip-release-dry-run.yml); it needs no network and no credentials.
#
# Usage: check-release-binary.sh <binary> <version> <commit>
#   <binary>   the extracted ReviewHost executable
#   <version>  the version it was built with, without a leading v (1.2.0-dryrun)
#   <commit>   the commit stamped as build metadata (7 to 40 hex characters); the stamp is its first 12 characters
#
# Environment:
#   EIP_BASE_POLICY_PATH  base policy file (default: review-host/policy/policy.yml of this checkout)
#   TREESITTER_DEBUG_LOADER=1 is set for the host run so a failed library load shows in the log.
#   EIP_FIXTURE_DIR       fixture directory with policy.yml and Orders.cs.txt (default: fixtures/release-dry-run beside this script)
#
# The fixture is a throw-away git repository: a base commit with a README and a head commit that adds src/Orders.cs, one method
# whose cyclomatic complexity is above the fixture policy's threshold. The host must report an AST finding for it: a
# PrRisk-FunctionComplexity finding with a line whose message names the function. The regex fallback of the host
# words its finding differently, so a binary whose AST libraries do not load fails this check.
# The fixture policy turns the Pre-merge checks block of report.md off; run-summary.json must still carry PreMergeChecks with the
# six checks (title, description, linked work item, linked issue, scope, docstrings), because the opt-in check runs workflow reads it on
# every run whatever that setting says.
set -euo pipefail

binary="${1:?usage: check-release-binary.sh <binary> <version> <commit>}"
version="${2:?usage: check-release-binary.sh <binary> <version> <commit>}"
commit="${3:?usage: check-release-binary.sh <binary> <version> <commit>}"

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
fixture="${EIP_FIXTURE_DIR:-${here}/fixtures/release-dry-run}"
base_policy="${EIP_BASE_POLICY_PATH:-${here}/../../review-host/policy/policy.yml}"

if [[ ! "${commit}" =~ ^[0-9a-fA-F]{7,40}$ ]]; then
  echo "::error::commit must be 7 to 40 hexadecimal characters"
  exit 1
fi
short="$(printf '%s' "${commit:0:12}" | tr 'A-F' 'a-f')"
expected="${version}+${short}"

if [[ ! -f "${binary}" || ! -x "${binary}" ]]; then
  echo "::error::${binary} is not an executable file"
  exit 1
fi

# 1. --version prints the informational version and exits without reading any environment.
printed="$("${binary}" --version)"
if [[ "${printed}" != "EIP Review Host ${expected}" ]]; then
  echo "::error::--version printed '${printed}', expected 'EIP Review Host ${expected}'"
  exit 1
fi
echo "--version: ${printed}"

# 2. Review the fixture repository.
work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT
repo="${work}/repo"
out="${work}/out"
mkdir -p "${repo}/src"
git -c init.defaultBranch=main init -q "${repo}"
git_commit() {
  git -C "${repo}" -c user.name="EIP dry run" -c user.email="dry-run@example.invalid" -c commit.gpgsign=false commit -q -m "$1"
}
printf '# acme-orders-web\n' > "${repo}/README.md"
git -C "${repo}" add README.md
git_commit "base"
base_sha="$(git -C "${repo}" rev-parse HEAD)"
cp -- "${fixture}/Orders.cs.txt" "${repo}/src/Orders.cs"
git -C "${repo}" add src/Orders.cs
git_commit "head"
head_sha="$(git -C "${repo}" rev-parse HEAD)"
cp -- "${fixture}/policy.yml" "${work}/policy.yml"

set +e
env GITHUB_WORKSPACE="${repo}" EIP_POLICY_PATH="${work}/policy.yml" EIP_POLICY_SOURCE=base \
  EIP_BASE_POLICY_PATH="${base_policy}" EIP_OUTPUT="${out}" EIP_BASE_SHA="${base_sha}" EIP_HEAD_SHA="${head_sha}" \
  EIP_ADVISORY_ONLY=true EIP_COMMIT="${head_sha}" TREESITTER_DEBUG_LOADER=1 \
  "${binary}" > "${work}/host.log" 2>&1
status=$?
set -e
cat "${work}/host.log"
if [[ "${status}" -ne 0 ]]; then
  echo "::error::the Review Host exited with status ${status} on the fixture"
  exit 1
fi
if ! grep -qF "EIP Review Host (${expected}): wrote findings.json" "${work}/host.log"; then
  echo "::error::the run banner does not carry the build version ${expected}"
  exit 1
fi

# 3. The artefacts carry the same version, and the AST finding exists.
python3 -I - "${out}" "${version}" "${expected}" <<'PY'
import json, os, sys

out, version, expected = sys.argv[1:4]
errors = []

def load(name):
    path = os.path.join(out, name)
    try:
        with open(path, encoding="utf-8") as handle:
            return json.load(handle)
    except (OSError, ValueError) as exc:
        errors.append(f"{name} is missing or does not parse: {exc}")
        return None

findings = load("findings.json")
sarif = load("results.sarif")
summary = load("run-summary.json")

if sarif is not None:
    driver = sarif["runs"][0]["tool"]["driver"]
    if driver.get("version") != version:
        errors.append(f"results.sarif tool.driver.version is {driver.get('version')!r}, expected {version!r}")
if findings is not None:
    if (findings.get("eip") or {}).get("version") != expected:
        errors.append(f"findings.json eip.version is {(findings.get('eip') or {}).get('version')!r}, expected {expected!r}")
    ast = []
    for finding in findings.get("findings", []):
        fid = finding.get("Id") or finding.get("id") or ""
        line = finding.get("Line") if "Line" in finding else finding.get("line")
        message = finding.get("Message") or finding.get("message") or ""
        if fid.startswith("PrRisk-") and line and "Function `" in message:
            ast.append(fid)
    if not ast:
        for finding in findings.get("findings", []):
            print("finding:", finding.get("Id"), finding.get("File"), finding.get("Line"), (finding.get("Message") or "")[:160])
        errors.append("no AST finding (PrRisk-* with a line and a named function): the tree-sitter libraries may not load from the single-file binary")
    else:
        print(f"AST findings: {', '.join(sorted(set(ast)))}")
if summary is not None:
    if (summary.get("Eip") or {}).get("Version") != expected:
        errors.append(f"run-summary.json Eip.Version is {(summary.get('Eip') or {}).get('Version')!r}, expected {expected!r}")
    pre_merge = summary.get("PreMergeChecks")
    ids = [c.get("Id") for c in (pre_merge or {}).get("Checks") or [] if isinstance(c, dict)]
    if ids != ["title", "description", "linked-work-item", "linked-issue", "scope", "docstrings"]:
        errors.append(f"run-summary.json PreMergeChecks lists {ids!r}; it must list the six checks even when report.preMergeChecks.enabled is false")
    elif (pre_merge or {}).get("CheckRunsEnabled") is not False:
        errors.append(f"run-summary.json PreMergeChecks.CheckRunsEnabled is {(pre_merge or {}).get('CheckRunsEnabled')!r}; the fixture policy leaves report.checkRuns off")
    else:
        print("run-summary.json carries PreMergeChecks with the six checks while the report block is off")

if errors:
    print("\n".join(f"::error::{e}" for e in errors))
    sys.exit(1)
print(f"artefacts carry {expected}; SARIF driver version is {version}")
PY
echo "Release binary check passed"
