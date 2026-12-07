#!/usr/bin/env python3
"""Builds and maintains the controls issue of the EIP dashboard for eip-dashboard-issue.yml with `controls: true`
(step 4, part 2, of docs/design/eip-dashboard-issue.md).

  collect  reads the facts that eip_dashboard_controls.py renders: the head commit of the default branch, the review
           caller workflow and its inputs at that commit, the effective policy at that commit (the EIP base policy, the
           organisation policy and the repository policy, merged as the Review Host merges them), which of the AI
           secrets the review caller passes are present (names and true or false only, never a value), the pinned and
           the latest EIP release (from the records document that collect of eip-dashboard-issue.py wrote) and the EIP
           commit whose docs the issue links to
  publish  renders the body from the facts and finds or creates the one controls issue that the github-actions app
           owns (its first line is the controls marker); it edits the issue only when the body changes in more than
           its ticks, so a tick alone never causes an edit

Every file of the caller's repository is read through the contents API at the head commit of the default branch, never
from the checkout. Every value comes from the environment:
  EIP_REPO                <owner>/<repo> the issue lives in
  DEFAULT_BRANCH          default branch of EIP_REPO
  SERVER_URL              https://github.com (or the GitHub host of the run)
  EIP_DIR                 the EIP checkout outside the caller's checkout (for the EIP base policy)
  EIP_REPOSITORY, EIP_REF the EIP checkout, for the links to EIP's docs
  REVIEW_WORKFLOW         exact path of the review caller workflow (default .github/workflows/eip-review.yml)
  STATUS_ISSUE_URL        URL of the status issue, for the link back; empty in a dry run
  SECRET_PRESENT_<NAME>   "true" or "false" for each AI secret of the review workflow (azure-ai-key becomes
                          SECRET_PRESENT_AZURE_AI_KEY); the workflow sets them from expressions, never from a value
  DRY_RUN, EVENT_NAME     only schedule and workflow_dispatch publish; every other event is a dry run
  GITHUB_TOKEN, GITHUB_API_URL, GITHUB_OUTPUT, GITHUB_STEP_SUMMARY

Lines are split on "\\n" only after CRLF becomes LF; str.splitlines is never used.
"""
import argparse
import importlib.util
import json
import os
import re
import sys
import urllib.parse
from pathlib import Path

HERE = Path(__file__).resolve().parent


def _load(name, file_name):
    spec = importlib.util.spec_from_file_location(name, HERE / file_name)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


ctl = _load("eip_dashboard_controls", "eip_dashboard_controls.py")
setup_checks = _load("eip_dashboard_setup", "eip_dashboard_setup.py")
status = _load("eip_dashboard_issue", "eip-dashboard-issue.py")

DEFAULT_POLICY_PATH = ".github/eip/policy.yml"  # the policy-path default of eip-pr-review.yml
DEFAULT_ORG_POLICY_PATH = "eip/org-policy.yml"  # what an empty org-policy-path means in eip-pr-review.yml
BASE_POLICY = "review-host/policy/policy.yml"  # the EIP base policy, the lowest layer
DUPLICATE_MARKER = "<!-- eip-dashboard-controls-duplicate v1 -->"
LABEL_COLOUR = "0e8a16"
MAX_ALIASES = 100  # a policy file with more YAML aliases than this is not read
# The AI secrets of eip-pr-review.yml (its workflow_call secrets), in the order the workflow lists them.
AI_SECRETS = ("azure-ai-endpoint", "azure-ai-key", "azure-ai-deployment", "openai-api-key", "ai-api-key",
              "anthropic-api-key")
# The built-in lock bundles of the organisation policy (OrgPolicy.Presets in review-host/src/ReviewHost.Core/OrgPolicy.cs);
# a test checks that the two lists agree.
LOCK_PRESETS = {"security": ("secretScan", "plugins.SecretScan", "gate.advisoryOnly", "gate.failThreshold",
                             "gate.newFindingsOnly", "inlineSuppressions", "suppressions", "ai.allowedProviders",
                             "ai.allowedModels", "ai.allowedHosts", "ai.maxCostPerRun", "ai.autofix.enabled",
                             "ai.autofix.ciFiles", "paths.exclude")}
INPUTS = ("policy-path", "policy-source", "advisory-only", "publish-baseline", "org-policy-repo", "org-policy-ref",
          "org-policy-path")
WITH_KEY = re.compile(r"[ \t]*(" + "|".join(INPUTS) + r"):[ \t]*([^#\n]*?)[ \t]*(?:#[^\n]*)?", re.ASCII)
SECRET_LINE = re.compile(r"[ \t]*(" + "|".join(AI_SECRETS) + r"):[ \t]*\$\{\{[ \t]*secrets\.([A-Za-z_][A-Za-z0-9_]{0,63})"
                         r"[ \t]*\}\}[ \t]*(?:#[^\n]*)?", re.ASCII)
ON_LINE = re.compile(r"""(?:on|"on"|'on'):[ \t]*([^#\n]*?)[ \t]*(?:#[^\n]*)?""", re.ASCII)
DISPATCH_KEY = re.compile(r"( +)workflow_dispatch:[ \t]*(?:\{\}|null|~)?[ \t]*(?:#[^\n]*)?", re.ASCII)
SHA = re.compile(r"[0-9a-f]{40}", re.ASCII)


# ---------------------------------------------------------------- the review caller

def declares_dispatch(lines, skip):
    """True when the top-level `on:` of a workflow lists workflow_dispatch: `on: workflow_dispatch`, a flow list that
    holds it, or a `workflow_dispatch:` key directly under `on:`."""
    for index, line in enumerate(lines):
        match = ON_LINE.fullmatch(line) if index not in skip else None
        if not match:
            continue
        value = match.group(1)
        if value:
            items = value[1:-1].split(",") if value.startswith("[") and value.endswith("]") else [value]
            return "workflow_dispatch" in [item.strip(" \t'\"") for item in items]
        child = None
        for later in lines[index + 1:]:
            if not setup_checks._content(later):
                continue
            indent = setup_checks._indent(later)
            if indent == 0:
                return False
            child = indent if child is None else child
            hit = DISPATCH_KEY.fullmatch(later)
            if hit and len(hit.group(1)) == child:
                return True
        return False
    return False


def parse_review_caller(text, eip_repository):
    """What the first job that calls eip-pr-review.yml of eip_repository passes: its inputs (raw text) and the
    repository secret name it maps to each AI secret, and whether the workflow can be started by hand. None when no
    such job is found."""
    lines = setup_checks.split_lines(text)
    skip = setup_checks.block_scalar_lines(lines)
    for index, line in enumerate(lines):
        match = setup_checks.USES.fullmatch(line) if index not in skip else None
        if not match or match.group(2).lower() != eip_repository.lower() \
                or match.group(3) != setup_checks.REVIEW_WORKFLOW_FILE:
            continue
        column, inputs, secrets = line.index("uses:"), {}, {}
        for later_index in range(index + 1, len(lines)):
            later = lines[later_index]
            if later_index in skip or not setup_checks._content(later):
                continue
            if setup_checks._indent(later) < column or setup_checks.ANY_USES.match(later):
                break
            hit = WITH_KEY.fullmatch(later)
            if hit and hit.group(1) not in inputs:
                inputs[hit.group(1)] = setup_checks._unquote(hit.group(2))
            hit = SECRET_LINE.fullmatch(later)
            if hit and hit.group(1) not in secrets:
                secrets[hit.group(1)] = hit.group(2).upper()
        return {"inputs": inputs, "secrets": secrets, "dispatch": declares_dispatch(lines, skip)}
    return None


def policy_source(value):
    """The policy-source the caller sets: base when it is not set (the input's default), unknown for an expression or
    any other value this run cannot read."""
    if value is None or value == "":
        return "base"
    return value if value in ("base", "head", "head-fallback") else "unknown"


def advisory_input(value):
    """False only for a literal false; the input's default is true, and an expression counts as true (the safe side)."""
    return setup_checks._flag(value) is not False if value is not None else True


# ---------------------------------------------------------------- the policy

class PolicyError(Exception):
    pass


def load_yaml_map(text):
    """A YAML mapping, read with the safe loader; refused when it is not a mapping or has more than MAX_ALIASES aliases."""
    try:
        import yaml  # noqa: PLC0415 - optional: without PyYAML the policy is shown as unreadable
    except ImportError:
        raise PolicyError("no-yaml")
    try:
        aliases = sum(1 for event in yaml.parse(text) if isinstance(event, yaml.AliasEvent))
        if aliases > MAX_ALIASES:
            raise PolicyError("too-many-aliases")
        data = yaml.safe_load(text)
    except yaml.YAMLError:
        raise PolicyError("not-yaml")
    if data is None:
        return {}
    if not isinstance(data, dict):
        raise PolicyError("not-a-map")
    return data


def _string_keys(node):
    """The mapping with null values dropped, as the Review Host drops them; nested mappings are copied the same way."""
    return {str(k): (_string_keys(v) if isinstance(v, dict) else v) for k, v in node.items() if v is not None}


def merge(lower, upper):
    """Maps merge key by key; a scalar or a list in the higher layer replaces the lower value (OrgPolicy.Merge)."""
    out = dict(lower)
    for k, v in upper.items():
        out[k] = merge(out[k], v) if isinstance(out.get(k), dict) and isinstance(v, dict) else v
    return out


def remove_locked(node, segments):
    """Removes a locked key from the repository layer in any letter case; a value of the wrong shape on the way is
    removed whole (OrgPolicy.RemoveLocked)."""
    for k in [k for k in node if k.lower() == segments[0].lower()]:
        if len(segments) == 1 or not isinstance(node[k], dict):
            del node[k]
        else:
            remove_locked(node[k], segments[1:])


def org_locks(org):
    """(locked keys, the organisation layer without its lock keys); refuses what the Review Host refuses."""
    locked = []
    raw = org.pop("locked", None)
    if raw is not None:
        if not isinstance(raw, list):
            raise PolicyError("org-locked-unreadable")
        for item in raw:
            entry = item.strip() if isinstance(item, str) else ""
            if not entry or any(not s or s.strip() != s for s in entry.split(".")):
                raise PolicyError("org-locked-unreadable")
            if entry not in locked:
                locked.append(entry)
    presets = org.pop("lockPresets", None)
    if presets is not None:
        if not isinstance(presets, list):
            raise PolicyError("org-presets-unreadable")
        for item in presets:
            name = item.strip().lower() if isinstance(item, str) else None
            if name not in LOCK_PRESETS:
                raise PolicyError("org-presets-unreadable")
            locked += [k for k in LOCK_PRESETS[name] if k not in locked]
    org.pop("lockViolation", None)
    return locked, org


def effective_policy(base, org, repo):
    """(effective policy, locked keys) of the three layers: the EIP base policy, then the organisation policy (or None),
    then the repository policy with the keys the organisation locks removed."""
    base, repo = _string_keys(base), _string_keys(repo)
    locked, org_layer = org_locks(_string_keys(org)) if org is not None else ([], {})
    for key in locked:
        remove_locked(repo, key.split("."))
    return merge(merge(base, org_layer), repo), locked


def ai_facts(ai):
    """The ai section in the shape clean_facts reads. A key that no layer sets stays out, so clean_facts shows the
    Review Host's default; ai.deployment is another name for ai.model, and model wins when both are set."""
    if not isinstance(ai, dict):
        return ai
    out = {k: ai[k] for k in ("enabled", "provider", "allowedProviders", "allowedModels", "maxCostPerRun",
                              "costBudgetPerRun", "costCurrency") if k in ai}
    model = ai.get("model") if ai.get("model") is not None else ai.get("deployment")
    if model is not None:
        out["model"] = model

    def rate(name):
        value = ai.get(name)
        return isinstance(value, (int, float)) and not isinstance(value, bool) and value >= 0
    out["ratesSet"] = rate("costPerMillionInputTokens") and rate("costPerMillionOutputTokens")
    return out


def policy_facts(effective, locked, path, inputs):
    facts = {"readable": True, "path": path, "source": policy_source(inputs.get("policy-source")),
             "advisoryOnlyInput": advisory_input(inputs.get("advisory-only")), "locked": locked,
             "ai": ai_facts(effective.get("ai"))}
    for section in ("gate", "dashboard"):
        if section in effective:
            facts[section] = effective[section]
    return facts


def unreadable_policy(path, inputs, reason):
    return {"readable": False, "path": path, "source": policy_source(inputs.get("policy-source")),
            "advisoryOnlyInput": advisory_input(inputs.get("advisory-only")), "reason": reason}


def read_policy(gh, repo, head, inputs, eip_dir):
    """The policy facts at the head commit of the default branch. Anything that cannot be read makes the whole policy
    unreadable, so no setting is offered from a guess."""
    path = inputs.get("policy-path") or DEFAULT_POLICY_PATH
    if not ctl.POLICY_PATH.fullmatch(path) or ".." in path:
        return unreadable_policy(None, inputs, "policy-path-unreadable")
    try:
        with open(os.path.join(eip_dir, BASE_POLICY), encoding="utf-8") as handle:
            base = load_yaml_map(handle.read())
        repo_layer = load_yaml_map(setup_checks._file_text(gh, repo, path, head))
        org = None
        if inputs.get("org-policy-repo"):
            org_repo, org_ref = inputs["org-policy-repo"], inputs.get("org-policy-ref") or ""
            org_path = inputs.get("org-policy-path") or DEFAULT_ORG_POLICY_PATH
            if not (ctl.REPO.fullmatch(org_repo) and SHA.fullmatch(org_ref) and ctl.POLICY_PATH.fullmatch(org_path)
                    and ".." not in org_path and ".." not in org_repo):
                raise PolicyError("org-policy-inputs-unreadable")
            org = load_yaml_map(setup_checks._file_text(gh, org_repo, org_path, org_ref))
        effective, locked = effective_policy(base, org, repo_layer)
    except PolicyError as error:
        return unreadable_policy(path, inputs, str(error))
    except Exception:  # noqa: BLE001 - a file the token cannot read (missing, private, too large) is unreadable
        return unreadable_policy(path, inputs, "file-unreadable")
    return policy_facts(effective, locked, path, inputs)


# ---------------------------------------------------------------- facts

def releases(records):
    """(pinned release, latest release) as plain versions, from the setup part of the records document."""
    setup = setup_checks.clean_setup((records or {}).get("setup"))
    if setup is None:
        return None, None
    cur = setup_checks.currency(setup)
    return cur["running"], setup_checks.plain(cur["latest"]) if cur["latest"] else None


def secret_facts(caller, env):
    """Each AI secret the review caller passes: the repository secret name it maps and whether this run received a
    value for it (true or false from the workflow, never the value)."""
    out = []
    for name in AI_SECRETS:
        if name in (caller or {}).get("secrets", {}):
            flag = env.get("SECRET_PRESENT_" + name.upper().replace("-", "_"))
            out.append({"name": caller["secrets"][name], "present": {"true": True, "false": False}.get(flag)})
    return out


def status_issue(url):
    match = re.search(r"/issues/([0-9]{1,9})$", url or "")
    return int(match.group(1)) if match else None


def collect(gh, env, records):
    """The facts document. Nothing here fails the run: what cannot be read is unknown, and unknown offers no box."""
    repo, branch = env["EIP_REPO"], env.get("DEFAULT_BRANCH") or ""
    eip_repository = env.get("EIP_REPOSITORY") or ""
    workflow = env.get("REVIEW_WORKFLOW") or status.DEFAULT_REVIEW_WORKFLOW
    pinned, latest = releases(records)
    facts = {"repository": repo, "serverUrl": env.get("SERVER_URL"), "statusIssue": status_issue(env.get("STATUS_ISSUE_URL")),
             "eipDocs": {"repository": eip_repository, "ref": env.get("EIP_REF")},
             "actions": {"reviewDispatch": False, "publishBaseline": False, "appToken": False,
                         "latestRelease": latest, "pinnedRelease": pinned},
             "policy": unreadable_policy(None, {}, "no-review-caller"), "secrets": [], "head": None}
    try:
        data = gh.get_json("repos/%s/branches/%s" % (repo, urllib.parse.quote(branch, safe="")))
        head = data["commit"]["sha"]
        if not SHA.fullmatch(head):
            raise ValueError("not a commit SHA")
        facts["head"] = head
        caller = parse_review_caller(setup_checks._file_text(gh, repo, workflow, head), eip_repository)
    except Exception:  # noqa: BLE001
        facts["policy"] = unreadable_policy(None, {}, "review-caller-unreadable")
        return facts
    if caller is None:
        return facts
    inputs = caller["inputs"]
    facts["actions"]["reviewDispatch"] = caller["dispatch"]
    facts["actions"]["publishBaseline"] = setup_checks._flag(inputs.get("publish-baseline")) is True
    facts["policy"] = read_policy(gh, repo, head, inputs, env.get("EIP_DIR") or "")
    facts["secrets"] = secret_facts(caller, env)
    return facts


# ---------------------------------------------------------------- the issue

def owned(issues):
    """The controls issues the github-actions app created with the controls marker as their first line, oldest first."""
    return sorted((i for i in issues if ctl.is_controls_issue(i)), key=lambda i: i["number"])


def plan(issues, body):
    """What publish does, as (action, issue number or None) pairs. The body is edited only when it differs in more
    than its ticks."""
    mine = owned(issues)
    if not mine:
        return [("create", None)]
    chosen, steps = mine[0], []
    if chosen.get("state") != "open":
        steps.append(("reopen", chosen["number"]))
    if ctl.LABEL.casefold() not in [str(l.get("name", "")).casefold() for l in chosen.get("labels") or []]:
        steps.append(("label", chosen["number"]))
    if ctl.controls_key(chosen.get("body")) != ctl.controls_key(body):
        steps.append(("edit", chosen["number"]))
    return steps + [("duplicate", other["number"]) for other in mine[1:]]


def duplicate_comment(url):
    return ("%s\nThis issue repeats the EIP dashboard controls, which are kept on %s. EIP does not edit this issue and "
            "ignores ticks on it; close it when you like." % (DUPLICATE_MARKER, url))


def publish(gh, repo, body, notes):
    """Applies the plan; returns (issue URL, action)."""
    base = "/repos/" + repo
    issues = gh.pages(base + "/issues?state=all&sort=created&direction=asc&creator=" + urllib.parse.quote(status.BOT_LOGIN))
    code, _ = gh.request("GET", "%s/labels/%s" % (base, ctl.LABEL))
    if code == 404:
        gh.request("POST", base + "/labels", {"name": ctl.LABEL, "color": LABEL_COLOUR,
                                               "description": "Controls issue from EIP"})
    mine = owned(issues)
    chosen, action = (mine[0] if mine else None), "unchanged"
    for step, number in plan(issues, body):
        if step == "create":
            code, chosen = gh.request("POST", base + "/issues", {"title": ctl.TITLE, "body": body, "labels": [ctl.LABEL]})
            if code != 201 or not isinstance(chosen, dict):
                raise RuntimeError("creating the controls issue answered %s" % code)
            action = "created"
        elif step == "reopen":
            code, _ = gh.request("PATCH", "%s/issues/%d" % (base, number), {"state": "open", "state_reason": "reopened"})
            if code != 200:
                raise RuntimeError("reopening the controls issue answered %s" % code)
            action = "reopened"
        elif step == "label":
            code, _ = gh.request("POST", "%s/issues/%d/labels" % (base, number), {"labels": [ctl.LABEL]})
            if code != 200:
                raise RuntimeError("adding the label answered %s" % code)
            action = "updated" if action == "unchanged" else action
        elif step == "edit":
            code, _ = gh.request("PATCH", "%s/issues/%d" % (base, number), {"body": body})
            if code != 200:
                raise RuntimeError("editing the controls issue answered %s" % code)
            action = "updated" if action == "unchanged" else action
        elif step == "duplicate":
            comments = gh.pages("%s/issues/%d/comments" % (base, number))
            if not any((c.get("user") or {}).get("login") == status.BOT_LOGIN
                       and ctl.split_lines(c.get("body") or "")[0].strip() == DUPLICATE_MARKER for c in comments):
                gh.request("POST", "%s/issues/%d/comments" % (base, number), {"body": duplicate_comment(chosen["html_url"])})
            notes.append("Issue #%d repeats the controls issue; it is left open and not edited." % number)
    return chosen["html_url"], action


# ---------------------------------------------------------------- command line

def main(argv=None, env=None, gh=None):
    env = dict(os.environ if env is None else env)
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    sub = parser.add_subparsers(dest="command", required=True)
    c = sub.add_parser("collect")
    c.add_argument("--records", required=True, help="the records document that collect of eip-dashboard-issue.py wrote")
    c.add_argument("--out", required=True)
    p = sub.add_parser("publish")
    p.add_argument("--facts", required=True)
    p.add_argument("--body", required=True, help="where the rendered body is written")
    args = parser.parse_args(argv)
    if not status.REPO_PATTERN.match(env.get("EIP_REPO", "")):
        raise SystemExit("::error::EIP_REPO must look like owner/name")
    if args.command == "collect":
        if not re.fullmatch(status.BRANCH_PATTERN, env.get("DEFAULT_BRANCH", "")):
            raise SystemExit("::error::DEFAULT_BRANCH is missing or malformed")
        workflow = env.get("REVIEW_WORKFLOW") or status.DEFAULT_REVIEW_WORKFLOW
        if not status.REVIEW_WORKFLOW.fullmatch(workflow) or ".." in workflow:
            raise SystemExit("::error::review-workflow must be a workflow path such as .github/workflows/eip-review.yml")
        try:
            with open(args.records, encoding="utf-8") as handle:
                records = json.load(handle)
        except (OSError, ValueError):
            records = None
        facts = collect(gh or status.agg.GhClient(), env, records if isinstance(records, dict) else None)
        with open(args.out, "w", encoding="utf-8") as handle:
            json.dump(facts, handle, indent=2, sort_keys=True)
        print("controls facts read; policy readable: %s" % facts["policy"]["readable"])
        return 0
    with open(args.facts, encoding="utf-8") as handle:
        facts = json.load(handle)
    body = ctl.render_body(ctl.clean_facts(facts))
    with open(args.body, "w", encoding="utf-8") as handle:
        handle.write(body)
    outputs, summary = env.get("GITHUB_OUTPUT"), env.get("GITHUB_STEP_SUMMARY")
    dry = env.get("DRY_RUN") == "true" or env.get("EVENT_NAME") not in status.PUBLISHING_EVENTS
    if dry:
        status.append(summary, "## EIP dashboard controls issue (dry run, no issue written)\n\n" + body + "\n")
        return 0
    gh = gh or status.GitHub(env.get("GITHUB_TOKEN", ""), env.get("GITHUB_API_URL") or "https://api.github.com", "")
    notes = []
    url, action = publish(gh, env["EIP_REPO"], body, notes)
    status.append(outputs, "controls-issue-url=%s\n" % url)
    words = {"created": "Created", "reopened": "Reopened", "updated": "Updated",
             "unchanged": "Left unchanged (the controls did not change)"}
    status.append(summary, "## EIP dashboard controls issue\n\n%s [the controls issue](%s).\n\n%s\n" % (
        words[action], url, "".join("- %s\n" % n for n in notes)))
    print("%s %s" % (action, url))
    return 0


if __name__ == "__main__":
    sys.exit(main())
