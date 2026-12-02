#!/usr/bin/env bash
# Opens the two-file EIP onboarding pull request in each repository of a list, with the GitHub REST API through `gh api`.
#
#   onboard.sh --repos <file> [--eip-version <tag> | --eip-ref <sha>] [options]
#
# Files added to each repository:
#   .github/workflows/eip-review.yml   the caller workflow, from docs/workflow-template.yml, pinned to a release commit
#   .github/eip/policy.yml             a minimal repository policy overlay
#
# Options:
#   --repos <file>              one <owner>/<repository> per line; blank lines and lines starting with # are ignored (required)
#   --eip-version <tag>         release tag to pin, such as v1.2.3 (default: the latest stable release); its commit SHA is looked up
#   --eip-ref <sha>             full 40-character lower-case commit SHA to pin; with --eip-version it must be the commit of that tag
#   --org-policy-repo <o/r>     organisation policy repository (needs --org-policy-ref)
#   --org-policy-ref <sha>      full 40-character commit SHA of the organisation policy repository
#   --org-policy-path <path>    path of the organisation policy file (default eip/org-policy.yml)
#   --policy-file <file>        repository policy overlay to add instead of the minimal one
#   --branch <name>             branch to create in each repository (default eip/onboard)
#   --dry-run                   print the planned `gh api` calls and make none
#   -h, --help                  this text
#
# The pin: without --eip-version and --eip-ref the script reads the latest stable release (`releases/latest` skips pre-releases and
# drafts) and the commit of its tag (`git/ref/tags/<tag>`, and `git/tags/<sha>` for an annotated tag). The workflow gets
# `uses: ...@<sha> # <tag>`, `eip-ref: <sha>` and `eip-version: <tag>`. A failed lookup stops the run before any repository is
# touched; the script never writes a branch name or a tag name as the reference. A dry run makes the lookups (they only read) and
# prints the pin. With --eip-ref alone nothing is looked up and `eip-version` stays commented out.
#
# A repository is skipped when both files already exist on its default branch or when an onboarding pull request from the branch
# is open. A file that is already on the branch is not written again, so a repeated run finishes an interrupted one.
# A private organisation policy repository needs the org-policy-token secret added to each workflow by hand.
# Authentication is whatever `gh` uses (GH_TOKEN or `gh auth login`); the token needs contents and pull requests write access.
# The environment variable GH names the gh executable (default gh); the tests set it to a stub.
set -euo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
gh_bin="${GH:-gh}"
template="${here}/../../docs/workflow-template.yml"
eip_repo="IcodeNet/icode-engineering-intelligence-platform"
eip_sha_pattern='^[0-9a-f]{40}$'
eip_tag_pattern='^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$'
repos_file="" eip_ref="" eip_version="" org_repo="" org_ref="" org_path="" policy_file="" branch="eip/onboard" dry_run=0
workflow_path=".github/workflows/eip-review.yml"
policy_path=".github/eip/policy.yml"

die() { echo "error: $*" >&2; exit 2; }
usage() { sed -n '2,/^set -euo/p' "${BASH_SOURCE[0]}" | sed '$d' | sed 's/^# \{0,1\}//'; }

while (( $# > 0 )); do
  case "$1" in
    --repos) repos_file="${2:-}"; shift 2 ;;
    --eip-ref) eip_ref="${2:-}"; shift 2 ;;
    --eip-version) eip_version="${2:-}"; shift 2 ;;
    --org-policy-repo) org_repo="${2:-}"; shift 2 ;;
    --org-policy-ref) org_ref="${2:-}"; shift 2 ;;
    --org-policy-path) org_path="${2:-}"; shift 2 ;;
    --policy-file) policy_file="${2:-}"; shift 2 ;;
    --branch) branch="${2:-}"; shift 2 ;;
    --dry-run) dry_run=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) die "unknown option '$1' (see --help)" ;;
  esac
done

[[ -n "${repos_file}" && -f "${repos_file}" ]] || die "--repos must name a file"
[[ -z "${eip_ref}" || "${eip_ref}" =~ ${eip_sha_pattern} ]] || die "--eip-ref must be a full 40-character lower-case commit SHA (use --eip-version for a release tag)"
[[ -z "${eip_version}" || "${eip_version}" =~ ${eip_tag_pattern} ]] || die "--eip-version must be a release tag such as v1.2.3 or v1.2.3-rc.1"
[[ "${branch}" =~ ^[A-Za-z0-9._/-]+$ && "${branch}" != */ && "${branch}" != *..* && "${branch}" != /* && "${branch}" != -* && "${branch}" != *.lock ]] || die "--branch is not a valid branch name"
if [[ -n "${org_repo}${org_ref}${org_path}" ]]; then
  [[ "${org_repo}" =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ ]] || die "--org-policy-repo must look like <owner>/<repository>"
  [[ "${org_ref}" =~ ^[0-9a-f]{40}$ ]] || die "--org-policy-ref must be a full 40-character lower-case commit SHA"
  [[ -n "${org_path}" ]] || org_path="eip/org-policy.yml"
  [[ "${org_path}" =~ ^[A-Za-z0-9._/-]+$ && "${org_path}" != /* && "${org_path}" != */ && "${org_path}" != *..* && "${org_path}" != *//* ]] || die "--org-policy-path must be a relative file path"
fi
[[ -f "${template}" ]] || die "workflow template not found at ${template}"
[[ -z "${policy_file}" || -f "${policy_file}" ]] || die "--policy-file must name a file"

# Resolves what the workflow is pinned to: eip_sha (always a commit SHA) and eip_tag (a release tag, or empty with --eip-ref alone).
# Lookups only read. A failed lookup stops the script; there is no fallback to a branch or a moving ref.
lookup_failed() { echo "error: $*" >&2; exit 1; }
# stdout is the parsed value; stderr goes to a file so a warning from gh never reaches a parsed value and only the error message.
lookup_err="$(mktemp)"
trap 'rm -f "${lookup_err}"' EXIT
max_tag_derefs=4 # an annotated tag may point at another annotated tag; at most this many tag objects are followed

resolve_tag_commit() { # resolve_tag_commit <tag> -> prints the commit SHA the tag points at
  local tag="$1" out type sha derefs=0
  out="$("${gh_bin}" api "repos/${eip_repo}/git/ref/tags/${tag}" --jq '.object.type + " " + .object.sha' 2>"${lookup_err}")" \
    || lookup_failed "cannot read the tag ${tag} of ${eip_repo}: $(<"${lookup_err}")"
  while :; do
    type="${out%% *}"; sha="${out#* }"
    [[ "${sha}" =~ ${eip_sha_pattern} ]] || lookup_failed "the lookup of ${tag} returned '${out}', not an object SHA"
    case "${type}" in
      commit) printf '%s\n' "${sha}"; return 0 ;;
      tag)
        (( derefs < max_tag_derefs )) || lookup_failed "the tag ${tag} is nested too deeply to resolve to a commit (more than ${max_tag_derefs} annotated tags)"
        derefs=$((derefs + 1))
        out="$("${gh_bin}" api "repos/${eip_repo}/git/tags/${sha}" --jq '.object.type + " " + .object.sha' 2>"${lookup_err}")" \
          || lookup_failed "cannot read the annotated tag object ${sha} of ${tag}: $(<"${lookup_err}")" ;;
      *) lookup_failed "the tag ${tag} points at a ${type}, not a commit" ;;
    esac
  done
}

resolve_pin() {
  eip_tag="${eip_version}" eip_sha="${eip_ref}"
  if [[ -z "${eip_tag}" && -n "${eip_sha}" ]]; then return 0; fi
  if [[ -z "${eip_tag}" ]]; then
    eip_tag="$("${gh_bin}" api "repos/${eip_repo}/releases/latest" --jq .tag_name 2>"${lookup_err}")" \
      || lookup_failed "cannot read the latest release of ${eip_repo}: $(<"${lookup_err}"). Pass --eip-version <tag> to pin a tag."
    [[ "${eip_tag}" =~ ${eip_tag_pattern} ]] \
      || lookup_failed "the latest release tag of ${eip_repo} is '${eip_tag}', not a version tag such as v1.2.3. Pass --eip-version <tag> to pin a tag."
  fi
  local commit
  commit="$(resolve_tag_commit "${eip_tag}")" || exit 1
  if [[ -n "${eip_sha}" && "${eip_sha}" != "${commit}" ]]; then
    lookup_failed "--eip-ref ${eip_sha} is not the commit of ${eip_tag} (${commit})"
  fi
  eip_sha="${commit}"
}
resolve_pin
if [[ -n "${eip_tag}" ]] && ! grep -qE '^      # eip-version: v[0-9]+\.[0-9]+\.[0-9]+$' "${template}"; then
  die "the workflow template has no line '      # eip-version: vX.Y.Z' to fill in with ${eip_tag}"
fi
if [[ -n "${eip_tag}" ]]; then
  echo "EIP pin: ${eip_tag} -> ${eip_sha}"
else
  echo "EIP pin: ${eip_sha} (explicit commit; no release tag, eip-version left out)"
fi

# The workflow: the template with the EIP reference filled in and, when asked for, the organisation policy inputs enabled.
render_workflow() {
  local text note=""
  [[ -z "${eip_tag}" ]] || note=" # ${eip_tag}"
  text="$(sed -e "s|@EIP_REF\$|@${eip_sha}${note}|" -e "s|^\\(      eip-ref: \\)EIP_REF\$|\\1${eip_sha}|" "${template}")"
  if [[ -n "${eip_tag}" ]]; then
    text="$(printf '%s\n' "${text}" | sed -e "s|^      # eip-version: v[0-9][0-9]*\\.[0-9][0-9]*\\.[0-9][0-9]*\$|      eip-version: ${eip_tag}|")"
  fi
  if [[ -n "${org_repo}" ]]; then
    text="$(printf '%s\n' "${text}" | sed \
      -e "s|^      # org-policy-repo: .*|      org-policy-repo: ${org_repo}|" \
      -e "s|^      # org-policy-ref: .*|      org-policy-ref: ${org_ref}|" \
      -e "s|^      # org-policy-path: .*|      org-policy-path: ${org_path}|")"
  fi
  printf '%s\n' "${text}"
}

render_policy() {
  if [[ -n "${policy_file}" ]]; then
    cat -- "${policy_file}"
  else
    cat <<'POLICY'
# Repository policy overlay for EIP. Sections that are not set here come from the organisation policy, when the workflow names
# one, and from the EIP base policy. Keys that the organisation policy locks cannot be set here.
schemaVersion: "1.0"

gate:
  advisoryOnly: true
POLICY
  fi
}

b64() { base64 | tr -d '\n'; }

# Runs gh, or prints the call in a dry run. Reads are never made in a dry run, so the checks they would make are printed as plans.
plan() { echo "  [dry-run] gh api $*"; }

repo_failed=0
onboard() {
  local repo="$1" default_branch base_sha pr_count existing_wf existing_policy

  echo "${repo}"
  if (( dry_run )); then
    plan "repos/${repo} --jq .default_branch"
    plan "repos/${repo}/git/ref/heads/<default-branch> --jq .object.sha"
    plan "repos/${repo}/contents/${workflow_path}?ref=<default-branch>   (skip the repository when this and the policy file exist)"
    plan "repos/${repo}/contents/${policy_path}?ref=<default-branch>"
    plan "repos/${repo}/pulls?state=open&head=${repo%%/*}:${branch}   (skip when an onboarding pull request is open)"
    plan "-X POST repos/${repo}/git/refs -f ref=refs/heads/${branch} -f sha=<default-branch-sha>"
    plan "-X PUT repos/${repo}/contents/${workflow_path} -f branch=${branch} -f message=... -f content=<base64>"
    plan "-X PUT repos/${repo}/contents/${policy_path} -f branch=${branch} -f message=... -f content=<base64>"
    plan "-X POST repos/${repo}/pulls -f head=${branch} -f base=<default-branch> -f title=..."
    return 0
  fi

  default_branch="$("${gh_bin}" api "repos/${repo}" --jq .default_branch)" || { echo "  failed: cannot read the repository"; return 1; }
  [[ "${default_branch}" =~ ^[A-Za-z0-9._/-]+$ ]] || { echo "  failed: unexpected default branch name"; return 1; }
  base_sha="$("${gh_bin}" api "repos/${repo}/git/ref/heads/${default_branch}" --jq .object.sha)" || { echo "  failed: cannot read the default branch"; return 1; }

  exists() { # exists <path> <ref>: 0 present, 1 absent, 2 error
    local out
    if out="$("${gh_bin}" api "repos/${repo}/contents/$1?ref=$2" --silent 2>&1)"; then return 0; fi
    if grep -q 'HTTP 404' <<<"${out}"; then return 1; fi
    echo "  failed: ${out}"
    return 2
  }

  existing_wf=0; existing_policy=0
  local rc=0
  exists "${workflow_path}" "${default_branch}" || rc=$?
  case "${rc}" in 0) existing_wf=1 ;; 1) ;; *) return 1 ;; esac
  rc=0
  exists "${policy_path}" "${default_branch}" || rc=$?
  case "${rc}" in 0) existing_policy=1 ;; 1) ;; *) return 1 ;; esac
  if (( existing_wf && existing_policy )); then
    echo "  skipped: both files are already on ${default_branch}"
    return 0
  fi

  pr_count="$("${gh_bin}" api "repos/${repo}/pulls?state=open&head=${repo%%/*}:${branch}" --jq length)" || { echo "  failed: cannot list pull requests"; return 1; }
  if [[ "${pr_count}" != "0" ]]; then
    echo "  skipped: an onboarding pull request from ${branch} is open"
    return 0
  fi

  local out
  if out="$("${gh_bin}" api -X POST "repos/${repo}/git/refs" -f "ref=refs/heads/${branch}" -f "sha=${base_sha}" 2>&1)"; then
    echo "  created branch ${branch}"
  elif grep -q 'already exists' <<<"${out}"; then
    echo "  branch ${branch} exists; continuing"
  else
    echo "  failed: ${out}"
    return 1
  fi

  put_file() { # put_file <path> <rendered content> <already on default branch>
    local path="$1" content="$2" present="$3" rc=0
    if (( present )); then echo "  ${path}: already on ${default_branch}"; return 0; fi
    exists "${path}" "${branch}" || rc=$?
    if (( rc == 0 )); then echo "  ${path}: already on ${branch}"; return 0; fi
    if (( rc == 2 )); then return 1; fi
    "${gh_bin}" api -X PUT "repos/${repo}/contents/${path}" -f "branch=${branch}" -f "message=Add ${path} for EIP" -f "content=$(printf '%s\n' "${content}" | b64)" --silent \
      || { echo "  failed: cannot write ${path}"; return 1; }
    echo "  ${path}: written"
  }
  put_file "${workflow_path}" "$(render_workflow)" "${existing_wf}" || return 1
  put_file "${policy_path}" "$(render_policy)" "${existing_policy}" || return 1

  local body url
  body="This pull request adds the EIP review workflow (\`${workflow_path}\`) and a repository policy overlay (\`${policy_path}\`). The workflow starts in advisory mode: findings are reported and never fail the check. Review the policy, then merge. Before gating, protect the caller workflow: add CODEOWNERS for \`.github/workflows/\` and \`.github/eip/\` and require the check with a ruleset, because a pull request that edits the caller workflow can change \`advisory-only\` or drop the organisation policy inputs. A private organisation policy repository also needs the \`org-policy-token\` secret under \`secrets:\` in the workflow."
  url="$("${gh_bin}" api -X POST "repos/${repo}/pulls" -f "title=Add EIP review" -f "head=${branch}" -f "base=${default_branch}" -f "body=${body}" --jq .html_url)" \
    || { echo "  failed: cannot open the pull request"; return 1; }
  echo "  opened ${url}"
}

while IFS= read -r line || [[ -n "${line}" ]]; do
  line="${line%%#*}"
  line="${line#"${line%%[![:space:]]*}"}"
  line="${line%"${line##*[![:space:]]}"}"
  [[ -n "${line}" ]] || continue
  if [[ ! "${line}" =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ ]]; then
    echo "${line}"
    echo "  failed: not a valid <owner>/<repository>"
    repo_failed=1
    continue
  fi
  onboard "${line}" || repo_failed=1
done < "${repos_file}"

exit "${repo_failed}"
