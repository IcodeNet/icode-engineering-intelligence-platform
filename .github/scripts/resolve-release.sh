#!/usr/bin/env bash
# For the composite action's release mode: resolves the commit of the release tag and reads the EIP default
# policy at that commit, as data, so the prebuilt Review Host and its default policy are one version whichever
# ref the action itself was pinned to. Fails closed: an unknown tag, a malformed commit or an unreadable or
# oversize policy stops the run before the binary is downloaded.
#
# Environment:
#   EIP_VERSION      release tag, for example v1.2.0 (required)
#   EIP_REPOSITORY   <owner>/<repo> that publishes the release (required)
#   GH_TOKEN         token for gh (required)
#   GITHUB_SERVER_URL, GH_HOST   on a server other than github.com, `gh` is pointed at it (eip-gh-host.sh)
#   EIP_POLICY_DEST  file that receives the default policy (required)
#   GITHUB_OUTPUT    receives commit=<40-hex SHA of the tag> and base-policy=<EIP_POLICY_DEST>
set -euo pipefail

version="${EIP_VERSION:?EIP_VERSION is required}"
repo="${EIP_REPOSITORY:?EIP_REPOSITORY is required}"
dest="${EIP_POLICY_DEST:?EIP_POLICY_DEST is required}"
out="${GITHUB_OUTPUT:-/dev/null}"
max_bytes=262144

if [[ ! "${repo}" =~ ^[A-Za-z0-9][A-Za-z0-9_-]*/[A-Za-z0-9._-]+$ || "${repo}" == */. || "${repo}" == */.. ]]; then
  echo "::error::EIP_REPOSITORY must look like owner/name (letters, digits, '.', '_' and '-')"
  exit 1
fi
# shellcheck source=eip-gh-host.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/eip-gh-host.sh"
eip_gh_host_setup || exit 1

if [[ ! "${version}" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
  echo "::error::eip-version must look like v1.2.3, got '${version}'"
  exit 1
fi

commit="$(gh api "repos/${repo}/commits/refs/tags/${version}" --jq '.sha')" \
  || { echo "::error::could not resolve the tag ${version} in ${repo}"; exit 1; }
if [[ ! "${commit}" =~ ^[0-9a-f]{40}$ ]]; then
  echo "::error::the commit of ${version} is not a 40-character SHA"
  exit 1
fi

tmp="$(mktemp)"
trap 'rm -f "${tmp}"' EXIT
gh api -H "Accept: application/vnd.github.raw" "repos/${repo}/contents/review-host/policy/policy.yml?ref=${commit}" > "${tmp}" \
  || { echo "::error::could not read review-host/policy/policy.yml at ${version} (${commit})"; exit 1; }
size="$(wc -c < "${tmp}" | tr -d ' ')"
if [[ "${size}" -eq 0 || "${size}" -gt "${max_bytes}" ]]; then
  echo "::error::the default policy at ${version} is empty or larger than ${max_bytes} bytes"
  exit 1
fi
mkdir -p -- "$(dirname -- "${dest}")"
cp -- "${tmp}" "${dest}"

echo "commit=${commit}" >> "${out}"
echo "base-policy=${dest}" >> "${out}"
echo "EIP ${version} is commit ${commit}; default policy written to ${dest}"
