"""Tests for the setting boxes of the EIP dashboard controls (step 4, part 4, of docs/design/eip-dashboard-issue.md): the
one-line policy edit of .github/scripts/eip_dashboard_policy_edit.py, and the one-change policy pull request that
eip-dashboard-controls-act.py opens, end to end against a fake GitHub client: the branch name, one record file per
tick, the act-time checks (lock, policy source, a box no longer offered), the replay rules (an open pull request, an
existing branch, two ticks in quick succession), refusals of a file that cannot be edited safely, and that EIP never
merges, approves or edits the issue. Synthetic names only (acme-co/acme-orders-web)."""
import base64
import copy
import importlib.util
import json
import os
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent


def _load(name, file_name):
    spec = importlib.util.spec_from_file_location(name, HERE.parent / file_name)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


act = _load("eip_dashboard_controls_act", "eip-dashboard-controls-act.py")
editor = act.editor
ctl = act.ctl
load = act.facts_reader.load_yaml_map

REPO = "acme-co/acme-orders-web"
HEAD = "a" * 40
TREE = "b" * 40
DAY = "2026-01-31"
BOT = {"login": "github-actions[bot]", "type": "Bot"}
PERSON = {"login": "acme-dev", "type": "User"}
POLICY = """# Policy of acme-orders-web.
schemaVersion: "1.0"

gate:
  failThreshold: Major   # block on Major and above
  advisoryOnly: true     # keep advisory while we adopt EIP
  newFindingsOnly: false

ai:
  enabled: false
  provider: anthropic

dashboard:
  details: true
"""
FACTS = {
    "repository": REPO, "serverUrl": "https://github.com", "statusIssue": 12, "head": HEAD,
    "eipDocs": {"repository": "acme-co/eip", "ref": "e" * 40},
    "actions": {"acting": True, "reviewDispatch": True, "publishBaseline": True, "appToken": False},
    "policy": {"readable": True, "path": ".github/eip/policy.yml", "source": "base", "advisoryOnlyInput": True,
               "orgPolicy": False, "locked": [], "ai": {"enabled": False},
               "gate": {"advisoryOnly": True, "newFindingsOnly": False}, "dashboard": {"details": True},
               "layers": {"base": {"gate": {"failThreshold": "Blocker", "advisoryOnly": True},
                                   "ai": {"enabled": False}, "dashboard": {"details": True}}, "org": None}},
    "secrets": []}
BODY = ctl.render_body(ctl.clean_facts(FACTS))
ENV = {"EIP_REPO": REPO, "DEFAULT_BRANCH": "main", "SERVER_URL": "https://github.com", "RUN_ID": "5150",
       "EIP_REPOSITORY": "acme-co/eip", "EIP_REF": "e" * 40}


def tick(body, *cids):
    out = []
    for line in body.split("\n"):
        if any(line.endswith("<!-- eip-control:%s -->" % cid) for cid in cids):
            line = "- [x] " + line[6:]
        out.append(line)
    return "\n".join(out)


def event(after):
    return {"action": "edited", "issue": {"number": 7, "user": BOT, "body": after}, "sender": PERSON,
            "changes": {"body": {"from": BODY}}}


class FakeGitHub:
    """A small in-memory GitHub: the policy file, refs, the git data API and pull requests."""

    def __init__(self, policy=POLICY, pulls=None, refs=None, pull_status=201, permission="write"):
        self.policy, self.pulls, self.refs = policy, list(pulls or []), dict(refs or {})
        self.pull_status, self.permission = pull_status, permission
        self.calls, self.blobs, self.trees, self.commits, self.count = [], {}, {}, {}, 0

    def _sha(self):
        self.count += 1
        return "%040x" % self.count

    def pages(self, path):
        self.calls.append(("GET", path, None))
        if path.startswith("/repos/%s/pulls?state=open" % REPO):
            return [p for p in self.pulls if p["state"] == "open"]
        raise RuntimeError("unexpected list " + path)

    def request(self, method, url, body=None):
        self.calls.append((method, url, body))
        if url.endswith("/permission"):
            return 200, {"permission": self.permission}
        if method == "GET" and "/contents/" in url:
            if self.policy is None:
                return 404, None
            return 200, {"type": "file", "encoding": "base64",
                         "content": base64.b64encode(self.policy.encode("utf-8")).decode("ascii")}
        if method == "GET" and "/git/ref/heads/" in url:
            name = url.split("/git/ref/heads/", 1)[1]
            return (200, {"object": {"sha": self.refs[name]}}) if name in self.refs else (404, None)
        if method == "GET" and "/pulls?state=all&head=" in url:
            ref = url.split("%3A", 1)[1].replace("%2F", "/")
            return 200, [p for p in self.pulls if p["head"]["ref"] == ref]
        if method == "GET" and "/git/commits/" in url:
            return 200, {"sha": HEAD, "tree": {"sha": TREE}}
        if method == "POST" and url.endswith("/git/blobs"):
            sha = self._sha()
            self.blobs[sha] = base64.b64decode(body["content"]).decode("utf-8")
            return 201, {"sha": sha}
        if method == "POST" and url.endswith("/git/trees"):
            sha = self._sha()
            self.trees[sha] = body
            return 201, {"sha": sha}
        if method == "POST" and url.endswith("/git/commits"):
            sha = self._sha()
            self.commits[sha] = body
            return 201, {"sha": sha}
        if method == "POST" and url.endswith("/git/refs"):
            name = body["ref"][len("refs/heads/"):]
            if name in self.refs:
                return 422, None
            self.refs[name] = body["sha"]
            return 201, {}
        if method == "DELETE" and "/git/refs/heads/" in url:
            self.refs.pop(url.split("/git/refs/heads/", 1)[1], None)
            return 204, None
        if method == "POST" and url.endswith("/pulls"):
            if self.pull_status != 201:
                return self.pull_status, None
            pull = {"number": 15 + len(self.pulls), "state": "open", "html_url": "https://github.com/%s/pull/%d" % (
                REPO, 15 + len(self.pulls)), "head": {"ref": body["head"], "repo": {"full_name": REPO}},
                    "user": {"login": "github-actions[bot]"}, "title": body["title"], "body": body["body"]}
            self.pulls.append(pull)
            return 201, pull
        if method == "POST" and url.endswith("/comments"):
            return 201, {}
        return 404, None

    def files(self):
        """{path: text} of the one commit written."""
        (tree,) = self.trees.values()
        return {entry["path"]: self.blobs[entry["sha"]] for entry in tree["tree"]}


def load_jsonschema(case):
    """jsonschema, or None outside CI when it is not installed. In CI (the CI variable is "true", as GitHub Actions
    sets it) a missing module fails the test, so the schema checks never skip there."""
    try:
        import jsonschema  # noqa: PLC0415 - installed by the script test job of ci.yml
    except ImportError:
        if os.environ.get("CI") == "true":
            case.fail("jsonschema is not installed; the script test job of ci.yml installs it")
        return None
    return jsonschema


JSON_TYPES = {"boolean": lambda v: isinstance(v, bool), "string": lambda v: isinstance(v, str),
              "number": lambda v: isinstance(v, (int, float)) and not isinstance(v, bool)}


def value_type_problems(schema, record):
    """The type rules of the record schema (its allOf of if/then on setting), checked by hand, so they hold even
    without jsonschema: a list of problems, empty when the value has the type its setting asks for."""
    import re  # noqa: PLC0415
    problems = []
    for rule in schema.get("allOf", []):
        pattern = rule["if"]["properties"]["setting"]["pattern"]
        wanted = rule["then"]["properties"]["value"]["type"]
        if re.search(pattern, record.get("setting", "")) and not JSON_TYPES[wanted](record.get("value")):
            problems.append("%s needs a %s value" % (record.get("setting"), wanted))
    return problems


def validate_record(case, record):
    """The record against schemas/controls-record.schema.json, with jsonschema when it is installed."""
    schema = json.loads((HERE.parents[2] / "schemas" / "controls-record.schema.json").read_text(encoding="utf-8"))
    case.assertEqual(schema["x-eip-schemaVersion"], act.RECORD_SCHEMA_VERSION)
    case.assertEqual(sorted(schema["required"]), sorted(record))
    case.assertEqual(value_type_problems(schema, record), [])
    jsonschema = load_jsonschema(case)
    if jsonschema is None:
        return
    jsonschema.validate(record, schema)
    for bad in ({"setting": "ai.baseUrl"}, {"run": "5150"}, {"tickedBy": "acme dev"}, {"control": "ai-base-url"}, {"target": "a b"},
                {"value": "true"} if isinstance(record["value"], bool) else {"value": True}):
        with case.assertRaises(jsonschema.ValidationError, msg=bad):
            jsonschema.validate(dict(record, **bad), schema)


def reply_for(gh, setting, facts=FACTS, env=ENV):
    return act.act(gh, env, event(tick(BODY, setting)), "act", "", [], setting, copy.deepcopy(facts), DAY)


class EditTests(unittest.TestCase):
    def test_one_line_changes_and_comments_stay(self):
        out = editor.set_value(POLICY, "gate", "advisoryOnly", False, False, load)
        diff = [(a, b) for a, b in zip(POLICY.split("\n"), out.split("\n")) if a != b]
        self.assertEqual(diff, [("  advisoryOnly: true     # keep advisory while we adopt EIP",
                                 "  advisoryOnly: false     # keep advisory while we adopt EIP")])
        self.assertEqual(len(out.split("\n")), len(POLICY.split("\n")))

    def test_a_missing_key_is_added_at_the_end_of_its_section(self):
        out = editor.set_value(POLICY, "gate", "advisoryOnly", False, False, load)
        out = editor.set_value(POLICY.replace("  newFindingsOnly: false\n", ""), "gate", "newFindingsOnly", True,
                               False, load)
        self.assertIn("  advisoryOnly: true     # keep advisory while we adopt EIP\n  newFindingsOnly: true\n", out)
        self.assertEqual(load(out)["gate"]["failThreshold"], "Major")

    def test_crlf_is_kept_and_mixed_endings_refused(self):
        crlf = POLICY.replace("\n", "\r\n")
        out = editor.set_value(crlf, "ai", "enabled", True, False, load)
        self.assertEqual(out.count("\r\n"), out.count("\n"))
        self.assertIn("  enabled: true\r\n", out)
        for bad in (POLICY.replace("ai:\n", "ai:\r\n", 1), POLICY.replace("ai:\n", "ai:\r", 1),
                    POLICY + "\x85", POLICY.replace("provider", "\u2028provider"), POLICY + "\u2029",
                    POLICY.replace("\n", "\r\n").replace("ai:\r\n", "ai:\n")):
            with self.assertRaises(editor.EditRefused):
                editor.set_value(bad, "ai", "enabled", True, False, load)

    def test_a_missing_section_is_added_only_with_an_organisation_policy(self):
        without = POLICY.replace("dashboard:\n  details: true\n", "")
        with self.assertRaises(editor.EditRefused) as refused:
            editor.set_value(without, "dashboard", "details", False, False, load)
        self.assertEqual(refused.exception.code, "section-missing")
        out = editor.set_value(without, "dashboard", "details", False, True, load)
        self.assertTrue(out.endswith("dashboard:\n  details: false\n"))

    def refused(self, text, section, key, value=False, may_add_section=False, effective=None):
        with self.assertRaises(editor.EditRefused) as caught:
            editor.set_value(text, section, key, value, may_add_section, load, effective)
        self.assertIn(caught.exception.code, editor.REFUSAL_WORDS)
        return caught.exception.code

    def test_files_that_cannot_be_edited_one_line_at_a_time_are_refused(self):
        cases = (
            ("section-not-block", POLICY.replace("dashboard:\n  details: true\n", "dashboard: {details: true}\n"),
             "dashboard", "details"),
            ("key-repeated", POLICY + "gate:\n  advisoryOnly: true\n", "gate", "advisoryOnly"),
            ("key-repeated", POLICY.replace("  newFindingsOnly: false\n", "  newFindingsOnly: false\n"
                                                                          "  advisoryOnly: true\n"), "gate", "advisoryOnly"),
            ("value-not-plain", POLICY.replace("schemaVersion", "flag: &on true\nschemaVersion").replace(
                "  details: true", "  details: *on"), "dashboard", "details"),
            ("not-yaml", "gate: [unclosed\n", "gate", "advisoryOnly"),
            ("section-not-a-map", POLICY.replace("dashboard:\n  details: true\n", "dashboard:\n  - details\n"),
             "dashboard", "details"),
            ("no-change", POLICY, "dashboard", "details", True),
        )
        for code, text, section, key, *value in cases:
            self.assertEqual(self.refused(text, section, key, *(value or [False])), code, code)

    def test_an_empty_or_comment_only_section_counts_as_missing(self):
        # a header with nothing under it is null, so the base section applies; filling it would replace the base
        empty = POLICY.replace("dashboard:\n  details: true\n", "dashboard:\n")
        comments = POLICY.replace("dashboard:\n  details: true\n", "dashboard:\n  # details: true\n\n# end\n")
        for text in (empty, comments):
            self.assertEqual(self.refused(text, "dashboard", "details"), "section-missing")
            out = editor.set_value(text, "dashboard", "details", False, True, load)
            self.assertEqual(load(out)["dashboard"], {"details": False})
        self.assertEqual(self.refused(POLICY.replace("ai:\n  enabled: false\n  provider: anthropic\n", "ai: ~\n"),
                                      "ai", "enabled", True), "section-missing")

    def test_merge_keys_other_spellings_and_a_byte_order_mark_are_refused(self):
        merged = POLICY.replace("gate:\n", "defaults: &d\n  advisoryOnly: true\ngate:\n  <<: *d\n", 1)
        self.assertEqual(self.refused(merged, "gate", "newFindingsOnly", True), "value-not-plain")
        spaced = POLICY.replace("  enabled: false", "  enabled : false")
        self.assertEqual(self.refused(spaced, "ai", "enabled", True), "key-not-plain")
        quoted = POLICY.replace("  enabled: false", '  "enabled": false')
        self.assertEqual(self.refused(quoted, "ai", "enabled", True), "key-not-plain")
        quoted_section = POLICY.replace("ai:\n", "'ai':\n")
        self.assertEqual(self.refused(quoted_section, "ai", "enabled", True), "key-not-plain")
        self.assertEqual(self.refused("\ufeff" + POLICY, "ai", "enabled", True), "byte-order-mark")

    def test_the_effective_policy_must_change_in_that_one_setting(self):
        base = {"gate": {"failThreshold": "Blocker", "advisoryOnly": True}, "ai": {"enabled": False}}

        def overlay(layer):
            return act.facts_reader.effective_policy(copy.deepcopy(base), None, layer)[0]
        out = editor.set_value(POLICY, "ai", "enabled", True, False, load, overlay)
        self.assertTrue(load(out)["ai"]["enabled"])
        # an organisation lock removes the repository key, so the edit would change nothing that reviews use
        org = {"locked": ["ai.enabled"], "ai": {"enabled": False}}

        def locked(layer):
            return act.facts_reader.effective_policy(copy.deepcopy(base), copy.deepcopy(org), layer)[0]
        self.assertEqual(self.refused(POLICY, "ai", "enabled", True, effective=locked), "effective-not-verified")

    def test_a_key_inside_a_block_scalar_or_nested_deeper_is_not_touched(self):
        text = POLICY.replace("ai:\n", "ai:\n  notes: |\n    enabled: true\n  review:\n    enabled: true\n", 1)
        out = editor.set_value(text, "ai", "enabled", True, False, load)
        self.assertIn("  notes: |\n    enabled: true\n  review:\n    enabled: true\n", out)
        self.assertTrue(load(out)["ai"]["enabled"])

    def test_only_the_fixed_list_is_written(self):
        self.assertEqual(editor.change("ai-enabled=on"), ("ai", "enabled", True))
        self.assertEqual(editor.change("gate-advisory=off"), ("gate", "advisoryOnly", False))
        self.assertEqual(editor.change("ai-provider=openai"), ("ai", "provider", "openai"))
        self.assertEqual(editor.change("ai-model=acme/model:v1.2"), ("ai", "model", "acme/model:v1.2"))
        self.assertEqual(editor.change("ai-max-cost=0.25"), ("ai", "maxCostPerRun", 0.25))
        for bad in ("ai-provider=OpenAI", "ai-provider=acme-llm", "ai-max-cost=0.30", "ai-max-cost=1", "ai-model=gpt-4o*",
                    "ai-model=*", "ai-enabled=yes", "ai-enabled", "upgrade", "ai-model=a=b", None):
            self.assertIsNone(editor.change(bad), bad)
        for bad in ("true\n", 'a"b', 0.3, 1, None, ["x"]):
            with self.assertRaises(ValueError):
                editor.set_value(POLICY, "ai", "model", bad, False, load)

    def test_the_acting_lists_agree(self):
        self.assertEqual(set(editor.SETTINGS), set(ctl.ACTING_SETTINGS))
        self.assertEqual(set(editor.SETTINGS), set(ctl.CONFIG_KEYS))
        self.assertEqual(set(editor.SETTINGS), set(act.SETTING_MEANING))
        self.assertLessEqual(set(act.SETTING_TITLES), set(editor.SETTINGS))
        for control, (section, key) in editor.SETTINGS.items():
            self.assertEqual(ctl.CONFIG_KEYS[control], "%s.%s" % (section, key))


class LayerTests(unittest.TestCase):
    def test_layers_are_written_only_on_request_and_only_when_they_survive_json(self):
        import datetime
        reader = act.facts_reader
        base, org = {"gate": {"advisoryOnly": True}}, {"locked": ["ai"], "ai": {"enabled": False}}
        self.assertEqual(reader._layers(base, org), {"base": base, "org": org})
        self.assertEqual(reader._layers(base, None), {"base": base, "org": None})
        self.assertIsNone(reader._layers({"review": {"since": datetime.date(2026, 1, 31)}}, None))
        facts = reader.policy_facts({"ai": {}}, [], ".github/eip/policy.yml", {})
        self.assertNotIn("layers", facts)  # the dashboard rebuild uploads its facts, so it never carries the layers
        self.assertEqual(reader.policy_facts({}, [], ".github/eip/policy.yml", {}, {"base": {}, "org": None})["layers"],
                         {"base": {}, "org": None})


class PolicyPullTests(unittest.TestCase):
    def test_a_tick_opens_one_pull_request_with_one_change_and_one_record(self):
        gh = FakeGitHub()
        reply = reply_for(gh, "ai-enabled=on")
        branch = "eip-controls/ai-enabled-on-%s" % DAY
        self.assertIn(branch, gh.refs)
        files = gh.files()
        self.assertEqual(sorted(files), [".github/eip/controls/ai-enabled-on-5150.json", ".github/eip/policy.yml"])
        changed = [(a, b) for a, b in zip(POLICY.split("\n"), files[".github/eip/policy.yml"].split("\n")) if a != b]
        self.assertEqual(changed, [("  enabled: false", "  enabled: true")])
        record = json.loads(files[".github/eip/controls/ai-enabled-on-5150.json"])
        validate_record(self, record)
        self.assertEqual(record, {"schema": "eip-controls-record", "schemaVersion": "1.1", "control": "ai-enabled",
                                  "target": "on", "setting": "ai.enabled", "value": True,
                                  "policyFile": ".github/eip/policy.yml", "tickedBy": "acme-dev", "issue": 7,
                                  "run": 5150, "baseCommit": HEAD, "date": DAY})
        (commit,) = gh.commits.values()
        self.assertEqual(commit["parents"], [HEAD])
        (pull,) = gh.pulls
        self.assertEqual(pull["title"], "EIP controls: turn AI review on (ai.enabled: true)")
        self.assertIn("| `.github/eip/policy.yml` | `ai.enabled` (AI review: advisory findings from an AI model, which "
                      "never block a merge) | off | on (written as `true`) |", pull["body"])
        self.assertIn("EIP never merges or approves this pull request", pull["body"])
        self.assertIn("waits for one", pull["body"])  # a code owner's review, when the repository requires it
        self.assertIn("close and reopen this pull request", pull["body"])
        self.assertIn("[pull request #15](https://github.com/%s/pull/15)" % REPO, reply)
        self.assertIn("`acme-dev` ticked **Turn AI review on** (the box `ai-enabled=on`)", reply)
        # never merges, approves or turns on auto-merge, and never edits the issue
        for method, url, _ in gh.calls:
            self.assertNotIn("/merge", url)
            self.assertNotIn("/reviews", url)
            self.assertNotEqual(method, "PATCH")

    def test_gating_notes_the_advisory_only_input(self):
        gh = FakeGitHub()
        reply_for(gh, "gate-advisory=off")
        self.assertIn("sets the `advisory-only` input", gh.pulls[0]["body"])
        facts = copy.deepcopy(FACTS)
        facts["policy"]["advisoryOnlyInput"] = False
        gh = FakeGitHub()
        reply_for(gh, "gate-advisory=off", facts)
        self.assertNotIn("`advisory-only` input", gh.pulls[0]["body"])

    def test_the_default_is_named_in_the_pull_request(self):
        facts = copy.deepcopy(FACTS)
        del facts["policy"]["dashboard"]
        gh = FakeGitHub()
        reply_for(gh, "dashboard-details=off", facts)
        self.assertIn("| on (the default) | off (written as `false`) |", gh.pulls[0]["body"])

    def test_an_open_pull_request_of_the_same_box_is_linked(self):
        gh = FakeGitHub()
        reply_for(gh, "gate-advisory=off")
        again = reply_for(gh, "gate-advisory=off")
        self.assertEqual(len(gh.pulls), 1)
        self.assertIn("A pull request for this box is already open, so EIP opened no other: see "
                      "[pull request #15](https://github.com/%s/pull/15)" % REPO, again)
        # an open pull request from an earlier day counts too
        old = copy.deepcopy(gh.pulls[0])
        old["head"]["ref"] = "eip-controls/gate-advisory-off-2026-01-30"
        later = FakeGitHub(pulls=[old])
        self.assertIn("already open", reply_for(later, "gate-advisory=off"))
        self.assertEqual(len(later.pulls), 1)

    def test_a_pull_request_by_someone_else_is_not_counted(self):
        other = {"number": 3, "state": "open", "html_url": "https://github.com/%s/pull/3" % REPO,
                 "head": {"ref": "eip-controls/gate-advisory-off-%s-x" % DAY, "repo": {"full_name": "acme-co/fork"}},
                 "user": {"login": "acme-dev"}}
        gh = FakeGitHub(pulls=[other])
        self.assertIn("EIP opened [pull request #16]", reply_for(gh, "gate-advisory=off"))

    def test_an_existing_branch_means_the_tick_is_handled(self):
        branch = "eip-controls/ai-enabled-on-%s" % DAY
        closed = {"number": 9, "state": "closed", "html_url": "https://github.com/%s/pull/9" % REPO,
                  "head": {"ref": branch, "repo": {"full_name": REPO}}, "user": {"login": "github-actions[bot]"}}
        gh = FakeGitHub(refs={branch: "c" * 40}, pulls=[closed])
        reply = reply_for(gh, "ai-enabled=on")
        self.assertIn("This tick was already handled today", reply)
        self.assertIn("[pull request #9](https://github.com/%s/pull/9) (closed)" % REPO, reply)
        self.assertIn("delete that branch first", reply)
        self.assertEqual(gh.commits, {})

    def test_two_ticks_in_quick_succession_open_one_pull_request(self):
        gh = FakeGitHub()
        branch = "eip-controls/ai-enabled-on-%s" % DAY
        real = gh.request

        def racing(method, url, body=None):  # another run creates the branch between the check and the write
            if method == "POST" and url.endswith("/git/refs") and branch not in gh.refs:
                gh.refs[branch] = "d" * 40
            return real(method, url, body)
        gh.request = racing
        reply = reply_for(gh, "ai-enabled=on")
        self.assertIn("a branch for this tick was created by another run first (branch-exists)", reply)
        self.assertEqual(gh.pulls, [])

    def test_act_time_checks_refuse_a_lock_a_head_source_and_a_box_no_longer_offered(self):
        cases = (("setting-locked", {"locked": ["ai"]}), ("policy-source-not-base", {"source": "head"}),
                 ("setting-not-offered", {"ai": {"enabled": True}}), ("policy-unreadable", {"readable": False}))
        for code, change in cases:
            facts = copy.deepcopy(FACTS)
            facts["policy"].update(change)
            gh = FakeGitHub()
            reply = reply_for(gh, "ai-enabled=on", facts)
            self.assertIn("EIP did nothing for this box: %s (%s)." % (act.SETTING_REFUSALS[code], code), reply)
            self.assertEqual([c for c in gh.calls if c[0] != "GET"], [], code)
        gh = FakeGitHub()
        reply = act.act(gh, ENV, event(tick(BODY, "ai-enabled=on")), "act", "", [], "ai-enabled=on", None, DAY)
        self.assertIn("(facts-unreadable)", reply)
        self.assertEqual(gh.calls, [])

    def test_a_file_that_cannot_be_edited_safely_is_refused_in_plain_words(self):
        gh = FakeGitHub(policy=POLICY.replace("dashboard:\n  details: true\n", "dashboard: {details: true}\n"))
        reply = reply_for(gh, "dashboard-details=off")
        self.assertIn("EIP could not change `.github/eip/policy.yml` safely: the section is not written as an "
                      "indented block", reply)
        self.assertIn("(section-not-block)", reply)
        self.assertIn("Change `dashboard.details` in `.github/eip/policy.yml` by hand", reply)
        self.assertEqual(gh.commits, {})
        missing = FakeGitHub(policy=None)
        self.assertIn("(policy-file-missing)", reply_for(missing, "ai-enabled=on"))

    def test_an_error_while_opening_the_pull_request_removes_its_branch(self):
        gh = FakeGitHub()
        real = gh.request

        def broken(method, url, body=None):
            if method == "POST" and url.endswith("/pulls"):
                raise act.urllib.error.URLError("connection reset")
            return real(method, url, body)
        gh.request = broken
        reply = reply_for(gh, "ai-enabled=on")
        self.assertIn("EIP stopped with an unexpected error while opening the pull request.", reply)
        self.assertIn("EIP removed the branch `eip-controls/ai-enabled-on-%s` it had created." % DAY, reply)
        self.assertEqual(gh.refs, {})

    def test_a_branch_that_cannot_be_removed_is_named_for_a_person(self):
        gh = FakeGitHub(pull_status=500)
        real = gh.request
        gh.request = lambda m, u, b=None: (403, None) if m == "DELETE" else real(m, u, b)
        reply = reply_for(gh, "ai-enabled=on")
        self.assertIn("EIP could not remove the branch `eip-controls/ai-enabled-on-%s` it had created; please delete it"
                      % DAY, reply)
        self.assertNotIn("EIP removed", reply)

    def test_an_error_on_a_setting_box_keeps_the_lines_of_started_workflows(self):
        class Exploding(FakeGitHub):
            def pages(self, path):
                raise KeyError("boom")
        gh = Exploding()
        gh.request = lambda m, u, b=None: ((200, {"workflow_runs": []}) if "/runs?" in u else
                                           (200, {"workflow_run_id": 4242}) if u.endswith("/dispatches") else
                                           FakeGitHub.request(gh, m, u, b))
        reply = act.act(gh, ENV, event(tick(BODY, "rerun-health", "ai-enabled=on")), "act", "", ["rerun-health"],
                        "ai-enabled=on", copy.deepcopy(FACTS), DAY)
        self.assertTrue(reply.startswith(act.REPLY_MARKER))
        self.assertIn("EIP started [this run](https://github.com/%s/actions/runs/4242)" % REPO, reply)
        self.assertIn("`acme-dev` ticked the setting box `ai-enabled=on`. EIP stopped with an unexpected error while "
                      "acting on it", reply)
        self.assertIn("[the controls workflow run](https://github.com/%s/actions/runs/5150)" % REPO, reply)

    def test_an_error_while_creating_the_branch_removes_only_this_runs_branch(self):
        branch = "eip-controls/ai-enabled-on-%s" % DAY
        for other_run_first in (False, True):
            gh = FakeGitHub()
            real = gh.request

            def lost_answer(method, url, body=None, gh=gh, real=real, other=other_run_first):
                if method == "POST" and url.endswith("/git/refs"):
                    if other:
                        gh.refs[branch] = "d" * 40  # another run's branch, at another commit
                    else:
                        real(method, url, body)  # the branch is created, but the answer is lost
                    raise act.urllib.error.URLError("connection reset")
                return real(method, url, body)
            gh.request = lost_answer
            reply = reply_for(gh, "ai-enabled=on")
            self.assertIn("EIP stopped with an unexpected error while creating the branch.", reply)
            if other_run_first:
                self.assertEqual(gh.refs, {branch: "d" * 40})
                self.assertIn("points at another commit, so EIP left it alone", reply)
                self.assertFalse(any(c[0] == "DELETE" for c in gh.calls))
            else:
                self.assertEqual(gh.refs, {})
                self.assertIn("EIP removed the branch `%s` it had created." % branch, reply)
            self.assertEqual(gh.pulls, [])

    def test_facts_without_the_policy_layers_are_refused(self):
        facts = copy.deepcopy(FACTS)
        del facts["policy"]["layers"]
        gh = FakeGitHub()
        self.assertIn("(policy-layers-unreadable)", reply_for(gh, "ai-enabled=on", facts))
        self.assertEqual(gh.commits, {})

    def test_a_refused_pull_request_removes_its_branch(self):
        gh = FakeGitHub(pull_status=403)
        reply = reply_for(gh, "ai-enabled=on")
        self.assertIn("\"Allow GitHub Actions to create and approve pull requests\" is off", reply)
        self.assertIn("EIP removed the branch", reply)
        self.assertEqual(gh.refs, {})
        self.assertIn(("DELETE", "/repos/%s/git/refs/heads/eip-controls/ai-enabled-on-%s" % (REPO, DAY), None),
                      gh.calls)

    def test_a_value_of_another_form_does_nothing(self):
        gh = FakeGitHub()
        reply = act.act(gh, ENV, event(BODY), "act", "", [], "ai-max-cost=0.30", copy.deepcopy(FACTS), DAY)
        self.assertIn("does not carry a value of the fixed form EIP writes", reply)
        self.assertEqual([c for c in gh.calls if c[0] != "GET"], [])


def outputs(path):
    with open(path, encoding="utf-8") as handle:
        return dict(line.split("=", 1) for line in handle.read().split("\n") if line)


class EndToEndTests(unittest.TestCase):
    """check, ticks and act as the workflow runs them, with the facts read again for the act job."""

    def run_all(self, ev, gh, act_facts=FACTS):
        with tempfile.TemporaryDirectory() as tmp:
            paths = {n: os.path.join(tmp, n) for n in ("event.json", "facts.json", "act-facts.json", "out1", "out2",
                                                         "summary")}
            for name, doc in (("event.json", ev), ("facts.json", FACTS), ("act-facts.json", act_facts)):
                if doc is not None:
                    with open(paths[name], "w", encoding="utf-8") as handle:
                        json.dump(doc, handle)
            env = dict(ENV, GITHUB_EVENT_PATH=paths["event.json"], GITHUB_STEP_SUMMARY=paths["summary"])
            act.main(["check"], env=dict(env, GITHUB_OUTPUT=paths["out1"]), gh=gh)
            act.main(["ticks", "--facts", paths["facts.json"]], env=dict(env, GITHUB_OUTPUT=paths["out2"]), gh=gh)
            out = outputs(paths["out2"])
            act.main(["act", "--facts", paths["act-facts.json"]],
                     env=dict(env, OUTCOME=out["outcome"], CODE=out["code"], CONTROLS=out.get("controls", ""),
                              SETTING=out.get("setting", "")), gh=gh)
            return out

    def test_tick_to_pull_request_and_reply(self):
        gh = FakeGitHub()
        out = self.run_all(event(tick(BODY, "gate-new-findings-only=on")), gh)
        self.assertEqual(out["setting"], "gate-new-findings-only=on")
        writes = [(c[0], c[1].split("/repos/%s" % REPO)[1]) for c in gh.calls if c[0] != "GET"]
        self.assertEqual([w[1] for w in writes], ["/git/blobs", "/git/blobs", "/git/trees", "/git/commits", "/git/refs",
                                                  "/pulls", "/issues/7/comments"])
        comment = [c for c in gh.calls if c[1].endswith("/comments")][0][2]["body"]
        self.assertTrue(comment.startswith(act.REPLY_MARKER))
        self.assertIn("EIP opened [pull request #15]", comment)
        self.assertIn("`gate.newFindingsOnly` in `.github/eip/policy.yml` (to `true`)", comment)

    def test_a_repeated_tick_while_its_pull_request_is_open(self):
        gh = FakeGitHub()
        self.run_all(event(tick(BODY, "ai-enabled=on")), gh)
        self.run_all(event(tick(BODY, "ai-enabled=on")), gh)
        self.assertEqual(len(gh.pulls), 1)
        comments = [c[2]["body"] for c in gh.calls if c[1].endswith("/comments")]
        self.assertEqual(len(comments), 2)
        self.assertIn("already open", comments[1])

    def test_without_act_time_facts_nothing_is_written(self):
        gh = FakeGitHub()
        self.run_all(event(tick(BODY, "ai-enabled=on")), gh, act_facts=None)
        writes = [c for c in gh.calls if c[0] != "GET"]
        self.assertEqual(len(writes), 1)
        self.assertIn("(facts-unreadable)", writes[0][2]["body"])

    def test_more_than_one_setting_in_one_edit_is_refused(self):
        gh = FakeGitHub()
        out = self.run_all(event(tick(BODY, "ai-enabled=on", "dashboard-details=off")), gh)
        self.assertEqual(out["code"], "more-than-one-setting")
        self.assertEqual(gh.pulls, [])


if __name__ == "__main__":
    unittest.main()
