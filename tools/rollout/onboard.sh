#!/usr/bin/env bash
# Opens the EIP onboarding pull request in each repository of a list, with the GitHub REST API through `gh api`.
#
#   onboard.sh --repos <file> [--eip-version <tag> | --eip-ref <sha>] [options]
#
# Files added to each repository (two, plus the template files when --templates-from is given):
#   .github/workflows/eip-review.yml   the caller workflow, from docs/workflow-template.yml, pinned to a release commit
#   .github/eip/policy.yml             a minimal repository policy overlay
#   (with --templates-from)            the pull request template and issue forms that `ReviewHost --render-templates` wrote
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
#   --templates-from <dir>      also add the template files in <dir>, which `ReviewHost --render-templates <dir>` writes (see below)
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
# --templates-from: the directory may hold only these files, at exactly these paths: one pull request template (.github/pull_request_template.md,
# docs/pull_request_template.md or pull_request_template.md) and the issue forms .github/ISSUE_TEMPLATE/bug.yml, feature.yml and chore.yml.
# Anything else is refused before any repository is touched, and nothing is written: another file or folder, a symbolic link, a path with
# `..` (a safety net: a folder listing never contains `..`, so this cannot normally happen), a `.git` part (the folder where Git keeps its data),
# a `.github/workflows` part (GitHub Actions workflow files), a name with a character other than ASCII letters, digits, `.`, `_`, `-` and `/`
# (ASCII is plain English letters, digits and punctuation), two pull request templates, and a directory that is missing or holds no
# template file. A refusal exits with status 2, the script's code for a mistake in the options. A file the repository already has on its
# default branch is not overwritten: the script skips it and says so, so the repository's own file wins (for the pull request template, any of
# its three places counts). A repository that is already onboarded is skipped as before, and no templates are added to it: the script says so
# plainly. For such a repository, use the templates-sync box ("Write the PR template and issue forms") on the EIP controls issue (docs/dashboard-controls.md#write-the-pr-template-and-issue-forms), or run `ReviewHost --render-templates`
# and open a pull request by hand. Without the option, only two files.
# A private organisation policy repository needs the org-policy-token secret added to each workflow by hand.
# Authentication is whatever `gh` uses (GH_TOKEN or `gh auth login`); the token needs contents and pull requests write access.
# The environment variable GH names the gh executable (default gh); the tests set it to a stub.
# Needs bash 4 or later (associative arrays). macOS ships bash 3.2: install a newer bash (for example with Homebrew) and run it with that bash.
set -euo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
gh_bin="${GH:-gh}"
template="${here}/../../docs/workflow-template.yml"
eip_repo="IcodeNet/icode-engineering-intelligence-platform"
eip_sha_pattern='^[0-9a-f]{40}$'
eip_tag_pattern='^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$'
templates_given=0 repos_file="" templates_from="" eip_ref="" eip_version="" org_repo="" org_ref="" org_path="" policy_file="" branch="eip/onboard" dry_run=0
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
    --templates-from) (( $# >= 2 )) || die "--templates-from needs a directory"; templates_from="$2"; templates_given=1; shift 2 ;;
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

# --templates-from: the only files that may be added, at exactly these paths (the places where GitHub reads a pull request template and
# the three issue forms that `ReviewHost --render-templates` writes).
allowed_pr_templates=(".github/pull_request_template.md" "docs/pull_request_template.md" "pull_request_template.md")
allowed_issue_forms=(".github/ISSUE_TEMPLATE/bug.yml" ".github/ISSUE_TEMPLATE/feature.yml" ".github/ISSUE_TEMPLATE/chore.yml")
allowed_template_dirs=(".github" ".github/ISSUE_TEMPLATE" "docs") # folders that may hold the files above
templates_dir="" template_files=()

in_list() { local needle="$1" item; shift; for item in "$@"; do [[ "${item}" == "${needle}" ]] && return 0; done; return 1; }
shown() { printf '%s' "$1" | LC_ALL=C tr -c 'A-Za-z0-9._/-' '?'; } # a name for a message, with every other character shown as ?

# Checks the whole directory before anything is read from GitHub. Prints every refusal, then stops; it writes nothing.
check_templates_dir() {
  local dir="$1" entry rel seg lower reason count=0 pr_count=0 refused=0 segments
  [[ ! -L "${dir}" ]] || die "--templates-from '$(shown "${dir}")' is a symbolic link; name the real directory"
  [[ -d "${dir}" ]] || die "--templates-from '$(shown "${dir}")' is not a directory (it is missing, or it is a file)"
  templates_dir="$(cd -- "${dir}" && pwd -P)" || die "--templates-from '$(shown "${dir}")' cannot be opened"
  while IFS= read -r -d '' entry; do
    count=$((count + 1))
    rel="${entry#"${templates_dir}"/}"
    lower="$(printf '%s' "${rel}" | LC_ALL=C tr 'A-Z' 'a-z')"
    reason=""
    if [[ -L "${entry}" ]]; then
      reason="it is a symbolic link"
    elif [[ -n "$(printf '%s' "${rel}" | LC_ALL=C tr -d 'A-Za-z0-9._/-')" ]]; then
      reason="its name has a character other than ASCII letters, digits, '.', '_', '-' and '/' (ASCII is plain English letters, digits and punctuation; a lookalike letter could pass for a letter of an allowed path)"
    else
      IFS=/ read -ra segments <<<"${rel}"
      for seg in "${segments[@]}"; do
        # Safety net only: `find` never lists a name that is '..', so this cannot normally happen. It stays in case that ever changes.
        [[ "${seg}" != ".." ]] || reason="its path has '..', which leads out of the directory"
      done
      if [[ -z "${reason}" ]]; then
        for seg in "${segments[@]}"; do
          [[ "$(printf '%s' "${seg}" | LC_ALL=C tr 'A-Z' 'a-z')" != ".git" ]] || reason="its path has a .git part (the folder where Git keeps its data)"
        done
      fi
      if [[ -z "${reason}" && ( "${lower}" == ".github/workflows" || "${lower}" == ".github/workflows/"* ) ]]; then
        reason="it is under .github/workflows (the folder of GitHub Actions workflows; a template pull request must never change a workflow)"
      fi
      if [[ -z "${reason}" ]]; then
        if [[ -d "${entry}" ]]; then
          in_list "${rel}" "${allowed_template_dirs[@]}" || reason="it is a folder that no template is read from"
        elif [[ ! -f "${entry}" ]]; then
          reason="it is not a regular file"
        elif in_list "${rel}" "${allowed_pr_templates[@]}"; then
          pr_count=$((pr_count + 1)); template_files+=("${rel}")
        elif in_list "${rel}" "${allowed_issue_forms[@]}"; then
          template_files+=("${rel}")
        else
          reason="it is not a pull request template or an issue form at one of the allowed paths (spelled exactly as in --help)"
        fi
      fi
    fi
    if [[ -n "${reason}" ]]; then
      echo "error: --templates-from: $(shown "${rel}") is refused: ${reason}" >&2
      refused=1
    fi
  done < <(find "${templates_dir}" -mindepth 1 -print0 | LC_ALL=C sort -z)
  (( count > 0 )) || die "--templates-from '$(shown "${dir}")' is empty; write the files into it first with: ReviewHost --render-templates <dir>"
  if (( pr_count > 1 )); then
    echo "error: --templates-from: more than one pull request template (GitHub reads only one place; keep one)" >&2
    refused=1
  fi
  (( refused == 0 )) || die "--templates-from '$(shown "${dir}")' holds files that are not allowed, so nothing was written and no repository was read"
  (( ${#template_files[@]} > 0 )) || die "--templates-from '$(shown "${dir}")' holds no template file (only empty folders)"
}
if (( templates_given )); then
  [[ -n "${templates_from}" ]] || die "--templates-from needs a directory"
  check_templates_dir "${templates_from}"
fi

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

if (( templates_given )); then
  echo "Templates from ${templates_dir}: ${template_files[*]}"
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

# Writes the base64 of a template file to <out file>, reading the file once through a file descriptor (a number the system gives an
# open file) so that nothing can be swapped between the check and the read. It opens the file, checks through that descriptor that it
# is a regular file, checks that the path is not a symbolic link and still names the file that was opened, then reads from the
# descriptor only. Bash on Linux and on macOS both give /dev/fd/9 for descriptor 9.
# Opening a named pipe (a FIFO, a file that passes data from one program to another) waits until another program writes to it, so a
# pipe swapped in after the first check would stop the run. The open therefore runs in the background and is stopped after
# open_wait_seconds (the open and read of a regular template file takes a fraction of a second). When the file is not sent, it prints the reason (one line) and returns 1.
open_wait_seconds=5
read_template_b64() { # read_template_b64 <path> <out file>
  local path="$1" out="$2" err pid rc=0 waited=0
  [[ -L "${path}" ]] && { echo "it is a symbolic link now"; return 1; }
  [[ -e "${path}" ]] || { echo "it is gone"; return 1; }
  err="$(mktemp)"
  (
    exec 9<"${path}" || exit 2
    [[ -f /dev/fd/9 ]] || exit 3
    [[ ! -L "${path}" && "${path}" -ef /dev/fd/9 ]] || exit 4
    b64 <&9 >"${out}" || exit 5
  ) 2>"${err}" &
  pid=$!
  while kill -0 "${pid}" 2>/dev/null; do
    if (( waited >= open_wait_seconds * 10 )); then
      kill "${pid}" 2>/dev/null; wait "${pid}" 2>/dev/null || true; rm -f -- "${err}"
      echo "it did not open and read within ${open_wait_seconds} seconds (a named pipe waits for a program to write to it)"
      return 1
    fi
    sleep 0.1; waited=$(( waited + 1 ))
  done
  wait "${pid}" || rc=$?
  case "${rc}" in
    0) [[ -s "${out}" ]] || { rc=1; echo "it is empty"; } ;;
    2) echo "it could not be opened: $(sed -n '$s/.*: //p' "${err}")" ;;
    3) echo "it is not a regular file now (a folder, a named pipe or a device)" ;;
    4) echo "it is a symbolic link now, or its path names another file than the one opened" ;;
    *) echo "it could not be read: $(sed -n '$s/.*: //p' "${err}")" ;;
  esac
  rm -f -- "${err}"
  (( rc == 0 ))
}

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
    local tpath
    for tpath in ${template_files[@]+"${template_files[@]}"}; do
      plan "repos/${repo}/contents/${tpath}?ref=<default-branch>   (skip this file when the repository has it; for a pull request template, when it has any of the three places)"
      plan "-X PUT repos/${repo}/contents/${tpath} -f branch=${branch} -f message=... -f content=<base64 of the file in ${templates_dir}>"
    done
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
    if (( templates_given )); then
      echo "  no templates were added: a repository that is already onboarded is skipped. To add templates to it, use the templates-sync box on the EIP controls issue (\"Write the PR template and issue forms\", see docs/dashboard-controls.md#write-the-pr-template-and-issue-forms), or run 'ReviewHost --render-templates' and open a pull request by hand."
    fi
    return 0
  fi

  pr_count="$("${gh_bin}" api "repos/${repo}/pulls?state=open&head=${repo%%/*}:${branch}" --jq length)" || { echo "  failed: cannot list pull requests"; return 1; }
  if [[ "${pr_count}" != "0" ]]; then
    echo "  skipped: an onboarding pull request from ${branch} is open"
    return 0
  fi

  # Plan the template files before anything is written (reads only).
  local -A tpath_state=() tpath_found=()
  local -a templates_written=() candidates
  local ptpath candidate trc
  for ptpath in ${template_files[@]+"${template_files[@]}"}; do
    candidates=("${ptpath}")
    if in_list "${ptpath}" "${allowed_pr_templates[@]}"; then candidates=("${allowed_pr_templates[@]}"); fi
    tpath_state[${ptpath}]=write
    for candidate in "${candidates[@]}"; do
      rc=0
      exists "${candidate}" "${default_branch}" || rc=$?
      case "${rc}" in 0) tpath_state[${ptpath}]=skip; tpath_found[${ptpath}]="${candidate}"; break ;; 1) ;; *) return 1 ;; esac
    done
    if [[ "${tpath_state[${ptpath}]}" == write ]]; then
      trc=0
      exists "${ptpath}" "${branch}" || trc=$?
      case "${trc}" in 0) tpath_state[${ptpath}]=onbranch ;; 1) ;; *) return 1 ;; esac
    fi
  done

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

  # Template files: a file the repository already has on its default branch is never overwritten; its own file wins.
  # tpath_state[i] is skip, onbranch or write. All the checks run before the first write, so an error other than 404 (403, 500) writes nothing.
  local tpath tcontent
  for tpath in ${template_files[@]+"${template_files[@]}"}; do
    if [[ "${tpath_state[${tpath}]}" == write ]]; then
      # The file is opened once and read through that open descriptor, after a check through the same descriptor, so a symbolic link
      # swapped in since the first check, or between a check and the read, is never sent.
      local treason tout
      tout="$(mktemp)"
      if ! treason="$(read_template_b64 "${templates_dir}/${tpath}" "${tout}")"; then
        rm -f -- "${tout}"
        echo "  failed: ${tpath} in the templates folder was not sent: ${treason}"
        return 1
      fi
      tcontent="$(<"${tout}")"; rm -f -- "${tout}"
      "${gh_bin}" api -X PUT "repos/${repo}/contents/${tpath}" -f "branch=${branch}" -f "message=Add ${tpath} for EIP" -f "content=${tcontent}" --silent \
        || { echo "  failed: cannot write ${tpath}"; return 1; }
      echo "  ${tpath}: written"
      templates_written+=("${tpath}")
    elif [[ "${tpath_state[${tpath}]}" == onbranch ]]; then
      echo "  ${tpath}: already on ${branch}"; templates_written+=("${tpath}")
    else
      echo "  ${tpath}: skipped, the repository already has ${tpath_found[${tpath}]} on ${default_branch}, and the repository's own file is kept"
    fi
  done

  local body url
  body="This pull request adds the EIP review workflow (\`${workflow_path}\`) and a repository policy overlay (\`${policy_path}\`). The workflow starts in advisory mode: findings are reported and never fail the check. Review the policy, then merge. Before gating, protect the caller workflow: add CODEOWNERS for \`.github/workflows/\` and \`.github/eip/\` and require the check with a ruleset, because a pull request that edits the caller workflow can change \`advisory-only\` or drop the organisation policy inputs. A private organisation policy repository also needs the \`org-policy-token\` secret under \`secrets:\` in the workflow."
  if (( templates_given )); then
    if (( ${#templates_written[@]} > 0 )); then
      body+=" It also adds the pull request template and issue forms that EIP renders from the policy (\`ReviewHost --render-templates\`): ${templates_written[*]}. A file the repository already had was not overwritten, so the repository's own template wins."
    else
      body+=" The template files were not added: the repository already has them, and the repository's own template wins."
    fi
  fi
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
