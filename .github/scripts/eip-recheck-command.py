#!/usr/bin/env python3
"""Run the EIP review of a pull request again when a person comments `/eip recheck`.

Runs in the reusable workflow eip-recheck-command.yml, which an `issue_comment` caller starts (docs/eip-commands.md). The
command asks GitHub to run the review workflow run of the pull request's current head commit again ("Re-run all jobs"), so a
person who edited the description or a linked issue does not need to push a commit. A rerun starts a new attempt of the same run;
the review workflow reads the pull request's current title and description on a rerun (eip-current-pr-text.py). The workflow
never checks out or runs the pull request.

Modes (the first argument):

  check   Parse the comment, refuse bots, check the commenter's permission through the REST collaborators endpoint (write,
          maintain or admin), and find the one run to rerun: the newest run of the caller's review workflow (EIP_REVIEW_WORKFLOW)
          for this pull request's current head commit, as `is_review_run` of eip-baseline-command.py matches it, whatever its
          status. Writes `outcome` (ignored, rejected or accepted) and the validated values to GITHUB_OUTPUT. Needs only read
          access (actions: read, pull-requests: read).
  rerun   Read the pull request and the run again from the API, check that the head commit and the run are still the ones
          `check` found, and ask GitHub to run that run again (`POST /repos/<repo>/actions/runs/<run-id>/rerun`), then reply on
          the pull request. The only mode that needs actions: write (and pull-requests: write for the reply).
  reply   Reply on the pull request that the command was not accepted, with a fixed message for the reason code. Needs
          pull-requests: write only.

What is never taken from the comment: the run id, the workflow, the commit and the pull request. The comment supplies the word
`recheck` and nothing else; a comment with any other text after it is refused. The pull request comes from the event, the head
commit and the run from the REST API, and the `rerun` mode reads them again before it acts, so a run on another commit, another
workflow or another pull request is never started, and neither is a run of a fork pull request.

Standard library only; REST calls go through `gh`. Exit codes: 0 done, ignored or rejected; 1 a wiring fault or an API failure.
"""
import datetime
import importlib.util
import os
import re
import sys
import urllib.parse
from pathlib import Path

_HERE = Path(__file__).resolve().parent
_SPEC = importlib.util.spec_from_file_location("eip_baseline_command_for_recheck", _HERE / "eip-baseline-command.py")
bc = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(bc)

COMMAND = re.compile(r"/eip[ \t]+recheck(?:[ \t]+(\S.*))?")
COMMENT_MAX = 1000
# GitHub refuses to run a workflow run again once it is older than 30 days.
MAX_RUN_AGE = datetime.timedelta(days=30)
DEFAULT_SERVER_URL = "https://github.com"
SERVER_URL = re.compile(r"https://[A-Za-z0-9.-]{1,100}(?::[0-9]{1,5})?")
RUN_ID = r"[1-9][0-9]{0,18}"
COMMANDS_DOC_URL = bc.DOC_BASE + "docs/eip-commands.md#run-the-review-again-with-eip-recheck"
REPLY_FOOTER = f"See [EIP commands]({COMMANDS_DOC_URL})."

REJECTIONS = {
    "extra-text": "`/eip recheck` takes no text after it",
    "not-open": "the pull request is not open",
    "fork-pr": ("the pull request comes from a fork. EIP does not start a review again on a fork pull request: the fork controls "
                "the files of its own runs, and its runs have a read-only token. Push a new commit to the fork's branch, or ask a "
                "maintainer of this repository to choose \"Re-run all jobs\" on the review run in the Actions tab"),
    "no-review-run": ("no run of the EIP review workflow (the `review-workflow` input of the recheck workflow) exists for the pull "
                      "request's current head commit, so there is nothing to run again. The review may not have started yet, or its "
                      "caller may not run for this pull request. Wait for it, or push a commit"),
    "in-progress": ("the review of the pull request's current head commit is still running, so EIP does not start it again. "
                    "Comment `/eip recheck` again when the run has finished"),
    "too-old": ("the review run of the pull request's current head commit is more than 30 days old, and GitHub does not run a "
                "workflow run that old again. Push a commit to start a new review"),
    "changed": ("the pull request or its review runs changed while the command was being checked, so EIP did not start anything. "
                "Comment `/eip recheck` again"),
    "rerun-failed": ("GitHub refused to start the review again (for example because the run is older than 30 days, it already "
                     "has 50 reruns, which is GitHub's cap, or it has just started another attempt). Push a commit, or choose \"Re-run all jobs\" on the review run in the Actions tab"),
}


class ConfigError(Exception):
    """A trusted value (event field or workflow input) is missing or malformed: a wiring fault, so the run fails."""


class Rejected(Exception):
    """A command from an allowed person that cannot be carried out; `code` is a key of REJECTIONS."""

    def __init__(self, code):
        super().__init__(code)
        self.code = code


# ---------------------------------------------------------------------------------------------------------------------
# The comment
# ---------------------------------------------------------------------------------------------------------------------

def parse_command(body):
    """Return the text after `recheck` ("" when there is none) for a `/eip recheck` comment, or None for any other comment.

    The whole comment, without surrounding white space, must be one line of at most COMMENT_MAX characters that starts with
    `/eip recheck`. The text after it is never used; it only makes the command refused with a reply that says so.
    """
    if not isinstance(body, str) or len(body) > COMMENT_MAX:
        return None
    text = body.strip()
    if "\n" in text or "\r" in text:
        return None
    match = COMMAND.fullmatch(text)
    return None if match is None else (match.group(1) or "")


# ---------------------------------------------------------------------------------------------------------------------
# The pull request and its review run, read from the API
# ---------------------------------------------------------------------------------------------------------------------

def read_pull_request(gh, repo, pr):
    """The (head SHA, base branch name) of the open pull request `pr` of `repo`, from a branch of `repo`.

    Raises Rejected("not-open") for a pull request that is not open or has no usable head commit, and Rejected("fork-pr")
    when its head repository is not `repo`.
    """
    pull = gh.api(f"repos/{repo}/pulls/{pr}") or {}
    head = pull.get("head") if isinstance(pull.get("head"), dict) else {}
    head_sha = head.get("sha")
    if pull.get("state") != "open" or not (isinstance(head_sha, str) and re.fullmatch(r"[0-9a-f]{40}", head_sha)):
        raise Rejected("not-open")
    head_repo = head.get("repo")
    head_name = head_repo.get("full_name") if isinstance(head_repo, dict) else None
    if not (isinstance(head_name, str) and head_name.lower() == repo.lower()):
        raise Rejected("fork-pr")
    base = pull.get("base") if isinstance(pull.get("base"), dict) else {}
    base_ref = base.get("ref")
    if not (isinstance(base_ref, str) and re.fullmatch(r"[A-Za-z0-9._/-]{1,200}", base_ref)):
        raise Rejected("not-open")
    return head_sha, base_ref


def is_review_run_any_status(run, repo, head_sha, review_workflow, pr_number, base_ref):
    """True when `run` is a run of the review workflow `review_workflow` for pull request `pr_number` on `head_sha`, in any status.

    The matching is `is_review_run` of eip-baseline-command.py (the right workflow file by exact path, a `pull_request` event,
    the head commit, a head repository that is `repo`, and the pull request listed in the run's `pull_requests` with `base_ref` as
    its base branch). That function accepts only completed runs, so a copy of the run with the status `completed` is passed;
    the real status is judged by the caller.
    """
    if not isinstance(run, dict):
        return False
    return bc.is_review_run({**run, "status": "completed"}, repo, head_sha, review_workflow, pr_number, base_ref) is not None


def find_newest_review_run(gh, repo, head_sha, review_workflow, pr_number, base_ref):
    """The newest run (highest run id) of the review workflow for the pull request on `head_sha`, in any status.

    Runs are listed by head commit (`actions/runs?head_sha=`) and only the runs that `is_review_run_any_status` accepts are
    considered, so a run of another workflow, commit, pull request, event or head repository is never returned. Raises
    Rejected("no-review-run") when none matches.
    """
    matching = []
    for page in range(1, bc.RUNS_MAX_PAGES + 1):
        listing = gh.api(f"repos/{repo}/actions/runs?head_sha={head_sha}&event=pull_request"
                         f"&per_page={bc.RUNS_PAGE_SIZE}&page={page}") or {}
        runs = listing.get("workflow_runs", []) if isinstance(listing, dict) else []
        runs = runs if isinstance(runs, list) else []
        matching += [run for run in runs if is_review_run_any_status(run, repo, head_sha, review_workflow, pr_number, base_ref)]
        if len(runs) < bc.RUNS_PAGE_SIZE:
            break
    if not matching:
        raise Rejected("no-review-run")
    return max(matching, key=lambda run: run["id"])


def parse_time(value):
    """A timezone-aware datetime from a GitHub timestamp such as 2030-01-01T00:00:00Z, or None."""
    if not isinstance(value, str):
        return None
    try:
        parsed = datetime.datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return None
    return parsed if parsed.tzinfo else None


def ensure_rerunnable(run, now=None):
    """Raise Rejected("in-progress") unless `run` is finished, and Rejected("too-old") when it is over 30 days old."""
    if run.get("status") != "completed":
        raise Rejected("in-progress")
    created = parse_time(run.get("created_at"))
    now = now or datetime.datetime.now(datetime.timezone.utc)
    if created is not None and now - created > MAX_RUN_AGE:
        raise Rejected("too-old")


# ---------------------------------------------------------------------------------------------------------------------
# Environment values
# ---------------------------------------------------------------------------------------------------------------------

_REPO = r"[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}"


def _need(environ, name, pattern):
    value = environ.get(name, "")
    if not re.fullmatch(pattern, value):
        raise ConfigError(f"{name} is missing or malformed")
    return value


def _review_workflow(environ):
    review_workflow = environ.get("EIP_REVIEW_WORKFLOW", "") or bc.DEFAULT_REVIEW_WORKFLOW
    if not bc.REVIEW_WORKFLOW.fullmatch(review_workflow) or ".." in review_workflow:
        raise ConfigError("EIP_REVIEW_WORKFLOW must be a workflow path such as .github/workflows/eip-review.yml")
    return review_workflow


def _server_url(environ):
    value = environ.get("EIP_SERVER_URL", "") or DEFAULT_SERVER_URL
    if not SERVER_URL.fullmatch(value):
        raise ConfigError("EIP_SERVER_URL must be an https address such as https://github.com")
    return value


def write_outputs(path, outputs):
    """Append key=value lines to GITHUB_OUTPUT. Every value is one line from a restricted set, so no output can be injected."""
    with open(path, "a", encoding="utf-8") as handle:
        for key, value in outputs.items():
            value = str(value)
            if "\n" in value or "\r" in value:
                raise ConfigError(f"output {key} has a line break")
            handle.write(f"{key}={value}\n")


# ---------------------------------------------------------------------------------------------------------------------
# Modes
# ---------------------------------------------------------------------------------------------------------------------

def run_check(gh, environ, now=None):
    """Return the outputs of `check`: a dict with `outcome` and, for accepted or rejected, the values the next job needs."""
    repo = _need(environ, "EIP_REPOSITORY", _REPO)
    pr = _need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}")
    review_workflow = _review_workflow(environ)
    login = environ.get("EIP_COMMENTER", "")
    extra = parse_command(environ.get("EIP_COMMENT_BODY", ""))
    if extra is None:
        print("EIP recheck command: the comment is not a recheck command; nothing to do.")
        return {"outcome": "ignored"}
    if bc.is_bot(login, environ.get("EIP_COMMENTER_TYPE", "")) or not bc.LOGIN.fullmatch(login):
        print("EIP recheck command: the comment is from a bot or an unusable login; ignored.")
        return {"outcome": "ignored"}
    try:
        answer = gh.api(f"repos/{repo}/collaborators/{login}/permission")
    except RuntimeError:
        answer = None
    if not bc.permission_allows(answer):
        print("::notice title=EIP recheck command ignored::The commenter does not have write, maintain or admin permission.")
        return {"outcome": "ignored"}
    base = {"pr": pr, "login": login}
    try:
        if extra:
            raise Rejected("extra-text")
        head_sha, base_ref = read_pull_request(gh, repo, pr)
        run = find_newest_review_run(gh, repo, head_sha, review_workflow, int(pr), base_ref)
        ensure_rerunnable(run, now)
    except Rejected as rejected:
        print(f"::notice title=EIP recheck command rejected::{REJECTIONS[rejected.code]}")
        return {"outcome": "rejected", "code": rejected.code, **base}
    print(f"EIP recheck command: {login} asked for run {run['id']} of pull request {pr} to run again.")
    return {"outcome": "accepted", **base, "head-sha": head_sha, "run-id": run["id"]}


def one_line(text, limit=300):
    """`text` on one line and cut to `limit` characters, so an API error cannot start another workflow command."""
    return re.sub(r"[\r\n]+", " ", str(text))[:limit]


def short_sha(sha):
    return sha[:12]


def render_started(values):
    run_url = f"{values['server_url']}/{values['repo']}/actions/runs/{values['run_id']}"
    return (f"EIP is running the review again for commit `{short_sha(values['head_sha'])}`, as `{values['login']}` asked. "
            "When the review uses the reusable workflow `eip-pr-review.yml`, it reads the pull request's current title and description, so an edit made since the last review counts. "
            "The report and this pull request's EIP comment update when the run finishes: "
            f"[the review run]({run_url}). {REPLY_FOOTER}")


def run_rerun(gh, environ, now=None):
    """Start the rerun, after reading the pull request and the run again, and reply. Raises Rejected for a refusal."""
    values = {
        "repo": _need(environ, "EIP_REPOSITORY", _REPO),
        "pr": _need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}"),
        "head_sha": _need(environ, "EIP_HEAD_SHA", r"[0-9a-f]{40}"),
        "run_id": _need(environ, "EIP_RUN_ID", RUN_ID),
        "login": _need(environ, "EIP_COMMENTER", bc.LOGIN.pattern),
        "review_workflow": _review_workflow(environ),
        "server_url": _server_url(environ),
    }
    repo, pr = values["repo"], values["pr"]
    # The head commit and the run are read again: the pull request can have moved on, or a newer run started, since `check`.
    head_sha, base_ref = read_pull_request(gh, repo, pr)
    if head_sha != values["head_sha"]:
        raise Rejected("changed")
    run = find_newest_review_run(gh, repo, head_sha, values["review_workflow"], int(pr), base_ref)
    if str(run["id"]) != values["run_id"]:
        raise Rejected("changed")
    ensure_rerunnable(run, now)
    try:
        gh.api(f"repos/{repo}/actions/runs/{run['id']}/rerun", method="POST")
    except RuntimeError as err:
        print(f"::error title=EIP recheck command::{one_line(err)}")
        raise Rejected("rerun-failed")
    body = render_started(values)
    gh.api(f"repos/{repo}/issues/{pr}/comments", method="POST", payload={"body": body})
    return body


def render_rejection(code):
    return f"EIP did not run the review again: {REJECTIONS[code]}. {REPLY_FOOTER}"


def run_reply(gh, environ, code=None):
    repo = _need(environ, "EIP_REPOSITORY", _REPO)
    pr = _need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}")
    code = code or environ.get("EIP_CODE", "")
    if code not in REJECTIONS:
        raise ConfigError("EIP_CODE is not a known rejection")
    body = render_rejection(code)
    gh.api(f"repos/{repo}/issues/{pr}/comments", method="POST", payload={"body": body})
    return body


def main(argv=None, environ=None, gh=None):
    argv = sys.argv[1:] if argv is None else argv
    environ = os.environ if environ is None else environ
    gh = gh or bc.Gh()
    mode = argv[0] if argv else ""
    try:
        if mode == "check":
            outputs = run_check(gh, environ)
            if environ.get("GITHUB_OUTPUT"):
                write_outputs(environ["GITHUB_OUTPUT"], outputs)
            return 0
        if mode == "rerun":
            try:
                run_rerun(gh, environ)
            except Rejected as rejected:
                print(f"::notice title=EIP recheck command::{REJECTIONS[rejected.code]}")
                run_reply(gh, environ, rejected.code)
                return 1 if rejected.code == "rerun-failed" else 0
            return 0
        if mode == "reply":
            run_reply(gh, environ)
            return 0
        raise ConfigError("the mode must be check, rerun or reply")
    except ConfigError as err:
        print(f"::error title=EIP recheck command::{err}")
        return 1
    except RuntimeError as err:
        print(f"::error title=EIP recheck command::{one_line(err)}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
