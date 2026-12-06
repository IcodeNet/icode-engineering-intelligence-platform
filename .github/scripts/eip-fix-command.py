#!/usr/bin/env python3
"""Act on `/eip fix` in a pull request comment: propose AI fixes for findings and post them as suggestions.

Step 3c of the AI autofix design (docs/design/ai-autofix.md). Runs in the reusable workflow eip-fix-command.yml, which
an `issue_comment` caller starts and which runs one mode per job or step (docs/fix-command.md). A maintainer
comments `/eip fix` (every eligible finding) or `/eip fix <finding id> ...` on a pull request. Nothing of the pull request
is built or run: the prebuilt Review Host reads its files as data, and the only output is one review of suggestion
comments and one reply.

Modes (the first argument), one per job or step:

  check     Parse the comment, refuse bots, check the commenter's permission (write, maintain or admin, through the REST
            collaborators endpoint), check that the pull request is open, comes from a branch of this repository and
            targets the default branch, and find the matching completed review run exactly as eip-baseline-command.py
            does (its functions are loaded with importlib). Downloads that run's findings artefact by id, selects the
            eligible findings and writes `outcome` (ignored, rejected or accepted) and the validated values to
            GITHUB_OUTPUT, among them the artefact id, the SHA-256 of findings.json, the head SHA and the default
            branch's head commit, from which the policy is read.
            Needs actions: read, contents: read, pull-requests: read.
  prepare   In the propose job, before the pull request is checked out and before any model call: refuse when another
            run for the same head commit and finding set is still working (its claim artefact) or has already replied
            (the marker `check` looks for), because the job's concurrency group only orders runs and a second command
            would otherwise pay for the same call. Then download the findings artefact again by the id from `check`,
            check that it belongs to the review run and has the same SHA-256, copy EIP's own base policy
            (EIP_RELEASE_BASE_POLICY, review-host/policy/policy.yml at eip-ref, which holds the built-in secret patterns)
            and read the repository policy file at the default branch's head commit that `check` recorded, through the
            contents API. All three are written to EIP_FIX_DIR, outside the checkout, with the claim file that the next
            step uploads as the artefact `claim-name`. Needs actions: read, contents: read, pull-requests: read.
  propose   In the propose job, after the checkout: require a real `.git` folder in the checkout (so the Review Host can
            check the head commit) and EIP's base policy, then run the prebuilt Review Host with `--fix`, with the base,
            organisation (EIP_ORG_POLICY_PATH, when set) and repository policy layers. Writes the SHA-256 of
            fix-proposals.json to GITHUB_OUTPUT. The model keys reach this step only; it holds no GitHub token.
  reply     With EIP_CHECK_OUTCOME rejected, reply with the reason. Otherwise download fix-proposals.json by the
            artefact id from `propose`, check that it belongs to this run and has the same SHA-256, download
            findings.json the same way, refuse when the pull request's head moved, run render-fix-suggestions.py, post
            the review and reply with what was suggested and what was not, each reason in plain English. Needs
            actions: read, pull-requests: write.

Trusted: the event fields and workflow values that the workflow passes in the environment, and this repository's REST
answers. Untrusted: the comment (a strict pattern), the findings artefact (read only through the checks below) and
fix-proposals.json (model output; only validated ids and known reason codes are shown, and the renderer checks the rest).
Standard library only; REST calls go through `gh`. Exit codes: 0 done, ignored or refused with a reply; 1 a wiring fault,
an API failure or an artefact that fails its check.
"""
import base64
import hashlib
import importlib.util
import json
import os
import re
import subprocess
import sys
import tempfile
import urllib.parse
from pathlib import Path

HERE = Path(__file__).resolve().parent


def _load(name, filename):
    spec = importlib.util.spec_from_file_location(name, HERE / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


base = _load("eip_baseline_command", "eip-baseline-command.py")
markdown = _load("eip_markdown", "eip_markdown.py")

Rejected = base.Rejected
ConfigError = base.ConfigError
FINGERPRINT = base.FINGERPRINT

# One line, nothing else: `/eip fix`, or `/eip fix` and up to MAX_IDS finding ids separated by spaces or tabs.
COMMAND = re.compile(r"/eip[ \t]+fix((?:[ \t]+[0-9a-f]{32})*)")
MAX_IDS = 20                      # FixRunner.MaxCallsPerRun: the Review Host makes at most 20 calls per run
MAX_LISTED = 50                   # findings listed by id in a reply
POLICY_CAP = 256 * 1024
PROPOSALS_CAP = 2 * 1024 * 1024
PROPOSALS_NAME = "fix-proposals.json"
EIP_BASE_POLICY_NAME = "eip-base-policy.yml"
SHA256 = re.compile(r"[0-9a-f]{64}")
SHA1 = re.compile(r"[0-9a-f]{40}")
RUN_MARKER = "<!-- eip-fix-command head={head} set={key} -->"
RUN_MARKER_PATTERN = re.compile(r"<!-- eip-fix-command head=([0-9a-f]{40}) set=([0-9a-f]{16}) -->")
CLAIM_NAME = "{prefix}-fix-claim-{pr}-{head}-{key}"
CLAIM_FILE = "claim.txt"
FIX_DOC_URL = base.DOC_BASE + "docs/fix-command.md"
SKIPPED = re.compile(r"(?:[0-9a-f]{32}:[a-z-]{1,40}(?:,[0-9a-f]{32}:[a-z-]{1,40})*)?")
ID_LIST = re.compile(r"[0-9a-f]{32}(?: [0-9a-f]{32}){0,19}")
POLICY_PATH = re.compile(r"(?!/)(?!.*\.\.)(?!.*//)[A-Za-z0-9._/-]{1,200}\.ya?ml")
PAGE_SIZE = 100
FILES_MAX_PAGES = 30              # the REST pull request files list stops at 3,000 files
COMMENTS_MAX_PAGES = 10

FOOTER = ("<sub>A finding id is the finding's v2 fingerprint: 32 hexadecimal characters that stay the same when its lines move. "
          "It is the Id column of the findings table in EIP's pull request comment and `fingerprintV2` in `findings.json`. "
          "The code in brackets after each reason is the reason code that the run's records use. To ask again, comment "
          "`/eip fix` alone, or `/eip fix` followed by up to 20 finding ids. "
          f"See [AI fix command]({FIX_DOC_URL}) for who can run it and what each reason means.</sub>")

# Why the command did not run, as the reply says it. Every code in a reply is shown with its label.
REJECTIONS = {
    "not-open": "the pull request is not open",
    "fork-pr": "the pull request comes from a fork, whose findings artefact and branch the fork controls; EIP proposes fixes only on pull requests from a branch of this repository",
    "default-branch-head": "the pull request's head branch is the repository's default branch",
    "too-many-ids": f"the command names more than {MAX_IDS} finding ids; name at most {MAX_IDS}, or none for every eligible finding",
    "already-run": "EIP already proposed fixes for the same findings on this head commit; push a new commit or name other findings to ask again",
    "already-running": "another `/eip fix` run for the same findings on this head commit is still working, and its reply follows; EIP does not ask the AI model twice",
    "no-eligible-finding": "none of the findings may be sent to an AI model (see the reasons listed below)",
    "no-base-policy": "the default branch's head commit has no readable policy file (the `policy-path` input), and the fix command reads its settings only from there, never from the pull request",
    "no-git-folder": "the checkout of the pull request has no `.git` folder, so the Review Host could not check that it reads the head commit",
    "host-failed": "the Review Host stopped with an error before it wrote its proposals; the run's log says why",
    "artefact-mismatch": "an artefact did not match the one this run recorded (its id, run or SHA-256 checksum), so EIP did not trust it",
    "head-moved": "the pull request's head commit changed while EIP was working, so the proposals no longer match the code; comment the command again",
    "propose-failed": "the job that asks the AI model for fixes did not finish; the run's log says why",
    "no-eip-base-policy": "EIP's own base policy, which holds the built-in secret patterns, was not found next to the scripts, so no code was sent to a model",
    **{code: base.REJECTIONS[code] for code in ("no-review-run", "base-not-default", "review-workflow-changed",
                                                "no-artefact", "unknown-id", "bad-artefact")},
}

# Why the Review Host refused the whole run (fix-proposals.json Status refused), in plain English.
RUN_REASONS = {
    "no-eligible-finding": "none of the requested findings may be sent to an AI model",
    "ai-disabled": "AI is off in the policy (`ai.enabled` is false)",
    "autofix-disabled": "the AI fix command is off in the policy: set `ai.autofix.enabled: true` on the default branch to turn it on (an organisation policy can lock it off)",
    "no-secret-patterns": "the policy has no secret patterns (for example a repository `secretScan` section without `patterns`), so EIP could not hide secret-like values in the code before sending it, and sent nothing",
    "policy-not-base": "the policy was not read from a trusted copy (EIP's release, the organisation policy and the default branch, never the pull request)",
    "findings-unreadable": "the review run's findings file could not be read",
    "head-moved": "the checkout or the findings file is not at the pull request's head commit",
    "provider-not-allowed": "the policy's allow-list (`ai.allowedProviders`) does not list the AI provider",
    "model-not-allowed": "the policy's allow-list (`ai.allowedModels`) does not list the AI model",
    "host-not-allowed": "the policy's allow-list (`ai.allowedHosts`) does not list the AI endpoint's host",
    "governance-invalid": "an AI allow-list or `ai.maxCostPerRun` (the cost limit per run) in the policy cannot be read",
    "cost-rates-missing": "`ai.maxCostPerRun` (the cost limit per run) is set without both cost rates, so a call cannot be priced",
    "not-configured": "the AI client could not be set up, for example because its key or endpoint secret is missing",
}

# Why one finding got no fix, as fix-proposals.json (Reason) or the check job records it, in plain English.
FINDING_REASONS = {
    "not-eligible-secret": "it is a secret finding, or a secret finding flags a line near it; EIP never sends those to a model",
    "not-eligible-blocker": "it is a `Blocker` finding (the highest severity); EIP never sends those to a model",
    "not-eligible-security": "its category is `Security`; EIP never sends those to a model",
    "not-eligible-ingested": "it comes from another scanner's results that EIP imported (ingested SARIF, the standard results format of code scanners); EIP never sends those to a model",
    "not-eligible-ai": "an AI reviewer raised it; only rule-based findings are eligible",
    "not-eligible-suppressed": "it is suppressed",
    "not-eligible-no-location": "it has no file and line",
    "not-eligible-has-fix": "it already carries a rule-based fix, which EIP posts as a suggestion in the review",
    "finding-not-found": "it is not in the review run's findings",
    "path-denied": "its file is one the fix command never changes (for example under `.github/`, a policy file, `CODEOWNERS`, a lockfile or a CI pipeline file such as `Jenkinsfile`)",
    "ci-file-denied": "its file is one that a build, test or CI step runs (for example `package.json`, a script or a test file)",
    "path-outside-checkout": "its path leads outside the checkout",
    "symlink": "its path is a symbolic link or passes through one",
    "file-not-in-pr": "the proposed patch changes another file, or adds, deletes or renames a file",
    "file-unreadable": "its file is not a regular file or is too large to read",
    "redaction-failed": "its code could not be cleaned of secret-like values in time, so nothing was sent",
    "not-called": "no call was made for it (AI is off, the policy's allow-lists refused the call, the AI client could not be set up, or the time limit had passed)",
    "call-failed": "the call to the AI model failed or timed out",
    "cost-cap": "the call would take the run over the policy's cost limit (`ai.maxCostPerRun`)",
    "cap-exceeded": (f"the run's limits were reached: at most {MAX_IDS} findings and 40 changed lines per finding, and the policy's "
                     "limits on files (`ai.autofix.maxFiles`, 5 unless set) and changed lines (`ai.autofix.maxChangedLines`, 100 unless set) per run"),
    "no-patch": "the model's reply held no usable patch",
    "binary": "the patch is binary, or the file holds a NUL byte (a zero byte, which marks a binary file)",
    "outside-finding-range": "the patch changes lines too far from the finding (more than the policy's `ai.autofix.lineWindow` lines either side, 3 unless set)",
    "redaction-marker": "the patch would write a hidden secret marker back into the code",
    "unsafe-character": "the patch holds an invisible, control or line-ending character, or its path does",
    "apply-check-failed": "the patch does not apply cleanly to the head commit",
    "one-fix-per-file": "another finding in the same file already has a fix in this run; one fix per file per run",
}


# ---------------------------------------------------------------------------------------------------------------------
# The comment and the findings
# ---------------------------------------------------------------------------------------------------------------------

def parse_command(body):
    """Return the list of finding ids (empty for every eligible finding, duplicates removed in order) for a well-formed
    `/eip fix` command, or None for any other comment. The whole comment, without surrounding white space, must be one
    line of at most base.COMMENT_MAX characters."""
    if not isinstance(body, str) or len(body) > base.COMMENT_MAX:
        return None
    text = body.strip()
    if "\n" in text or "\r" in text:
        return None
    match = COMMAND.fullmatch(text)
    if not match:
        return None
    return list(dict.fromkeys(match.group(1).split()))


def ineligible_reason(finding):
    """The reason code why `finding` may not be sent to a model, or None when the check job lets it through.

    The same order as FixEligibility in the Review Host, which checks again (and also checks paths and secret
    neighbours): secret, Blocker, Security, ingested, AI, suppressed, no file or line, a rule-based fix.
    """
    field = base._field
    rule, plugin = field(finding, "Rule", "rule"), field(finding, "sourcePlugin", "SourcePlugin")
    severity, category = field(finding, "severity", "Severity"), field(finding, "Category", "category")
    line, path = field(finding, "Line", "line"), field(finding, "File", "file")
    if rule == base.SECRET_SCAN or plugin == base.SECRET_SCAN or field(finding, "secret", "Secret") is True:
        return "not-eligible-secret"
    if isinstance(severity, str) and severity.strip().lower() == "blocker":
        return "not-eligible-blocker"
    if isinstance(category, str) and category.strip().lower() == "security":
        return "not-eligible-security"
    if isinstance(plugin, str) and plugin.lower() == "sarifingest":
        return "not-eligible-ingested"
    if (isinstance(plugin, str) and plugin.lower() in ("aicodereview", "reasoningstub")) or (isinstance(rule, str) and rule.lower().startswith("ai-")):
        return "not-eligible-ai"
    if field(finding, "IsSuppressed", "isSuppressed") is True:
        return "not-eligible-suppressed"
    if not (isinstance(path, str) and path.strip()) or type(line) is not int or line < 1:
        return "not-eligible-no-location"
    if field(finding, "fix", "Fix") is not None:
        return "not-eligible-has-fix"
    return None


def select_findings(parsed, requested):
    """(eligible ids, skipped (id, reason) pairs) for the requested ids, or for every finding when `requested` is empty.

    Raises Rejected("unknown-id") when a requested id is not in the findings. At most MAX_IDS eligible findings are
    selected; the rest are skipped with `cap-exceeded`.
    """
    if any(fp not in parsed for fp in requested):
        raise Rejected("unknown-id")
    eligible, skipped = [], []
    for fp in requested or list(parsed):
        reason = ineligible_reason(parsed[fp])
        if reason is None and len(eligible) >= MAX_IDS:
            reason = "cap-exceeded"
        if reason:
            skipped.append((fp, reason))
        else:
            eligible.append(fp)
    return eligible, skipped


def selection_key(ids):
    """A short key of the selected finding set: the first 16 hex characters of the SHA-256 of the sorted ids."""
    return hashlib.sha256(" ".join(sorted(ids)).encode("ascii")).hexdigest()[:16]


def already_run(comments, head_sha, key):
    """True when a reply of this command for the same head commit and finding set is already on the pull request.
    Only a comment by github-actions[bot] counts, and only its first line is read."""
    for page in comments if isinstance(comments, list) else []:
        for c in page if isinstance(page, list) else [page]:
            user = c.get("user") if isinstance(c, dict) else None
            if not (isinstance(user, dict) and user.get("login") == "github-actions[bot]" and user.get("type") == "Bot"):
                continue
            body = c.get("body")
            match = RUN_MARKER_PATTERN.fullmatch(body.split("\n", 1)[0].strip()) if isinstance(body, str) else None
            if match and match.group(1) == head_sha and match.group(2) == key:
                return True
    return False


def _pages(gh, path, max_pages):
    items = []
    joiner = "&" if "?" in path else "?"
    for page in range(1, max_pages + 1):
        answer = gh.api(f"{path}{joiner}per_page={PAGE_SIZE}&page={page}") or []
        answer = answer if isinstance(answer, list) else []
        items += answer
        if len(answer) < PAGE_SIZE:
            break
    return items


# ---------------------------------------------------------------------------------------------------------------------
# Artefacts by id
# ---------------------------------------------------------------------------------------------------------------------

def verified_artefact(gh, repo, artefact_id, name, run_id, sha256, member, cap, work_dir, head_sha=None):
    """The bytes of `member` in the artefact `artefact_id`, after checking that the artefact has the expected name, is
    not expired, belongs to the run `run_id` (and head commit `head_sha` when given) and that the member's SHA-256 is
    `sha256`. Raises Rejected("artefact-mismatch") on any difference."""
    meta = gh.api(f"repos/{repo}/actions/artifacts/{artefact_id}") or {}
    run = meta.get("workflow_run") if isinstance(meta.get("workflow_run"), dict) else {}
    size = meta.get("size_in_bytes")
    if (meta.get("id") != int(artefact_id) or meta.get("name") != name or meta.get("expired") is not False
            or str(run.get("id")) != str(run_id) or (head_sha is not None and run.get("head_sha") != head_sha)
            or type(size) is not int or not 0 <= size <= base.ZIP_CAP):
        raise Rejected("artefact-mismatch")
    dest = Path(work_dir) / f"{artefact_id}.zip"
    gh.download(f"repos/{repo}/actions/artifacts/{artefact_id}/zip", str(dest))
    if dest.stat().st_size > base.ZIP_CAP:
        raise Rejected("artefact-mismatch")
    try:
        data = base.read_expected_member(dest, member, cap)
    except base.Refused:
        raise Rejected("artefact-mismatch")
    if hashlib.sha256(data).hexdigest() != sha256:
        raise Rejected("artefact-mismatch")
    return data


def _values(environ, *names):
    """Validated workflow values: each name maps to its pattern."""
    patterns = {
        "EIP_REPOSITORY": base._REPO, "EIP_PR_NUMBER": r"[1-9][0-9]{0,9}", "EIP_HEAD_SHA": SHA1.pattern,
        "EIP_POLICY_SHA": SHA1.pattern, "EIP_ARTIFACT_PREFIX": r"[A-Za-z0-9._-]{1,64}",
        "EIP_FINDINGS_ARTIFACT_ID": r"[1-9][0-9]{0,19}", "EIP_FINDINGS_SHA256": SHA256.pattern,
        "EIP_REVIEW_RUN_ID": r"[1-9][0-9]{0,19}", "EIP_FINDING_IDS": ID_LIST.pattern, "EIP_SKIPPED": SKIPPED.pattern,
        "EIP_SELECTION_KEY": r"[0-9a-f]{16}", "EIP_RUN_ID": r"[1-9][0-9]{0,19}", "EIP_COMMENTER": base.LOGIN.pattern,
    }
    return {name: base._need(environ, name, patterns[name]) for name in names}


# ---------------------------------------------------------------------------------------------------------------------
# Modes
# ---------------------------------------------------------------------------------------------------------------------

def run_check(gh, environ, work_dir):
    """The outputs of the check job: `outcome` and, for accepted or rejected, the values the next jobs need."""
    repo = base._need(environ, "EIP_REPOSITORY", base._REPO)
    pr = base._need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}")
    prefix = base._need(environ, "EIP_ARTIFACT_PREFIX", r"[A-Za-z0-9._-]{1,64}")
    review_workflow = environ.get("EIP_REVIEW_WORKFLOW", "") or base.DEFAULT_REVIEW_WORKFLOW
    if not base.REVIEW_WORKFLOW.fullmatch(review_workflow) or ".." in review_workflow:
        raise ConfigError("EIP_REVIEW_WORKFLOW must be a workflow path such as .github/workflows/eip-review.yml")
    login = environ.get("EIP_COMMENTER", "")
    body = environ.get("EIP_COMMENT_BODY", "")
    requested = parse_command(body)
    too_many = requested is not None and len(requested) > MAX_IDS
    if requested is None:
        print("EIP fix command: the comment is not a fix command; nothing to do.")
        return {"outcome": "ignored"}
    if base.is_bot(login, environ.get("EIP_COMMENTER_TYPE", "")) or not base.LOGIN.fullmatch(login):
        print("EIP fix command: the comment is from a bot or an unusable login; ignored.")
        return {"outcome": "ignored"}
    try:
        answer = gh.api(f"repos/{repo}/collaborators/{login}/permission")
    except RuntimeError:
        answer = None
    if not base.permission_allows(answer, base.ALLOWED_PERMISSIONS):
        print("::notice title=EIP fix command ignored::The commenter does not have write, maintain or admin permission.")
        return {"outcome": "ignored"}
    out = {"pr": pr, "login": login}
    try:
        if too_many:
            raise Rejected("too-many-ids")
        pull = gh.api(f"repos/{repo}/pulls/{pr}") or {}
        head = pull.get("head") if isinstance(pull.get("head"), dict) else {}
        head_sha = head.get("sha")
        if pull.get("state") != "open" or not (isinstance(head_sha, str) and SHA1.fullmatch(head_sha)):
            raise Rejected("not-open")
        head_repo = head.get("repo") if isinstance(head.get("repo"), dict) else {}
        if not (isinstance(head_repo.get("full_name"), str) and head_repo["full_name"].lower() == repo.lower()):
            raise Rejected("fork-pr")
        base_info = pull.get("base") if isinstance(pull.get("base"), dict) else {}
        default_branch = (base_info.get("repo") if isinstance(base_info.get("repo"), dict) else {}).get("default_branch")
        if not (isinstance(default_branch, str) and re.fullmatch(r"[A-Za-z0-9._/-]{1,200}", default_branch)):
            raise Rejected("review-workflow-changed")
        if head.get("ref") == default_branch:
            raise Rejected("default-branch-head")
        if base_info.get("ref") != default_branch:
            raise Rejected("base-not-default")
        default_sha = base.default_branch_sha(gh, repo, default_branch)
        default_blob = base.check_review_workflow_unchanged(gh, repo, review_workflow, head_sha, default_sha)
        artefact = base.find_findings_artefact(gh, repo, f"{prefix}-findings", head_sha, review_workflow, int(pr),
                                               default_branch, default_blob)
        data = base.download_findings(gh, repo, artefact["id"], work_dir)
        parsed = base.parse_findings(data)
        eligible, skipped = select_findings(parsed, requested)
        if not eligible:
            out["skipped"] = ",".join(f"{fp}:{reason}" for fp, reason in skipped[:MAX_LISTED])
            raise Rejected("no-eligible-finding")
        key = selection_key(eligible)
        if already_run(_pages(gh, f"repos/{repo}/issues/{pr}/comments", COMMENTS_MAX_PAGES), head_sha, key):
            raise Rejected("already-run")
    except Rejected as rejected:
        print(f"::notice title=EIP fix command rejected::{REJECTIONS[rejected.code]}")
        return {"outcome": "rejected", "code": rejected.code, "skipped": out.pop("skipped", ""), **out}
    print(f"EIP fix command: {len(eligible)} eligible finding(s) on {head_sha} for pull request {pr}, asked by {login}.")
    return {
        "outcome": "accepted", **out, "head-sha": head_sha, "policy-sha": default_sha,
        "review-run-id": str(artefact["workflow_run"]["id"]), "findings-artifact-id": str(artefact["id"]),
        "findings-sha256": hashlib.sha256(data).hexdigest(), "finding-ids": " ".join(eligible),
        "skipped": ",".join(f"{fp}:{reason}" for fp, reason in skipped[:MAX_LISTED]), "selection-key": key,
    }


def claim_name(prefix, pr, head_sha, key):
    """The name of the artefact that marks a run for one pull request, head commit and finding set as started."""
    return CLAIM_NAME.format(prefix=prefix, pr=pr, head=head_sha, key=key)


def check_not_repeated(gh, repo, pr, head_sha, key, name, run_id):
    """Raise Rejected when another run for the same head commit and finding set is still working (its claim artefact
    belongs to an unfinished run of the same caller workflow) or has replied (`already_run`). The claims are read first:
    a run that finishes between the two reads has posted its reply by then, so the marker read finds it."""
    own = gh.api(f"repos/{repo}/actions/runs/{run_id}") or {}
    answer = gh.api(f"repos/{repo}/actions/artifacts?name={urllib.parse.quote(name)}&per_page={PAGE_SIZE}") or {}
    artefacts = answer.get("artifacts") if isinstance(answer, dict) else None
    for artefact in artefacts if isinstance(artefacts, list) else []:
        if not isinstance(artefact, dict):
            continue
        run = artefact.get("workflow_run") if isinstance(artefact.get("workflow_run"), dict) else {}
        other_id = run.get("id")
        if artefact.get("name") != name or artefact.get("expired") is not False or type(other_id) is not int or str(other_id) == str(run_id):
            continue
        other = gh.api(f"repos/{repo}/actions/runs/{other_id}") or {}
        if (other.get("status") != "completed" and other.get("event") == "issue_comment"
                and isinstance(own.get("path"), str) and other.get("path") == own.get("path")):
            raise Rejected("already-running")
    if already_run(_pages(gh, f"repos/{repo}/issues/{pr}/comments", COMMENTS_MAX_PAGES), head_sha, key):
        raise Rejected("already-run")


def run_prepare(gh, environ):
    """Refuse a repeated run, then write findings.json (verified by artefact id, run and SHA-256), EIP's base policy, the
    repository policy file at the default branch's head commit and the claim file to EIP_FIX_DIR. Returns the outputs of
    the step: `outcome` ready or refused, `code`, and `claim-name` when ready."""
    v = _values(environ, "EIP_REPOSITORY", "EIP_PR_NUMBER", "EIP_HEAD_SHA", "EIP_POLICY_SHA", "EIP_ARTIFACT_PREFIX",
                "EIP_FINDINGS_ARTIFACT_ID", "EIP_FINDINGS_SHA256", "EIP_REVIEW_RUN_ID", "EIP_SELECTION_KEY", "EIP_RUN_ID")
    policy_path = environ.get("EIP_POLICY_REPO_PATH", "")
    if not POLICY_PATH.fullmatch(policy_path):
        raise ConfigError("EIP_POLICY_REPO_PATH must be a relative path to a .yml or .yaml file (no '..')")
    fix_dir = Path(environ.get("EIP_FIX_DIR", ""))
    if not fix_dir.is_absolute():
        raise ConfigError("EIP_FIX_DIR must be an absolute path")
    eip_policy = Path(environ.get("EIP_RELEASE_BASE_POLICY", ""))
    if not eip_policy.is_absolute():
        raise ConfigError("EIP_RELEASE_BASE_POLICY must be an absolute path")
    fix_dir.mkdir(parents=True, exist_ok=True)
    # EIP's own base policy (review-host/policy/policy.yml at eip-ref) holds the built-in secret patterns. Without it the
    # Review Host would compose the repository policy alone and could send a credential near a finding to the model.
    if eip_policy.is_symlink() or not eip_policy.is_file() or eip_policy.stat().st_size > POLICY_CAP:
        print(f"::error title=EIP fix command::{REJECTIONS['no-eip-base-policy']}")
        return {"outcome": "refused", "code": "no-eip-base-policy"}
    (fix_dir / EIP_BASE_POLICY_NAME).write_bytes(eip_policy.read_bytes())
    repo = v["EIP_REPOSITORY"]
    claim = claim_name(v["EIP_ARTIFACT_PREFIX"], v["EIP_PR_NUMBER"], v["EIP_HEAD_SHA"], v["EIP_SELECTION_KEY"])
    try:
        check_not_repeated(gh, repo, v["EIP_PR_NUMBER"], v["EIP_HEAD_SHA"], v["EIP_SELECTION_KEY"], claim, v["EIP_RUN_ID"])
        with tempfile.TemporaryDirectory() as work:
            data = verified_artefact(gh, repo, v["EIP_FINDINGS_ARTIFACT_ID"], f"{v['EIP_ARTIFACT_PREFIX']}-findings",
                                     v["EIP_REVIEW_RUN_ID"], v["EIP_FINDINGS_SHA256"], base.FINDINGS_NAME,
                                     base.FINDINGS_CAP, work, v["EIP_HEAD_SHA"])
        answer = gh.get_optional(f"repos/{repo}/contents/{urllib.parse.quote(policy_path)}?ref={v['EIP_POLICY_SHA']}")
        if (not isinstance(answer, dict) or answer.get("type") != "file" or answer.get("encoding") != "base64"
                or type(answer.get("size")) is not int or answer["size"] > POLICY_CAP):
            raise Rejected("no-base-policy")
        try:
            policy = base64.b64decode(answer.get("content", ""), validate=False)
        except ValueError:
            raise Rejected("no-base-policy")
    except Rejected as rejected:
        print(f"::notice title=EIP fix command refused::{REJECTIONS[rejected.code]}")
        return {"outcome": "refused", "code": rejected.code}
    (fix_dir / "findings.json").write_bytes(data)
    (fix_dir / "policy.yml").write_bytes(policy)
    (fix_dir / CLAIM_FILE).write_text(f"head={v['EIP_HEAD_SHA']} set={v['EIP_SELECTION_KEY']}\n", encoding="ascii")
    print(f"EIP fix command: findings.json, EIP's base policy and the repository policy ({policy_path} at {v['EIP_POLICY_SHA']}) are in {fix_dir}.")
    return {"outcome": "ready", "code": "", "claim-name": claim}


def run_propose(environ, run=subprocess.run):
    """Run the prebuilt Review Host with --fix. Returns the step outputs: `outcome` proposed or refused, `code`, and the
    SHA-256 of fix-proposals.json (`proposals-sha256`) when the file exists."""
    v = _values(environ, "EIP_HEAD_SHA", "EIP_FINDING_IDS", "EIP_COMMENTER")
    checkout, fix_dir, out_dir = (Path(environ.get(n, "")) for n in ("EIP_CHECKOUT", "EIP_FIX_DIR", "EIP_FIX_OUTPUT"))
    host = Path(environ.get("EIP_HOST_BIN", ""))
    for name, path in (("EIP_CHECKOUT", checkout), ("EIP_FIX_DIR", fix_dir), ("EIP_FIX_OUTPUT", out_dir), ("EIP_HOST_BIN", host)):
        if not path.is_absolute():
            raise ConfigError(f"{name} must be an absolute path")
    real_checkout = checkout.resolve()
    for name, path in (("EIP_FIX_DIR", fix_dir), ("EIP_FIX_OUTPUT", out_dir)):
        resolved = path.resolve()
        if resolved == real_checkout or real_checkout in resolved.parents:
            raise ConfigError(f"{name} must be outside the checkout")
    # actions/checkout writes a real .git folder. A .git file (a worktree or submodule pointer) or a link could send the
    # Review Host's head check to another repository's HEAD, and without .git the host skips the check.
    git = checkout / ".git"
    if git.is_symlink() or not git.is_dir():
        print(f"::notice title=EIP fix command refused::{REJECTIONS['no-git-folder']}")
        return {"outcome": "refused", "code": "no-git-folder"}
    args = [str(host), "--fix", "--findings", str(fix_dir / "findings.json"), "--head-sha", v["EIP_HEAD_SHA"],
            "--output", str(out_dir), "--checkout", str(checkout), "--requested-by", v["EIP_COMMENTER"]]
    for fp in v["EIP_FINDING_IDS"].split():
        args += ["--finding", fp]
    eip_policy = fix_dir / EIP_BASE_POLICY_NAME
    if eip_policy.is_symlink() or not eip_policy.is_file():
        print(f"::error title=EIP fix command::{REJECTIONS['no-eip-base-policy']}")
        return {"outcome": "refused", "code": "no-eip-base-policy"}
    dropped = ("GH_TOKEN", "GITHUB_TOKEN", "EIP_BASE_POLICY_PATH", "EIP_ORG_POLICY_PATH", "EIP_ORG_POLICY_SOURCE", "EIP_POLICY_OVERLAY")
    env = {k: val for k, val in environ.items() if k not in dropped}
    env.update({"EIP_POLICY_PATH": str(fix_dir / "policy.yml"), "EIP_POLICY_SOURCE": "base", "EIP_OUTPUT": str(out_dir),
                "EIP_BASE_POLICY_PATH": str(eip_policy)})
    # The organisation layer (prepare-org-policy.sh copied it under the runner's temporary folder) binds the fix run as it
    # binds a review: its locked keys, such as ai.enabled or the allow-lists, cannot be loosened by the repository policy.
    org_policy = environ.get("EIP_ORG_POLICY_PATH", "")
    if org_policy:
        org = Path(org_policy)
        resolved = org.resolve()
        if not org.is_absolute() or resolved == real_checkout or real_checkout in resolved.parents:
            raise ConfigError("EIP_ORG_POLICY_PATH must be an absolute path outside the checkout")
        env["EIP_ORG_POLICY_PATH"] = str(org)
        env["EIP_ORG_POLICY_SOURCE"] = environ.get("EIP_ORG_POLICY_SOURCE", "")
    proposals = out_dir / PROPOSALS_NAME
    if proposals.is_file() or proposals.is_symlink():
        proposals.unlink()  # never upload a file that this run's Review Host did not write
    result = run(args, env=env, cwd=str(fix_dir), check=False, timeout=900)
    if result.returncode not in (0, 1) or not proposals.is_file() or proposals.is_symlink():
        print(f"::error title=EIP fix command::{REJECTIONS['host-failed']} (exit code {result.returncode})")
        return {"outcome": "refused", "code": "host-failed"}
    data = proposals.read_bytes()
    if len(data) > PROPOSALS_CAP:
        return {"outcome": "refused", "code": "host-failed"}
    return {"outcome": "proposed", "code": "", "proposals-sha256": hashlib.sha256(data).hexdigest()}


def _rule_and_label(item_id, parsed, renderer, catalogue):
    finding = parsed.get(item_id) if item_id else None
    rule = base._field(finding, "Rule", "rule") if finding else None
    rule = rule if isinstance(rule, str) and base.RULE.fullmatch(rule) else None
    return renderer.finding_text(item_id or "", rule, finding, catalogue)


def finding_reason_text(code):
    if code in FINDING_REASONS:
        return f"{FINDING_REASONS[code]} (`{code}`)"
    return "another reason" + (f" (`{code}`)" if isinstance(code, str) and re.fullmatch(r"[a-z0-9-]{1,40}", code) else "")


def reply_body(v, suggested, not_suggested, parsed, renderer, catalogue):
    """The reply after a completed proposal run. The first line is the marker that `already_run` reads."""
    lines = [RUN_MARKER.format(head=v["EIP_HEAD_SHA"], key=v["EIP_SELECTION_KEY"]), "",
             f"**EIP fix** for commit `{v['EIP_HEAD_SHA']}`, asked by `{v['EIP_COMMENTER']}`.", ""]
    if suggested:
        lines.append(f"EIP posted {len(suggested)} AI fix suggestion{'' if len(suggested) == 1 else 's'} in a review on this pull request. "
                     "An AI model proposed each fix and EIP checked it; it is advisory, so read each one before you commit it.")
        lines.append("")
        for item in suggested:
            span = f"line {item['line']}" if item["startLine"] == item["line"] else f"lines {item['startLine']} to {item['line']}"
            # The path is escaped as text, not put in a code span, so no backtick, Markdown, link or mention in it takes effect.
            lines.append(f"- {_rule_and_label(item['findingId'], parsed, renderer, catalogue)}: {markdown.md_escape(item['path'])} {span}")
    else:
        lines.append("EIP has no AI fix that it can show as a suggestion for this commit, so it posted no review.")
    if not_suggested:
        lines += ["", "**Not suggested**", ""]
        for item_id, text in not_suggested[:MAX_LISTED]:
            lines.append(f"- {_rule_and_label(item_id, parsed, renderer, catalogue)}: {text}")
        if len(not_suggested) > MAX_LISTED:
            lines.append(f"- and {len(not_suggested) - MAX_LISTED} more.")
    lines += ["", FOOTER]
    return "\n".join(lines) + "\n"


def refusal_body(code, skipped=(), detail=None):
    text = f"EIP did not propose fixes: {REJECTIONS[code]} (`{code}`)."
    if detail:
        text = f"EIP did not propose fixes: {detail}."
    lines = [text]
    if skipped:
        lines += ["", "**Not eligible**", ""]
        lines += [f"- finding `{fp}`: {finding_reason_text(reason)}" for fp, reason in skipped]
    lines += ["", FOOTER]
    return "\n".join(lines) + "\n"


def _skipped(environ):
    text = environ.get("EIP_SKIPPED", "")
    if not SKIPPED.fullmatch(text):
        return []
    return [tuple(item.split(":", 1)) for item in text.split(",") if item]


def run_reply_rejected(gh, environ):
    """Reply that the command was not accepted (check job outcome rejected)."""
    v = _values(environ, "EIP_REPOSITORY", "EIP_PR_NUMBER")
    code = environ.get("EIP_CODE", "")
    if code not in REJECTIONS:
        raise ConfigError("EIP_CODE is not a known rejection")
    body = refusal_body(code, _skipped(environ))
    gh.api(f"repos/{v['EIP_REPOSITORY']}/issues/{v['EIP_PR_NUMBER']}/comments", method="POST", payload={"body": body})
    return body


def _head_is(gh, repo, pr, head_sha):
    pull = gh.api(f"repos/{repo}/pulls/{pr}") or {}
    return pull.get("state") == "open" and (pull.get("head") or {}).get("sha") == head_sha


def run_reply(gh, environ, render=None):
    """Post the review and the reply after the propose job. Returns the reply body."""
    v = _values(environ, "EIP_REPOSITORY", "EIP_PR_NUMBER", "EIP_HEAD_SHA", "EIP_ARTIFACT_PREFIX",
                "EIP_FINDINGS_ARTIFACT_ID", "EIP_FINDINGS_SHA256", "EIP_REVIEW_RUN_ID", "EIP_RUN_ID",
                "EIP_SELECTION_KEY", "EIP_COMMENTER")
    repo, pr, sha = v["EIP_REPOSITORY"], v["EIP_PR_NUMBER"], v["EIP_HEAD_SHA"]
    comments_path = f"repos/{repo}/issues/{pr}/comments"
    skipped = _skipped(environ)

    def refuse(code, detail=None):
        body = refusal_body(code, skipped, detail)
        gh.api(comments_path, method="POST", payload={"body": body})
        return body

    if environ.get("EIP_PROPOSE_RESULT") != "success":
        return refuse("propose-failed")
    if environ.get("EIP_PROPOSE_OUTCOME") != "proposed":
        code = environ.get("EIP_PROPOSE_CODE", "")
        return refuse(code if code in REJECTIONS else "propose-failed")
    artefact_id = environ.get("EIP_PROPOSALS_ARTIFACT_ID", "")
    proposals_sha = environ.get("EIP_PROPOSALS_SHA256", "")
    if not (re.fullmatch(r"[1-9][0-9]{0,19}", artefact_id) and SHA256.fullmatch(proposals_sha)):
        return refuse("artefact-mismatch")
    if not _head_is(gh, repo, pr, sha):
        return refuse("head-moved")
    renderer = _load("render_fix_suggestions", "render-fix-suggestions.py")
    catalogue = base.load_catalogue()
    with tempfile.TemporaryDirectory() as work:
        work_dir = Path(work)
        try:
            proposals = verified_artefact(gh, repo, artefact_id, f"{v['EIP_ARTIFACT_PREFIX']}-fix-proposals", v["EIP_RUN_ID"],
                                          proposals_sha, PROPOSALS_NAME, PROPOSALS_CAP, work)
            findings = verified_artefact(gh, repo, v["EIP_FINDINGS_ARTIFACT_ID"], f"{v['EIP_ARTIFACT_PREFIX']}-findings",
                                         v["EIP_REVIEW_RUN_ID"], v["EIP_FINDINGS_SHA256"], base.FINDINGS_NAME,
                                         base.FINDINGS_CAP, work, sha)
        except Rejected as rejected:
            refuse(rejected.code)
            raise ConfigError(REJECTIONS[rejected.code])
        parsed = base.parse_findings(findings)
        try:
            doc = json.loads(proposals.decode("utf-8"))
        except (ValueError, UnicodeDecodeError):
            doc = None
        if not isinstance(doc, dict):
            refuse("artefact-mismatch")
            raise ConfigError("fix-proposals.json is not a JSON object")
        if doc.get("Status") == "refused":
            reason = doc.get("Reason")
            detail = None
            if reason in RUN_REASONS:
                detail = f"the Review Host refused the run: {RUN_REASONS[reason]} (`{reason}`)"
            return refuse("host-failed", detail or "the Review Host refused the run for another reason")
        (work_dir / "proposals.json").write_bytes(proposals)
        (work_dir / "findings.json").write_bytes(findings)
        (work_dir / "files.json").write_text(json.dumps(_pages(gh, f"repos/{repo}/pulls/{pr}/files", FILES_MAX_PAGES)), encoding="utf-8")
        (work_dir / "comments.json").write_text(json.dumps(_pages(gh, f"repos/{repo}/pulls/{pr}/comments", COMMENTS_MAX_PAGES)), encoding="utf-8")
        args = ["--proposals", str(work_dir / "proposals.json"), "--findings", str(work_dir / "findings.json"),
                "--pr-files", str(work_dir / "files.json"), "--existing-comments", str(work_dir / "comments.json"),
                "--head-sha", sha, "--output", str(work_dir / "review-payload.json")]
        code = (render or _render)(args)
        if code != 0:
            refuse("artefact-mismatch", "the suggestion renderer refused the proposals file, so nothing was posted")
            raise ConfigError("render-fix-suggestions.py refused its input")
        payload = json.loads((work_dir / "review-payload.json").read_text(encoding="utf-8"))
    not_suggested = []
    for entry in doc.get("Findings") if isinstance(doc.get("Findings"), list) else []:
        if isinstance(entry, dict) and entry.get("Status") == "rejected" and FINGERPRINT.fullmatch(str(entry.get("FindingId"))):
            not_suggested.append((entry["FindingId"], finding_reason_text(entry.get("Reason"))))
    for item in payload.get("skipped", []):
        not_suggested.append((item.get("findingId"), f"{item['label']} (`{item['reason']}`)"))
    for fp, reason in skipped:
        not_suggested.append((fp, finding_reason_text(reason)))
    # The head can move while the review is rendered: check it again just before anything is posted.
    if not _head_is(gh, repo, pr, sha):
        return refuse("head-moved")
    review = payload["review"]
    posted = bool(review.get("comments"))
    if posted:
        gh.api(f"repos/{repo}/pulls/{pr}/reviews", method="POST", payload=review)
    body = reply_body(v, payload.get("suggested", []) if posted else [], not_suggested, parsed, renderer, catalogue)
    gh.api(comments_path, method="POST", payload={"body": body})
    return body


def _render(args):
    return subprocess.run([sys.executable, "-I", str(HERE / "render-fix-suggestions.py"), *args], check=False, timeout=300).returncode


def main(argv=None, environ=None, gh=None):
    argv = sys.argv[1:] if argv is None else argv
    environ = os.environ if environ is None else environ
    mode = argv[0] if argv else ""
    try:
        if mode == "propose":
            outputs = run_propose(environ)
        else:
            gh = gh or base.Gh()
            if mode == "check":
                with tempfile.TemporaryDirectory() as work_dir:
                    outputs = run_check(gh, environ, work_dir)
            elif mode == "prepare":
                outputs = run_prepare(gh, environ)
            elif mode == "reply":
                if environ.get("EIP_CHECK_OUTCOME") == "rejected":
                    run_reply_rejected(gh, environ)
                else:
                    run_reply(gh, environ)
                outputs = {}
            else:
                raise ConfigError("the mode must be check, prepare, propose or reply")
        if outputs and environ.get("GITHUB_OUTPUT"):
            base.write_outputs(environ["GITHUB_OUTPUT"], outputs)
        return 0
    except ConfigError as err:
        print(f"::error title=EIP fix command::{err}")
        return 1
    except RuntimeError as err:
        print(f"::error title=EIP fix command::{str(err)[:300]}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
