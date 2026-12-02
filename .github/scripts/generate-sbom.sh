#!/usr/bin/env bash
# Generates and validates the CycloneDX software bill of materials (JSON) of the Review Host release for one runtime identifier:
# eip-review-host-<rid>.cdx.json with its SHA-256 checksum file. The release workflow runs it in the `sbom` job, which holds no
# signing permission; the attest job validates the artefact again (validate-sbom.sh) and attests it. The release dry run
# (eip-release-dry-run.yml) runs this script in a job of its own as well, so the dry run proves the step a release runs. The SBOM is a
# separate release asset: the archive holds exactly one entry, ReviewHost.
#
# Usage: generate-sbom.sh <version> <out-dir>
#   <version>  the release version without the leading v: x.y.z or x.y.z-suffix (1.2.0, 1.2.0-rc.1, 1.2.0-dryrun)
#   <out-dir>  receives the SBOM and its .sha256 file (created when missing)
#
# It reads the project, not the binary. It restores the project for the runtime identifier in locked mode (dotnet restore -p:RuntimeIdentifier=<rid> --locked-mode,
# the restore that build-release.sh's publish runs; the property, not `restore -r`, because `restore -r` replaces the RuntimeIdentifiers list of
# review-host/Directory.Build.props with that one identifier and the lock files hold both), then the tool reads the assets file of that restore (--disable-package-restore), so
# the SBOM runs from a fresh checkout at the same commit as the build. The packages.lock.json files in the repository fix the packages:
# the build and this restore resolve the same ones from the same lock files, and a restore that differs from them fails.
# It lists the NuGet packages of ReviewHost and its project references. The .NET runtime that the single-file binary bundles
# is not a NuGet package of the project and is not listed. The tool writes to a temporary directory and the script copies the
# validated files to <out-dir>.
#
# Environment:
#   EIP_RID        the runtime identifier: linux-x64 (default) or linux-arm64. Each architecture has its own SBOM, because the
#                  SBOM is generated from the restore of that runtime identifier and is attested to that architecture's archive.
#   EIP_CYCLONEDX  the CycloneDX command (default: the pinned CycloneDX .NET tool, installed into a temporary directory);
#                  the shell tests replace it with a stub
#   EIP_DOTNET     the dotnet command used to restore and to install the tool (default: dotnet)
#
# The check is validate-sbom.sh. Any failure leaves no file in <out-dir>.
set -euo pipefail

version="${1:?usage: generate-sbom.sh <version> <out-dir>}"
out="${2:?usage: generate-sbom.sh <version> <out-dir>}"
dotnet_cmd="${EIP_DOTNET:-dotnet}"
# CycloneDX .NET tool (NuGet package CycloneDX, command dotnet-CycloneDX). An exact version, so a release is reproducible.
cyclonedx_version="6.3.2"
rid="${EIP_RID:-linux-x64}"
sbom="eip-review-host-${rid}.cdx.json"

if [[ ! "${version}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
  echo "::error::version must look like 1.2.3 or 1.2.3-rc.1 (no leading v), got '${version}'"
  exit 1
fi

if [[ "${rid}" != "linux-x64" && "${rid}" != "linux-arm64" ]]; then
  echo "::error::EIP_RID must be linux-x64 or linux-arm64, got '${rid}'"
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

echo "Restoring ReviewHost for ${rid}"
"${dotnet_cmd}" restore "${project}" "-p:RuntimeIdentifier=${rid}" --locked-mode

echo "Generating the CycloneDX SBOM for ReviewHost ${version}"
"${cyclonedx_cmd}" "${project}" --output-format json --output "${work}/sbom" --filename "${sbom}" \
  --set-name ReviewHost --set-version "${version}" --disable-package-restore

if [[ ! -s "${work}/sbom/${sbom}" ]]; then
  echo "::error::CycloneDX did not write a non-empty ${sbom}"
  exit 1
fi

bash "$(dirname -- "${BASH_SOURCE[0]}")/validate-sbom.sh" "${version}" "${work}/sbom/${sbom}"

# The checksum is written beside the SBOM first, so a failure leaves neither file in the output directory.
(cd "${work}/sbom" && sha256sum "${sbom}" > "${work}/${sbom}.sha256")
cp -- "${work}/sbom/${sbom}" "${out}/${sbom}"
cp -- "${work}/${sbom}.sha256" "${out}/${sbom}.sha256"
ls -l "${out}/${sbom}" "${out}/${sbom}.sha256"
cat "${out}/${sbom}.sha256"
