"""Controls issue of the EIP dashboard: rendering and tamper check (step 4, part 1, of docs/design/eip-dashboard-issue.md).

  clean_facts      keeps only values of a fixed form from the facts that a later step reads (the default-branch policy,
                   the review caller, the EIP releases and which secrets are present); nothing else reaches the issue
  controls         the fixed list of boxes that the facts allow, as (control id, text) pairs
  render_body      the controls issue body: a hidden marker, the controls block of checkboxes, the current settings in
                   plain words, secrets shown only as present or missing, and a link back to the status issue
  parse_block      the control lines of a body, found between the block markers
  tamper_check     None when the control lines of the before and after bodies, tick state ignored, are exactly the block
                   that the current facts render; otherwise the reason code of the refusal
  sender_allowed   a person (type User) with write or admin permission; never a bot or an app
  newly_ticked     runs the tamper check, then returns the boxes that went from unticked to ticked in one edit (only
                   boxes the current facts render) and the one policy choice it may carry
  controls_key     the body with every tick cleared, so the rebuild edits the issue only when the controls change

The box `templates-sync` (Write the PR template and issue forms) is offered only when the controls caller passes the
`eip-version` input and the newest review record says the files that the `templates` policy section manages differ from
the policy. The controls workflow cannot read review records, so its tamper check also accepts the list with that one box
added, when the caller passes `eip-version` (see block_variants); the act job then checks again, against the files
themselves, that something differs.

This module acts on nothing: it reads no API and opens no pull request. The rebuild job (part 2,
eip-dashboard-controls-issue.py) reads the facts and renders the issue with it; the act workflow (part 3,
eip-dashboard-controls-act.py) runs the sender check, the tamper check and the tick transitions on each edit. Every parser normalises CRLF to LF and splits on "\\n" only; str.splitlines is never used,
because it also splits on \\r, \\x0b, \\x0c, \\x1c to \\x1e, \\x85, U+2028 and U+2029, so a forged control hidden behind one
of them would pass in one parser and be read as a line by another. Choices come only from fixed lists and from the
allow-lists of the default-branch policy, each value checked against a strict ASCII pattern; nothing typed in the issue
is ever a value. A release approval is never a box, and a secret is never set from the issue.
"""
import re

MARKER = "<!-- eip-dashboard-controls v1 -->"
TITLE = "EIP dashboard controls"
LABEL = "eip-dashboard-controls"
BLOCK_START = "<!-- eip-controls-start -->"
BLOCK_END = "<!-- eip-controls-end -->"
MAX_BYTES = 60000  # the status issue's budget, under the GitHub limit of 65,536 characters
MAX_PROVIDERS = 10
MAX_MODELS = 20
NAME = re.compile(r"[A-Za-z0-9](?:[A-Za-z0-9._:/]|-(?!-)){0,63}", re.ASCII)  # no "--", so it cannot end a comment
SECRET = re.compile(r"[A-Z][A-Z0-9_]{0,63}", re.ASCII)
VERSION = re.compile(r"(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})", re.ASCII)
REPO = re.compile(r"[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}", re.ASCII)
REF = re.compile(r"[A-Za-z0-9._/-]{1,255}", re.ASCII)
SERVER = re.compile(r"https://[A-Za-z0-9.-]{1,253}(:[0-9]{1,5})?", re.ASCII)
POLICY_PATH = re.compile(r"[A-Za-z0-9._-]{1,100}(/[A-Za-z0-9._-]{1,100}){0,9}\.ya?ml", re.ASCII)
CURRENCY = re.compile(r"[A-Z]{3}", re.ASCII)
AMOUNT_TEXT = re.compile(r"[0-9]{1,7}(\.[0-9]{1,6})?", re.ASCII)
CONTROL_ID = re.compile(r"[a-z]+(?:-[a-z]+)*(?:=" + NAME.pattern + r")?", re.ASCII)
CONTROL_LINE = re.compile(r"- \[( |x|X)\] ([ -~]+?) <!-- eip-control:(" + CONTROL_ID.pattern + r") -->", re.ASCII)
PROVIDERS = ("azure-openai", "openai", "openai-compatible", "anthropic", "ollama")  # docs/ai-providers.md
COST_PRESETS = ("0.10", "0.25", "0.50", "1.00")  # provisional hard cost stop presets: an open question of the design note
DEFAULT_CURRENCY = "USD"  # the host's default for ai.costCurrency (PolicyConfig.CostCurrency)
# The host's built-in defaults when no policy layer sets the key: AiConfig.Enabled, GateConfig.AdvisoryOnly,
# GateConfig.NewFindingsOnly, DashboardConfig.Details and AiConfig.CostBudgetPerRun.
DEFAULTS = {"ai.enabled": False, "gate.advisoryOnly": True, "gate.newFindingsOnly": False, "dashboard.details": True,
            "ai.costBudgetPerRun": 0.10}  # PolicyConfig.CostBudgetPerRun
MIN_DIFF_CHARS = 500  # the host keeps at least this many characters of the change (AICodeReviewPlugin)
REVIEW_DEPLOYMENTS = "https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/review-deployments"
GATE_DOCS = "docs/wiki/Adoption-2-Enforce.md#how-the-gate-works"
SOURCES = ("base", "head", "head-fallback", "unknown")
TEMPLATES_ID = "templates-sync"  # Write the PR template and issue forms
ACTION_IDS = ("rerun-health", "refresh-baseline", TEMPLATES_ID, "upgrade")
# The release tag form of the controls caller's `eip-version` input (the same form fetch-review-host.sh accepts).
TAG = re.compile(r"v(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})(-[0-9A-Za-z.]{1,40})?", re.ASCII)
# What the newest review record says about the files that the templates policy section manages (setup check states).
TEMPLATE_STATES = ("in-sync", "drifted", "missing", "unknown", "not-used", "none")
TEMPLATE_FILE_STATUSES = ("InSync", "Drifted", "Missing", "Unknown")
TEMPLATE_PATH = re.compile(r"(\.github/pull_request_template\.md|docs/pull_request_template\.md|pull_request_template\.md"
                           r"|\.github/ISSUE_TEMPLATE/(bug|feature|chore)\.yml)", re.ASCII | re.IGNORECASE)
TEMPLATE_REASONS = ("base-unavailable", "too-large", "no-required-section")
# The setting boxes that the act workflow turns into a one-change policy pull request (eip_dashboard_policy_edit.py):
# every one of them.
ACTING_SETTINGS = ("ai-enabled", "gate-advisory", "gate-new-findings-only", "dashboard-details", "ai-provider",
                   "ai-model", "ai-max-cost")
# Why a provider or model box is not offered: EIP cannot tell which provider serves which model, so it never proposes a
# combination it cannot check. The act workflow refuses with the same codes when the facts changed after the tick.
PAIRING_WORDS = {
    "provider-model-unchecked": "the policy names an AI model (`ai.model`), and EIP cannot tell whether that model "
                                "works with another provider; change the provider and the model together by pull "
                                "request",
    "provider-endpoint-unchecked": "the policy sets an endpoint (`ai.baseUrl`) for the current provider, and EIP "
                                   "cannot tell whether it works with another provider; change them together by pull "
                                   "request",
    "provider-needs-model": "the policy names no AI model, so reviews would use `gpt-4o`, the policy reader's default; "
                            "`anthropic` and `ollama` refuse to run without `ai.model`, and `openai-compatible` also "
                            "needs an endpoint (`ai.baseUrl`) and a model its gateway serves; set them together by pull "
                            "request",
    "model-provider-unchecked": "models are offered only when the policy sets the provider (`ai.provider`) and "
                                "`ai.allowedProviders` lists exactly that one provider, because EIP cannot tell which "
                                "provider serves each model in `ai.allowedModels`",
    "model-deployment-secret": "the review workflow passes the `azure-ai-deployment` secret, which decides the Azure "
                               "OpenAI deployment (the model) ahead of `ai.model`, so a change of `ai.model` would "
                               "change nothing; change the secret instead",
}
CONFIG_KEYS = {"ai-enabled": "ai.enabled", "ai-provider": "ai.provider", "ai-model": "ai.model",
               "ai-max-cost": "ai.maxCostPerRun", "gate-advisory": "gate.advisoryOnly",
               "gate-new-findings-only": "gate.newFindingsOnly", "dashboard-details": "dashboard.details"}
SOURCE_WORDS = {"head": "the pull request's own policy file (`policy-source: head`)",
                "head-fallback": "the pull request's own policy file when the base commit has none "
                                 "(`policy-source: head-fallback`)",
                "unknown": "a policy source that could not be read"}


def split_lines(text):
    """CRLF becomes LF, then the text is split on LF only."""
    return str(text).replace("\r\n", "\n").split("\n")


# ---------------------------------------------------------------- facts

def _bool(value):
    return value if isinstance(value, bool) else None


def _name(value):
    """A name of the strict form; a name with ".." (a path step up) is refused too."""
    return value if isinstance(value, str) and NAME.fullmatch(value) and ".." not in value else None


def _names(value, limit):
    """The names of a list that have the strict form, in order, without repeats in any letter case (the first spelling
    is kept); None when the value is not a list. A pattern entry such as `gpt-4o*` or `*` has no strict form, so it is
    dropped here and never offered."""
    if not isinstance(value, list):
        return None
    out = []
    for item in value:
        if _name(item) and item.lower() not in [o.lower() for o in out] and len(out) < limit:
            out.append(item)
    return out


def _is_locked(key, locked):
    """True when a lock entry is the key itself or a section above it, segment by segment, in any letter case: the rule
    of IsLocked in review-host/src/ReviewHost/PolicyOrigins.cs."""
    segments = key.lower().split(".")
    for entry in locked:
        parts = entry.lower().split(".")
        if len(parts) <= len(segments) and parts == segments[:len(parts)]:
            return True
    return False


def _amount(value):
    """A number from 0 to a million; a quoted number such as "0.10" counts as that number, so no box offers to write
    the same amount again."""
    if isinstance(value, str) and AMOUNT_TEXT.fullmatch(value.strip()):
        value = float(value.strip())
    if isinstance(value, bool) or not isinstance(value, (int, float)) or not 0 <= value <= 10 ** 6:
        return None
    return float(value)


def _dict(value):
    return value if isinstance(value, dict) else {}


def _match(value, pattern):
    return value if isinstance(value, str) and pattern.fullmatch(value) else None


def _issue_number(value):
    return value if isinstance(value, int) and not isinstance(value, bool) and 1 <= value <= 10 ** 9 else None


def _clean_secrets(value):
    """At most 10 secrets, each a name of the strict form and whether it is present; never a value."""
    out = []
    for entry in value if isinstance(value, list) else []:
        name = _match(_dict(entry).get("name"), SECRET)
        if name and len(out) < 10 and name not in [s["name"] for s in out]:
            out.append({"name": name, "present": _bool(entry.get("present"))})
    return out


def _clean_actions(actions):
    return {"acting": actions.get("acting") is True,
            "reviewDispatch": actions.get("reviewDispatch") is True,
            "publishBaseline": actions.get("publishBaseline") is True,
            "appToken": actions.get("appToken") is True,
            "latestRelease": _match(actions.get("latestRelease"), VERSION),
            "pinnedRelease": _match(actions.get("pinnedRelease"), VERSION)}


def _provider(value):
    """A provider name EIP knows, in lower case, or None."""
    return value.lower() if isinstance(value, str) and value.lower() in PROVIDERS else None


def _clean_providers(value):
    names = _names(value, MAX_PROVIDERS)
    return None if names is None else [p for p in (_provider(n) for n in names) if p]


def _currency(ai):
    """The cost currency in upper case, as the host reads it; USD, the host's default, when the key is missing or
    blank."""
    value = ai.get("costCurrency")
    if "costCurrency" not in ai or (isinstance(value, str) and not value.strip()):
        return DEFAULT_CURRENCY
    return _match(value.strip().upper(), CURRENCY) if isinstance(value, str) else None


def _budget(ai, defaults):
    """ai.costBudgetPerRun: its value, the host default when the key is missing, or None when it cannot be read."""
    if "costBudgetPerRun" not in ai:
        defaults.append("ai.costBudgetPerRun")
        return DEFAULTS["ai.costBudgetPerRun"]
    return _amount(ai["costBudgetPerRun"])


def _flag(section, key, path, defaults):
    """A boolean setting: its value, the host default (recorded in defaults) when the key is missing, or None when it is
    there but cannot be read."""
    if section is not None and not isinstance(section, dict):
        return None
    if section is None or key not in section:
        defaults.append(path)
        return DEFAULTS[path]
    return _bool(section[key])


def _clean_ai(raw, defaults):
    """The ai section. A section that is there but is not a mapping cannot be read: every value is None or empty, so
    nothing about AI is offered."""
    enabled = _flag(raw, "enabled", "ai.enabled", defaults)
    if raw is not None and not isinstance(raw, dict):
        return {"enabled": enabled, "provider": None, "model": None, "allowedProviders": None, "allowedModels": None,
                "maxCostPerRun": None, "costBudgetPerRun": None, "ratesSet": False, "costCurrency": None,
                "baseUrlSet": False}
    ai = raw or {}
    return {"enabled": enabled, "provider": _provider(ai.get("provider")),
            "model": _name(ai.get("model")), "allowedProviders": _clean_providers(ai.get("allowedProviders")),
            "allowedModels": _names(ai.get("allowedModels"), MAX_MODELS),
            "maxCostPerRun": _amount(ai.get("maxCostPerRun")), "costBudgetPerRun": _budget(ai, defaults),
            "ratesSet": ai.get("ratesSet") is True, "costCurrency": _currency(ai),
            "baseUrlSet": ai.get("baseUrlSet") is True}


def _clean_path(value):
    path = _match(value, POLICY_PATH)
    return path if path and ".." not in path else None


def _clean_policy(policy):
    gate, dashboard, defaults = policy.get("gate"), policy.get("dashboard"), []
    return {"readable": policy.get("readable") is True, "path": _clean_path(policy.get("path")),
            "source": policy.get("source") if policy.get("source") in SOURCES else "unknown",
            "advisoryOnlyInput": policy.get("advisoryOnlyInput") is not False,  # the input's default is true
            "deploymentSecret": policy.get("deploymentSecret") is True,  # the review caller maps azure-ai-deployment
            "locked": _names(policy.get("locked"), 200) or [],
            "ai": _clean_ai(policy.get("ai"), defaults),
            "gate": {"advisoryOnly": _flag(gate, "advisoryOnly", "gate.advisoryOnly", defaults),
                     "newFindingsOnly": _flag(gate, "newFindingsOnly", "gate.newFindingsOnly", defaults)},
            "dashboard": {"details": _flag(dashboard, "details", "dashboard.details", defaults)},
            "defaults": defaults}


def _clean_docs(docs):
    """The EIP repository and commit whose docs the issue links to, or None."""
    repo, ref = _match(docs.get("repository"), REPO), _match(docs.get("ref"), REF)
    return {"repository": repo, "ref": ref} if repo and ref and ".." not in ref else None


def clean_templates(value):
    """The template facts: the release tag the controls caller passes as `eip-version` (None when it passes none), and what
    the newest review record says about the files (a state, and for each file its path, source and status; at most 6
    files, each path one of the places the Review Host writes). Anything else becomes None or is dropped."""
    value = _dict(value)
    state = value.get("state") if value.get("state") in TEMPLATE_STATES else "none"
    files = []
    for entry in value.get("files") if isinstance(value.get("files"), list) else []:
        entry = _dict(entry)
        path = _match(entry.get("path"), TEMPLATE_PATH)
        if path and len(files) < 6 and path not in [f["path"] for f in files]:
            files.append({"path": path, "source": "repo-file" if entry.get("source") == "repo-file" else "policy",
                          "status": entry.get("status") if entry.get("status") in TEMPLATE_FILE_STATUSES else "Unknown",
                          "reason": entry.get("reason") if entry.get("reason") in TEMPLATE_REASONS else None})
    return {"version": _match(value.get("version"), TAG), "state": state, "files": files}


def clean_facts(facts):
    """The facts with only values of a fixed form; anything else becomes None (shown as unknown, never offered).

    The facts hold the effective policy of the default branch, every layer merged. Whoever builds them must:
    - expand the organisation policy's `lockPresets` into `locked` (as OrgPolicyDocument.Locked in
      review-host/src/ReviewHost.Core/OrgPolicy.cs does), because only `locked` is read here;
    - map `ai.deployment` to `model` (the host treats it as another name for `ai.model`; `model` wins when both are set);
    - leave out a key that no layer sets: a missing `ai.enabled`, `gate.advisoryOnly`, `gate.newFindingsOnly` or
      `dashboard.details` takes the host's default (listed in "defaults" and shown as "the default"), and a missing
      `ai.costCurrency` is USD. A key that is set but cannot be read is None and is never offered."""
    facts = _dict(facts)
    return {"repository": _match(facts.get("repository"), REPO), "serverUrl": _match(facts.get("serverUrl"), SERVER),
            "statusIssue": _issue_number(facts.get("statusIssue")), "eipDocs": _clean_docs(_dict(facts.get("eipDocs"))),
            "actions": _clean_actions(_dict(facts.get("actions"))),
            "policy": _clean_policy(_dict(facts.get("policy"))),
            "templates": clean_templates(facts.get("templates")),
            "secrets": _clean_secrets(facts.get("secrets"))}


# ---------------------------------------------------------------- controls

def _newer(latest, pinned):
    if latest is None:
        return False
    return pinned is None or tuple(int(p) for p in latest.split(".")) > tuple(int(p) for p in pinned.split("."))


TEMPLATES_TITLE = "Write the PR template and issue forms"
TEMPLATES_TEXT = (TEMPLATES_TITLE + ": opens a pull request that adds or updates the pull request template and the issue "
                  "forms that the policy's `templates` section describes, so that the files match it, for you to review "
                  "and merge. The repository's own template (`templates.pullRequest.source: repo-file`) is never written.")


def templates_capable(facts):
    """True when the controls caller passes the `eip-version` input, so the act job can fetch the Review Host of that
    release. Without it the box is never offered."""
    return facts["templates"]["version"] is not None


def templates_offered(facts):
    """True when the box is offered: the caller passes `eip-version` and the newest review record says that the files
    drift from the policy (`drifted`, or `missing`)."""
    return templates_capable(facts) and facts["templates"]["state"] in ("drifted", "missing")


def action_controls(facts, force_templates=False):
    """The boxes that start an existing workflow or open a pull request of files, each shown only when the facts allow it.
    force_templates adds the templates box whenever the caller passes `eip-version`, whatever the record says (see
    block_variants)."""
    actions = facts["actions"]
    out = [("rerun-health", "Rebuild the dashboard now: starts the dashboard issue workflow, which refreshes both issues.")]
    if actions["reviewDispatch"] and actions["publishBaseline"]:
        out.append(("refresh-baseline", "Refresh the baseline: starts the review workflow on the default branch, which "
                                        "reviews its newest commit and publishes a new baseline (the findings that "
                                        "already exist there, so pull requests are judged on new findings)."))
    if templates_offered(facts) or (force_templates and templates_capable(facts)):
        out.append((TEMPLATES_ID, TEMPLATES_TEXT))
    if actions["appToken"] and _newer(actions["latestRelease"], actions["pinnedRelease"]):
        out.append(("upgrade", "Upgrade EIP to %s, the latest release: opens a pull request that moves every EIP pin "
                               "to it, for you to review and merge." % actions["latestRelease"]))
    return out


def _on_off(key, current, on_text, off_text):
    """The box for the one state that is not the current one; none when the current state cannot be read, so no box
    ever changes nothing."""
    if current is None:
        return []
    return [("%s=off" % key, off_text)] if current else [("%s=on" % key, on_text)]


def config_offered(facts):
    """True when ticks may propose policy changes: the policy was read and pull requests are judged by the base
    branch's policy, so a change takes effect only after a person merges it."""
    policy = facts["policy"]
    return policy["readable"] and policy["path"] is not None and policy["source"] == "base"


# The providers that cannot run on the policy reader's default model (`gpt-4o`) alone: `anthropic` and `ollama` refuse
# to run without `ai.model` (ModelProblem in review-host/src/ReviewHost.Plugins.AI/Providers/AiClientFactory.cs), and
# `openai-compatible` also needs an endpoint (`ai.baseUrl`, GetProviderWarnings there) and a model its gateway serves.
NEEDS_MODEL = ("anthropic", "ollama", "openai-compatible")


def pairing_problem(facts, control, target=None):
    """The code of PAIRING_WORDS that keeps a provider or model box (for target, when given) from being offered, or
    None."""
    policy, ai = facts["policy"], facts["policy"]["ai"]
    if control == "ai-provider":
        if ai["model"] is not None:
            return "provider-model-unchecked"
        if ai["baseUrlSet"]:
            return "provider-endpoint-unchecked"
        if target in NEEDS_MODEL:
            return "provider-needs-model"
    if control == "ai-model":
        allowed = [p.lower() for p in ai["allowedProviders"] or []]
        if ai["provider"] is None or allowed != [ai["provider"]]:
            return "model-provider-unchecked"
        if ai["provider"] == "azure-openai" and policy["deploymentSecret"]:
            return "model-deployment-secret"
    return None


def _list_choices(key, names, current, text):
    """One box per name of an allow-list other than the current value, compared in any letter case. Pattern entries
    never get here: clean_facts drops them."""
    return [("%s=%s" % (key, name), text % name) for name in names or [] if name.lower() != (current or "").lower()]


def _cost_choices(ai):
    """The hard cost stop presets other than the current value, only when both token rates and the currency are set."""
    if not (ai["ratesSet"] and ai["costCurrency"]):
        return []
    current = ai["maxCostPerRun"]
    return [("ai-max-cost=%s" % preset, "Stop AI review at %s %s per run: no AI call is made when its estimated cost "
                                        "would take the run over this amount." % (preset, ai["costCurrency"]))
            for preset in COST_PRESETS if current is None or abs(float(preset) - current) > 1e-9]


def config_controls(facts):
    """The boxes that each open a pull request with one change to the policy file. Locked keys are never offered."""
    if not config_offered(facts):
        return []
    policy, ai = facts["policy"], facts["policy"]["ai"]
    out = _on_off("ai-enabled", ai["enabled"],
                  "Turn AI review on: the next reviews also ask the AI model for advisory findings, which never block "
                  "a merge.",
                  "Turn AI review off: the next reviews make no AI call and cost nothing.")
    if not pairing_problem(facts, "ai-provider"):
        providers = [p for p in ai["allowedProviders"] or [] if not pairing_problem(facts, "ai-provider", p)]
        out += _list_choices("ai-provider", providers, ai["provider"],
                             "Use the AI provider `%s` (allowed by the policy's `ai.allowedProviders` list).")
    if not pairing_problem(facts, "ai-model"):
        out += _list_choices("ai-model", ai["allowedModels"], ai["model"],
                             "Use the AI model `%s` (allowed by the policy's `ai.allowedModels` list).")
    out += _cost_choices(ai)
    out += _on_off("gate-advisory", policy["gate"]["advisoryOnly"],
                   "Make the EIP check advisory: findings are reported but never block a merge.",
                   _gating_text(facts))
    out += _on_off("gate-new-findings-only", policy["gate"]["newFindingsOnly"],
                   "Gate only on new findings: findings already in the baseline of the default branch do not block.",
                   "Gate on every active finding, new or already in the baseline.")
    out += _on_off("dashboard-details", policy["dashboard"]["details"],
                   "Put finding details (rule, file and line) in the dashboard record of each review.",
                   "Leave finding details out of the dashboard record; it keeps counts only.")
    return [(cid, text) for cid, text in out if not _is_locked(CONFIG_KEYS[cid.split("=")[0]], policy["locked"])]


def _gating_text(facts):
    """The gating box: names the fail threshold key, links to where the gate is defined, and says when the caller's
    advisory-only input still keeps the run advisory."""
    docs = facts["eipDocs"]
    key = "`gate.failThreshold`"
    if docs:
        key = "[%s](%s/%s/blob/%s/%s)" % (key, facts["serverUrl"] or "https://github.com", docs["repository"],
                                          docs["ref"], GATE_DOCS)
    text = ("Make the EIP check gating: a finding at or above the policy's fail threshold (%s, a severity from Info, "
            "the lowest, to Blocker, the highest) blocks a merge" % key)
    if facts["policy"]["advisoryOnlyInput"]:
        text += " (only once the review caller's `advisory-only` input is false)"
    return text + "."


def controls(facts, force_templates=False):
    """Every box the facts allow, in a fixed order: the workflow boxes, then the policy boxes."""
    return action_controls(facts, force_templates) + config_controls(facts)


def control_line(cid, text, ticked=False):
    return "- [%s] %s <!-- eip-control:%s -->" % ("x" if ticked else " ", text, cid)


def render_block(facts, force_templates=False):
    """The lines between the block markers, every box unticked."""
    return [control_line(cid, text) for cid, text in controls(facts, force_templates)]


def block_variants(facts):
    """The control blocks that the tamper check accepts, ticks ignored: the list the facts render, and, when the caller
    passes `eip-version` but the facts do not say that the files drift, the same list with the templates box added in
    its place. The controls workflow reads no review record, so it cannot tell which of the two the rebuild drew; it
    accepts both, and no other line. The act job then checks against the files themselves that something differs."""
    variants = [render_block(facts)]
    if templates_capable(facts) and not templates_offered(facts):
        variants.append(render_block(facts, force_templates=True))
    return variants


# ---------------------------------------------------------------- body

def _value(value, unknown="not set"):
    if value is None:
        return unknown
    if isinstance(value, bool):
        return "on" if value else "off"
    return "`%s`" % value


def _flag_value(policy, path, value):
    if value is None:
        return "unknown (the value could not be read)"
    return _value(value) + (" (the default)" if path in policy["defaults"] else "")


def _money(amount, currency, zero):
    if amount is None or not currency:
        return None
    return "0.00 %s (%s)" % (currency, zero) if amount == 0 else "%.2f %s" % (amount, currency)


def settings_lines(facts):
    """The current policy of the default branch in plain words, one line per setting. No box here."""
    policy, ai = facts["policy"], facts["policy"]["ai"]
    if not policy["readable"] or policy["path"] is None:
        return ["The policy file on the default branch could not be read, so no setting can be changed from here."]
    def lock(key):
        return " Locked by the organisation policy, so it cannot be changed here." if _is_locked(key, policy["locked"]) else ""
    cost = _money(ai["maxCostPerRun"], ai["costCurrency"], "no AI call is made") or "no limit set"
    budget = _money(ai["costBudgetPerRun"], ai["costCurrency"],
                    "the change sent is cut to its first %d characters" % MIN_DIFF_CHARS)
    budget = "unknown (the value could not be read)" if budget is None else budget + (
        " (the default)" if "ai.costBudgetPerRun" in policy["defaults"] else "")
    lines = ["Read from `%s` on the default branch." % policy["path"], "",
             "- AI review (advisory findings from an AI model): %s.%s" % (
                 _flag_value(policy, "ai.enabled", ai["enabled"]), lock("ai.enabled")),
             "- AI provider: %s.%s" % (_value(ai["provider"]), lock("ai.provider")),
             "- AI model: %s.%s" % (_value(ai["model"]), lock("ai.model")),
             "- Hard cost stop per run (`ai.maxCostPerRun`; no AI call is made once a run would cost more than this): "
             "%s.%s" % (cost, lock("ai.maxCostPerRun")),
             "- AI input budget per request (`ai.costBudgetPerRun`): a large change is shortened before it is sent so "
             "one request's estimated cost stays under this amount: %s. Shown only; it cannot be changed here." % budget,
             "- EIP check advisory, never blocking (`gate.advisoryOnly`): %s.%s" % (
                 _flag_value(policy, "gate.advisoryOnly", policy["gate"]["advisoryOnly"]), lock("gate.advisoryOnly")),
             "- Gate only on new findings (`gate.newFindingsOnly`): %s.%s" % (
                 _flag_value(policy, "gate.newFindingsOnly", policy["gate"]["newFindingsOnly"]), lock("gate.newFindingsOnly")),
             "- Finding details in the dashboard record (`dashboard.details`): %s.%s" % (
                 _flag_value(policy, "dashboard.details", policy["dashboard"]["details"]), lock("dashboard.details"))]
    if ai["allowedModels"] is None:
        lines.append("- The policy has no `ai.allowedModels` list (no model restriction), so no model is offered.")
    for control, what in (("ai-provider", "No provider is offered"), ("ai-model", "No model is offered")):
        code = pairing_problem(facts, control)
        if code and not (control == "ai-model" and ai["allowedModels"] is None) \
                and not (control == "ai-provider" and not ai["allowedProviders"]):
            lines.append("- %s: %s (%s)." % (what, PAIRING_WORDS[code], code))
    held = [p for p in ai["allowedProviders"] or [] if p != ai["provider"]
            and pairing_problem(facts, "ai-provider", p) == "provider-needs-model"]
    if held and not pairing_problem(facts, "ai-provider"):
        lines.append("- Not offered: %s, because %s (provider-needs-model)." % (
            ", ".join("`%s`" % p for p in held), PAIRING_WORDS["provider-needs-model"]))
    lines.append(templates_line(facts))
    if policy["advisoryOnlyInput"]:
        lines.append("- The review caller sets the `advisory-only` workflow input (default true), which keeps every "
                     "run advisory whatever the policy says; a box here cannot change it.")
    if policy["source"] != "base":
        lines += ["", "No setting is offered, because pull requests are reviewed under %s: a change would review "
                      "itself. Set `policy-source: base` in the review caller to change settings from here."
                  % SOURCE_WORDS[policy["source"]]]
    return lines


TEMPLATE_STATE_WORDS = {
    "in-sync": "the files match the policy",
    "drifted": "at least one file differs from what the policy renders",
    "missing": "at least one file is missing",
    "unknown": "the newest review could not compare the files with the policy",
    "not-used": "the policy has no `templates` section, so nothing is compared",
    "none": "no review record with a template result was read"}


def templates_line(facts):
    """The PR template and issue forms in plain words: what the newest review record says, and whether the box is
    offered and why not."""
    templates = facts["templates"]
    line = "- PR template and issue forms (the `templates` policy section): %s." % TEMPLATE_STATE_WORDS[templates["state"]]
    if templates_offered(facts):
        return line + " The box \"%s\" is offered." % TEMPLATES_TITLE
    if not templates_capable(facts):
        return line + (" The box \"%s\" is not offered, because the controls caller does not pass the `eip-version` "
                       "input (the release tag of `eip-ref`), which the workflow needs to fetch the Review Host that "
                       "writes the files." % TEMPLATES_TITLE)
    return line + " The box \"%s\" is offered when they differ." % TEMPLATES_TITLE


def _secret_lines(facts, settings_url):
    if not facts["secrets"]:
        return []
    where = ("the [repository's secrets settings](%s)" % settings_url if settings_url
             else "the repository's secrets settings (Settings, then Secrets and variables, then Actions)")
    lines = ["### Secrets", "", "Secrets such as AI keys and endpoints are never set from this issue. Each is shown as "
             "present or missing only; add or change them in %s." % where, ""]
    words = {True: "present", False: "missing, or not passed to the dashboard workflow", None: "unknown (could not be read)"}
    lines += ["- `%s`: %s" % (s["name"], words[s["present"]]) for s in facts["secrets"]]
    return lines + [""]


def render_body(facts):
    """The controls issue body for clean facts. The controls block holds only the boxes of controls(facts)."""
    server = facts["serverUrl"] or "https://github.com"
    base = "%s/%s" % (server, facts["repository"]) if facts["repository"] else None
    status = ("the [EIP dashboard status issue](%s/issues/%d)" % (base, facts["statusIssue"])
              if facts["statusIssue"] and base else "the EIP dashboard status issue")
    acting = facts["actions"]["acting"]
    if not acting:
        not_acting = ["**No workflow acts on these boxes yet; ticking one does nothing.**", ""]
    else:
        not_acting = []
    start = ("Tick a box to start one action; EIP replies on this issue with a link to what it started."
             if acting else "Once a workflow acts on them, ticking a box will start one action.")
    lines = [MARKER, ""] + not_acting + [
             "These are the controls of EIP (Engineering Intelligence Platform), the code review and governance checks "
             "that run on this repository's pull requests. " + start + " Each tick only starts an existing workflow or opens a pull request for a "
             "person to review and merge; nothing here changes the repository by itself. Only people with write or "
             "admin access count; ticks by bots and apps are ignored. Scores and findings are on %s." % status, "",
             "A setting box opens a pull request that changes that one setting in the policy file and adds a small "
             "record of the tick, and nothing else. Pull requests are reviewed under the default branch's policy, so "
             "the change takes effect only after a person merges it; EIP never merges or approves it. Tick one setting "
             "at a time.", "",
             "Release approvals are never a box here: approve a release on its run's [Review deployments](%s) page." %
             REVIEW_DEPLOYMENTS, "",
             "## Controls", "", BLOCK_START] + render_block(facts) + [BLOCK_END, "",
             "When the controls change (for example, a new EIP release appears), the next rebuild redraws this list and "
             "clears every tick. A tick on a list that no longer matches the current data is refused.", "",
             "## Current settings", ""] + settings_lines(facts) + [""]
    lines += _secret_lines(facts, base + "/settings/secrets/actions" if base else None)
    body = "\n".join(lines)
    if len(body.encode("utf-8")) > MAX_BYTES:  # bounded by the list caps; a guard, never expected
        raise ValueError("the controls issue body is larger than %d bytes" % MAX_BYTES)
    return body


# ---------------------------------------------------------------- reading an edit

def is_controls_issue(issue):
    """True for an issue that the github-actions app opened with the controls marker as its first line."""
    user = (issue or {}).get("user") or {}
    if "pull_request" in (issue or {}) or user.get("login") != "github-actions[bot]" or user.get("type") != "Bot":
        return False
    return split_lines((issue or {}).get("body") or "")[0].strip() == MARKER


def parse_block(body):
    """(lines of the block, or None when the body has not exactly one well-formed block, and the count of control
    markers outside it)."""
    text = body if isinstance(body, str) else ""
    lines = split_lines(text)
    starts = [i for i, line in enumerate(lines) if line == BLOCK_START]
    ends = [i for i, line in enumerate(lines) if line == BLOCK_END]
    outside = sum(line.count("<!-- eip-control:") for i, line in enumerate(lines)
                  if not (starts and ends and starts[0] < i < ends[0]))
    # a block marker anywhere else, even inside another line, makes the body ambiguous
    if len(starts) != 1 or len(ends) != 1 or starts[0] > ends[0] \
            or text.count(BLOCK_START) != 1 or text.count(BLOCK_END) != 1:
        return None, outside
    return lines[starts[0] + 1:ends[0]], outside


def _untick(line):
    """The line with its tick cleared; only the box at the start of a control line is touched."""
    return "- [ ] " + line[6:] if line.startswith(("- [x] ", "- [X] ")) else line


def tamper_check(before, after, facts):
    """None when both bodies hold exactly the rendered block, ticks ignored; else a reason code."""
    expected = block_variants(facts)
    for name, body in (("before", before), ("after", after)):
        block, outside = parse_block(body)
        if block is None:
            return "block-missing-" + name
        if outside:
            return "control-outside-block-" + name
        if [_untick(line) for line in block] not in expected:
            return "block-mismatch-" + name
    return None


def ticks(body):
    """{control id: ticked} of the block's control lines (printable ASCII only, so a line with another separator in it
    is no control line); an id that appears twice counts as unticked."""
    block, _ = parse_block(body)
    out, seen = {}, set()
    for line in block or []:
        match = CONTROL_LINE.fullmatch(line)
        if match:
            cid = match.group(3)
            out[cid] = match.group(1) != " " and cid not in seen
            seen.add(cid)
    return out


def newly_ticked(before, after, facts):
    """(workflow control ids, policy choice id or None, reason code or None) for one edit. The tamper check runs first
    and its reason code refuses the whole edit; only ids that controls(facts) renders count. A box that was already
    ticked, or that a person unticks, does nothing. One edit carries at most one policy choice, so each tick makes at
    most one one-change policy pull request; an edit with more is refused whole."""
    code = tamper_check(before, after, facts)
    if code:
        return [], None, code
    allowed = set(cid for cid, _ in controls(facts, force_templates=True))
    old, new = ticks(before), ticks(after)
    turned = [cid for cid, ticked in new.items() if ticked and not old.get(cid, False) and cid in allowed]
    workflow = [cid for cid in turned if cid in ACTION_IDS]
    config = [cid for cid in turned if cid.split("=")[0] in CONFIG_KEYS]
    if len(config) > 1:
        return [], None, "more-than-one-setting"
    return workflow, (config[0] if config else None), None


def sender_allowed(sender, permission):
    """A person, never a bot or an app, with write or admin permission (the maintain role reports write)."""
    return isinstance(sender, dict) and sender.get("type") == "User" and permission in ("write", "admin")


def controls_key(body):
    """The body with every tick cleared, for change detection: a tick alone is not a change of the controls."""
    return "\n".join(_untick(line).rstrip() for line in split_lines(body or "")).strip()


REFUSAL_WORDS = {
    "block-missing-before": "the controls list was missing or repeated before the edit",
    "block-missing-after": "the controls list was missing or repeated after the edit",
    "control-outside-block-before": "a control line stood outside the controls list before the edit",
    "control-outside-block-after": "a control line stood outside the controls list after the edit",
    "block-mismatch-before": "the controls list before the edit did not match the current data",
    "block-mismatch-after": "the controls list after the edit did not match the current data",
    "more-than-one-setting": "the edit ticked more than one setting; tick one setting at a time",
    "sender-not-allowed": "only people with write or admin access to this repository can use these controls"}

# The short title of each box that starts a workflow: the words before the colon of its text in action_controls.
ACTION_TITLES = {"rerun-health": "Rebuild the dashboard now", "refresh-baseline": "Refresh the baseline",
                 TEMPLATES_ID: TEMPLATES_TITLE, "upgrade": "Upgrade EIP"}


def refusal_reply(code):
    """The reply to a refused edit, in plain words with the reason code kept in brackets."""
    if not isinstance(code, str):
        return ("The controls changed or do not match the current data; tick again after the refresh. EIP did "
                "nothing: the edit was refused.")
    if code in ("more-than-one-setting", "sender-not-allowed"):
        return "EIP did nothing: %s (%s)." % (REFUSAL_WORDS[code], code)
    if code.startswith(("block-missing-", "control-outside-block-")):
        return "The controls list was edited by hand; the next rebuild restores it. EIP did nothing: %s (%s)." % (
            REFUSAL_WORDS[code], code)
    return ("The controls changed or do not match the current data; tick again after the refresh. EIP did nothing: "
            "%s (%s)." % (REFUSAL_WORDS.get(code, "the edit was refused"), code))
