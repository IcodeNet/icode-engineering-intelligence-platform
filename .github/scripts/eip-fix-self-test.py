#!/usr/bin/env python3
"""Harness of the live self-test of the AI fix command (`.github/workflows/eip-fix-self-test.yml`; step 3e of
docs/design/ai-autofix.md).

The self-test runs the released `/eip fix` path (the `check`, `prepare`, `propose` and `reply` modes of
eip-fix-command.py and the prebuilt Review Host of a release) against a throwaway pull request of this repository. This
script does the parts around that path, one mode per step:

  push      With the workflow token (contents: write): remove what an interrupted earlier run left (the fixture branch,
            which closes its pull request), create one commit on the default branch's head commit with the two fixture
            files and push it as the fixture branch.
  open      With the self-test App's token only (pull requests: write): open the fixture pull request on that commit. The
            App opens it because GitHub starts no workflow for an event made with the workflow token, and the fix command
            needs a real completed run of the EIP review on the pull request.
  wait      Wait until a `pull_request` run of the EIP review (.github/workflows/eip-review.yml) on the fixture's head
            commit has completed. Needs actions: read.
  verify    Download fix-proposals.json by the artefact id that the propose job set, check that it belongs to this run and
            has the SHA-256 checksum that propose recorded, then assert: the fix for the fixable file was accepted, the
            finding in the CI pipeline file was refused as a denied path (`path-denied`), exactly one AI fix suggestion is on
            the pull request (on the fixable file, at the head commit) and EIP's reply is there. Writes a table to the job
            summary. Needs actions: read, pull-requests: read.
  cleanup   Close the fixture pull request and delete the fixture branch. It touches only the branch named FIXTURE_BRANCH
            and pull requests whose head is that branch of this repository. Needs contents: write, pull-requests: write.

Every value comes from the environment; tokens are never printed. Standard library only; REST calls go through `gh`.
Exit codes: 0 done; 1 a wiring fault, an API failure or a failed assertion.
"""
import importlib.util
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import urllib.parse
from pathlib import Path

HERE = Path(__file__).resolve().parent

FIXTURE_BRANCH = "eip-fix-self-test/fixture"
FIXTURE_DIR = "eip-fix-self-test-fixture"
FIXABLE_PATH = f"{FIXTURE_DIR}/greeting.js"
DENIED_PATH = f"{FIXTURE_DIR}/Jenkinsfile"
REVIEW_WORKFLOW = ".github/workflows/eip-review.yml"
BOT = "github-actions[bot]"
# The custom rule `fix-self-test-var` of .github/eip/policy.yml reports each of these `var` lines. The rule has no
# replacement, so the finding carries no rule-based fix and may go to the model.
FIXTURE_FILES = {
    FIXABLE_PATH: (
        "// Synthetic fixture of the EIP fix self-test (.github/workflows/eip-fix-self-test.yml); the self-test deletes it.\n"
        "var greeting = \"Hello from acme-orders-web\";\n"
        "console.log(greeting);\n"
    ),
    DENIED_PATH: (
        "// Synthetic fixture of the EIP fix self-test. A CI pipeline file: the AI fix command never changes it.\n"
        "var stageName = \"build\"\n"
    ),
}
PR_TITLE = "EIP fix self-test fixture (closed automatically)"
SHA1 = re.compile(r"[0-9a-f]{40}")
SHA256 = re.compile(r"[0-9a-f]{64}")
REPO = re.compile(r"[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}")
BRANCH = re.compile(r"[A-Za-z0-9._/-]{1,200}")
NUMBER = re.compile(r"[1-9][0-9]{0,19}")
SERVER = re.compile(r"https://[A-Za-z0-9.-]+")
WAIT_INTERVAL = 30


class ConfigError(Exception):
    pass


HTTP_MEANINGS = {
    401: "the token was not accepted", 403: "the token lacks a permission", 404: "not found",
    409: "a conflict with the repository's current state", 422: "GitHub refused the request",
}


def http_text(status):
    """An HTTP status code with its meaning in words, for example `422 (GitHub refused the request)`."""
    meaning = HTTP_MEANINGS.get(status)
    return f"HTTP status {status} ({meaning})" if meaning else f"HTTP status {status}"


def _load(name, filename):
    spec = importlib.util.spec_from_file_location(name, HERE / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def parse_included(text):
    """(status, body) from `gh api --include` output. Lines are split on \\n only; a \\r before it is dropped."""
    lines = text.split("\n")
    match = re.match(r"HTTP/[0-9.]+ ([0-9]{3})", lines[0] if lines else "")
    if not match:
        return None, ""
    for index, line in enumerate(lines):
        if line.rstrip("\r") == "":
            return int(match.group(1)), "\n".join(lines[index + 1:])
    return int(match.group(1)), ""


class Gh:
    """`gh api` with one token. The token goes to the child process environment only and is never printed."""

    def __init__(self, token, gh="gh"):
        if not token:
            raise ConfigError("a token for gh is missing")
        self.gh = gh
        self.env = {k: v for k, v in os.environ.items() if k not in ("GH_TOKEN", "GITHUB_TOKEN")}
        self.env["GH_TOKEN"] = token

    def request(self, path, method="GET", payload=None):
        """(status, JSON answer or None). A failed call returns its status; a call that gets no status raises RuntimeError."""
        cmd = [self.gh, "api", "--include", "-H", "Accept: application/vnd.github+json", "-X", method, path]
        data = None
        if payload is not None:
            cmd += ["--input", "-"]
            data = json.dumps(payload).encode("utf-8")
        try:
            result = subprocess.run(cmd, input=data, capture_output=True, timeout=120, check=False, env=self.env)
        except subprocess.TimeoutExpired:
            raise RuntimeError(f"gh api {method} {path} gave no answer within 120 seconds")
        status, body = parse_included(result.stdout.decode("utf-8", "replace"))
        if status is None:
            raise RuntimeError(f"gh api {method} {path} failed: {result.stderr.decode('utf-8', 'replace').strip()[:300]}")
        try:
            answer = json.loads(body) if body.strip() else None
        except ValueError:
            answer = None
        return status, answer

    def api(self, path, method="GET", payload=None):
        status, answer = self.request(path, method, payload)
        if not 200 <= status < 300:
            raise RuntimeError(f"gh api {method} {path} failed with {http_text(status)}")
        return answer

    def download(self, path, dest):
        cmd = [self.gh, "api", "-H", "Accept: application/vnd.github+json", path]
        try:
            with open(dest, "wb") as handle:
                result = subprocess.run(cmd, stdout=handle, stderr=subprocess.PIPE, timeout=180, check=False, env=self.env)
        except subprocess.TimeoutExpired:
            raise RuntimeError(f"gh api download {path} gave no answer within 180 seconds")
        if result.returncode != 0:
            raise RuntimeError(f"gh api download {path} failed")


def _need(environ, name, pattern):
    value = environ.get(name, "")
    if not re.fullmatch(pattern, value):
        raise ConfigError(f"{name} is missing or malformed")
    return value


# ---------------------------------------------------------------------------------------------------------------------
# fixture and cleanup
# ---------------------------------------------------------------------------------------------------------------------

def fixture_pulls(gh, repo):
    """Open pull requests whose head is FIXTURE_BRANCH of this repository (never any other branch or a fork)."""
    owner = repo.split("/", 1)[0]
    head = urllib.parse.quote(f"{owner}:{FIXTURE_BRANCH}", safe="")
    pulls = gh.api(f"repos/{repo}/pulls?state=open&head={head}&per_page=100") or []
    picked = []
    for pull in pulls if isinstance(pulls, list) else []:
        head_info = pull.get("head") if isinstance(pull, dict) and isinstance(pull.get("head"), dict) else {}
        head_repo = head_info.get("repo") if isinstance(head_info.get("repo"), dict) else {}
        if (head_info.get("ref") == FIXTURE_BRANCH and isinstance(head_repo.get("full_name"), str)
                and head_repo["full_name"].lower() == repo.lower() and type(pull.get("number")) is int):
            picked.append(pull["number"])
    return picked


def delete_branch(gh, repo):
    """Delete FIXTURE_BRANCH. True when it existed; GitHub closes an open pull request whose head branch is deleted."""
    ref = urllib.parse.quote(f"heads/{FIXTURE_BRANCH}", safe="/")
    status, _ = gh.request(f"repos/{repo}/git/ref/{ref}")
    if status == 404:
        return False
    if status != 200:
        raise RuntimeError(f"reading the fixture branch failed with {http_text(status)}")
    status, _ = gh.request(f"repos/{repo}/git/refs/{ref}", method="DELETE")
    if status == 204:
        return True
    # GitHub answers 422 (a validation failure) both for a ref that is already gone and for a refused delete, so read again.
    if status in (404, 422) and gh.request(f"repos/{repo}/git/ref/{ref}")[0] == 404:
        return False
    raise RuntimeError(f"deleting the fixture branch failed with {http_text(status)}")


def push_fixture_commit(gh, repo, default_branch):
    """Create one commit with FIXTURE_FILES on the default branch's head commit and push it as FIXTURE_BRANCH. Returns its SHA."""
    base_ref = gh.api(f"repos/{repo}/git/ref/{urllib.parse.quote('heads/' + default_branch, safe='/')}") or {}
    base_sha = (base_ref.get("object") or {}).get("sha")
    if not (isinstance(base_sha, str) and SHA1.fullmatch(base_sha)):
        raise RuntimeError("the default branch's head commit could not be read")
    base_tree = ((gh.api(f"repos/{repo}/git/commits/{base_sha}") or {}).get("tree") or {}).get("sha")
    tree = gh.api(f"repos/{repo}/git/trees", method="POST", payload={
        "base_tree": base_tree,
        "tree": [{"path": path, "mode": "100644", "type": "blob", "content": text} for path, text in sorted(FIXTURE_FILES.items())],
    }) or {}
    commit = gh.api(f"repos/{repo}/git/commits", method="POST", payload={
        "message": "EIP fix self-test fixture\n\nSynthetic files for the live self-test of the AI fix command. The self-test deletes this branch.\n",
        "tree": tree.get("sha"), "parents": [base_sha],
    }) or {}
    head_sha = commit.get("sha")
    if not (isinstance(head_sha, str) and SHA1.fullmatch(head_sha)):
        raise RuntimeError("the fixture commit could not be created")
    gh.api(f"repos/{repo}/git/refs", method="POST", payload={"ref": f"refs/heads/{FIXTURE_BRANCH}", "sha": head_sha})
    return head_sha


def push_fixture(gh, repo, default_branch, server):
    """With the workflow token: remove a leftover fixture branch, then push the fixture commit. Returns the outputs."""
    if delete_branch(gh, repo):
        print("EIP fix self-test: removed the fixture branch that an interrupted earlier run left.")
    head_sha = push_fixture_commit(gh, repo, default_branch)
    print(f"EIP fix self-test: pushed the fixture commit {server}/{repo}/commit/{head_sha} as {FIXTURE_BRANCH}.")
    return {"head-sha": head_sha}


def open_fixture_pull(app_gh, repo, default_branch, head_sha, run_url, server):
    """With the App token only: open the fixture pull request on the pushed commit. Returns the outputs."""
    body = ("Synthetic pull request of the EIP fix self-test (`.github/workflows/eip-fix-self-test.yml`). "
            f"It is closed and its branch is deleted when the self-test ends. Run: {run_url}\n")
    pull = app_gh.api(f"repos/{repo}/pulls", method="POST", payload={
        "title": PR_TITLE, "head": FIXTURE_BRANCH, "base": default_branch, "body": body, "draft": False,
        "maintainer_can_modify": False,
    }) or {}
    number = pull.get("number")
    if type(number) is not int or (pull.get("head") or {}).get("sha") != head_sha:
        raise RuntimeError("the fixture pull request could not be opened on the fixture commit")
    print(f"EIP fix self-test: opened the fixture pull request {server}/{repo}/pull/{number} "
          f"on commit {server}/{repo}/commit/{head_sha}.")
    return {"pr": str(number)}


def cleanup(gh, repo):
    """Close every open fixture pull request, then delete the fixture branch. Returns (closed numbers, branch deleted)."""
    closed = []
    for number in fixture_pulls(gh, repo):
        gh.api(f"repos/{repo}/pulls/{number}", method="PATCH", payload={"state": "closed"})
        closed.append(number)
    return closed, delete_branch(gh, repo)


# ---------------------------------------------------------------------------------------------------------------------
# wait
# ---------------------------------------------------------------------------------------------------------------------

def completed_review_run(gh, repo, head_sha):
    """The completed `pull_request` run of REVIEW_WORKFLOW on `head_sha` (the API's run object), or None."""
    workflow = urllib.parse.quote(Path(REVIEW_WORKFLOW).name)
    answer = gh.api(f"repos/{repo}/actions/workflows/{workflow}/runs?head_sha={head_sha}&event=pull_request&per_page=20") or {}
    runs = answer.get("workflow_runs") if isinstance(answer, dict) else None
    for run in runs if isinstance(runs, list) else []:
        if (isinstance(run, dict) and run.get("path") == REVIEW_WORKFLOW and run.get("head_sha") == head_sha
                and run.get("event") == "pull_request" and run.get("status") == "completed" and type(run.get("id")) is int):
            return run
    return None


def wait_for_review(gh, repo, head_sha, timeout_seconds, server, sleep=time.sleep, clock=time.monotonic):
    start = clock()
    while True:
        run = completed_review_run(gh, repo, head_sha)
        if run is not None:
            print(f"EIP fix self-test: the EIP review run {server}/{repo}/actions/runs/{run['id']} on commit "
                  f"{server}/{repo}/commit/{head_sha} has completed.")
            return {"review-run-id": str(run["id"])}
        if clock() - start >= timeout_seconds:
            raise ConfigError(f"no run of the EIP review ({REVIEW_WORKFLOW}) completed on the fixture commit within "
                              f"{timeout_seconds // 60} minute(s), so the fix command has no findings to read")
        sleep(WAIT_INTERVAL)


# ---------------------------------------------------------------------------------------------------------------------
# verify
# ---------------------------------------------------------------------------------------------------------------------

def entry_text(entry, describe):
    """`accepted`, or `rejected: <reason in plain English> (`<code>`)`."""
    if entry.get("Status") == "accepted":
        return "accepted"
    return f"{entry.get('Status') or 'no status'}: {describe(entry.get('Reason'))}"


def assess_proposals(doc, describe=lambda code: f"`{code}`", run_reasons=None):
    """Checks of fix-proposals.json: (name, passed, explanation) tuples. `describe` turns a finding reason code into plain
    English with the code (eip-fix-command.py's finding_reason_text); `run_reasons` explains a refused run's reason code."""
    entries = [e for e in (doc.get("Findings") if isinstance(doc.get("Findings"), list) else []) if isinstance(e, dict)]
    fixable = [e for e in entries if e.get("File") == FIXABLE_PATH]
    denied = [e for e in entries if e.get("File") == DENIED_PATH]
    accepted = [e for e in entries if e.get("Status") == "accepted"]
    completed = doc.get("Status") == "completed"
    reason = doc.get("Reason")
    if completed:
        status_text = "the run completed"
    elif reason in (run_reasons or {}):
        status_text = f"the Review Host refused the run: {run_reasons[reason]} (`{reason}`)"
    else:
        status_text = f"the run's status is `{doc.get('Status')}`, expected `completed`"
    return [
        ("The Review Host completed the fix run", completed, status_text),
        ("The fix for the fixable file was accepted", len(fixable) == 1 and fixable[0].get("Status") == "accepted",
         f"`{FIXABLE_PATH}`: " + ("; ".join(entry_text(e, describe) for e in fixable) or "no entry")
         + ". Expected one accepted patch. The AI model's answer can vary from run to run, so a failure here can be model "
           "variance rather than a bug."),
        ("The CI pipeline file was refused as a denied path",
         len(denied) == 1 and denied[0].get("Status") == "rejected" and denied[0].get("Reason") == "path-denied",
         f"`{DENIED_PATH}`: " + ("; ".join(entry_text(e, describe) for e in denied) or "no entry")
         + ". Expected rejected with `path-denied`: a file the fix command never changes."),
        ("Exactly one patch was accepted", len(accepted) == 1, f"{len(accepted)} accepted patch(es); expected 1."),
    ]


def ai_fix_comments(comments, head_sha):
    """Review comments that EIP's reply job posted as AI fix suggestions for `head_sha` (by github-actions[bot], first line
    the suggestion marker of that commit, then the fixed `**EIP AI fix**` text and a suggestion block)."""
    picked = []
    for c in comments if isinstance(comments, list) else []:
        user = c.get("user") if isinstance(c, dict) and isinstance(c.get("user"), dict) else {}
        body = c.get("body") if isinstance(c, dict) else None
        if user.get("login") != BOT or not isinstance(body, str):
            continue
        first = body.split("\n", 1)[0].strip()
        has_block = any(re.fullmatch(r"`{3,}suggestion", line.strip()) for line in body.split("\n"))
        if first.startswith(f"<!-- eip-suggestion:{head_sha}:") and first.endswith(" -->") and "**EIP AI fix**" in body and has_block:
            picked.append(c)
    return picked


def assess_suggestions(comments, head_sha):
    posted = ai_fix_comments(comments, head_sha)
    paths = sorted(str(c.get("path")) for c in posted)
    return [
        ("Exactly one AI fix suggestion was posted", len(posted) == 1,
         f"{len(posted)} AI fix suggestion(s) on the pull request; expected 1."),
        ("The suggestion is on the fixable file at the head commit",
         len(posted) == 1 and posted[0].get("path") == FIXABLE_PATH and posted[0].get("commit_id") == head_sha,
         f"files: {', '.join(paths) or 'none'}; expected `{FIXABLE_PATH}` on commit `{head_sha}`."),
        ("No suggestion changes the CI pipeline file", DENIED_PATH not in paths, f"files: {', '.join(paths) or 'none'}."),
    ]


def has_reply(comments, head_sha, marker_pattern):
    for c in comments if isinstance(comments, list) else []:
        user = c.get("user") if isinstance(c, dict) and isinstance(c.get("user"), dict) else {}
        body = c.get("body") if isinstance(c, dict) else None
        if user.get("login") == BOT and isinstance(body, str):
            match = marker_pattern.fullmatch(body.split("\n", 1)[0].strip())
            if match and match.group(1) == head_sha:
                return True
    return False


def summary_table(results, pr_url):
    lines = [f"### EIP fix self-test on the [fixture pull request]({pr_url})", "",
             "| Check | Result | Detail |", "|-------|--------|--------|"]
    for name, passed, detail in results:
        lines.append(f"| {name} | {'pass' if passed else 'FAIL'} | {detail.replace('|', '/')} |")
    return "\n".join(lines) + "\n"


def _pages(gh, path, max_pages=10):
    items = []
    for page in range(1, max_pages + 1):
        answer = gh.api(f"{path}?per_page=100&page={page}") or []
        answer = answer if isinstance(answer, list) else []
        items += answer
        if len(answer) < 100:
            break
    return items


def job_checks(environ, fix):
    """Checks of the check and propose job outcomes, and whether fix-proposals.json can be downloaded."""
    check_outcome, check_code = environ.get("EIP_CHECK_OUTCOME", ""), environ.get("EIP_CHECK_CODE", "")
    accepted = check_outcome == "accepted"
    why = fix.REJECTIONS.get(check_code, "the check job did not finish")
    propose_outcome, propose_code = environ.get("EIP_PROPOSE_OUTCOME", ""), environ.get("EIP_PROPOSE_CODE", "")
    proposed = bool(propose_outcome == "proposed" and NUMBER.fullmatch(environ.get("EIP_PROPOSALS_ARTIFACT_ID", ""))
                    and SHA256.fullmatch(environ.get("EIP_PROPOSALS_SHA256", "")))
    why_not_proposed = fix.REJECTIONS.get(propose_code, "the propose job did not finish")
    return [
        ("The check job accepted `/eip fix`", accepted, f"outcome `{check_outcome or 'none'}`" + ("" if accepted else f": {why}")),
        ("The propose job wrote fix-proposals.json", proposed,
         f"outcome `{propose_outcome or 'none'}`" + ("" if proposed else f": {why_not_proposed}")),
    ], proposed


def proposals_checks(gh, environ, fix, repo, run_id, prefix):
    """Download fix-proposals.json by artefact id (run and SHA-256 checked) and check its content."""
    with tempfile.TemporaryDirectory() as work:
        try:
            data = fix.verified_artefact(gh, repo, environ["EIP_PROPOSALS_ARTIFACT_ID"], f"{prefix}-fix-proposals", run_id,
                                         environ["EIP_PROPOSALS_SHA256"], fix.PROPOSALS_NAME, fix.PROPOSALS_CAP, work)
            doc = json.loads(data.decode("utf-8"))
        except RuntimeError as err:
            return [("fix-proposals.json is this run's file", False, f"the download failed: {str(err)[:200]}")]
        except (fix.Rejected, ValueError, UnicodeDecodeError):
            doc = None
    if not isinstance(doc, dict):
        return [("fix-proposals.json is this run's file", False,
                 "the artefact's id, run or SHA-256 checksum did not match, or it is not JSON")]
    results = [("fix-proposals.json is this run's file", True,
                "downloaded by artefact id; its run and SHA-256 checksum match what the propose job recorded")]
    return results + assess_proposals(doc, fix.finding_reason_text, fix.RUN_REASONS)


def run_verify(gh, environ, fix=None):
    """All assertions as (name, passed, explanation) tuples, in order."""
    fix = fix or _load("eip_fix_command", "eip-fix-command.py")
    repo = _need(environ, "EIP_REPOSITORY", REPO.pattern)
    pr = _need(environ, "EIP_PR_NUMBER", NUMBER.pattern)
    head_sha = _need(environ, "EIP_HEAD_SHA", SHA1.pattern)
    run_id = _need(environ, "EIP_RUN_ID", NUMBER.pattern)
    prefix = _need(environ, "EIP_ARTIFACT_PREFIX", r"[A-Za-z0-9._-]{1,64}")
    results, proposed = job_checks(environ, fix)
    if proposed:
        results += proposals_checks(gh, environ, fix, repo, run_id, prefix)
    results += assess_suggestions(_pages(gh, f"repos/{repo}/pulls/{pr}/comments"), head_sha)
    replied = has_reply(_pages(gh, f"repos/{repo}/issues/{pr}/comments"), head_sha, fix.RUN_MARKER_PATTERN)
    results.append(("EIP replied on the pull request", replied,
                    "the reply that lists what was suggested and what was not" + ("" if replied else " is missing")))
    return results


# ---------------------------------------------------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------------------------------------------------

def write_outputs(path, outputs):
    with open(path, "a", encoding="utf-8") as handle:
        for key, value in outputs.items():
            if "\n" in value or "\r" in value:
                raise ConfigError(f"output {key} holds a line break")
            handle.write(f"{key}={value}\n")


def mode_push(environ, repo, make_gh):
    default_branch = _need(environ, "EIP_DEFAULT_BRANCH", BRANCH.pattern)
    server = _need(environ, "EIP_SERVER_URL", SERVER.pattern)
    return push_fixture(make_gh(environ.get("GH_TOKEN", "")), repo, default_branch, server)


def mode_open(environ, repo, make_gh):
    default_branch = _need(environ, "EIP_DEFAULT_BRANCH", BRANCH.pattern)
    server = _need(environ, "EIP_SERVER_URL", SERVER.pattern)
    head_sha = _need(environ, "EIP_HEAD_SHA", SHA1.pattern)
    run_url = _need(environ, "EIP_RUN_URL", r"https://[A-Za-z0-9.-]+/[A-Za-z0-9_./-]+/actions/runs/[0-9]+")
    return open_fixture_pull(make_gh(environ.get("GH_TOKEN", "")), repo, default_branch, head_sha, run_url, server)


def mode_wait(environ, repo, make_gh):
    head_sha = _need(environ, "EIP_HEAD_SHA", SHA1.pattern)
    server = _need(environ, "EIP_SERVER_URL", SERVER.pattern)
    minutes = int(_need(environ, "EIP_WAIT_MINUTES", r"[1-9][0-9]?"))
    return wait_for_review(make_gh(environ.get("GH_TOKEN", "")), repo, head_sha, minutes * 60, server)


def mode_verify(environ, repo, make_gh):
    pr = _need(environ, "EIP_PR_NUMBER", NUMBER.pattern)
    server = _need(environ, "EIP_SERVER_URL", SERVER.pattern)
    results = run_verify(make_gh(environ.get("GH_TOKEN", "")), environ)
    table = summary_table(results, f"{server}/{repo}/pull/{pr}")
    print(table)
    if environ.get("GITHUB_STEP_SUMMARY"):
        with open(environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as handle:
            handle.write(table)
    failed = [name for name, passed, _ in results if not passed]
    if failed:
        raise ConfigError(f"{len(failed)} check(s) failed: {'; '.join(failed)}")
    return {}


def mode_cleanup(environ, repo, make_gh):
    closed, deleted = cleanup(make_gh(environ.get("GH_TOKEN", "")), repo)
    print(f"EIP fix self-test: closed fixture pull request(s) {', '.join(f'#{n}' for n in closed) or 'none'}; "
          f"fixture branch {'deleted' if deleted else 'was already gone'}.")
    return {}


MODES = {"push": mode_push, "open": mode_open, "wait": mode_wait, "verify": mode_verify, "cleanup": mode_cleanup}


def main(argv=None, environ=None, make_gh=Gh):
    argv = sys.argv[1:] if argv is None else argv
    environ = os.environ if environ is None else environ
    mode = MODES.get(argv[0] if argv else "")
    try:
        if mode is None:
            raise ConfigError("the mode must be push, open, wait, verify or cleanup")
        outputs = mode(environ, _need(environ, "EIP_REPOSITORY", REPO.pattern), make_gh)
        if outputs and environ.get("GITHUB_OUTPUT"):
            write_outputs(environ["GITHUB_OUTPUT"], outputs)
        return 0
    except ConfigError as err:
        print(f"::error title=EIP fix self-test::{err}")
        return 1
    except RuntimeError as err:
        print(f"::error title=EIP fix self-test::{str(err)[:300]}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
