#!/usr/bin/env bash
# Offline test for check-release-binary.sh with a stub Review Host: a binary that reports the build version everywhere and
# an AST finding passes; a wrong --version, a banner or artefact version that differs, a missing AST finding (including the
# regex fallback wording) and a failing run all fail.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../check-release-binary.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
version="1.2.0-dryrun"
commit="0123456789abcdef0123456789abcdef01234567"
short="0123456789ab"

# The stub behaves as STUB_MODE says: ok, wrong-flag, wrong-banner, wrong-sarif, wrong-stamp, no-ast, regex-fallback, no-line,
# no-pre-merge (run-summary.json without PreMergeChecks), crash.
cat > "${root}/ReviewHost" <<'STUB'
#!/usr/bin/env bash
mode="${STUB_MODE:-ok}"
info="${STUB_INFO}"
plain="${STUB_VERSION}"
if [[ "${1:-}" == "--version" ]]; then
  [[ "${mode}" == "wrong-flag" ]] && info="9.9.9+deadbeef0000"
  echo "EIP Review Host ${info}"
  exit 0
fi
[[ "${mode}" == "crash" ]] && { echo "boom" >&2; exit 3; }
out="${EIP_OUTPUT}"
mkdir -p "${out}"
sarif_version="${plain}"; stamp="${info}"; banner="${info}"
[[ "${mode}" == "wrong-sarif" ]] && sarif_version="1.0.0"
[[ "${mode}" == "wrong-stamp" ]] && stamp="1.0.0"
[[ "${mode}" == "wrong-banner" ]] && banner="1.0.0"
line=12; message='Function `Route` is over its per-function limits: cyclomatic complexity 9 (limit 3).'
[[ "${mode}" == "no-line" ]] && line=null
[[ "${mode}" == "regex-fallback" ]] && message='Cyclomatic complexity proxy is high (9); threshold is 3. This file contributes 9 complexity signal(s).'
findings='[{"Id":"PrRisk-FunctionComplexity","Line":'"${line}"',"Message":"'"${message}"'"}]'
[[ "${mode}" == "no-ast" ]] && findings='[]'
printf '{"eip":{"version":"%s","commit":"x"},"findings":%s}' "${stamp}" "${findings}" > "${out}/findings.json"
printf '{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"EIP","version":"%s"}}}]}' "${sarif_version}" > "${out}/results.sarif"
pre_merge='{"CheckRunsEnabled":false,"Checks":[{"Id":"title"},{"Id":"description"},{"Id":"linked-work-item"},{"Id":"linked-issue"},{"Id":"scope"},{"Id":"docstrings"}]}'
[[ "${mode}" == "no-pre-merge" ]] && pre_merge='null'
printf '{"Eip":{"Version":"%s","Commit":"x"},"PreMergeChecks":%s}' "${stamp}" "${pre_merge}" > "${out}/run-summary.json"
echo "EIP Review Host (${banner}): wrote findings.json, report.md, results.sarif, run-summary.json, routing.json to ${out}; 1 changed file(s); 1 finding(s); gate passed."
STUB
chmod +x "${root}/ReviewHost"

# The stub does not read policies, but the fixture and the base policy must exist for the real script's copy and path.
mkdir -p "${root}/fixture"
cp "${here}/../fixtures/release-dry-run/Orders.cs.txt" "${here}/../fixtures/release-dry-run/policy.yml" "${root}/fixture/"

run_check() { # run_check <mode>
  STUB_MODE="$1" STUB_INFO="${version}+${short}" STUB_VERSION="${version}" EIP_FIXTURE_DIR="${root}/fixture" \
    bash "${script}" "${root}/ReviewHost" "${version}" "${commit}" > "${root}/run.log" 2>&1
}

if run_check ok && grep -q "Release binary check passed" "${root}/run.log" && grep -q "AST findings: PrRisk-FunctionComplexity" "${root}/run.log" && grep -q "carries PreMergeChecks with the six checks" "${root}/run.log"; then
  echo "ok   - a correct binary passes"
else
  echo "FAIL - a correct binary passes"; cat "${root}/run.log"; failures=$((failures + 1))
fi

for mode in wrong-flag wrong-banner wrong-sarif wrong-stamp no-ast regex-fallback no-line no-pre-merge crash; do
  if run_check "${mode}"; then
    echo "FAIL - ${mode} should fail"; cat "${root}/run.log"; failures=$((failures + 1))
  else
    echo "ok   - ${mode} fails"
  fi
done

# The fixture repository reaches the host: the stub is run with the head commit and the policy outside the checkout.
cat > "${root}/ReviewHost-env" <<'STUB'
#!/usr/bin/env bash
if [[ "${1:-}" == "--version" ]]; then echo "EIP Review Host ${STUB_INFO}"; exit 0; fi
{
  echo "workspace=${GITHUB_WORKSPACE}"; echo "policy=${EIP_POLICY_PATH}"; echo "source=${EIP_POLICY_SOURCE}"
  echo "advisory=${EIP_ADVISORY_ONLY}"; echo "base=${EIP_BASE_SHA}"; echo "head=${EIP_HEAD_SHA}"
  echo "files=$(git -C "${GITHUB_WORKSPACE}" diff --name-only "${EIP_BASE_SHA}" "${EIP_HEAD_SHA}" | tr '\n' ' ')"
  echo "policyexists=$([[ -f "${EIP_POLICY_PATH}" ]] && echo yes || echo no)"
} > "${STUB_ENV_FILE}"
exit 3
STUB
chmod +x "${root}/ReviewHost-env"
STUB_INFO="${version}+${short}" STUB_ENV_FILE="${root}/env.txt" EIP_FIXTURE_DIR="${root}/fixture" bash "${script}" "${root}/ReviewHost-env" "${version}" "${commit}" > /dev/null 2>&1
if grep -q "^files=src/Orders.cs $" "${root}/env.txt" && grep -q "^source=base$" "${root}/env.txt" && grep -q "^advisory=true$" "${root}/env.txt" \
  && grep -q "^policyexists=yes$" "${root}/env.txt" && ! grep -q "^policy=.*/repo/" "${root}/env.txt"; then
  echo "ok   - the host runs on a two-commit fixture repository with a base-source policy"
else
  echo "FAIL - the host environment is wrong"; cat "${root}/env.txt"; failures=$((failures + 1))
fi

# Argument checks.
if STUB_INFO="${version}+${short}" bash "${script}" "${root}/ReviewHost" "${version}" "not-hex" > /dev/null 2>&1; then
  echo "FAIL - a malformed commit is accepted"; failures=$((failures + 1))
else
  echo "ok   - a malformed commit is refused"
fi
if bash "${script}" "${root}/absent" "${version}" "${commit}" > /dev/null 2>&1; then
  echo "FAIL - a missing binary is accepted"; failures=$((failures + 1))
else
  echo "ok   - a missing binary is refused"
fi

if [[ "${failures}" -ne 0 ]]; then
  echo "${failures} check(s) failed"
  exit 1
fi
echo "all checks passed"
