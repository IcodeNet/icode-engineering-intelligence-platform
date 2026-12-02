#!/usr/bin/env bash
# Opens the two-file EIP onboarding pull request in each repository of a list, with the GitHub REST API through `gh api`.
#
#   onboard.sh --repos <file> --eip-ref <tag-or-sha> [options]
#
# Files added to each repository:
#   .github/workflows/eip-review.yml   the caller workflow, from docs/workflow-template.yml
#   .github/eip/policy.yml             a minimal repository policy overlay
#
# Options:
#   --repos <file>              one <owner>/<repository> per line; blank lines and lines starting with # are ignored (required)
#   --eip-ref <ref>             release tag such as v1.2.3, or a full 40-character commit SHA (required); written into the workflow
#   --org-policy-repo <o/r>     organisation policy repository (needs --org-policy-ref)
#   --org-policy-ref <sha>      full 40-character commit SHA of the organisation policy repository
#   --org-policy-path <path>    path of the organisation policy file (default eip/org-policy.yml)
#   --policy-file <file>        repository policy overlay to add instead of the minimal one
#   --branch <name>             branch to create in each repository (default eip/onboard)
#   --dry-run                   print the planned `gh api` calls and make none
#   -h, --help                  this text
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
repos_file="" eip_ref="" org_repo="" org_ref="" org_path="" policy_file="" branch="eip/onboard" dry_run=0
workflow_path=".github/workflows/eip-review.yml"
policy_path=".github/eip/policy.yml"

die() { echo "error: $*" >&2; exit 2; }
usage() { sed -n '2,/^set -euo/p' "${BASH_SOURCE[0]}" | sed '$d' | sed 's/^# \{0,1\}//'; }

while (( $# > 0 )); do
  case "$1" in
    --repos) repos_file="${2:-}"; shift 2 ;;
    --eip-ref) eip_ref="${2:-}"; shift 2 ;;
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
[[ -n "${eip_ref}" ]] || die "--eip-ref is required"
[[ "${eip_ref}" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ || "${eip_ref}" =~ ^[0-9a-f]{40}$ ]] || die "--eip-ref must be a release tag such as v1.2.3 or a full 40-character commit SHA"
[[ "${branch}" =~ ^[A-Za-z0-9._/-]+$ && "${branch}" != */ && "${branch}" != *..* && "${branch}" != /* && "${branch}" != -* && "${branch}" != *.lock ]] || die "--branch is not a valid branch name"
if [[ -n "${org_repo}${org_ref}${org_path}" ]]; then
  [[ "${org_repo}" =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ ]] || die "--org-policy-repo must look like <owner>/<repository>"
  [[ "${org_ref}" =~ ^[0-9a-f]{40}$ ]] || die "--org-policy-ref must be a full 40-character lower-case commit SHA"
  [[ -n "${org_path}" ]] || org_path="eip/org-policy.yml"
  [[ "${org_path}" =~ ^[A-Za-z0-9._/-]+$ && "${org_path}" != /* && "${org_path}" != */ && "${org_path}" != *..* && "${org_path}" != *//* ]] || die "--org-policy-path must be a relative file path"
fi
[[ -f "${template}" ]] || die "workflow template not found at ${template}"
[[ -z "${policy_file}" || -f "${policy_file}" ]] || die "--policy-file must name a file"

# The workflow: the template with the EIP reference filled in and, when asked for, the organisation policy inputs enabled.
render_workflow() {
  local text
  text="$(sed -e "s|@EIP_REF\$|@${eip_ref}|" -e "s|^\\(      eip-ref: \\)EIP_REF\$|\\1${eip_ref}|" "${template}")"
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
