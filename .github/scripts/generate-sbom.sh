#!/usr/bin/env bash
# Generates and validates the CycloneDX software bill of materials (JSON) of the Review Host release:
# eip-review-host-linux-x64.cdx.json with its SHA-256 checksum file. release.yml attests it and attaches it to the release; the
# release dry run (eip-release-dry-run.yml) runs this script as well, so the dry run proves the step a release runs. The SBOM
# is a separate release asset: the archive holds exactly one entry, ReviewHost.
#
# Usage: generate-sbom.sh <version> <out-dir>
#   <version>  the release version without the leading v: x.y.z or x.y.z-suffix (1.2.0, 1.2.0-rc.1, 1.2.0-dryrun)
#   <out-dir>  receives the SBOM and its .sha256 file (created when missing)
#
# Run it after build-release.sh: the tool does not restore (--disable-package-restore); it reads the project assets file that the
# release build's restore (-r linux-x64) wrote, so the SBOM lists the packages of the published binary.
# It lists the NuGet packages of ReviewHost and its project references. The .NET runtime that the single-file binary bundles
# is not a NuGet package of the project and is not listed. The tool never writes into the archive directory: it writes to a
# temporary directory and the script copies the validated files (the workflow also checks the archive digest around this step).
#
# Environment:
#   EIP_CYCLONEDX  the CycloneDX command (default: the pinned CycloneDX .NET tool, installed into a temporary directory);
#                  the shell tests replace it with a stub
#   EIP_DOTNET     the dotnet command used to install the tool (default: dotnet)
#
# The check: the file parses, is a CycloneDX document, names ReviewHost with the release version as metadata.component, and lists
# at least one component. Any failure removes the file and fails the run.
set -euo pipefail

version="${1:?usage: generate-sbom.sh <version> <out-dir>}"
out="${2:?usage: generate-sbom.sh <version> <out-dir>}"
dotnet_cmd="${EIP_DOTNET:-dotnet}"
# CycloneDX .NET tool (NuGet package CycloneDX, command dotnet-CycloneDX). An exact version, so a release is reproducible.
cyclonedx_version="6.3.2"
sbom="eip-review-host-linux-x64.cdx.json"

if [[ ! "${version}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
  echo "::error::version must look like 1.2.3 or 1.2.3-rc.1 (no leading v), got '${version}'"
  exit 1
fi

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
project="${root}/review-host/src/ReviewHost/ReviewHost.csproj"

work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT

if [[ -n "${EIP_CYCLONEDX:-}" ]]; then
  cyclonedx_cmd="${EIP_CYCLONEDX}"
else
  echo "Installing CycloneDX ${cyclonedx_version}"
  "${dotnet_cmd}" tool install CycloneDX --version "${cyclonedx_version}" --tool-path "${work}/tool"
  cyclonedx_cmd="${work}/tool/dotnet-CycloneDX"
fi

mkdir -p -- "${out}"
mkdir -p -- "${work}/sbom"
rm -f -- "${out}/${sbom}" "${out}/${sbom}.sha256"

echo "Generating the CycloneDX SBOM for ReviewHost ${version}"
"${cyclonedx_cmd}" "${project}" --output-format json --output "${work}/sbom" --filename "${sbom}" \
  --set-name ReviewHost --set-version "${version}" --disable-package-restore

if [[ ! -s "${work}/sbom/${sbom}" ]]; then
  echo "::error::CycloneDX did not write a non-empty ${sbom}"
  exit 1
fi

python3 -I - "${work}/sbom/${sbom}" "${version}" <<'PY'
import json, sys

path, version = sys.argv[1:3]
errors = []
try:
    with open(path, encoding="utf-8") as handle:
        bom = json.load(handle)
except (OSError, ValueError) as exc:
    print(f"::error::the SBOM does not parse as JSON: {exc}")
    sys.exit(1)
if not isinstance(bom, dict):
    print("::error::the SBOM is not a JSON object")
    sys.exit(1)

if bom.get("bomFormat") != "CycloneDX":
    errors.append(f"bomFormat is {bom.get('bomFormat')!r}, expected 'CycloneDX'")
if not isinstance(bom.get("specVersion"), str) or not bom.get("specVersion"):
    errors.append("specVersion is missing")
metadata = bom.get("metadata")
component = metadata.get("component") if isinstance(metadata, dict) else None
if not isinstance(component, dict):
    errors.append("metadata.component is missing")
else:
    if component.get("name") != "ReviewHost":
        errors.append(f"metadata.component.name is {component.get('name')!r}, expected 'ReviewHost'")
    if component.get("version") != version:
        errors.append(f"metadata.component.version is {component.get('version')!r}, expected {version!r}")
components = bom.get("components")
if not isinstance(components, list) or not components:
    errors.append("components is missing or empty")
else:
    unnamed = [c for c in components if not isinstance(c, dict) or not c.get("name")]
    if unnamed:
        errors.append(f"{len(unnamed)} component(s) have no name")

if errors:
    print("\n".join(f"::error::{e}" for e in errors))
    sys.exit(1)
print(f"SBOM: CycloneDX {bom['specVersion']}, metadata.component ReviewHost {version}, {len(components)} components")
PY

# The checksum is written beside the SBOM first, so a failure leaves neither file in the output directory.
(cd "${work}/sbom" && sha256sum "${sbom}" > "${work}/${sbom}.sha256")
cp -- "${work}/sbom/${sbom}" "${out}/${sbom}"
cp -- "${work}/${sbom}.sha256" "${out}/${sbom}.sha256"
ls -l "${out}/${sbom}" "${out}/${sbom}.sha256"
cat "${out}/${sbom}.sha256"
