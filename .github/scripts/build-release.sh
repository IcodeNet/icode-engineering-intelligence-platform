#!/usr/bin/env bash
# Builds the release assets of the Review Host: a self-contained single-file binary for linux-x64 or linux-arm64, packed as
# eip-review-host-<rid>.tar.gz (one entry, ReviewHost) with its SHA-256 checksum file. release.yml and the
# release dry run (eip-release-dry-run.yml) both call this script, so the dry run builds exactly what a release builds.
#
# Usage: build-release.sh <version> <out-dir>
#   <version>  the release version without the leading v: x.y.z or x.y.z-suffix (1.2.0, 1.2.0-rc.1, 1.2.0-dryrun)
#   <out-dir>  receives the archive and its .sha256 file (created when missing)
#
# Environment:
#   EIP_RID            the runtime identifier: linux-x64 (default) or linux-arm64. It names the archive and is the publish -r value. The
#                      release builds each on a runner of its own architecture, so the smoke test runs the binary natively.
#   EIP_SOURCE_COMMIT  commit SHA (7 to 40 hex characters) stamped as build metadata: the informational version becomes
#                      <version>+<first 12 characters>. Without it the informational version is <version>.
#   EIP_PUBLISH_DIR    directory for the dotnet publish output (default: a temporary directory removed on exit)
#   EIP_DOTNET         the dotnet command (default: dotnet); the shell tests replace it with a stub
set -euo pipefail

version="${1:?usage: build-release.sh <version> <out-dir>}"
out="${2:?usage: build-release.sh <version> <out-dir>}"
dotnet_cmd="${EIP_DOTNET:-dotnet}"
rid="${EIP_RID:-linux-x64}"
asset="eip-review-host-${rid}.tar.gz"

if [[ ! "${version}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
  echo "::error::version must look like 1.2.3 or 1.2.3-rc.1 (no leading v), got '${version}'"
  exit 1
fi

if [[ "${rid}" != "linux-x64" && "${rid}" != "linux-arm64" ]]; then
  echo "::error::EIP_RID must be linux-x64 or linux-arm64, got '${rid}'"
  exit 1
fi

informational="${version}"
if [[ -n "${EIP_SOURCE_COMMIT:-}" ]]; then
  if [[ ! "${EIP_SOURCE_COMMIT}" =~ ^[0-9a-fA-F]{7,40}$ ]]; then
    echo "::error::EIP_SOURCE_COMMIT must be 7 to 40 hexadecimal characters"
    exit 1
  fi
  short="$(printf '%s' "${EIP_SOURCE_COMMIT:0:12}" | tr 'A-F' 'a-f')"
  informational="${version}+${short}"
fi

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
if [[ -n "${EIP_PUBLISH_DIR:-}" ]]; then
  publish="${EIP_PUBLISH_DIR}"
else
  publish="$(mktemp -d)"
  trap 'rm -rf "${publish}"' EXIT
fi

# RestoreLockedMode makes the publish's restore use the packages.lock.json files of the repository; a restore that differs fails.
# PublishSingleFile switches the single-file analyzer on, and the SDK then adds the implicit package Microsoft.NET.ILLink.Tasks (at the
# version of the installed SDK) to every project, which no lock file holds. EnableSingleFileAnalyzer=false keeps the restore of the
# publish equal to the plain restore, so one lock file covers both and an SDK update does not change it. The lock files hold a target
# for each runtime identifier (net10.0/linux-x64 and net10.0/linux-arm64), so either value of EIP_RID restores in locked mode.
echo "Building Review Host ${informational} (${rid}, single file)"
"${dotnet_cmd}" publish "${root}/review-host/src/ReviewHost/ReviewHost.csproj" -c Release \
  -r "${rid}" --self-contained -p:RestoreLockedMode=true -p:EnableSingleFileAnalyzer=false \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  "-p:Version=${version}" "-p:InformationalVersion=${informational}" -p:IncludeSourceRevisionInInformationalVersion=false \
  -o "${publish}"

if [[ ! -f "${publish}/ReviewHost" || ! -x "${publish}/ReviewHost" ]]; then
  echo "::error::the publish did not produce an executable ${publish}/ReviewHost"
  exit 1
fi

mkdir -p "${out}"
# Only the executable goes in the archive; the consumer extracts exactly one entry.
tar -czf "${out}/${asset}" -C "${publish}" ReviewHost
(cd "${out}" && sha256sum "${asset}" > "${asset}.sha256")

entries="$(tar -tzf "${out}/${asset}")"
if [[ "${entries}" != "ReviewHost" ]]; then
  echo "::error::${asset} must contain exactly one entry named ReviewHost"
  exit 1
fi

ls -l "${out}"
cat "${out}/${asset}.sha256"
