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
  act    starts the workflow of each newly ticked box that starts a workflow, opens the one-change policy pull request
         of a newly ticked setting box that acts (see below), and replies on the issue in plain words, with a link to
         the run or the pull request; on a refusal it replies why and does nothing else

Two boxes start a workflow: `rerun-health` (Rebuild the dashboard now) starts the dashboard issue caller, and
`refresh-baseline` (Refresh the baseline) starts the review caller on the default branch, whose `publish-baseline` job
runs on a `workflow_dispatch` event on the default branch.

Every setting box acts (step 4, part 4): AI review on or off (`ai-enabled`), advisory or gating (`gate-advisory`), gate
on new findings only (`gate-new-findings-only`), finding details in the dashboard record (`dashboard-details`), the AI
provider (`ai-provider`, a provider of `ai.allowedProviders`), the AI model (`ai-model`, an exact name of
`ai.allowedModels`) and the hard cost stop (`ai-max-cost`, a provisional preset of 0.10, 0.25, 0.50 or 1.00 per run in
the policy's cost currency, `ai.costCurrency`). A tick opens one pull request on the branch
`eip-controls/<control>-<target slug>-<yyyy-mm-dd>` (the day in UTC; a model name becomes a readable part and a hash, see
target_slug) into the default branch, with one commit that sets that one value in the repository's policy file
(eip_dashboard_policy_edit.py edits only that line, or refuses) and adds one new record file,
`.github/eip/controls/<control>-<target slug>-<run id>.json`. Before it writes, it checks the setting again against facts
that `eip-dashboard-controls-issue.py collect --with-layers` reads in the act job itself: the policy file is readable,
pull requests are reviewed under the base branch's policy (`policy-source: base`), the key is not locked by the
organisation policy, a provider or model change is one EIP can check (ctl.pairing_problem), the value is on the
allow-list, a cost stop can be priced, and the box is still offered. Replay: while a pull request of the same control and
target is open, or once a branch of the same name exists, it links that pull request or branch instead of opening
another; when the branch is created by another run first, GitHub refuses the second branch and the reply links the
first. It never merges, approves or enables auto-merge, and a secret is never set from the issue.

This script never edits the issue body, so no tick is reset: it only adds comments. Nothing from the issue is run or
passed on as a value; only control ids of the fixed list leave a step, and the branch name, the file content and every
text of the pull request are built from those ids and from checked values only.

Every value comes from the environment:
  EIP_REPO             <owner>/<repo> the issue lives in
  DEFAULT_BRANCH       default branch of EIP_REPO, where the workflows are started
  SERVER_URL           https://github.com (or the GitHub host of the run)
  DASHBOARD_WORKFLOW   path of the dashboard issue caller (default .github/workflows/eip-dashboard-issue.yml)
  REVIEW_WORKFLOW      path of the review caller (default .github/workflows/eip-review.yml)
  OUTCOME, CODE, CONTROLS, SETTING   for act: the outputs of check and ticks, each checked again against a fixed form;
                       OUTCOME go means the check passed but reading the facts or the ticks failed
  RUN_ID               id of this run, for links to its log and the name of the record file (digits only)
  EIP_REPOSITORY, EIP_REF   the EIP checkout, for links to EIP's docs in a reply
  GITHUB_EVENT_PATH, GITHUB_TOKEN, GITHUB_API_URL, GITHUB_OUTPUT, GITHUB_STEP_SUMMARY

Lines are split on "\\n" only after CRLF becomes LF; str.splitlines is never used.
"""
import argparse
import base64
import copy
import datetime
import hashlib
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
editor = _load("eip_dashboard_policy_edit", "eip_dashboard_policy_edit.py")
facts_reader = _load("eip_dashboard_controls_issue", "eip-dashboard-controls-issue.py")

ACTING = ("rerun-health", "refresh-baseline", "templates-sync")  # the boxes this workflow acts on; `upgrade` needs an App token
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
    return ("The box `%s` (for `%s` in the policy file) does not carry a value of the fixed form EIP writes, so EIP did "
            "nothing for it." % (setting, key))


# ---------------------------------------------------------------- a setting box: the one-change policy pull request

BRANCH_PREFIX = "eip-controls/"
RECORD_DIR = ".github/eip/controls"
PR_MARKER = "<!-- eip-dashboard-controls-pr v1 -->"
RECORD_SCHEMA = "eip-controls-record"
RECORD_SCHEMA_VERSION = "1.1"  # schemas/controls-record.schema.json
# The short title of each on and off setting box, by its target: the words a person reads in the reply and the pull
# request title. setting_title gives the titles of the provider, model and cost boxes.
SETTING_TITLES = {
    "ai-enabled": {"on": "Turn AI review on", "off": "Turn AI review off"},
    "gate-advisory": {"on": "Make the EIP check advisory", "off": "Make the EIP check gating"},
    "gate-new-findings-only": {"on": "Gate only on new findings", "off": "Gate on every active finding"},
    "dashboard-details": {"on": "Put finding details in the dashboard record",
                          "off": "Leave finding details out of the dashboard record"}}
# What each setting means, for the table of the pull request body.
SETTING_MEANING = {
    "ai-enabled": "AI review: advisory findings from an AI model, which never block a merge",
    "gate-advisory": "EIP check advisory: findings are reported but never block a merge",
    "gate-new-findings-only": "gate only on findings that are new against the baseline of the default branch",
    "dashboard-details": "finding details (rule, file and line) in the dashboard record of each review",
    "ai-provider": "the AI provider that serves AI review, one of the policy's `ai.allowedProviders` list",
    "ai-model": "the AI model that AI review asks, an exact name from the policy's `ai.allowedModels` list",
    "ai-max-cost": "hard cost stop per run: no AI call is made once a run would cost more than this, an amount in the "
                   "policy's cost currency (`ai.costCurrency`); the presets 0.10, 0.25, 0.50 and 1.00 are provisional"}
# The longest part of a model name kept readable in a branch name; a hash of the whole name follows it.
SLUG_CHARS = 40
HASH_CHARS = 10
# Why a setting box was refused at act time, in plain words; the reply keeps the code in brackets.
SETTING_REFUSALS = {
    "facts-unreadable": "EIP could not read the current settings of the default branch",
    "policy-unreadable": "the policy file on the default branch could not be read",
    "policy-source-not-base": "pull requests are not reviewed under the default branch's policy "
                              "(`policy-source: base`), so a change would review itself",
    "setting-locked": "the organisation policy locks this setting, so the repository policy cannot change it",
    "setting-not-offered": "the box is no longer offered by the current settings (for example the setting already "
                           "has that value)",
    "policy-file-missing": "the repository has no policy file at that path; add one by pull request first",
    "policy-file-unreadable": "the policy file could not be read through the GitHub API",
    "sender-unknown": "the person who ticked could not be read from the event",
    "run-unknown": "the id of this run could not be read, so no record file can be named",
    "branch-exists": "a branch for this tick was created by another run first",
    "policy-layers-unreadable": "EIP could not read the EIP base policy and the organisation policy again, or could "
                                "not carry them over to the step that checks the change (a value such as a date does "
                                "not survive being saved as JSON), so it cannot check what the change does to the "
                                "settings that reviews use",
    "value-not-allowed": "the value is not on the policy's allow-list (`ai.allowedProviders` or `ai.allowedModels`) "
                         "any more",
    "cost-unpriced": "the policy does not set both token rates (`ai.costPerMillionInputTokens` and "
                     "`ai.costPerMillionOutputTokens`) and a readable cost currency (`ai.costCurrency`), so a hard cost "
                     "stop cannot be priced",
}
SETTING_REFUSALS.update(ctl.PAIRING_WORDS)


def _today(now=None):
    return (now or datetime.datetime.now(datetime.timezone.utc)).strftime("%Y-%m-%d")


def target_slug(setting):
    """The target of a box as it appears in a branch and a record file name: letters, digits and hyphens only.

    On and off, a provider and a cost preset come from fixed lists and map one to one ("0.25" becomes "0-25"). A model
    name may hold characters a branch name cannot (such as `:`), so it becomes its first readable part, lower case with
    every other character run turned into one hyphen, then a hyphen and the first 10 hexadecimal characters of the
    SHA-256 hash of the exact name: two names that read the same in the slug still get different branches."""
    control, target = setting.split("=")
    if control == "ai-max-cost":
        return target.replace(".", "-")
    if control != "ai-model":
        return target
    readable = re.sub(r"[^a-z0-9]+", "-", target.lower()).strip("-")[:SLUG_CHARS].strip("-") or "model"
    return "%s-%s" % (readable, hashlib.sha256(target.encode("utf-8")).hexdigest()[:HASH_CHARS])


def branch_name(setting, day):
    """eip-controls/<control>-<target slug>-<yyyy-mm-dd>, the day in UTC."""
    return "%s%s-%s-%s" % (BRANCH_PREFIX, setting.split("=")[0], target_slug(setting), day)


def _branch_prefix(setting):
    return "%s%s-%s-" % (BRANCH_PREFIX, setting.split("=")[0], target_slug(setting))


def is_branch_of(setting, ref):
    """True only for the branch of this exact box on some day: the prefix, then a date and nothing else. A prefix match
    alone would let `openai` match `openai-compatible`, or a crafted model name match another model's branch."""
    return isinstance(ref, str) and re.fullmatch(re.escape(_branch_prefix(setting)) + r"[0-9]{4}-[0-9]{2}-[0-9]{2}",
                                                 ref) is not None


def setting_title(setting, facts=None):
    """The short title of a setting box, for the reply and the pull request."""
    control, target = setting.split("=")
    if control in SETTING_TITLES:
        return SETTING_TITLES[control][target]
    if control == "ai-provider":
        return "Use the AI provider `%s`" % target
    if control == "ai-model":
        return "Use the AI model `%s`" % target
    currency = None
    if isinstance(facts, dict):
        currency = ctl.clean_facts(facts)["policy"]["ai"]["costCurrency"]
    return "Stop AI review at %s %s per run" % (target, currency or "(in the policy's cost currency)")


def value_words(setting, value, facts):
    """A value of the setting in plain words: on or off, a name in code format, or an amount with its currency."""
    control = setting.split("=")[0]
    if isinstance(value, bool):
        return "on" if value else "off"
    if control == "ai-max-cost":
        currency = ctl.clean_facts(facts)["policy"]["ai"]["costCurrency"] if isinstance(facts, dict) else None
        return "%.2f %s" % (value, currency or "(in the policy's cost currency)")
    return "`%s`" % value


def offered_check(setting, facts):
    """None when the setting box is still offered by facts read in the act job; otherwise a code of SETTING_REFUSALS.
    The order says the most useful reason: unreadable, policy source, lock, then anything else."""
    if not isinstance(facts, dict):
        return "facts-unreadable"
    clean = ctl.clean_facts(facts)
    policy = clean["policy"]
    if not policy["readable"] or policy["path"] is None:
        return "policy-unreadable"
    if policy["source"] != "base":
        return "policy-source-not-base"
    if ctl._is_locked(ctl.CONFIG_KEYS[setting.split("=")[0]], policy["locked"]):
        return "setting-locked"
    control, target = setting.split("=")
    if control in ("ai-provider", "ai-model"):
        pairing = ctl.pairing_problem(clean, control, target)
        if pairing:
            return pairing
        allowed = policy["ai"]["allowedProviders" if control == "ai-provider" else "allowedModels"] or []
        if target not in allowed:
            return "value-not-allowed"
    if control == "ai-max-cost" and not (policy["ai"]["ratesSet"] and policy["ai"]["costCurrency"]):
        return "cost-unpriced"
    if setting not in [cid for cid, _ in ctl.config_controls(clean)] or not SHA.fullmatch(str(facts.get("head") or "")):
        return "setting-not-offered"
    return None


def _current_words(setting, facts):
    """The current effective value of the setting in plain words, with "(the default)" when no policy layer sets it."""
    clean = ctl.clean_facts(facts)
    section, key, _ = editor.change(setting)
    value = clean["policy"][section][key]
    if value is None:
        words = "unknown" if setting.split("=")[0] in SETTING_TITLES else "not set"
        if setting.startswith("ai-max-cost="):
            words = "no limit set"
    else:
        words = value_words(setting, value, facts)
    path = "%s.%s" % (section, key)
    return words + (" (the default)" if path in clean["policy"]["defaults"] else "")


def existing_pull(gh, repo, setting):
    """The open pull request of the same control and target that the github-actions app opened from this repository,
    as a dict, or None."""
    for pull in gh.pages("/repos/%s/pulls?state=open" % repo):
        head = pull.get("head") or {}
        if (is_branch_of(setting, head.get("ref")) and (head.get("repo") or {}).get("full_name") == repo
                and (pull.get("user") or {}).get("login") == status.BOT_LOGIN):
            return pull
    return None


def branch_exists(gh, repo, branch):
    code, _ = gh.request("GET", "/repos/%s/git/ref/heads/%s" % (repo, urllib.parse.quote(branch, safe="/")))
    return code == 200


def _pull_of_branch(gh, repo, branch):
    """A pull request of any state from the branch, as a dict, or None."""
    owner = repo.split("/")[0]
    code, data = gh.request("GET", "/repos/%s/pulls?state=all&head=%s" % (
        repo, urllib.parse.quote("%s:%s" % (owner, branch), safe="")))
    return data[0] if code == 200 and isinstance(data, list) and data and isinstance(data[0], dict) else None


def read_policy_file(gh, repo, path, head):
    """(text, None) or (None, refusal code)."""
    code, data = gh.request("GET", "/repos/%s/contents/%s?ref=%s" % (repo, urllib.parse.quote(path, safe="/"), head))
    if code == 404:
        return None, "policy-file-missing"
    if code != 200 or not isinstance(data, dict) or data.get("type") != "file" or data.get("encoding") != "base64" \
            or not isinstance(data.get("content"), str):
        return None, "policy-file-unreadable"
    try:
        raw = base64.b64decode(data["content"])
        if len(raw) > editor.MAX_BYTES:
            return None, "policy-file-unreadable"
        return raw.decode("utf-8"), None
    except (ValueError, UnicodeDecodeError):
        return None, "policy-file-unreadable"


def record(setting, facts, login, issue, run_id, day, path):
    """The record file of one tick: who ticked which box, when, and the run that opened the pull request. Every value is
    of a checked form."""
    control, target = setting.split("=")
    section, key, value = editor.change(setting)
    doc = {"schema": RECORD_SCHEMA, "schemaVersion": RECORD_SCHEMA_VERSION, "control": control, "target": target,
           "setting": "%s.%s" % (section, key), "value": value, "policyFile": path, "tickedBy": login,
           "issue": issue, "run": int(run_id), "baseCommit": facts["head"], "date": day}
    return json.dumps(doc, indent=2, sort_keys=True) + "\n"


def pull_title(setting, facts=None):
    section, key, value = editor.change(setting)
    words = setting_title(setting, facts)
    return "EIP controls: %s (%s.%s: %s)" % (words[0].lower() + words[1:], section, key, editor.literal(value))


def pull_body(env, setting, facts, login, issue, path, record_path, branch):
    control, target = setting.split("=")
    section, key, value = editor.change(setting)
    server, repo = env.get("SERVER_URL") or "https://github.com", env["EIP_REPO"]
    issue_link = "%s/%s/issues/%d" % (server, repo, issue)
    run = this_run(env)
    lines = [
        PR_MARKER,
        "`%s` ticked **%s** (the box `%s`) in the [EIP dashboard controls issue](%s). EIP (Engineering Intelligence "
        "Platform, the code review and governance checks of this repository) opened this pull request to make that one "
        "change to the EIP policy file, the file of settings that EIP reads for each review." % (
            login, setting_title(setting, facts), setting, issue_link),
        "",
        "| File | Setting | Now | After merge |",
        "|------|---------|-----|-------------|",
        "| `%s` | `%s.%s` (%s) | %s | %s (written as `%s`) |" % (
            path, section, key, SETTING_MEANING[control], _current_words(setting, facts),
            value_words(setting, value, facts), editor.literal(value)),
        "",
        "Only that line of the policy file changes; its comments and the order of its keys stay as they are. The pull "
        "request also adds `%s`, a record of the tick (who ticked which box, the day, the issue and the run that opened "
        "this pull request). Nothing reads the record; it keeps the history of changes made from the controls issue." %
        record_path,
    ]
    if control == "gate-advisory" and not value and ctl.clean_facts(facts)["policy"]["advisoryOnlyInput"]:
        lines += ["", "Note: the review caller workflow sets the `advisory-only` input (true unless it is set to "
                      "false), which keeps every review advisory whatever the policy says. The check blocks merges only "
                      "once that input is also false."]
    lines += _pairing_note(env, setting, facts)
    lines += [
        "",
        "**What happens next**",
        "",
        "- Nothing changes until a person reviews and merges this pull request. Pull requests are reviewed under the "
        "default branch's policy (`policy-source: base`), so the new value applies to reviews after the merge.",
        "- EIP never merges or approves this pull request, and never turns on auto-merge.",
        "- Checks do not start by themselves: a pull request opened with a workflow's own token (`GITHUB_TOKEN`) "
        "starts no workflows. To run them, close and reopen this pull request, or push a commit to its branch.",
        "- If the repository requires a review from a code owner (a person or team named for these files in "
        "`CODEOWNERS`) for the policy file, this pull request waits for one.",
        "- To decline the change, close this pull request and delete its branch `%s`. While the branch exists, ticking "
        "the same box links this pull request instead of opening another." % branch,
        "",
        "See [how setting boxes work](%s)." % eip_doc(env, "docs/dashboard-controls.md#setting-boxes")
        + (" Opened by [this run](%s) of the controls workflow." % run if run else ""),
    ]
    return "\n".join(lines) + "\n"


def _pairing_note(env, setting, facts):
    """What a reviewer of a provider, model or cost change should know, in plain words."""
    control, target = setting.split("=")
    ai = ctl.clean_facts(facts)["policy"]["ai"]
    if control == "ai-provider":
        return ["", "Note: the policy names no model, so reviews use `gpt-4o`, the policy reader's default ([Default "
                    "model](%s)); set `ai.model` if `%s` does not serve it. If `ai.allowedModels` does not allow "
                    "`gpt-4o`, AI review is skipped (it never blocks a merge). The review workflow must also pass that "
                    "provider's key secret ([Workflow secrets](%s)); without it, AI review is skipped." % (
                        eip_doc(env, "docs/ai-providers.md#azure-openai"), target,
                        eip_doc(env, "docs/ai-providers.md#workflow-secrets"))]
    if control == "ai-model":
        return ["", "Note: EIP offered this model because `ai.allowedProviders` lists only the provider `%s`, the one "
                    "in use, so the model is for that provider. Check that `%s` serves the model `%s` before you "
                    "merge. The branch name ends with the first 10 characters of a SHA-256 hash (a fingerprint) of the "
                    "exact model name, so that names that read alike get different branches." % (
                        ai["provider"], ai["provider"], target)]
    if control == "ai-max-cost":
        return ["", "Note: the presets 0.10, 0.25, 0.50 and 1.00 (amounts per run in the policy's cost currency, "
                    "`ai.costCurrency`) are provisional. The stop is priced with the policy's token rates "
                    "(`ai.costPerMillionInputTokens` and `ai.costPerMillionOutputTokens`)."]
    return []


def _refused(setting, code, words=None):
    """"EIP did nothing" with the reason in plain words, and the reason code in brackets when there is one."""
    reason = words or SETTING_REFUSALS[code]
    return "EIP did nothing for this box: %s%s." % (reason, " (%s)" % code if code else "")


def _created_sha(answer):
    """The sha of an object that a POST created (HTTP status 201), or None."""
    code, data = answer
    sha = data.get("sha") if code == 201 and isinstance(data, dict) else None
    return sha if isinstance(sha, str) and SHA.fullmatch(sha) else None


def _commit(gh, repo, head, files, message):
    """The id of a new commit on head that writes files ({path: text}), or None. Nothing points at it yet."""
    code, data = gh.request("GET", "/repos/%s/git/commits/%s" % (repo, head))
    tree = (data or {}).get("tree", {}).get("sha") if code == 200 and isinstance(data, dict) else None
    if not isinstance(tree, str) or not SHA.fullmatch(tree):
        return None
    entries = []
    for path, text in files.items():
        blob = _created_sha(gh.request("POST", "/repos/%s/git/blobs" % repo, {
            "content": base64.b64encode(text.encode("utf-8")).decode("ascii"), "encoding": "base64"}))
        if blob is None:
            return None
        entries.append({"path": path, "mode": "100644", "type": "blob", "sha": blob})
    new_tree = _created_sha(gh.request("POST", "/repos/%s/git/trees" % repo, {"base_tree": tree, "tree": entries}))
    if new_tree is None:
        return None
    return _created_sha(gh.request("POST", "/repos/%s/git/commits" % repo,
                                   {"message": message, "tree": new_tree, "parents": [head]}))


def _pull_link(pull):
    url, number = pull.get("html_url"), pull.get("number")
    if isinstance(url, str) and url.startswith("https://") and isinstance(number, int) and not isinstance(number, bool):
        return "[pull request #%d](%s)" % (number, url)
    return "a pull request"


def _preflight(gh, env, event, setting, facts, day):
    """The refusal or replay line when the box must not open a pull request now, else None: the checks at act time,
    then an open pull request of the same box, then an existing branch of the same name."""
    code = offered_check(setting, facts)
    if not code and sender_login(event) is None:
        code = "sender-unknown"
    if not code and not RUN_ID.fullmatch(env.get("RUN_ID", "")):
        code = "run-unknown"
    if code:
        return _refused(setting, code)
    repo = env["EIP_REPO"]
    try:
        pull = existing_pull(gh, repo, setting)
    except RuntimeError:
        return "%s %s" % (_refused(setting, "", "EIP could not list the open pull requests"), see_run(env))
    if pull:
        return ("A pull request for this box is already open, so EIP opened no other: see %s. It takes effect once a "
                "person reviews and merges it." % _pull_link(pull))
    branch = branch_name(setting, day)
    if branch_exists(gh, repo, branch):
        earlier = _pull_of_branch(gh, repo, branch)
        state = " (closed)" if earlier and earlier.get("state") == "closed" else ""
        where = (" Its pull request is %s%s." % (_pull_link(earlier), state)) if earlier else ""
        return ("This tick was already handled today: the branch %s exists, so EIP opened no other pull request.%s The "
                "branch name holds the day, so to tick the same box again today, delete that branch first; tomorrow a "
                "tick opens a new pull request." % (_branch_link(env, branch), where))
    return None


def _branch_link(env, branch):
    return "[`%s`](%s/%s/tree/%s)" % (branch, env.get("SERVER_URL") or "https://github.com", env["EIP_REPO"], branch)


def effective_of(facts):
    """A function from a repository policy layer to the policy reviews use, built as the Review Host builds it from the
    EIP base and organisation layers that collect --with-layers read; None when the facts do not hold them."""
    layers = (facts.get("policy") or {}).get("layers")
    if not isinstance(layers, dict) or not isinstance(layers.get("base"), dict):
        return None
    org = layers.get("org")
    if org is not None and not isinstance(org, dict):
        return None

    def effective(layer):
        policy, _ = facts_reader.effective_policy(copy.deepcopy(layers["base"]), copy.deepcopy(org), layer)
        return policy
    return effective


def _edited_files(gh, env, event, setting, facts, day):
    """({path: text} of the commit, None), or (None, the refusal line) when the policy file cannot be read or edited."""
    policy_path = ctl.clean_facts(facts)["policy"]["path"]
    text, code = read_policy_file(gh, env["EIP_REPO"], policy_path, facts["head"])
    if code:
        return None, _refused(setting, code)
    section, key, value = editor.change(setting)
    effective = effective_of(facts)
    if effective is None:
        return None, _refused(setting, "policy-layers-unreadable")
    try:
        edited = editor.set_value(text, section, key, value, (facts.get("policy") or {}).get("orgPolicy") is True,
                                  facts_reader.load_yaml_map, effective)
    except editor.EditRefused as error:
        return None, "%s Change `%s.%s` in `%s` by hand in a pull request instead." % (
            _refused(setting, error.code, "EIP could not change `%s` safely: %s" % (
                policy_path, editor.refusal_words(error.code))), section, key, policy_path)
    control, target = setting.split("=")
    record_path = "%s/%s-%s-%s.json" % (RECORD_DIR, control, target_slug(setting), env["RUN_ID"])
    return {policy_path: edited, record_path: record(setting, facts, sender_login(event), issue_number(event),
                                                     env["RUN_ID"], day, policy_path)}, None


def _open_pull(gh, env, event, setting, facts, branch, files):
    """The line for the pull request opened from branch, or why it could not be opened (its branch then removed)."""
    repo = env["EIP_REPO"]
    policy_path, record_path = list(files)
    code, pull = gh.request("POST", "/repos/%s/pulls" % repo, {
        "title": pull_title(setting, facts), "head": branch, "base": env["DEFAULT_BRANCH"],
        "body": pull_body(env, setting, facts, sender_login(event), issue_number(event), policy_path, record_path,
                          branch)})
    if code == 201 and isinstance(pull, dict):
        section, key, value = editor.change(setting)
        return ("EIP opened %s, titled \"%s\", on the branch %s. It changes only `%s.%s` in `%s` (to `%s`) and adds a "
                "record of this tick. The setting takes effect once a person reviews and merges it; EIP never merges "
                "or approves it. Its checks start once a person closes and reopens it." % (
                    _pull_link(pull), pull_title(setting, facts), _branch_link(env, branch), section, key,
                    policy_path, editor.literal(value)))
    if code == 403:
        why = ("GitHub refused to open the pull request (HTTP status 403): the repository or organisation setting "
               "\"Allow GitHub Actions to create and approve pull requests\" is off, or the controls caller does not "
               "grant `pull-requests: write`")
    else:
        why = "EIP could not open the pull request (GitHub answered with HTTP status %s)" % code
    return "%s %s %s" % (_refused(setting, "", why), remove_branch(gh, env, branch), see_run(env))


def remove_own_branch(gh, env, branch, commit):
    """After an error while creating the branch: reads the branch, and deletes it only when it points at this run's
    commit (so a branch another run created is never touched)."""
    try:
        code, data = gh.request("GET", "/repos/%s/git/ref/heads/%s" % (env["EIP_REPO"],
                                                                        urllib.parse.quote(branch, safe="/")))
    except Exception:  # noqa: BLE001 - unknown state: name the branch for a person to check
        code, data = None, None
    if code == 404:
        return "The branch `%s` was not created." % branch
    sha = ((data or {}).get("object") or {}).get("sha") if code == 200 and isinstance(data, dict) else None
    if sha == commit:
        return remove_branch(gh, env, branch)
    if code == 200:
        return ("The branch `%s` exists but points at another commit, so EIP left it alone; it may belong to another "
                "run of the same tick." % branch)
    return ("EIP could not check whether the branch `%s` was created; if it exists and has no pull request, please "
            "delete it." % branch)


def remove_branch(gh, env, branch):
    """Deletes the branch this run created, and says so only when GitHub confirms it (HTTP status 204); otherwise names
    the branch for a person to delete."""
    try:
        code, _ = gh.request("DELETE", "/repos/%s/git/refs/heads/%s" % (env["EIP_REPO"],
                                                                         urllib.parse.quote(branch, safe="/")))
    except Exception:  # noqa: BLE001 - a network error is reported like any other failed delete
        code = None
    if code == 204:
        return "EIP removed the branch `%s` it had created." % branch
    return ("EIP could not remove the branch `%s` it had created; please delete it, or a tick of this box today links "
            "the branch instead of opening a pull request." % branch)


def _commit_branch_open(gh, env, facts, branch, files, message, open_pull):
    """Writes files in one commit on the head of the default branch, creates the branch at it and opens the pull request
    with open_pull(branch); returns the reply line. Never touches the default branch itself: only the new branch points at
    the commit."""
    repo = env["EIP_REPO"]
    commit = _commit(gh, repo, facts["head"], files, message)
    if commit is None:
        return "%s %s" % (_refused(None, "", "EIP could not write the commit"), see_run(env))
    try:
        code, _ = gh.request("POST", "/repos/%s/git/refs" % repo, {"ref": "refs/heads/" + branch, "sha": commit})
    except Exception:  # noqa: BLE001 - the branch may exist without an answer; remove it only if it is this run's
        return "%s %s %s" % (_refused(None, "", "EIP stopped with an unexpected error while creating the branch"),
                             remove_own_branch(gh, env, branch, commit), see_run(env))
    if code == 422:  # the branch exists: another run handled the same tick first
        earlier = _pull_of_branch(gh, repo, branch)
        where = (" See %s." % _pull_link(earlier)) if earlier else " See the branch %s." % _branch_link(env, branch)
        return _refused(None, "branch-exists") + where
    if code != 201:
        return "%s %s" % (_refused(None, "", "EIP could not create the branch `%s` (GitHub answered with HTTP "
                                             "status %s)" % (branch, code)), see_run(env))
    try:
        return open_pull(branch)
    except Exception:  # noqa: BLE001 - whatever stops the pull request, the branch must not stay behind
        return "%s %s %s" % (_refused(None, "", "EIP stopped with an unexpected error while opening the pull "
                                                "request"), remove_branch(gh, env, branch), see_run(env))


def _write_and_open(gh, env, event, setting, facts, day):
    files, refusal = _edited_files(gh, env, event, setting, facts, day)
    if refusal:
        return refusal
    section, key, value = editor.change(setting)
    message = "%s\n\nSet %s.%s to %s in %s, ticked by %s in the EIP dashboard controls issue.\n" % (
        pull_title(setting, facts), section, key, editor.literal(value), list(files)[0], sender_login(event))
    return _commit_branch_open(gh, env, facts, branch_name(setting, day), files, message,
                               lambda branch: _open_pull(gh, env, event, setting, facts, branch, files))


def open_policy_pull(gh, env, event, setting, facts, day):
    """The reply line for a ticked setting box that acts: the pull request it opened or linked, or why it did nothing."""
    head = "`%s` ticked **%s** (the box `%s`)." % (sender_login(event) or "someone", setting_title(setting, facts),
                                                    setting)
    line = _preflight(gh, env, event, setting, facts, day) or _write_and_open(gh, env, event, setting, facts, day)
    return "%s %s" % (head, line)


# ---------------------------------------------------------------- the templates box: the pull request of the files

TEMPLATES_ID = ctl.TEMPLATES_ID  # templates-sync, "Write the PR template and issue forms"
TEMPLATES_BRANCH_PREFIX = BRANCH_PREFIX + "templates-sync-"
# The only files the Review Host writes (ReviewHost --render-templates), at exactly these paths: one pull request
# template at one of the three places where GitHub reads it, and the three issue forms. Nothing else is ever written
# from the box, and nothing under .github/workflows/.
PR_TEMPLATE_TARGETS = (".github/pull_request_template.md", "docs/pull_request_template.md", "pull_request_template.md")
FORM_TARGETS = (".github/ISSUE_TEMPLATE/bug.yml", ".github/ISSUE_TEMPLATE/feature.yml", ".github/ISSUE_TEMPLATE/chore.yml")
TEMPLATE_TARGETS = PR_TEMPLATE_TARGETS + FORM_TARGETS
MAX_TEMPLATE_BYTES = 64 * 1024  # one rendered file; the Review Host writes far less
TEMPLATES_REFUSALS = {
    "templates-no-version": "the controls caller passes no `eip-version` input (the release tag of `eip-ref`), so EIP has "
                            "no verified Review Host to write the files with",
    "templates-host-unavailable": "EIP could not download the Review Host of the release in `eip-version`, or its checksum "
                                  "(a fingerprint of the file that shows it was not changed) or its build proof (the attestation that GitHub signs for a release build) did not "
                                  "verify, so nothing was written; the run's log says which",
    "templates-version-mismatch": "`eip-ref` is not the commit of the release tag in `eip-version`, so the scripts and the "
                                  "Review Host would be from different releases, or the tag could not be read; the run's "
                                  "log says which",
    "templates-render-refused": "the Review Host refused to render the files from the policy (for example a policy layer or "
                                "a target path was refused); its message is in the run's log, and nothing was written",
    "templates-render-unsafe": "the rendered folder holds something other than the pull request template and the three issue "
                               "forms at their exact paths, or a file that is not plain text (no NUL character, the zero byte that "
                               "marks a binary file) or is over 64 KB, or the rendered folder is missing or empty, so "
                               "nothing was written",
    "templates-repo-file": "the only file that differs is the repository's own pull request template, because "
                           "`templates.pullRequest.source` is `repo-file`: the repository's file is the definition, so EIP "
                           "never writes it; add or fix that file by a pull request of your own",
    "templates-in-sync": "the files already match the policy, so there is nothing to write",
    "templates-path-not-file": "a path that EIP would write holds something other than a regular file (a folder, a link or a "
                               "submodule), which EIP never replaces",
    "templates-repo-unreadable": "EIP could not read one of the files from the default branch to compare it with the policy",
}
SETTING_REFUSALS.update(TEMPLATES_REFUSALS)


def policy_facts_org(facts):
    """True when an organisation policy is in use."""
    return (facts.get("policy") or {}).get("orgPolicy") is True


def templates_check(env, facts):
    """None when the box may go on, or a refusal code: the facts of the default branch were read, the controls caller passes
    a release tag as `eip-version` (EIP_VERSION), the policy is readable and its layers are known."""
    if not isinstance(facts, dict) or not SHA.fullmatch(str(facts.get("head") or "")):
        return "facts-unreadable"
    if not ctl.TAG.fullmatch(env.get("EIP_VERSION", "")):
        return "templates-no-version"
    policy = ctl.clean_facts(facts)["policy"]
    if not policy["readable"] or policy["path"] is None:
        return "policy-unreadable"
    if effective_of(facts) is None or (policy_facts_org(facts) and not isinstance(facts["policy"]["layers"].get("org"), dict)):
        return "policy-layers-unreadable"
    return None


def _fresh_dir(path):
    import shutil  # noqa: PLC0415
    shutil.rmtree(path, ignore_errors=True)
    path.mkdir(parents=True)
    return path


def templates_dir(env):
    """The working folder of the box, under the runner's temporary folder; anything else is refused."""
    folder, temp = env.get("TEMPLATES_DIR", ""), env.get("RUNNER_TEMP", "")
    if not folder or not temp:
        raise SystemExit("::error::TEMPLATES_DIR and RUNNER_TEMP are required")
    real_folder, real_temp = os.path.realpath(folder), os.path.realpath(temp)
    if real_folder == real_temp or os.path.commonpath([real_folder, real_temp]) != real_temp:
        raise SystemExit("::error::TEMPLATES_DIR must be a folder under RUNNER_TEMP")
    return Path(folder)


def templates_prepare(gh, env, facts):
    """Writes what `ReviewHost --render-templates` reads, outside any checkout: the repository policy file of the default
    branch at <dir>/workspace/policy.yml (an empty mapping when the repository has none), the organisation policy layer at
    <dir>/org/org-policy.json when one is in use, and an empty <dir>/out. Returns a refusal code, or None."""
    code = templates_check(env, facts)
    if code:
        return code
    work = templates_dir(env)
    policy_path = ctl.clean_facts(facts)["policy"]["path"]
    text, code = read_policy_file(gh, env["EIP_REPO"], policy_path, facts["head"])
    if code and code != "policy-file-missing":
        return code
    for name in ("workspace", "org", "out", "home"):
        _fresh_dir(work / name)
    (work / "workspace" / "policy.yml").write_text(text if text is not None else "{}\n", encoding="utf-8")
    if policy_facts_org(facts):
        (work / "org" / "org-policy.json").write_text(json.dumps(facts["policy"]["layers"]["org"], sort_keys=True),
                                                      encoding="utf-8")
    return None


def _read_rendered(out):
    """{path: text} of the rendered files, or None when the folder holds anything but the allowed files. Every entry must
    be a regular file (never a link) at one of the exact target paths, plain UTF-8 text without a NUL, at most 64 KB, with
    at most one pull request template."""
    found = {}
    root = Path(out)
    if os.path.islink(root) or not os.path.isdir(root) or not any(root.iterdir()):
        return None  # a missing, swapped or empty folder is never "nothing to write": the Review Host always writes files
    for folder, dirs, names in os.walk(root, followlinks=False):
        for name in dirs:
            if os.path.islink(os.path.join(folder, name)):
                return None
        for name in names:
            full = os.path.join(folder, name)
            rel = os.path.relpath(full, root).replace(os.sep, "/")
            if rel not in TEMPLATE_TARGETS or os.path.islink(full) or not os.path.isfile(full) \
                    or os.path.getsize(full) > MAX_TEMPLATE_BYTES:
                return None
            try:
                with open(full, "rb") as handle:
                    text = handle.read().decode("utf-8")
            except (OSError, UnicodeDecodeError):
                return None
            if "\x00" in text:
                return None
            found[rel] = text
    if len([p for p in found if p in PR_TEMPLATE_TARGETS]) > 1:
        return None
    return found


def normalise(text):
    """The comparison of the drift check (TemplateDrift.Normalise in the Review Host): no byte order mark, line endings made
    the same, trailing white space removed from each line and blank lines from the end."""
    lines = text.lstrip("﻿").replace("\r\n", "\n").replace("\r", "\n").split("\n")
    return "\n".join(line.rstrip() for line in lines).rstrip("\n")


def read_repo_file(gh, repo, path, head):
    """("missing", None), ("file", text or None when it cannot equal a rendered file) or ("other", None) for the path at
    head; raises RuntimeError when GitHub does not answer clearly."""
    code, data = gh.request("GET", "/repos/%s/contents/%s?ref=%s" % (repo, urllib.parse.quote(path, safe="/"), head))
    if code == 404:
        return "missing", None
    if code != 200:
        raise RuntimeError("contents answered %s" % code)
    if not isinstance(data, dict) or data.get("type") != "file":
        return "other", None
    if data.get("encoding") != "base64" or not isinstance(data.get("content"), str):
        return "file", None  # larger than the contents API serves: it cannot equal a rendered file
    try:
        return "file", base64.b64decode(data["content"]).decode("utf-8")
    except (ValueError, UnicodeDecodeError):
        return "file", None


def repo_file_source(facts, policy_text):
    """True when the effective policy sets templates.pullRequest.source to repo-file (letter case and surrounding white
    space ignored, as the Review Host reads it)."""
    try:
        layer = facts_reader.load_yaml_map(policy_text) if policy_text.strip() else {}
        templates = effective_of(facts)(layer).get("templates")
        section = templates.get("pullRequest") if isinstance(templates, dict) else None
        source = section.get("source") if isinstance(section, dict) else None
    except Exception:  # noqa: BLE001 - an unreadable layer was refused earlier; here it means "not repo-file"
        return False
    return isinstance(source, str) and source.strip().lower() == "repo-file"


def templates_branch(day):
    return TEMPLATES_BRANCH_PREFIX + day


def is_templates_branch(ref):
    """True only for the branch of this box on some day: the prefix, a date and nothing else."""
    return isinstance(ref, str) and re.fullmatch(re.escape(TEMPLATES_BRANCH_PREFIX) + r"[0-9]{4}-[0-9]{2}-[0-9]{2}",
                                                 ref) is not None


def existing_templates_pull(gh, repo):
    """The open pull request of this box that the github-actions app opened from this repository, from any day, or None."""
    for pull in gh.pages("/repos/%s/pulls?state=open" % repo):
        head = pull.get("head") or {}
        if (is_templates_branch(head.get("ref")) and (head.get("repo") or {}).get("full_name") == repo
                and (pull.get("user") or {}).get("login") == status.BOT_LOGIN):
            return pull
    return None


def record_templates(facts, login, issue, run_id, day, policy_path, written):
    """The record file of one templates tick. It follows controls-record.schema.json: the fields every record has, with the
    fixed target `templates` (the box has no choice), the setting `templates` (the policy section the files are rendered
    from), the number of files written as value, and `files`, the paths written."""
    doc = {"schema": RECORD_SCHEMA, "schemaVersion": RECORD_SCHEMA_VERSION, "control": TEMPLATES_ID, "target": "templates",
           "setting": "templates", "value": len(written), "policyFile": policy_path, "files": sorted(written),
           "tickedBy": login, "issue": issue, "run": int(run_id), "baseCommit": facts["head"], "date": day}
    return json.dumps(doc, indent=2, sort_keys=True) + "\n"


def templates_title(count):
    return "EIP controls: write the PR template and issue forms (%d file%s)" % (count, "" if count == 1 else "s")


def templates_body(env, login, issue, rows, record_path, branch, own_template):
    """The pull request text: who ticked what, which files are added or updated, what the files are, and what happens next.
    rows is a list of (path, "added" or "updated")."""
    server, repo = env.get("SERVER_URL") or "https://github.com", env["EIP_REPO"]
    run = this_run(env)
    lines = [
        PR_MARKER,
        "`%s` ticked **%s** (the box `%s`) in the [EIP dashboard controls issue](%s/%s/issues/%d). EIP (Engineering "
        "Intelligence Platform, the code review and governance checks of this repository) opened this pull request so "
        "that the pull request template and the issue forms match the `templates` section of the EIP policy, the file of "
        "settings that EIP reads for each review." % (login, ctl.TEMPLATES_TITLE, TEMPLATES_ID, server, repo, issue),
        "",
        "| File | Change |", "|------|--------|"]
    lines += ["| `%s` | %s |" % (path, change) for path, change in rows]
    lines += [
        "",
        "Each file starts with a comment that says EIP wrote it from the policy, so a later change to the policy, not to "
        "the file, is the way to change it. An issue form is a YAML file that GitHub shows as a web form when someone "
        "opens an issue. The pull request also adds `%s`, a record of the tick (who ticked the box, the day, the issue and "
        "the run that opened this pull request). Nothing reads the record; it keeps the history of changes made from the "
        "controls issue." % record_path]
    if own_template:
        lines += ["", "The repository's own pull request template is not in this list: `templates.pullRequest.source` is "
                      "`repo-file`, so that file is the definition and EIP never writes it."]
    lines += [
        "",
        "**What happens next**",
        "",
        "- Nothing changes until a person reviews and merges this pull request. EIP never merges or approves it, and never "
        "turns on auto-merge.",
        "- Checks do not start by themselves: a pull request opened with a workflow's own token (`GITHUB_TOKEN`) starts no "
        "workflows. To run them, close and reopen this pull request, or push a commit to its branch.",
        "- If the repository requires a review from a code owner (a person or team named for these files in `CODEOWNERS`), "
        "this pull request waits for one.",
        "- To decline the change, close this pull request and delete its branch `%s`. While the branch exists, ticking the "
        "same box links this pull request instead of opening another." % branch,
        "",
        "See [how the templates box works](%s)." % eip_doc(env, "docs/dashboard-controls.md#write-the-pr-template-and-issue-forms")
        + (" Opened by [this run](%s) of the controls workflow." % run if run else ""),
    ]
    return "\n".join(lines) + "\n"


def _templates_preflight(gh, env, event, facts, day):
    """The refusal or replay line when the box must not go on now, else None."""
    code = templates_check(env, facts)
    if not code and sender_login(event) is None:
        code = "sender-unknown"
    if not code and not RUN_ID.fullmatch(env.get("RUN_ID", "")):
        code = "run-unknown"
    if code:
        return _refused(None, code)
    repo = env["EIP_REPO"]
    try:
        pull = existing_templates_pull(gh, repo)
    except RuntimeError:
        return "%s %s" % (_refused(None, "", "EIP could not list the open pull requests"), see_run(env))
    if pull:
        return ("A pull request for this box is already open, so EIP opened no other: see %s. It takes effect once a person "
                "reviews and merges it." % _pull_link(pull))
    branch = templates_branch(day)
    if branch_exists(gh, repo, branch):
        earlier = _pull_of_branch(gh, repo, branch)
        state = " (closed)" if earlier and earlier.get("state") == "closed" else ""
        where = (" Its pull request is %s%s." % (_pull_link(earlier), state)) if earlier else ""
        return ("This tick was already handled today: the branch %s exists, so EIP opened no other pull request.%s The "
                "branch name holds the day, so to tick the same box again today, delete that branch first; tomorrow a tick "
                "opens a new pull request." % (_branch_link(env, branch), where))
    return None


def _read_text(path):
    try:
        return Path(path).read_text(encoding="utf-8")
    except OSError:
        return ""


def _templates_rendered(env):
    """({path: text}, None), or (None, refusal code): the Review Host was fetched and verified, the files were prepared and
    rendered, and the rendered folder holds only allowed files."""
    if env.get("TAG_OUTCOME") != "success":
        return None, "templates-version-mismatch"
    if env.get("HOST_OUTCOME") != "success":
        return None, "templates-host-unavailable"
    work = templates_dir(env)
    prepared = _read_text(work / "prepare.txt").strip()
    if prepared != "ok":
        return None, prepared if prepared in SETTING_REFUSALS else "templates-render-refused"
    if _read_text(work / "render-exit.txt").strip() != "0":
        return None, "templates-render-refused"
    rendered = _read_rendered(work / "out")
    return (rendered, None) if rendered is not None else (None, "templates-render-unsafe")


def _templates_changes(gh, env, facts, rendered):
    """(rows, files to write, refusal code): the rendered files that differ from the default branch (compared as the drift
    check compares), with "added" or "updated"; a path that holds something other than a file refuses the whole box."""
    rows, files = [], {}
    for path in sorted(rendered):
        try:
            kind, text = read_repo_file(gh, env["EIP_REPO"], path, facts["head"])
        except RuntimeError:
            return None, None, "templates-repo-unreadable"
        if kind == "other":
            return None, None, "templates-path-not-file"
        if kind == "file" and text is not None and normalise(text) == normalise(rendered[path]):
            continue
        rows.append((path, "added" if kind == "missing" else "updated"))
        files[path] = rendered[path]
    return rows, files, None


def open_templates_pull(gh, env, event, facts, day):
    """The reply line for the ticked templates box: the pull request it opened or linked, or why it did nothing. Checks
    again, against the files themselves, that something differs; refuses the repository's own template."""
    head = "`%s` ticked **%s** (the box `%s`)." % (sender_login(event) or "someone", ctl.TEMPLATES_TITLE, TEMPLATES_ID)
    line = _templates_preflight(gh, env, event, facts, day) or _templates_go(gh, env, event, facts, day)
    return "%s %s" % (head, line)


def _templates_go(gh, env, event, facts, day):
    rendered, code = _templates_rendered(env)
    if code:
        return _refused(None, code)
    rows, files, code = _templates_changes(gh, env, facts, rendered)
    if code:
        return _refused(None, code)
    own_template = repo_file_source(facts, _read_text(templates_dir(env) / "workspace" / "policy.yml"))
    if not files:
        return _refused(None, "templates-repo-file" if own_template else "templates-in-sync")
    policy_path = ctl.clean_facts(facts)["policy"]["path"]
    branch = templates_branch(day)
    record_path = "%s/%s-%s.json" % (RECORD_DIR, TEMPLATES_ID, env["RUN_ID"])
    if not set(files) <= set(TEMPLATE_TARGETS) or any(p.lower().startswith(".github/workflows") for p in files):
        return _refused(None, "templates-render-unsafe")  # never reached: _read_rendered checks the same list
    to_write = dict(files)
    to_write[record_path] = record_templates(facts, sender_login(event), issue_number(event), env["RUN_ID"], day,
                                             policy_path, list(files))
    title = templates_title(len(files))
    message = ("%s\n\nWritten from the templates policy section by the Review Host %s, ticked by %s in the EIP dashboard "
               "controls issue.\n" % (title, env["EIP_VERSION"], sender_login(event)))

    def open_pull(new_branch):
        code, pull = gh.request("POST", "/repos/%s/pulls" % env["EIP_REPO"], {
            "title": title, "head": new_branch, "base": env["DEFAULT_BRANCH"],
            "body": templates_body(env, sender_login(event), issue_number(event), rows, record_path, new_branch,
                                   own_template)})
        if code == 201 and isinstance(pull, dict):
            return ("EIP opened %s, titled \"%s\", on the branch %s. It writes %d file%s from the policy and adds a record "
                    "of this tick. They take effect once a person reviews and merges it; EIP never merges or approves it. "
                    "Its checks start once a person closes and reopens it." % (
                        _pull_link(pull), title, _branch_link(env, new_branch), len(files), "" if len(files) == 1 else "s"))
        if code == 403:
            why = ("GitHub refused to open the pull request (HTTP status 403): the repository or organisation setting "
                   "\"Allow GitHub Actions to create and approve pull requests\" is off, or the controls caller does not "
                   "grant `pull-requests: write`")
        else:
            why = "EIP could not open the pull request (GitHub answered with HTTP status %s)" % code
        return "%s %s %s" % (_refused(None, "", why), remove_branch(gh, env, new_branch), see_run(env))

    return _commit_branch_open(gh, env, facts, branch, to_write, message, open_pull)


def _templates_reply(gh, env, event, facts, day):
    """The line of the templates box. An unexpected error here becomes this box's line only."""
    try:
        return open_templates_pull(gh, env, event, facts, day or _today())
    except Exception as error:  # noqa: BLE001 - a person ticked the box and must hear back
        print("::warning::the templates box stopped with %s" % type(error).__name__)
        return ("`%s` ticked the box `%s`. EIP stopped with an unexpected error while acting on it, so it may not have "
                "opened a pull request. %s Untick the box, then tick it again to retry."
                % (sender_login(event) or "someone", TEMPLATES_ID, see_run(env)))


def _workflow_paths(env):
    return {"rerun-health": env.get("DASHBOARD_WORKFLOW") or DEFAULT_DASHBOARD_WORKFLOW,
            "refresh-baseline": env.get("REVIEW_WORKFLOW") or status.DEFAULT_REVIEW_WORKFLOW}


def _not_acting_reply(env, event, outcome, code):
    """The reply to a refused edit, or to an edit whose facts or ticks could not be read (None: no reply)."""
    login = sender_login(event) or "someone"
    if outcome == "refuse":
        reply = "%s\n`%s` edited the controls. %s" % (REPLY_MARKER, login, ctl.refusal_reply(code))
        if code.startswith("block-mismatch-"):
            reply += "\n\n" + mismatch_help(env, _workflow_paths(env)["rerun-health"])
        return reply
    raw = raw_ticked(event)  # outcome go: the check passed, but the facts or the ticks could not be read
    if raw is False:
        return None  # the list was read and no box went from unticked to ticked, such as an untick: no reply
    retry = ("Untick the box, then tick it again to retry." if raw
             else "If you ticked a box, untick it and tick it again to retry.")
    return ("%s\n`%s` edited the controls. EIP could not read the current settings, so nothing started. %s %s"
            % (REPLY_MARKER, login, see_run(env), retry))


def _setting_reply(gh, env, event, setting, facts, day):
    """The line of the setting box. An unexpected error here becomes this box's line only, so the lines of the
    workflows already started, with their links, stay in the reply."""
    try:
        if editor.change(setting):
            return open_policy_pull(gh, env, event, setting, facts, day or _today())
        return "`%s` ticked a setting. %s" % (sender_login(event) or "someone", setting_line(setting))
    except Exception as error:  # noqa: BLE001 - a person ticked the box and must hear back
        print("::warning::the setting box stopped with %s" % type(error).__name__)
        return ("`%s` ticked the setting box `%s`. EIP stopped with an unexpected error while acting on it, so it may "
                "not have opened a pull request. %s Untick the box, then tick it again to retry."
                % (sender_login(event) or "someone", setting, see_run(env)))


def act(gh, env, event, outcome, code, controls, setting, facts=None, day=None):
    """The reply for one edit, after starting the workflow of each newly ticked box that starts a workflow and opening
    the pull request of a newly ticked setting box that acts. facts are the controls facts read in the act job. Any
    unexpected error still gets a reply in plain words."""
    try:
        return _act(gh, env, event, outcome, code, controls, setting, facts, day)
    except Exception as error:  # noqa: BLE001 - a person ticked a box and must hear back, whatever went wrong
        print("::warning::the act step stopped with %s" % type(error).__name__)
        return ("%s\n`%s` edited the controls. EIP stopped with an unexpected error while acting on this edit, so some "
                "actions may not have happened. %s Untick the box, then tick it again to retry."
                % (REPLY_MARKER, sender_login(event) or "someone", see_run(env)))


def _act(gh, env, event, outcome, code, controls, setting, facts, day):
    if outcome in ("refuse", "go"):
        return _not_acting_reply(env, event, outcome, code)
    login, paths = sender_login(event) or "someone", _workflow_paths(env)
    repo, server, branch = env["EIP_REPO"], env.get("SERVER_URL") or "https://github.com", env["DEFAULT_BRANCH"]
    lines = []
    for cid in controls:
        if cid == TEMPLATES_ID:
            lines.append(_templates_reply(gh, env, event, facts, day))
            continue
        result, detail = start(gh, repo, server, paths[cid], branch)
        lines.append("`%s` ticked **%s** (the box `%s`). %s" % (
            login, ctl.ACTION_TITLES[cid], cid, started_line(cid, result, detail, server, repo, paths[cid], branch, env)))
    if setting:
        lines.append(_setting_reply(gh, env, event, setting, facts, day))
    lines.append("EIP never edits the controls list, so your tick stays until the next rebuild redraws the list.")
    return REPLY_MARKER + "\n" + "\n\n".join(lines)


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
    if setting and not (ctl.CONTROL_ID.fullmatch(setting) and setting.split("=")[0] in ctl.CONFIG_KEYS and "=" in setting
                        and editor.change(setting)):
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
    sub.add_parser("templates-prepare").add_argument("--facts", required=True,
                                                     help="the facts that collect --with-layers wrote in the act job")
    a = sub.add_parser("act")
    a.add_argument("--facts", help="the facts that eip-dashboard-controls-issue.py collect wrote in the act job; read "
                                   "only for a setting box, which is refused when the file is missing")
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
    if args.command == "templates-prepare":
        try:
            with open(args.facts, encoding="utf-8") as handle:
                facts = json.load(handle)
        except (OSError, ValueError):
            facts = None
        code = templates_prepare(gh, env, facts)
        work = templates_dir(env)
        work.mkdir(parents=True, exist_ok=True)
        (work / "prepare.txt").write_text(code or "ok", encoding="utf-8")
        status.append(outputs, "prepared=%s\norg-policy=%s\n" % (
            "false" if code else "true",
            str(work / "org" / "org-policy.json") if not code and policy_facts_org(facts) else ""))
        print("templates prepare: %s" % (code or "ok"))
        return 0
    check_paths(env)
    outcome, code, controls, setting = checked_values(env)
    number = issue_number(event)
    if number is None or not ctl.is_controls_issue(event.get("issue")):
        raise SystemExit("::error::the event is not an edit of the controls issue")
    facts = None
    if (setting or TEMPLATES_ID in controls) and args.facts:
        try:
            with open(args.facts, encoding="utf-8") as handle:
                facts = json.load(handle)
        except (OSError, ValueError):
            facts = None
    reply = act(gh, env, event, outcome, code, controls, setting, facts)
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
