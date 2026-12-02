#!/usr/bin/env bash
# Offline test for generate-sbom.sh with a stub CycloneDX command and a stub dotnet: the project is restored for linux-x64, the tool is called for the ReviewHost project with JSON output,
# the file name and the name and version of the metadata component, the SBOM and its checksum land in the output directory, the
# SBOM is separate from the archive that build-release.sh makes, and a document that is missing, empty, not CycloneDX, without
# components or about another component is refused. A stub dotnet checks the install of the pinned tool.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../generate-sbom.sh"
sbom="eip-review-host-linux-x64.cdx.json"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0

# A stub CycloneDX: records its arguments and writes a document into --output/--filename; STUB_MODE picks what it writes.
mkdir -p "${root}/bin"
cat > "${root}/bin/cyclonedx" <<'STUB'
#!/usr/bin/env bash
echo "$@" > "${STUB_ARGS_FILE}"
out=""; name=""; set_name=""; set_version=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --output) out="$2" ;;
    --filename) name="$2" ;;
    --set-name) set_name="$2" ;;
    --set-version) set_version="$2" ;;
  esac
  shift
done
mkdir -p "${out}"
case "${STUB_MODE:-ok}" in
  nowrite) exit 0 ;;
  empty) : > "${out}/${name}" ;;
  badjson) printf '{ not json' > "${out}/${name}" ;;
  array) printf '[]' > "${out}/${name}" ;;
  notcdx) printf '{"bomFormat":"SPDX","specVersion":"1.6","metadata":{"component":{"name":"%s","version":"%s"}},"components":[{"name":"Anthropic"}]}' "${set_name}" "${set_version}" > "${out}/${name}" ;;
  nocomponents) printf '{"bomFormat":"CycloneDX","specVersion":"1.6","metadata":{"component":{"name":"%s","version":"%s"}},"components":[]}' "${set_name}" "${set_version}" > "${out}/${name}" ;;
  nometadata) printf '{"bomFormat":"CycloneDX","specVersion":"1.6","components":[{"name":"Anthropic"}]}' > "${out}/${name}" ;;
  wrongname) printf '{"bomFormat":"CycloneDX","specVersion":"1.6","metadata":{"component":{"name":"Other","version":"%s"}},"components":[{"name":"Anthropic"}]}' "${set_version}" > "${out}/${name}" ;;
  wrongversion) printf '{"bomFormat":"CycloneDX","specVersion":"1.6","metadata":{"component":{"name":"%s","version":"0.0.0"}},"components":[{"name":"Anthropic"}]}' "${set_name}" > "${out}/${name}" ;;
  unnamed) printf '{"bomFormat":"CycloneDX","specVersion":"1.6","metadata":{"component":{"name":"%s","version":"%s"}},"components":[{"name":"Anthropic"},{"version":"1.0.0"}]}' "${set_name}" "${set_version}" > "${out}/${name}" ;;
  *) printf '{"bomFormat":"CycloneDX","specVersion":"1.6","metadata":{"component":{"type":"application","name":"%s","version":"%s"}},"components":[{"name":"Anthropic","version":"13.16.0"},{"name":"OpenAI","version":"2.15.0"}]}' "${set_name}" "${set_version}" > "${out}/${name}" ;;
esac
STUB
# A stub dotnet: records its calls (one line each) and, for a tool install, creates the tool command in --tool-path.
cat > "${root}/bin/dotnet" <<'STUB'
#!/usr/bin/env bash
echo "$@" >> "${STUB_DOTNET_ARGS_FILE}"
[[ "${STUB_DOTNET_FAIL_RESTORE:-}" == "1" && "$1" == "restore" ]] && exit 1
[[ "$1" == "restore" ]] && exit 0
dir=""
while [[ $# -gt 0 ]]; do
  if [[ "$1" == "--tool-path" ]]; then dir="$2"; fi
  shift
done
mkdir -p "${dir}"
cp "${STUB_CYCLONEDX}" "${dir}/dotnet-CycloneDX"
chmod +x "${dir}/dotnet-CycloneDX"
STUB
chmod +x "${root}/bin/cyclonedx" "${root}/bin/dotnet"

pass() { echo "ok   - $1"; }
fail() { echo "FAIL - $1"; failures=$((failures + 1)); }

run_sbom() { # run_sbom <version> <outdir> ; environment is inherited
  EIP_DOTNET="${root}/bin/dotnet" STUB_DOTNET_ARGS_FILE="${root}/dotnet-args.txt" EIP_CYCLONEDX="${root}/bin/cyclonedx" STUB_ARGS_FILE="${root}/args.txt" bash "${script}" "$1" "$2" > "${root}/sbom.log" 2>&1
}

# 1. a good document: the restore, the tool arguments, the files and the checksum
rm -f "${root}/args.txt" "${root}/dotnet-args.txt"
if run_sbom 1.2.0-rc.1 "${root}/out1"; then
  pass "a valid SBOM is accepted"
else
  fail "a valid SBOM is accepted"; cat "${root}/sbom.log"
fi
[[ "$(cat "${root}/dotnet-args.txt" 2>/dev/null)" == "restore "*"review-host/src/ReviewHost/ReviewHost.csproj -p:RuntimeIdentifier=linux-x64 --locked-mode" ]] && pass "the project is restored for linux-x64 in locked mode (one dotnet call)" || { fail "the project is restored for linux-x64 in locked mode (one dotnet call)"; cat "${root}/dotnet-args.txt" 2>/dev/null; }
args="$(cat "${root}/args.txt" 2>/dev/null || true)"
for want in "review-host/src/ReviewHost/ReviewHost.csproj" "--output-format json" "--filename ${sbom}" "--set-name ReviewHost" "--set-version 1.2.0-rc.1" "--disable-package-restore"; do
  [[ "${args}" == *"${want}"* ]] && pass "tool argument: ${want}" || { fail "tool argument missing: ${want}"; echo "  args: ${args}"; }
done
[[ "$(ls "${root}/out1" | sort | tr '\n' ' ')" == "${sbom} ${sbom}.sha256 " ]] && pass "the output directory holds the SBOM and its checksum only" || fail "the output directory holds the SBOM and its checksum only"
(cd "${root}/out1" && sha256sum -c "${sbom}.sha256" >/dev/null 2>&1) && pass "the checksum file verifies" || fail "the checksum file verifies"
grep -q "2 components" "${root}/sbom.log" && pass "the log states the component count" || { fail "the log states the component count"; cat "${root}/sbom.log"; }

# 2. the SBOM is separate from the archive: it lives beside the archive and is not inside it
mkdir -p "${root}/dist" && printf 'x' > "${root}/dist/ReviewHost" && tar -czf "${root}/dist/eip-review-host-linux-x64.tar.gz" -C "${root}/dist" ReviewHost
if run_sbom 1.2.0 "${root}/dist" && [[ "$(tar -tzf "${root}/dist/eip-review-host-linux-x64.tar.gz")" == "ReviewHost" && -s "${root}/dist/${sbom}" ]]; then
  pass "the SBOM sits beside the archive and the archive keeps one entry"
else
  fail "the SBOM sits beside the archive and the archive keeps one entry"
fi

# 3. a nested output directory and a re-run replace the files
if run_sbom 1.2.0 "${root}/deep/er/out" && run_sbom 1.2.1 "${root}/deep/er/out" && grep -q '"version":"1.2.1"' "${root}/deep/er/out/${sbom}"; then
  pass "a nested output directory works and a second run replaces the SBOM"
else
  fail "a nested output directory works and a second run replaces the SBOM"
fi

# 4. bad input fails before the tool runs
rm -f "${root}/args.txt"
for bad in v1.2.0 1.2 "1.2.0 rc" '1.2.0;Foo=bar'; do
  rm -f "${root}/args.txt"
  if run_sbom "${bad}" "${root}/bad"; then
    fail "version '${bad}' is refused (expected failure)"
  elif [[ -e "${root}/args.txt" ]]; then
    fail "version '${bad}' is refused (the tool ran)"
  else
    pass "version '${bad}' is refused"
  fi
done

# 4b. a failed restore stops before the tool runs and leaves nothing behind
rm -f "${root}/args.txt"; rm -rf "${root}/norestore"
if STUB_DOTNET_FAIL_RESTORE=1 run_sbom 1.2.0 "${root}/norestore"; then
  fail "a failed restore fails the run"
elif [[ -e "${root}/args.txt" || -e "${root}/norestore/${sbom}" ]]; then
  fail "a failed restore stops before the tool runs"
else
  pass "a failed restore fails the run before the tool runs"
fi

# 5. documents that fail the check leave no SBOM behind
expect_refused() { # expect_refused <mode> <message fragment>
  rm -rf "${root}/refused"
  if STUB_MODE="$1" run_sbom 1.2.0 "${root}/refused"; then
    fail "$1 is refused (expected failure)"
  elif ! grep -qF -- "$2" "${root}/sbom.log"; then
    fail "$1 is refused with '$2'"; cat "${root}/sbom.log"
  elif [[ -e "${root}/refused/${sbom}" || -e "${root}/refused/${sbom}.sha256" ]]; then
    fail "$1 leaves no SBOM behind"
  else
    pass "$1 is refused"
  fi
}
expect_refused nowrite "did not write a non-empty"
expect_refused empty "did not write a non-empty"
expect_refused badjson "does not parse"
expect_refused array "not a JSON object"
expect_refused notcdx "bomFormat"
expect_refused nocomponents "components is missing or empty"
expect_refused nometadata "metadata.component is missing"
expect_refused wrongname "metadata.component.name"
expect_refused wrongversion "metadata.component.version"
expect_refused unnamed "have no name"

# 6. without EIP_CYCLONEDX the pinned tool is installed into a temporary directory and run
rm -f "${root}/dotnet-args.txt" "${root}/args.txt"
if EIP_DOTNET="${root}/bin/dotnet" STUB_DOTNET_ARGS_FILE="${root}/dotnet-args.txt" STUB_CYCLONEDX="${root}/bin/cyclonedx" STUB_ARGS_FILE="${root}/args.txt" \
  bash "${script}" 1.2.0 "${root}/out6" > "${root}/sbom.log" 2>&1; then
  pass "the tool is installed and run when no command is given"
else
  fail "the tool is installed and run when no command is given"; cat "${root}/sbom.log"
fi
pin="$(grep -oE '^cyclonedx_version="[0-9]+\.[0-9]+\.[0-9]+"' "${script}" | grep -oE '[0-9]+\.[0-9]+\.[0-9]+')"
[[ -n "${pin}" ]] && pass "the script pins an exact tool version (${pin})" || fail "the script pins an exact tool version"
dargs="$(grep '^tool install' "${root}/dotnet-args.txt" 2>/dev/null || true)"
[[ "${dargs}" == "tool install CycloneDX --version ${pin} --tool-path "* ]] && pass "dotnet installs CycloneDX at the pinned version" || { fail "dotnet installs CycloneDX at the pinned version"; echo "  args: ${dargs}"; }

# 7. EIP_RID selects the restore and the file name; the default is linux-x64; anything else fails before dotnet runs
rm -f "${root}/args.txt" "${root}/dotnet-args.txt"
arm_sbom="eip-review-host-linux-arm64.cdx.json"
if EIP_RID=linux-arm64 run_sbom 1.2.0 "${root}/out-arm64"; then
  pass "an arm64 SBOM is accepted"
else
  fail "an arm64 SBOM is accepted"; cat "${root}/sbom.log"
fi
[[ "$(cat "${root}/dotnet-args.txt" 2>/dev/null)" == "restore "*"review-host/src/ReviewHost/ReviewHost.csproj -p:RuntimeIdentifier=linux-arm64 --locked-mode" ]] && pass "the project is restored for linux-arm64 in locked mode" || { fail "the project is restored for linux-arm64 in locked mode"; cat "${root}/dotnet-args.txt" 2>/dev/null; }
[[ "$(cat "${root}/args.txt" 2>/dev/null)" == *"--filename ${arm_sbom}"* ]] && pass "the tool writes ${arm_sbom}" || fail "the tool writes ${arm_sbom}"
[[ "$(ls "${root}/out-arm64" | sort | tr '\n' ' ')" == "${arm_sbom} ${arm_sbom}.sha256 " ]] && pass "the arm64 output directory holds the arm64 SBOM and its checksum only" || fail "the arm64 output directory holds the arm64 SBOM and its checksum only"
(cd "${root}/out-arm64" && sha256sum -c "${arm_sbom}.sha256" >/dev/null 2>&1) && pass "the arm64 checksum file verifies" || fail "the arm64 checksum file verifies"
for bad in linux-arm win-x64 "linux-x64;linux-arm64" "../x"; do
  rm -f "${root}/args.txt" "${root}/dotnet-args.txt"
  if EIP_RID="${bad}" run_sbom 1.2.0 "${root}/bad-rid"; then
    fail "EIP_RID '${bad}' is refused (expected failure)"
  elif [[ -e "${root}/args.txt" || -e "${root}/dotnet-args.txt" ]] || ! grep -q "EIP_RID must be linux-x64 or linux-arm64" "${root}/sbom.log"; then
    fail "EIP_RID '${bad}' is refused before dotnet or the tool run"
  else
    pass "EIP_RID '${bad}' is refused"
  fi
done

if [[ "${failures}" -ne 0 ]]; then
  echo "${failures} check(s) failed"
  exit 1
fi
echo "all checks passed"
