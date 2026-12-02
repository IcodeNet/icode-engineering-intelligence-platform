#!/usr/bin/env bash
# Offline test for validate-sbom.sh: a CycloneDX document that names ReviewHost at the release version and lists named components
# passes; a missing or empty file, a document that does not parse, an array, another format, another component or version, no
# components, an unnamed component and a malformed version fail. The script only reads the file.
set -uo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../validate-sbom.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0
pass() { echo "ok   - $1"; }
fail() { echo "FAIL - $1"; failures=$((failures + 1)); }

doc() { printf '%s' "$1" > "${root}/sbom.json"; }
good='{"bomFormat":"CycloneDX","specVersion":"1.7","metadata":{"component":{"type":"application","name":"ReviewHost","version":"1.2.0"}},"components":[{"name":"Anthropic","version":"13.16.0"},{"name":"OpenAI","version":"2.15.0"}]}'

expect_ok() { # expect_ok <label> <version>
  if bash "${script}" "$2" "${root}/sbom.json" > "${root}/log.txt" 2>&1; then pass "$1"; else fail "$1"; cat "${root}/log.txt"; fi
}
expect_refused() { # expect_refused <label> <version> <message fragment>
  if bash "${script}" "$2" "${root}/sbom.json" > "${root}/log.txt" 2>&1; then
    fail "$1 (expected failure)"
  elif ! grep -qF -- "$3" "${root}/log.txt"; then
    fail "$1 (message '$3')"; cat "${root}/log.txt"
  else
    pass "$1"
  fi
}

doc "${good}"; expect_ok "a valid SBOM passes" 1.2.0
grep -q "2 components" "${root}/log.txt" && pass "the log states the component count" || fail "the log states the component count"
doc "${good//1.2.0/1.2.0-rc.1}"; expect_ok "a pre-release version passes" 1.2.0-rc.1

rm -f "${root}/sbom.json"; expect_refused "a missing file is refused" 1.2.0 "missing or empty"
: > "${root}/sbom.json"; expect_refused "an empty file is refused" 1.2.0 "missing or empty"
doc '{ not json'; expect_refused "a document that does not parse is refused" 1.2.0 "does not parse"
doc '[]'; expect_refused "a JSON array is refused" 1.2.0 "not a JSON object"
doc "${good//CycloneDX/SPDX}"; expect_refused "another format is refused" 1.2.0 "bomFormat"
doc "${good//ReviewHost/Other}"; expect_refused "another component is refused" 1.2.0 "metadata.component.name"
doc "${good}"; expect_refused "another version is refused" 1.3.0 "metadata.component.version"
doc '{"bomFormat":"CycloneDX","specVersion":"1.7","components":[{"name":"Anthropic"}]}'; expect_refused "no metadata is refused" 1.2.0 "metadata.component is missing"
doc "${good%%\"components\"*}\"components\":[]}"; expect_refused "no components is refused" 1.2.0 "components is missing or empty"
doc "${good/\{\"name\":\"OpenAI\",\"version\":\"2.15.0\"\}/\{\"version\":\"2.15.0\"\}}"; expect_refused "an unnamed component is refused" 1.2.0 "have no name"
doc '{"bomFormat":"CycloneDX","bomFormat":"CycloneDX","specVersion":"1.7","metadata":{"component":{"name":"ReviewHost","version":"1.2.0"}},"components":[{"name":"A"}]}'
expect_refused "a duplicate key is refused" 1.2.0 "duplicate key"
doc "${good/\"components\":[/\"extra\":NaN,\"components\":[}"; expect_refused "NaN is refused" 1.2.0 "NaN"
doc "${good/\"components\":[/\"extra\":Infinity,\"components\":[}"; expect_refused "Infinity is refused" 1.2.0 "Infinity"
for spec in 1.3 1.8 2.0 1.10 "1.7.1" ""; do
  doc "${good/\"1.7\"/\"${spec}\"}"; expect_refused "specVersion '${spec}' is refused" 1.2.0 "specVersion"
done
for spec in 1.4 1.5 1.6; do doc "${good/\"1.7\"/\"${spec}\"}"; expect_ok "specVersion ${spec} passes" 1.2.0; done
doc '{"bomFormat":"CycloneDX","specVersion":1.7,"metadata":{"component":{"name":"ReviewHost","version":"1.2.0"}},"components":[{"name":"A"}]}'; expect_refused "a numeric specVersion is refused" 1.2.0 "specVersion"
python3 -c "print('[' * 100000)" > "${root}/sbom.json"; expect_refused "deep nesting is refused cleanly" 1.2.0 "does not parse"
python3 -c "print('{\"bomFormat\":\"CycloneDX\",\"specVersion\":\"1.7\",\"pad\":\"' + 'x' * (5 * 1024 * 1024) + '\"}')" > "${root}/sbom.json"; expect_refused "a document over 5 MB is refused" 1.2.0 "larger than 5 MB"
doc "${good}"
for bad in v1.2.0 1.2 "1.2.0 rc" '1.2.0;x'; do
  if bash "${script}" "${bad}" "${root}/sbom.json" > "${root}/log.txt" 2>&1; then fail "version '${bad}' is refused"; else pass "version '${bad}' is refused"; fi
done

# The script only reads: the document and its directory are unchanged.
before="$(sha256sum "${root}/sbom.json" | cut -d' ' -f1)"; listing="$(ls "${root}")"
bash "${script}" 1.2.0 "${root}/sbom.json" > /dev/null 2>&1
[[ "$(sha256sum "${root}/sbom.json" | cut -d' ' -f1)" == "${before}" && "$(ls "${root}")" == "${listing}" ]] && pass "the script writes nothing" || fail "the script writes nothing"

[[ "${failures}" -eq 0 ]] && { echo "all checks passed"; exit 0; }
echo "${failures} check(s) failed"; exit 1
