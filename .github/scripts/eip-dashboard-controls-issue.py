#!/usr/bin/env python3
"""Builds and maintains the controls issue of the EIP dashboard for eip-dashboard-issue.yml with `controls: true`
(step 4, part 2, of docs/design/eip-dashboard-issue.md).

  collect  reads the facts that eip_dashboard_controls.py renders: the head commit of the default branch, the review
           caller workflow and its inputs at that commit, the effective policy at that commit (the EIP base policy, the
           organisation policy and the repository policy, merged as the Review Host merges them), which of the AI
           secrets the review caller passes are present (names and true or false only, never a value), the pinned and
           the latest EIP release (from the records document that collect of eip-dashboard-issue.py wrote) and the EIP
           commit whose docs the issue links to, and whether a workflow on the default branch calls the act workflow
           (eip-dashboard-controls.yml), which makes the boxes that start a workflow act
  publish  renders the body from the facts and finds or creates the one controls issue that the github-actions app
           owns (its first line is the controls marker); it edits the issue only when the body changes in more than
           its ticks, so a tick alone never causes an edit

Every file of the caller's repository is read through the contents API at the head commit of the default branch, never
from the checkout. Every value comes from the environment:
  EIP_REPO                <owner>/<repo> the issue lives in
  DEFAULT_BRANCH          default branch of EIP_REPO
  SERVER_URL              https://github.com (or the GitHub host of the run)
  EIP_DIR                 the EIP checkout outside the caller's checkout (for the EIP base policy, when the review
                          caller pins the same commit as EIP_REF; otherwise the base is read at the caller's pin)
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
MAX_NODES = 50000  # PolicyYamlBudget.MaxNodes: nodes of one layer once its aliases are expanded
MAX_DEPTH = 64  # PolicyYamlBudget.MaxDepth: the deepest nesting of one layer
# The top-level sections of the policy (PolicySchema.SectionNames in review-host/src/ReviewHost.Core/PolicySchema.cs);
# without an organisation policy the Review Host takes each one whole from the repository policy. A test checks the list.
SECTIONS = ("gate", "architecture", "paths", "secretScan", "customRules", "actionPinning", "testExpectation", "changedLineCoverage", "dependencyReview",
            "aiInventory", "portability", "prRisk", "suppressions", "inlineSuppressions", "ingest", "plugins", "ai", "persistence", "crossRepo", "businessContext",
            "prHygiene", "incidentFeedback", "review", "report", "dashboard", "templates")
# The AI secrets of eip-pr-review.yml (its workflow_call secrets), in the order the workflow lists them.
AI_SECRETS = ("azure-ai-endpoint", "azure-ai-key", "azure-ai-deployment", "openai-api-key", "ai-api-key",
              "anthropic-api-key")
# The built-in lock bundles of the organisation policy (OrgPolicy.Presets in review-host/src/ReviewHost.Core/OrgPolicy.cs);
# a test checks that the two lists agree.
LOCK_VIOLATION_MODES = ("warn", "block")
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
        start = index
        while start > 0:  # back to the job key, so `with:` and `secrets:` written before `uses:` are read too
            start -= 1
            if start not in skip and setup_checks._content(lines[start]) and setup_checks._indent(lines[start]) < column:
                break
        end = index + 1
        while end < len(lines) and (end in skip or not setup_checks._content(lines[end])
                                    or setup_checks._indent(lines[end]) >= column):
            end += 1
        for later_index in range(start + 1, end):
            later = lines[later_index]
            if later_index in skip or not setup_checks._content(later):
                continue
            if later_index != index and setup_checks.ANY_USES.match(later) and setup_checks._indent(later) == column:
                return None  # two calls in one job: not the fixed form
            hit = WITH_KEY.fullmatch(later)
            if hit and hit.group(1) not in inputs:
                inputs[hit.group(1)] = setup_checks._unquote(hit.group(2))
            hit = SECRET_LINE.fullmatch(later)
            if hit and hit.group(1) not in secrets:
                secrets[hit.group(1)] = hit.group(2).upper()
        ref = match.group(4)
        return {"inputs": inputs, "secrets": secrets, "dispatch": declares_dispatch(lines, skip),
                "sha": ref if SHA.fullmatch(ref) else None}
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


def check_budget(text, yaml):
    """Refuses a document over the Review Host's limits, counted exactly as PolicyYamlBudget counts them: every scalar
    (map keys included), map and list is one node, an alias adds the nodes and height of its anchor again, and the
    nesting may not go deeper than MAX_DEPTH. An alias inside its own anchor is refused."""
    anchors, frames, total = {}, [], 0  # frames: [anchor, total before, child height]

    def bubble(height):
        if frames and height > frames[-1][2]:
            frames[-1][2] = height

    def complete(anchor, nodes, height):
        if anchor:
            anchors[anchor] = (nodes, height)
        bubble(height)

    for event in yaml.parse(text, Loader=yaml.SafeLoader):
        if isinstance(event, yaml.DocumentStartEvent):
            anchors, frames, total = {}, [], 0
        elif isinstance(event, yaml.ScalarEvent):
            total += 1
            if total > MAX_NODES or len(frames) + 1 > MAX_DEPTH:
                raise PolicyError("too-complex")
            complete(event.anchor, 1, 1)
        elif isinstance(event, (yaml.MappingStartEvent, yaml.SequenceStartEvent)):
            total += 1
            if total > MAX_NODES or len(frames) + 1 > MAX_DEPTH:
                raise PolicyError("too-complex")
            frames.append([event.anchor, total - 1, 0])
        elif isinstance(event, (yaml.MappingEndEvent, yaml.SequenceEndEvent)):
            if frames:
                anchor, before, child = frames.pop()
                complete(anchor, total - before, 1 + child)
        elif isinstance(event, yaml.AliasEvent) and event.anchor:
            shape = anchors.get(event.anchor)
            if shape is None:
                if any(f[0] == event.anchor for f in frames):
                    raise PolicyError("too-complex")
                shape = (1, 1)
            total += shape[0]
            if total > MAX_NODES or len(frames) + shape[1] > MAX_DEPTH:
                raise PolicyError("too-complex")
            bubble(shape[1])


def load_yaml_map(text):
    """A YAML mapping, read with the safe loader; refused when it is not a mapping or is over the Review Host's size
    limits (PolicyYamlBudget)."""
    try:
        import yaml  # noqa: PLC0415 - optional: without PyYAML the policy is shown as unreadable
    except ImportError:
        raise PolicyError("no-yaml")
    try:
        check_budget(text, yaml)
        data = yaml.safe_load(text)
    except (yaml.YAMLError, RecursionError):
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


def effective_locks(locked):
    """The keys removed from the repository layer (OrgPolicyLayer.EffectiveLocks): every lock, and for a lock on
    prHygiene.<rule>.enabled also prHygiene.<rule>.mode, because a rule's mode wins over its enabled."""
    out = list(locked)
    for key in locked:
        parts = key.split(".")
        if len(parts) == 3 and parts[0].lower() == "prhygiene" and parts[2].lower() == "enabled":
            implied = f"{parts[0]}.{parts[1]}.mode"
            if implied.lower() not in (k.lower() for k in out):
                out.append(implied)
    return out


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
    mode = org.pop("lockViolation", None)
    if mode is not None and (not isinstance(mode, str) or mode.strip().lower() not in LOCK_VIOLATION_MODES):
        raise PolicyError("org-lock-violation-unreadable")  # a misspelt block is refused, never read as warn
    return locked, org


def overlay(base, repo):
    """The merge without an organisation policy (PolicyLoader.GetEffectivePolicyPath): the base, then each section that
    the repository policy sets taken whole from it, then its schemaVersion and any key outside the sections."""
    out = dict(base)
    for section in SECTIONS:
        if section in repo:  # null values are already dropped
            out[section] = repo[section]
    for k, v in repo.items():  # schemaVersion and keys outside the sections, which the loaders ignore
        if k not in SECTIONS:
            out[k] = v
    return out


def effective_policy(base, org, repo):
    """(effective policy, locked keys) as the Review Host builds it. Without an organisation policy (org is None) a
    section the repository policy sets replaces the base section whole. With one, the three layers merge key by key
    (OrgPolicy.Compose): the EIP base policy, the organisation policy, then the repository policy with the keys the
    organisation locks removed."""
    base, repo = _string_keys(base), _string_keys(repo)
    if org is None:
        return overlay(base, repo), []
    org = _string_keys(org)
    if not org:
        raise PolicyError("org-policy-empty")  # the Review Host refuses an empty organisation policy file
    locked, org_layer = org_locks(org)
    for key in effective_locks(locked):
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
    out["baseUrlSet"] = isinstance(ai.get("baseUrl"), str) and bool(ai["baseUrl"].strip())  # only whether, never the URL
    return out


def _layers(base, org):
    """The EIP base and organisation policy layers for the act job's check of a setting box, or None when they do not
    survive a JSON round trip unchanged (a YAML date, for example). Never written for the dashboard rebuild, whose facts
    are uploaded as an artefact: the organisation policy may live in a private repository."""
    doc = {"base": _string_keys(base), "org": None if org is None else _string_keys(org)}
    try:
        return doc if json.loads(json.dumps(doc)) == doc else None
    except (TypeError, ValueError):
        return None


def policy_facts(effective, locked, path, inputs, layers=None):
    """The policy part of the facts. orgPolicy says whether an organisation policy is in use, so the layers merge key by
    key; the act workflow reads it to decide whether a setting box may add a missing section to the policy file."""
    facts = {"readable": True, "path": path, "source": policy_source(inputs.get("policy-source")),
             "advisoryOnlyInput": advisory_input(inputs.get("advisory-only")), "locked": locked,
             "orgPolicy": bool(inputs.get("org-policy-repo")), "ai": ai_facts(effective.get("ai"))}
    for section in ("gate", "dashboard"):
        if section in effective:
            facts[section] = effective[section]
    if layers is not None:
        facts["layers"] = layers
    return facts


def unreadable_policy(path, inputs, reason):
    return {"readable": False, "path": path, "source": policy_source(inputs.get("policy-source")),
            "advisoryOnlyInput": advisory_input(inputs.get("advisory-only")), "reason": reason}


GH_NOT_FOUND = re.compile(r"gh: Not Found \(HTTP 404\)")  # the whole error text of `gh api` for a missing file


def _not_found(error):
    """True only when gh reported HTTP 404 Not Found and nothing else; a 404 inside another message is not it."""
    return GH_NOT_FOUND.fullmatch(str(error)) is not None


def read_base(gh, caller_sha, env):
    """The EIP base policy of the release the review caller pins: the local EIP checkout when it is that commit, else
    the file at the pinned commit through the contents API. A caller that pins no commit has no known base."""
    if not caller_sha:
        raise PolicyError("review-pin-not-a-commit")
    if caller_sha == env.get("EIP_REF"):
        with open(os.path.join(env.get("EIP_DIR") or "", BASE_POLICY), encoding="utf-8") as handle:
            return load_yaml_map(handle.read())
    return load_yaml_map(setup_checks._file_text(gh, env.get("EIP_REPOSITORY") or "", BASE_POLICY, caller_sha))


def read_policy(gh, repo, head, inputs, env, caller_sha=None, with_layers=False):
    """The policy facts at the head commit of the default branch. Anything that cannot be read makes the whole policy
    unreadable, so no setting is offered from a guess. A repository without a policy file has an empty layer, as in the
    Review Host."""
    path = inputs.get("policy-path") or DEFAULT_POLICY_PATH
    if not ctl.POLICY_PATH.fullmatch(path) or ".." in path:
        return unreadable_policy(None, inputs, "policy-path-unreadable")
    try:
        base = read_base(gh, caller_sha, env)
        try:
            repo_layer = load_yaml_map(setup_checks._file_text(gh, repo, path, head))
        except status.agg.AggregateError as error:
            if not _not_found(error):
                raise
            repo_layer = {}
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
    return policy_facts(effective, locked, path, inputs, _layers(base, org) if with_layers else None)


# ---------------------------------------------------------------- facts

def releases(records):
    """(pinned release, latest release) as plain versions, from the setup part of the records document."""
    setup = setup_checks.clean_setup((records or {}).get("setup"))
    if setup is None:
        return None, None
    cur = setup_checks.currency(setup)
    return cur["running"], setup_checks.plain(cur["latest"]) if cur["latest"] else None


CONTROLS_WORKFLOW_FILE = "eip-dashboard-controls.yml"  # the act workflow (step 4, part 3)


def acting(records):
    """True when a workflow file on the default branch calls the act workflow, eip-dashboard-controls.yml, of EIP: the
    version currency data of the same run lists every caller of an EIP workflow, so the act workflow needs no input of
    its own here. Every box acts: the boxes that start a workflow and every setting box."""
    setup = setup_checks.clean_setup((records or {}).get("setup"))
    return bool(setup) and any(c["workflow"] == CONTROLS_WORKFLOW_FILE for c in setup["callers"])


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


def templates_facts(records, env):
    """The `templates` facts: the release tag the controls caller passes as `eip-version` and what the newest review record
    says about the template files. The controls workflow knows its own input (EIP_CONTROLS_VERSION) and reads no review
    record; the dashboard rebuild reads the tag from the controls caller's file and the state from the newest record."""
    setup = setup_checks.clean_setup((records or {}).get("setup"))
    version = env.get("EIP_CONTROLS_VERSION") or (setup_checks.controls_version(setup) if setup else None)
    state = setup["templates"] if setup else {"state": "none", "files": []}
    return {"version": version, "state": state["state"], "files": state["files"]}


def collect(gh, env, records, with_layers=False):
    """The facts document. Nothing here fails the run: what cannot be read is unknown, and unknown offers no box.
    with_layers adds the EIP base and organisation policy layers, for the act job only (see _layers)."""
    repo, branch = env["EIP_REPO"], env.get("DEFAULT_BRANCH") or ""
    eip_repository = env.get("EIP_REPOSITORY") or ""
    workflow = env.get("REVIEW_WORKFLOW") or status.DEFAULT_REVIEW_WORKFLOW
    pinned, latest = releases(records)
    facts = {"repository": repo, "serverUrl": env.get("SERVER_URL"), "statusIssue": status_issue(env.get("STATUS_ISSUE_URL")),
             "eipDocs": {"repository": eip_repository, "ref": env.get("EIP_REF")},
             "actions": {"acting": acting(records), "reviewDispatch": False, "publishBaseline": False, "appToken": False,
                         "latestRelease": latest, "pinnedRelease": pinned},
             "policy": unreadable_policy(None, {}, "no-review-caller"), "secrets": [], "head": None,
             "templates": templates_facts(records, env)}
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
    facts["policy"] = read_policy(gh, repo, head, inputs, env, caller.get("sha"), with_layers)
    # whether the azure-ai-deployment secret is mapped, which decides the Azure OpenAI deployment ahead of ai.model
    facts["policy"]["deploymentSecret"] = "azure-ai-deployment" in caller["secrets"]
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

def write_new(path, text):
    """Writes a file that must not exist yet and is not a link (O_CREAT, O_EXCL and O_NOFOLLOW)."""
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0), 0o644)
    with os.fdopen(fd, "w", encoding="utf-8") as handle:
        handle.write(text)


def main(argv=None, env=None, gh=None):
    env = dict(os.environ if env is None else env)
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    sub = parser.add_subparsers(dest="command", required=True)
    c = sub.add_parser("collect")
    c.add_argument("--records", help="the records document that collect of eip-dashboard-issue.py wrote; the act "
                                     "workflow passes none: the one box that depends on it, the templates box, is "
                                     "checked there against the files themselves")
    c.add_argument("--out", required=True)
    c.add_argument("--with-layers", action="store_true",
                   help="also write the EIP base and organisation policy layers, for the act job's check of a setting "
                        "box; never for facts that are uploaded")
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
            with open(args.records or "", encoding="utf-8") as handle:
                records = json.load(handle)
        except (OSError, ValueError):
            records = None
        facts = collect(gh or status.agg.GhClient(), env, records if isinstance(records, dict) else None,
                        args.with_layers)
        write_new(args.out, json.dumps(facts, indent=2, sort_keys=True))
        print("controls facts read; policy readable: %s" % facts["policy"]["readable"])
        return 0
    with open(args.facts, encoding="utf-8") as handle:
        facts = json.load(handle)
    body = ctl.render_body(ctl.clean_facts(facts))
    write_new(args.body, body)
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
