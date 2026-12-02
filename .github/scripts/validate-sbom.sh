#!/usr/bin/env bash
# Validates a CycloneDX software bill of materials (JSON) of the Review Host release as data: the file parses, is a CycloneDX
# document, names ReviewHost with the release version as metadata.component, and lists at least one named component. It reads the
# file and nothing else. It is a shape check with limits (at most 5 MB, no duplicate keys, no NaN or Infinity, a CycloneDX 1.4 to 1.7
# specVersion); it does not vouch for what the tool wrote in the fields it does not read. generate-sbom.sh runs it on the generated document, and release.yml runs it again in the attest job on the
# SBOM artefact, before the SBOM is signed.
#
# Usage: validate-sbom.sh <version> <sbom-file>
#   <version>    the release version without the leading v: x.y.z or x.y.z-suffix (1.2.0, 1.2.0-rc.1, 1.2.0-dryrun)
#   <sbom-file>  the CycloneDX JSON document
set -euo pipefail

version="${1:?usage: validate-sbom.sh <version> <sbom-file>}"
file="${2:?usage: validate-sbom.sh <version> <sbom-file>}"

if [[ ! "${version}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
  echo "::error::version must look like 1.2.3 or 1.2.3-rc.1 (no leading v), got '${version}'"
  exit 1
fi
if [[ ! -s "${file}" ]]; then
  echo "::error::the SBOM ${file} is missing or empty"
  exit 1
fi

if [[ "$(wc -c < "${file}")" -gt 5242880 ]]; then
  echo "::error::the SBOM ${file} is larger than 5 MB"
  exit 1
fi

python3 -I - "${file}" "${version}" <<'PY'
import json, re, sys

path, version = sys.argv[1:3]
errors = []


def no_duplicates(pairs):
    keys = [key for key, _ in pairs]
    duplicate = sorted({key for key in keys if keys.count(key) > 1})
    if duplicate:
        raise ValueError(f"duplicate key {duplicate[0]!r}")
    return dict(pairs)


def refuse_constant(name):
    raise ValueError(f"{name} is not a JSON number")


try:
    with open(path, encoding="utf-8") as handle:
        bom = json.load(handle, object_pairs_hook=no_duplicates, parse_constant=refuse_constant)
except (OSError, ValueError, RecursionError) as exc:
    print(f"::error::the SBOM does not parse as JSON: {exc}")
    sys.exit(1)
if not isinstance(bom, dict):
    print("::error::the SBOM is not a JSON object")
    sys.exit(1)

if bom.get("bomFormat") != "CycloneDX":
    errors.append(f"bomFormat is {bom.get('bomFormat')!r}, expected 'CycloneDX'")
spec = bom.get("specVersion")
if not isinstance(spec, str) or not re.fullmatch(r"1\.[4-7]", spec):
    errors.append(f"specVersion is {spec!r}, expected 1.4 to 1.7")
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
