#!/usr/bin/env bash
# Checks that a release tag can be cut on a commit. The Cut release workflow (cut-release.yml) runs it before the owner approves the
# run and again, in the approved job, right before it creates the tag.
#
# Usage: cut-release-checks.sh <tag> <sha>
#   <tag>  vX.Y.Z or vX.Y.Z-<suffix> (for example v1.4.0-rc.1), the pattern release.yml accepts
#   <sha>  the full 40-character commit SHA to tag, lower-case hexadecimal
#
# Environment:
#   GH_REPO        owner/name of the repository (set by the workflow to github.repository)
#   GITHUB_REF     the ref the workflow runs from; it must be refs/heads/<default branch>
#   EIP_DEFAULT_BRANCH  the branch the commit must be on (default master)
#   EIP_IGNORE_CHECK_PREFIX  check runs whose name starts with this are not counted (default "Cut release"), so the runs of this
#                  workflow itself, which run on the default branch head, neither pass nor block the check
#
# The checks, in order:
#   1. the tag matches the release tag pattern and the SHA is 40 lower-case hexadecimal characters;
#   2. the workflow runs from the default branch;
#   3. the commit is on the default branch (the compare API reports it as identical to or behind the branch head);
#   4. the tag does not exist;
#   5. for a final tag (no suffix): a release candidate tag vX.Y.Z-rc.N points at the same commit;
#   6. for a final tag: CHANGELOG.md at the commit has a non-empty `## [X.Y.Z]` section;
#   7. every check run on the commit has completed with success or skipped, and there is at least one.
#
# Exit status: 0 when every check passes; 1 with an ::error:: line naming the failed check; 2 for a usage error.
set -euo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tag="${1:-}"
sha="${2:-}"
repo="${GH_REPO:-}"
branch="${EIP_DEFAULT_BRANCH:-master}"
ignore_prefix="${EIP_IGNORE_CHECK_PREFIX:-Cut release}"

error() { echo "::error::$*"; exit 1; }

if [[ -z "${tag}" || -z "${sha}" ]]; then
  echo "usage: cut-release-checks.sh <tag> <sha>" >&2
  exit 2
fi
if [[ ! "${repo}" =~ ^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$ || "${repo}" == *..* ]]; then
  echo "GH_REPO must be owner/name, got '${repo}'" >&2
  exit 2
fi

# 1. Shapes. The pattern is the one release.yml validates.
if [[ ! "${tag}" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
  error "tag must look like v1.2.3 or v1.2.3-rc.1, got '${tag}'"
fi
if [[ ! "${sha}" =~ ^[0-9a-f]{40}$ ]]; then
  error "sha must be a full 40-character lower-case hexadecimal commit SHA, got '${sha}'"
fi
version="${tag#v}"
final=false
[[ "${tag}" == *-* ]] || final=true

# 2. The workflow runs from the default branch.
if [[ "${GITHUB_REF:-}" != "refs/heads/${branch}" ]]; then
  error "the Cut release workflow must run from refs/heads/${branch}, but ran from '${GITHUB_REF:-}'. Start it with --ref ${branch}."
fi

# 3. The commit is on the default branch: compared with the branch head it is identical or behind (the head is ahead of it).
if ! status="$(gh api "repos/${repo}/compare/${sha}...${branch}" --jq '.status')"; then
  error "cannot compare ${sha} with ${branch}; the commit may not exist in ${repo}"
fi
case "${status}" in
  identical|ahead) ;;
  *) error "commit ${sha} is not on ${branch} (compare status '${status}'). Tag a commit that ${branch} contains." ;;
esac

# 4. The tag does not exist. matching-refs lists refs that start with the name, so the exact ref is looked for in the list.
if ! refs="$(gh api "repos/${repo}/git/matching-refs/tags/${tag}" --jq '.[].ref')"; then
  error "cannot list the tags of ${repo}"
fi
if grep -qxF "refs/tags/${tag}" <<< "${refs}"; then
  error "tag ${tag} already exists. A release tag is never moved; choose a new version."
fi

# commit_of <ref>: the commit a tag ref points at, following an annotated tag object.
commit_of() {
  local object type
  object="$(gh api "repos/${repo}/git/ref/${1#refs/}" --jq '.object.type + " " + .object.sha')" || return 1
  type="${object%% *}"
  object="${object#* }"
  if [[ "${type}" == "tag" ]]; then
    object="$(gh api "repos/${repo}/git/tags/${object}" --jq '.object.sha')" || return 1
  fi
  echo "${object}"
}

if [[ "${final}" == "true" ]]; then
  # 5. A release candidate of this version is tagged on the same commit (docs/releasing.md: the release candidate and the release are
  # both tagged on the release commit).
  if ! candidates="$(gh api "repos/${repo}/git/matching-refs/tags/${tag}-rc." --jq '.[].ref')"; then
    error "cannot list the release candidate tags of ${tag}"
  fi
  found=""
  while IFS= read -r ref; do
    [[ "${ref}" =~ ^refs/tags/v[0-9]+\.[0-9]+\.[0-9]+-rc\.[0-9]+$ && "${ref}" == "refs/tags/${tag}-rc."* ]] || continue
    if target="$(commit_of "${ref}")" && [[ "${target}" == "${sha}" ]]; then
      found="${ref#refs/tags/}"
      break
    fi
  done <<< "${candidates}"
  if [[ -z "${found}" ]]; then
    error "no release candidate tag ${tag}-rc.N points at ${sha}. Cut ${tag}-rc.1 on this commit first, then the release."
  fi
  echo "Release candidate ${found} is on ${sha}"

  # 6. CHANGELOG.md at the commit has the version's own section, and it is not empty.
  work="$(mktemp -d)"
  trap 'rm -rf "${work}"' EXIT
  if ! gh api -H "Accept: application/vnd.github.raw" "repos/${repo}/contents/CHANGELOG.md?ref=${sha}" > "${work}/CHANGELOG.md"; then
    error "cannot read CHANGELOG.md at ${sha}"
  fi
  if ! tr -d '\r' < "${work}/CHANGELOG.md" | grep -Eq "^## \[${version//./\\.}\]([[:space:]]|$)"; then
    error "CHANGELOG.md at ${sha} has no '## [${version}]' section. The release commit renames [Unreleased] to [${version}]."
  fi
  if ! bash "${here}/extract-release-notes.sh" "${work}/CHANGELOG.md" "${version}" "${work}/notes.md" > /dev/null 2>&1; then
    error "the '## [${version}]' section of CHANGELOG.md at ${sha} is empty"
  fi
  echo "CHANGELOG.md at ${sha} has a [${version}] section"
fi

# 7. Every check run on the commit (the latest of each name) has completed with success or skipped.
if ! runs="$(gh api --paginate "repos/${repo}/commits/${sha}/check-runs?per_page=100" --jq '.check_runs[] | [.name, .status, (.conclusion // "")] | @tsv')"; then
  error "cannot list the check runs of ${sha}"
fi
counted=0
bad=()
while IFS=$'\t' read -r name state conclusion; do
  [[ -n "${name}" ]] || continue
  [[ -n "${ignore_prefix}" && "${name}" == "${ignore_prefix}"* ]] && continue
  counted=$((counted + 1))
  if [[ "${state}" != "completed" ]]; then
    bad+=("${name} (${state})")
  elif [[ "${conclusion}" != "success" && "${conclusion}" != "skipped" ]]; then
    bad+=("${name} (${conclusion})")
  fi
done <<< "${runs}"
if [[ ${counted} -eq 0 ]]; then
  error "commit ${sha} has no check runs. Tag a commit whose EIP CI run is green."
fi
if [[ ${#bad[@]} -gt 0 ]]; then
  error "not every check run on ${sha} succeeded: $(IFS=';'; echo "${bad[*]}" | sed 's/;/, /g')"
fi
echo "All ${counted} check runs on ${sha} succeeded or were skipped"
echo "${tag} can be cut on ${sha}"
