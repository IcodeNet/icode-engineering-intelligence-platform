#!/usr/bin/env python3
"""Acts on a tick in the controls issue of the EIP dashboard for eip-dashboard-controls.yml (step 4, part 3, of
docs/design/eip-dashboard-issue.md).

  check  reads the `issues` event that started the run and decides whether the edit is EIP's to read: it ignores an edit
         whose event has no `changes.body` (a title-only edit), an issue that is not the controls issue (opened by the
         github-actions app, with the controls marker on its first line) and a sender that is not a person (a bot or an
         app); it refuses a person when the permission GitHub reports for that person (the REST endpoint
         https://docs.github.com/en/rest/collaborators/collaborators#get-repository-permissions-for-a-user) is not
         write or admin (the maintain role reports write)
  ticks  runs the tamper check and the tick transitions of eip_dashboard_controls.newly_ticked on the body before and
         after the edit, against the facts that `eip-dashboard-controls-issue.py collect` rebuilt from the default branch.
         collect runs here without the records document of the dashboard rebuild, so the facts have no pinned or latest
         EIP release; the list is the same, because the `upgrade` box needs the App token (appToken), which no part
         before part 4 sets. Part 4 must pass the release data when it sets appToken, or every list with `upgrade`
         would be refused as not matching.
  act    starts the workflow of each newly ticked box that starts a workflow, and replies on the issue in plain words,
         with a link to the run it started; on a refusal it replies why and does nothing else

Only two boxes act here: `rerun-health` (Rebuild the dashboard now) starts the dashboard issue caller, and
`refresh-baseline` (Refresh the baseline) starts the review caller on the default branch, whose `publish-baseline` job
runs on a `workflow_dispatch` event on the default branch. A setting box (a one-change policy pull request) is part 4:
ticking one gets a reply that it does not act yet. This script never edits the issue body, so no tick is reset: it only
adds comments. Nothing from the issue is run or passed on as a value; only control ids of the fixed list leave a step.

Every value comes from the environment:
  EIP_REPO             <owner>/<repo> the issue lives in
  DEFAULT_BRANCH       default branch of EIP_REPO, where the workflows are started
  SERVER_URL           https://github.com (or the GitHub host of the run)
  DASHBOARD_WORKFLOW   path of the dashboard issue caller (default .github/workflows/eip-dashboard-issue.yml)
  REVIEW_WORKFLOW      path of the review caller (default .github/workflows/eip-review.yml)
  OUTCOME, CODE, CONTROLS, SETTING   for act: the outputs of check and ticks, each checked again against a fixed form;
                       OUTCOME go means the check passed but reading the facts or the ticks failed
  RUN_ID               id of this run, for links to its log (digits only)
  EIP_REPOSITORY, EIP_REF   the EIP checkout, for links to EIP's docs in a reply
  GITHUB_EVENT_PATH, GITHUB_TOKEN, GITHUB_API_URL, GITHUB_OUTPUT, GITHUB_STEP_SUMMARY

Lines are split on "\\n" only after CRLF becomes LF; str.splitlines is never used.
"""
import argparse
import importlib.util
import json
import os
import re
import sys
import urllib.error
import urllib.parse
from pathlib import Path

HERE = Path(__file__).resolve().parent


def _load(name, file_name):
    spec = importlib.util.spec_from_file_location(name, HERE / file_name)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


ctl = _load("eip_dashboard_controls", "eip_dashboard_controls.py")
status = _load("eip_dashboard_issue", "eip-dashboard-issue.py")

ACTING = ("rerun-health", "refresh-baseline")  # the boxes this part acts on; `upgrade` is part 4
DEFAULT_DASHBOARD_WORKFLOW = ".github/workflows/eip-dashboard-issue.yml"
LOGIN = re.compile(r"[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})", re.ASCII)
OUTCOMES = ("ignore", "refuse", "go", "act")
REPLY_MARKER = "<!-- eip-dashboard-controls-reply v1 -->"
WORKFLOW_WORDS = {"rerun-health": "the dashboard issue workflow", "refresh-baseline": "the review workflow"}
# What a GitHub answer to a workflow start means, in plain words (HTTP status codes of the REST API).
HTTP_WORDS = {403: "the run's token may not start workflows: the controls caller must grant `actions: write`",
              404: "the workflow file was not found on the default branch",
              422: "the workflow cannot be started by hand: its `on:` does not list `workflow_dispatch`, or its "
                   "`workflow_dispatch` has a required input"}
RUN_ID = re.compile(r"[0-9]{1,20}", re.ASCII)
SHA = re.compile(r"[0-9a-f]{40}", re.ASCII)


# ---------------------------------------------------------------- the event

def read_event(path):
    try:
        with open(path or "", encoding="utf-8") as handle:
            event = json.load(handle)
    except (OSError, ValueError):
        return {}
    return event if isinstance(event, dict) else {}


def body_change(event):
    """(before, after) bodies of an edit whose event carries `changes.body`; None for any other event, such as a
    title-only edit."""
    changes = event.get("changes")
    body = changes.get("body") if isinstance(changes, dict) else None
    issue = event.get("issue")
    if event.get("action") != "edited" or not isinstance(body, dict) or not isinstance(body.get("from"), str) \
            or not isinstance(issue, dict):
        return None
    after = issue.get("body")
    return body["from"], after if isinstance(after, str) else ""


def sender_login(event):
    sender = event.get("sender")
    login = sender.get("login") if isinstance(sender, dict) else None
    return login if isinstance(login, str) and LOGIN.fullmatch(login) else None


def issue_number(event):
    issue = event.get("issue")
    number = issue.get("number") if isinstance(issue, dict) else None
    return number if isinstance(number, int) and not isinstance(number, bool) and 1 <= number <= 10 ** 9 else None


def raw_ticked(event):
    """Whether a box went from unticked to ticked in the edit, read from the two bodies alone, without facts and without
    the tamper check: True or False, or None when either body has no readable controls list. Used only to decide
    whether to reply when the facts could not be read; it never starts anything."""
    change = body_change(event)
    if change is None:
        return False
    if ctl.parse_block(change[0])[0] is None or ctl.parse_block(change[1])[0] is None:
        return None
    old, new = ctl.ticks(change[0]), ctl.ticks(change[1])
    return any(ticked and not old.get(cid, False) for cid, ticked in new.items())


def check(event, permission_of):
    """(outcome, code): ignore an edit that is not EIP's to read, refuse a person without write or admin permission,
    and go on otherwise. permission_of(login) returns the `permission` of the collaborators endpoint, or None."""
    if body_change(event) is None:
        return "ignore", "no-body-change"
    if not ctl.is_controls_issue(event.get("issue")) or issue_number(event) is None:
        return "ignore", "not-the-controls-issue"
    sender = event.get("sender")
    login = sender_login(event)
    if not isinstance(sender, dict) or sender.get("type") != "User" or login is None or login.endswith("[bot]"):
        return "ignore", "sender-not-a-person"  # never answered, so a bot or an app cannot start a loop of replies
    if not ctl.sender_allowed(sender, permission_of(login)):
        return "refuse", "sender-not-allowed"
    return "go", ""


def ticks(event, facts):
    """(outcome, code, workflow control ids, setting id): refuse on the reason code of the tamper check, act when a box
    went from unticked to ticked, and ignore an edit that ticks nothing (for example an untick)."""
    change = body_change(event)
    if change is None:
        return "ignore", "no-body-change", [], ""
    workflow, setting, code = ctl.newly_ticked(change[0], change[1], ctl.clean_facts(facts))
    if code:
        return "refuse", code, [], ""
    if not workflow and not setting:
        return "ignore", "nothing-ticked", [], ""
    return "act", "", workflow, setting or ""


# ---------------------------------------------------------------- starting a workflow

def run_link(server, repo, run_id):
    if isinstance(run_id, int) and not isinstance(run_id, bool) and run_id > 0:
        return "%s/%s/actions/runs/%d" % (server, repo, run_id)
    return None


def start(gh, repo, server, workflow_path, branch):
    """("queued", link) when a hand-started run of the workflow is already waiting on the branch, so the tick is linked
    rather than repeated; ("started", link or None) after a start; ("failed", HTTP status) otherwise. The start asks
    GitHub for the new run's id (`return_run_details`); a host that does not answer with it still starts the run, and
    the reply then links the workflow's runs page."""
    try:
        return _start(gh, repo, server, workflow_path, branch)
    except (urllib.error.URLError, OSError):  # no answer at all: DNS, connection or timeout
        return "failed", "network"


def _start(gh, repo, server, workflow_path, branch):
    name = workflow_path.rsplit("/", 1)[-1]
    base = "/repos/%s/actions/workflows/%s" % (repo, urllib.parse.quote(name, safe=""))
    code, data = gh.request("GET", "%s/runs?event=workflow_dispatch&status=queued&branch=%s&per_page=1"
                            % (base, urllib.parse.quote(branch, safe="")))
    runs = data.get("workflow_runs") if code == 200 and isinstance(data, dict) else None
    if isinstance(runs, list) and runs and isinstance(runs[0], dict):
        link = run_link(server, repo, runs[0].get("id"))
        if link:
            return "queued", link
    code, data = gh.request("POST", base + "/dispatches", {"ref": branch, "return_run_details": True})
    if code == 422:  # a host that does not know return_run_details; a workflow without workflow_dispatch fails again
        code, data = gh.request("POST", base + "/dispatches", {"ref": branch})
    if code in (200, 204):
        run_id = data.get("workflow_run_id") if isinstance(data, dict) else None
        return "started", run_link(server, repo, run_id)
    return "failed", code


def runs_page(server, repo, workflow_path):
    return "%s/%s/actions/workflows/%s" % (server, repo, urllib.parse.quote(workflow_path.rsplit("/", 1)[-1], safe=""))


def this_run(env):
    """A link to this run of the controls workflow, or None when RUN_ID is not digits only."""
    run_id = env.get("RUN_ID", "")
    if not RUN_ID.fullmatch(run_id):
        return None
    return "%s/%s/actions/runs/%s" % (env.get("SERVER_URL") or "https://github.com", env["EIP_REPO"], run_id)


def see_run(env):
    link = this_run(env)
    return "See [the controls workflow run](%s) for details." % link if link else \
        "See the run of the controls workflow on the Actions tab for details."


def eip_doc(env, path):
    """An absolute link to a page of EIP's docs at the pinned commit (a relative link does not resolve in an issue)."""
    repo, ref = env.get("EIP_REPOSITORY", ""), env.get("EIP_REF", "")
    if not (ctl.REPO.fullmatch(repo) and SHA.fullmatch(ref)):
        repo, ref = "IcodeNet/icode-engineering-intelligence-platform", "master"
    return "%s/%s/blob/%s/%s" % (env.get("SERVER_URL") or "https://github.com", repo, ref, path)


def mismatch_help(env, dashboard_workflow):
    """The way out of a block mismatch: a rebuild by hand, the pin to check, and what to do with the tick."""
    return ("To redraw the list now, start [the dashboard issue workflow](%s) by hand (**Run workflow**). Untick the box, "
            "then tick it again once the list is redrawn. If this keeps happening, check that your controls caller pins "
            "the same EIP release as your dashboard issue caller ([set up](%s))."
            % (runs_page(env.get("SERVER_URL") or "https://github.com", env["EIP_REPO"], dashboard_workflow),
               eip_doc(env, "docs/dashboard-controls.md#set-up")))


def started_line(cid, outcome, detail, server, repo, workflow_path, branch, env=None):
    what = "%s (`%s`)" % (WORKFLOW_WORDS[cid], workflow_path)
    if outcome == "queued":
        return ("A run of %s was already waiting to start on `%s`, so EIP linked [that run](%s) instead of starting "
                "another." % (what, branch, detail))
    if outcome == "started" and detail:
        return "EIP started [this run](%s) of %s on `%s`." % (detail, what, branch)
    if outcome == "started":
        runs = runs_page(server, repo, workflow_path)
        return "EIP started %s on `%s`; the run appears on [the workflow's runs page](%s)." % (what, branch, runs)
    if detail == "network":
        return ("For %s, EIP could not reach GitHub (a network error), so the run may not have started; check "
                "[the workflow's runs page](%s)." % (what, runs_page(server, repo, workflow_path)))
    if detail in HTTP_WORDS:
        return "EIP could not start %s: GitHub answered with HTTP status %s, which means %s." % (
            what, detail, HTTP_WORDS[detail])
    return "EIP could not start %s: GitHub answered with HTTP status %s. %s" % (
        what, detail, see_run(env or {"EIP_REPO": repo}))


def setting_line(setting):
    key = ctl.CONFIG_KEYS[setting.split("=")[0]]
    return ("The setting box `%s` (it would change `%s` in the policy file) does not act yet, so EIP did nothing for "
            "it. Setting boxes will open a one-change pull request in a later release; until then, change the policy "
            "file by pull request." % (setting, key))


def act(gh, env, event, outcome, code, controls, setting):
    """The reply for one edit, after starting the workflow of each newly ticked box that starts a workflow."""
    login = sender_login(event) or "someone"
    paths = {"rerun-health": env.get("DASHBOARD_WORKFLOW") or DEFAULT_DASHBOARD_WORKFLOW,
             "refresh-baseline": env.get("REVIEW_WORKFLOW") or status.DEFAULT_REVIEW_WORKFLOW}
    if outcome == "refuse":
        reply = "%s\n`%s` edited the controls. %s" % (REPLY_MARKER, login, ctl.refusal_reply(code))
        if code.startswith("block-mismatch-"):
            reply += "\n\n" + mismatch_help(env, paths["rerun-health"])
        return reply
    if outcome == "go":  # the check passed, but the facts or the ticks could not be read
        raw = raw_ticked(event)
        if raw is False:
            return None  # the list was read and no box went from unticked to ticked, such as an untick: no reply
        retry = ("Untick the box, then tick it again to retry." if raw
                 else "If you ticked a box, untick it and tick it again to retry.")
        return ("%s\n`%s` edited the controls. EIP could not read the current settings, so nothing started. %s %s"
                % (REPLY_MARKER, login, see_run(env), retry))
    repo, server, branch = env["EIP_REPO"], env.get("SERVER_URL") or "https://github.com", env["DEFAULT_BRANCH"]
    lines = [REPLY_MARKER]
    for cid in controls:
        result, detail = start(gh, repo, server, paths[cid], branch)
        lines.append("`%s` ticked **%s** (the box `%s`). %s" % (
            login, ctl.ACTION_TITLES[cid], cid, started_line(cid, result, detail, server, repo, paths[cid], branch, env)))
    if setting:
        lines.append("`%s` ticked a setting. %s" % (login, setting_line(setting)))
    lines.append("EIP never edits the controls list, so your tick stays until the next rebuild redraws the list.")
    return REPLY_MARKER + "\n" + "\n\n".join(lines[1:])


# ---------------------------------------------------------------- command line

def checked_values(env):
    """OUTCOME, CODE, CONTROLS and SETTING of the earlier steps, each checked against its fixed form; anything else
    stops the run, so no value of another form reaches a reply or an API path."""
    outcome, code = env.get("OUTCOME", ""), env.get("CODE", "")
    controls = [c for c in env.get("CONTROLS", "").split(" ") if c]
    setting = env.get("SETTING", "")
    if outcome not in ("refuse", "act", "go"):
        raise SystemExit("::error::OUTCOME must be refuse, act or go")
    if outcome == "go" and (code or controls or setting):
        raise SystemExit("::error::OUTCOME go carries no values")
    if outcome == "refuse" and code not in ctl.REFUSAL_WORDS:
        raise SystemExit("::error::CODE is not a known refusal")
    if any(c not in ACTING for c in controls) or len(set(controls)) != len(controls):
        raise SystemExit("::error::CONTROLS holds a control this workflow does not act on")
    if setting and not (ctl.CONTROL_ID.fullmatch(setting) and setting.split("=")[0] in ctl.CONFIG_KEYS and "=" in setting):
        raise SystemExit("::error::SETTING is not a setting box")
    if outcome == "act" and not controls and not setting:
        raise SystemExit("::error::nothing to act on")
    return outcome, code, controls, setting


def check_paths(env):
    for name, default in (("DASHBOARD_WORKFLOW", DEFAULT_DASHBOARD_WORKFLOW),
                          ("REVIEW_WORKFLOW", status.DEFAULT_REVIEW_WORKFLOW)):
        value = env.get(name) or default
        if not status.REVIEW_WORKFLOW.fullmatch(value) or ".." in value:
            raise SystemExit("::error::%s must be a workflow path such as %s" % (name, default))
    if not re.fullmatch(status.BRANCH_PATTERN, env.get("DEFAULT_BRANCH", "")):
        raise SystemExit("::error::DEFAULT_BRANCH is missing or malformed")


def main(argv=None, env=None, gh=None):
    env = dict(os.environ if env is None else env)
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("check")
    t = sub.add_parser("ticks")
    t.add_argument("--facts", required=True, help="the facts that eip-dashboard-controls-issue.py collect wrote")
    sub.add_parser("act")
    args = parser.parse_args(argv)
    if not status.REPO_PATTERN.match(env.get("EIP_REPO", "")):
        raise SystemExit("::error::EIP_REPO must look like owner/name")
    event = read_event(env.get("GITHUB_EVENT_PATH"))
    outputs, summary = env.get("GITHUB_OUTPUT"), env.get("GITHUB_STEP_SUMMARY")
    gh = gh or status.GitHub(env.get("GITHUB_TOKEN", ""), env.get("GITHUB_API_URL") or "https://api.github.com", "")
    if args.command == "check":
        def permission_of(login):
            code, data = gh.request("GET", "/repos/%s/collaborators/%s/permission" % (env["EIP_REPO"], login))
            return data.get("permission") if code == 200 and isinstance(data, dict) else None
        outcome, code = check(event, permission_of)
        status.append(outputs, "outcome=%s\ncode=%s\n" % (outcome, code))
        print("controls edit: %s %s" % (outcome, code))
        return 0
    if args.command == "ticks":
        with open(args.facts, encoding="utf-8") as handle:
            facts = json.load(handle)
        outcome, code, workflow, setting = ticks(event, facts)
        controls = [c for c in workflow if c in ACTING]
        if outcome == "act" and not controls and not setting:
            outcome, code = "ignore", "nothing-to-act-on"  # only a box of a later part was ticked
        status.append(outputs, "outcome=%s\ncode=%s\ncontrols=%s\nsetting=%s\n" % (
            outcome, code, " ".join(controls), setting))
        print("controls ticks: %s %s %s %s" % (outcome, code, " ".join(controls), setting))
        return 0
    check_paths(env)
    outcome, code, controls, setting = checked_values(env)
    number = issue_number(event)
    if number is None or not ctl.is_controls_issue(event.get("issue")):
        raise SystemExit("::error::the event is not an edit of the controls issue")
    reply = act(gh, env, event, outcome, code, controls, setting)
    if reply is None:
        print("no box was ticked; no reply")
        return 0
    answer, _ = gh.request("POST", "/repos/%s/issues/%d/comments" % (env["EIP_REPO"], number), {"body": reply})
    if answer != 201:
        raise SystemExit("::error::replying on the controls issue answered %s" % answer)
    status.append(summary, "## EIP dashboard controls\n\n" + reply.split("\n", 1)[1] + "\n")
    print("replied on issue %d" % number)
    return 0


if __name__ == "__main__":
    sys.exit(main())
