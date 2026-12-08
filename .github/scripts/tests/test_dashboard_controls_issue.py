"""Tests for the rebuild of the controls issue (step 4, part 2, of docs/design/eip-dashboard-issue.md):
.github/scripts/eip-dashboard-controls-issue.py. Reading the review caller (hand start, inputs, the AI secrets it maps),
the effective policy of the three layers (merge order, organisation locks and lockPresets, ai.deployment as ai.model,
keys no layer sets), the facts read against a fake GitHub client at the head commit of the default branch, and the
ownership and edit plan of the controls issue (a tick alone is no change). Synthetic names only
(acme-co/acme-orders-web)."""
import base64
import copy
import importlib.util
import json
import os
import re
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
SPEC = importlib.util.spec_from_file_location("eip_dashboard_controls_issue", HERE.parent / "eip-dashboard-controls-issue.py")
rb = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(rb)
ctl = rb.ctl

REPO = "acme-co/acme-orders-web"
EIP = "acme-co/eip"
HEAD = "c" * 40
ORG_REF = "d" * 40
BOT = {"login": "github-actions[bot]", "type": "Bot"}
PERSON = {"login": "dev-one", "type": "User"}

CALLER = """name: EIP Review
on:
  pull_request:
  workflow_dispatch:
jobs:
  eip:
    uses: acme-co/eip/.github/workflows/eip-pr-review.yml@%s # v1.8.0
    with:
      eip-ref: %s
      policy-path: .github/eip/policy.yml
      policy-source: base
      advisory-only: false
      publish-baseline: true
      # org-policy-repo: acme-co/not-this-one
      org-policy-repo: acme-co/eip-policy
      org-policy-ref: %s
    secrets:
      anthropic-api-key: ${{ secrets.ACME_ANTHROPIC_KEY }}
      openai-api-key: ${{ secrets.OPENAI_API_KEY }} # a comment
      azure-devops-pat: ${{ secrets.AZURE_DEVOPS_PAT }}
  other:
    runs-on: ubuntu-latest
    with:
      policy-source: head
""" % ("e" * 40, "e" * 40, ORG_REF)

REPO_POLICY = """gate:
  advisoryOnly: false
  newFindingsOnly: true
ai:
  enabled: true
  model: acme-model-small
  maxCostPerRun: 0.25
  costPerMillionInputTokens: 2.5
  costPerMillionOutputTokens: 10
"""

ORG_POLICY = """lockPresets: [Security]
locked: [dashboard]
lockViolation: block
ai:
  allowedProviders: [anthropic, openai]
  allowedModels: [acme-model-small, acme-model-large, "acme-*"]
  provider: anthropic
"""

BASE_POLICY = (ROOT / "review-host/policy/policy.yml").read_text(encoding="utf-8")


def encoded(text):
    return {"encoding": "base64", "content": base64.b64encode(text.encode("utf-8")).decode("ascii")}


class FakeGh:
    """The REST reads of collect, through gh api paths."""

    def __init__(self, files=None, fail=(), forbidden=False):
        self.files = {("acme-co/acme-orders-web", ".github/workflows/eip-review.yml", HEAD): CALLER,
                      ("acme-co/acme-orders-web", ".github/eip/policy.yml", HEAD): REPO_POLICY,
                      ("acme-co/eip-policy", "eip/org-policy.yml", ORG_REF): ORG_POLICY}
        self.files.update(files or {})
        self.fail, self.calls, self.forbidden = set(fail), [], forbidden

    def get_json(self, path):
        self.calls.append(path)
        if any(key in path for key in self.fail):
            raise rb.status.agg.AggregateError(self.forbidden or "gh: Not Found (HTTP 404)")
        if path == "repos/%s/branches/main" % REPO:
            return {"commit": {"sha": HEAD}}
        match = re.fullmatch(r"repos/([^/]+/[^/]+)/contents/(.+)\?ref=(.+)", path)
        text = self.files.get((match.group(1), match.group(2), match.group(3))) if match else None
        if text is None:
            raise rb.status.agg.AggregateError("gh: Not Found (HTTP 404)")
        return encoded(text)


ENV = {"EIP_REPO": REPO, "DEFAULT_BRANCH": "main", "SERVER_URL": "https://github.com", "EIP_DIR": str(ROOT),
       "EIP_REPOSITORY": EIP, "EIP_REF": "e" * 40, "STATUS_ISSUE_URL": "https://github.com/%s/issues/12" % REPO,
       "SECRET_PRESENT_ANTHROPIC_API_KEY": "true", "SECRET_PRESENT_OPENAI_API_KEY": "false"}


def records(latest="v1.9.0", pinned="v1.8.0"):
    """A records document whose setup part pins `pinned` in the review caller and lists `latest` as a release."""
    return {"setup": {"callers": [{"file": ".github/workflows/eip-review.yml", "workflow": "eip-pr-review.yml",
                                   "sha": "e" * 40, "comment": pinned, "commentState": "version", "eipRef": "e" * 40,
                                   "eipVersion": "absent", "publishBaseline": True, "useBaseline": False}],
                      "releases": [{"tag": latest, "security": False}, {"tag": pinned, "security": False}],
                      "tags": {latest: "f" * 40, pinned: "e" * 40}}}


def issue(number, user=BOT, body=None, state="open", labels=(ctl.LABEL,)):
    return {"number": number, "user": user, "title": ctl.TITLE, "state": state,
            "body": ctl.MARKER + "\nold" if body is None else body, "labels": [{"name": l} for l in labels],
            "html_url": "https://github.com/%s/issues/%d" % (REPO, number)}


class FakeGitHub:
    def __init__(self, issues=(), label_exists=True, comments=None):
        self.issues, self.label_exists, self.comments, self.calls = list(issues), label_exists, comments or {}, []

    def pages(self, path):
        self.calls.append(("GET", path))
        if path.endswith("/comments"):
            return self.comments.get(int(path.split("/")[-2]), [])
        return self.issues

    def request(self, method, url, body=None):
        self.calls.append((method, url, body))
        if method == "GET" and "/labels/" in url:
            return (200 if self.label_exists else 404), {}
        if method == "POST" and url.endswith("/issues"):
            return 201, issue(99, body=body["body"])
        if method == "POST" and url.endswith("/labels") and "/issues/" in url:
            return 200, []
        return (201 if method == "POST" else 200), {}

    def writes(self):
        return [c for c in self.calls if c[0] in ("POST", "PATCH")]


def lines(text):
    return text.split("\n")


class ReviewCallerTests(unittest.TestCase):
    def test_reads_inputs_and_mapped_secret_names_of_the_eip_job_only(self):
        caller = rb.parse_review_caller(CALLER, EIP)
        self.assertEqual(caller["inputs"]["policy-source"], "base")
        self.assertEqual(caller["inputs"]["advisory-only"], "false")
        self.assertEqual(caller["inputs"]["org-policy-repo"], "acme-co/eip-policy")  # the commented line is skipped
        self.assertEqual(caller["secrets"], {"anthropic-api-key": "ACME_ANTHROPIC_KEY", "openai-api-key": "OPENAI_API_KEY"})
        self.assertTrue(caller["dispatch"])

    def test_with_and_secrets_before_uses_are_read(self):
        caller = """jobs:
  eip:
    secrets:
      anthropic-api-key: ${{ secrets.ACME_KEY }}
    with:
      policy-source: head
    if: true
    uses: acme-co/eip/.github/workflows/eip-pr-review.yml@%s # v1.8.0
  other:
    with:
      advisory-only: false
""" % ("e" * 40)
        parsed = rb.parse_review_caller(caller, EIP)
        self.assertEqual(parsed["inputs"], {"policy-source": "head"})
        self.assertEqual(parsed["secrets"], {"anthropic-api-key": "ACME_KEY"})
        self.assertEqual(parsed["sha"], "e" * 40)

    def test_with_after_uses_is_read_and_another_jobs_values_are_not(self):
        parsed = rb.parse_review_caller(CALLER, EIP)
        self.assertEqual(parsed["inputs"]["policy-source"], "base")  # not the other job's head

    def test_another_repository_is_not_the_review_caller(self):
        self.assertIsNone(rb.parse_review_caller(CALLER.replace("acme-co/eip/", "acme-co/fork/"), EIP))

    def test_hand_start_forms(self):
        def dispatch(text):
            lines_ = text.split("\n")
            return rb.declares_dispatch(lines_, rb.setup_checks.block_scalar_lines(lines_))
        self.assertTrue(dispatch("on: workflow_dispatch\njobs: {}"))
        self.assertTrue(dispatch("on: [pull_request, 'workflow_dispatch']"))
        self.assertTrue(dispatch('"on":\n  workflow_dispatch: {}\n'))
        self.assertFalse(dispatch("on: [pull_request]"))
        self.assertFalse(dispatch("on:\n  pull_request:\n    types:\n      workflow_dispatch:\n"))  # not a child of on:
        self.assertFalse(dispatch("on:\n  pull_request:\njobs:\n  a:\n    steps:\n      - run: |\n          on: workflow_dispatch"))
        self.assertFalse(dispatch("on:\n  pull_request:\nworkflow_dispatch:\n"))

    def test_policy_source_and_advisory_input(self):
        self.assertEqual([rb.policy_source(v) for v in (None, "", "base", "head", "head-fallback", "${{ inputs.x }}")],
                         ["base", "base", "base", "head", "head-fallback", "unknown"])
        self.assertEqual([rb.advisory_input(v) for v in (None, "true", "false", "'false'", "${{ inputs.x }}")],
                         [True, True, False, False, True])


class PolicyTests(unittest.TestCase):
    def layers(self):
        return (rb.load_yaml_map(BASE_POLICY), rb.load_yaml_map(ORG_POLICY), rb.load_yaml_map(REPO_POLICY))

    def test_lock_presets_match_the_review_host(self):
        text = (ROOT / "review-host/src/ReviewHost.Core/OrgPolicy.cs").read_text(encoding="utf-8")
        block = re.search(r'\["security"\] =\s*\[(.*?)\]', text, re.S).group(1)
        self.assertEqual(tuple(re.findall(r'"([^"]+)"', block)), rb.LOCK_PRESETS["security"])

    def test_org_locks_remove_repository_values_in_any_case(self):
        base, org, repo = self.layers()
        repo["Gate"] = repo.pop("gate")  # another letter case still matches the lock
        effective, locked = rb.effective_policy(base, org, repo)
        self.assertIn("gate.advisoryOnly", locked)
        self.assertIn("dashboard", locked)
        self.assertNotIn("lockPresets", effective)
        self.assertNotIn("lockViolation", effective)
        self.assertEqual(effective["Gate"], {})  # both gate keys are locked by the security preset
        self.assertTrue(effective["gate"]["advisoryOnly"])  # the base policy's value stays
        self.assertNotIn("maxCostPerRun", effective["ai"])  # locked, and no other layer sets it

    def test_a_lock_on_a_pr_hygiene_enabled_also_locks_its_mode(self):
        # A rule's mode wins over its enabled, so a lock on enabled alone would let a repository switch the rule with mode.
        org = {"locked": ["prHygiene.title.enabled"], "prHygiene": {"title": {"enabled": True}}}
        repo = {"prHygiene": {"title": {"Mode": "off", "minLength": 20}}}
        effective, locked = rb.effective_policy({}, org, repo)
        self.assertEqual(effective["prHygiene"]["title"], {"enabled": True, "minLength": 20})
        self.assertEqual(locked, ["prHygiene.title.enabled"])
        self.assertEqual(rb.effective_locks(["prHygiene.title.enabled", "gate"]), ["prHygiene.title.enabled", "gate", "prHygiene.title.mode"])
        self.assertEqual(rb.effective_locks(["prHygiene.title.enabled", "prhygiene.TITLE.mode"]), ["prHygiene.title.enabled", "prhygiene.TITLE.mode"])

    def test_a_lock_on_one_template_area_keeps_its_globs_and_other_areas_still_merge(self):
        # templates.areas is a map of area name to path globs: a lock on one area freezes that area only, as in the Review Host.
        org = {"locked": ["templates.areas.web"], "templates": {"areas": {"web": ["src/web/**"]}}}
        repo = {"templates": {"areas": {"web": ["**"], "api": ["src/api/**"]}}}
        effective, locked = rb.effective_policy({}, org, repo)
        self.assertEqual(effective["templates"]["areas"], {"web": ["src/web/**"], "api": ["src/api/**"]})
        self.assertEqual(locked, ["templates.areas.web"])

    def test_effective_locks_match_the_review_host(self):
        text = (ROOT / "review-host/src/ReviewHost.Core/OrgPolicy.cs").read_text(encoding="utf-8")
        self.assertIn('var implied = $"{segments[0]}.{segments[1]}.mode";', text)

    def test_merge_order_is_base_then_organisation_then_repository(self):
        base, org, repo = self.layers()
        effective, _ = rb.effective_policy(base, org, repo)
        self.assertEqual(effective["ai"]["provider"], "anthropic")  # organisation over base
        self.assertTrue(effective["ai"]["enabled"])  # repository over base
        self.assertEqual(effective["ai"]["timeoutSeconds"], 60)  # base kept

    def test_unknown_preset_and_unreadable_locks_are_refused(self):
        base, _, repo = self.layers()
        for org in ({"lockPresets": ["everything"]}, {"lockPresets": "security"}, {"locked": "ai"},
                    {"locked": ["ai..model"]}):
            with self.assertRaises(rb.PolicyError):
                rb.effective_policy(base, org, repo)

    def test_ai_deployment_is_the_model_and_model_wins(self):
        self.assertEqual(rb.ai_facts({"deployment": "acme-a"})["model"], "acme-a")
        self.assertEqual(rb.ai_facts({"deployment": "acme-a", "model": "acme-b"})["model"], "acme-b")

    def test_deployment_is_read_from_the_effective_policy_as_the_review_host_reads_it(self):
        # Without an organisation policy the repository's ai section replaces the base section whole, so its
        # ai.deployment is the model. With one, the layers merge key by key and the base ai.model, read first, wins.
        effective, _ = rb.effective_policy({"ai": {"model": "acme-base"}}, None, {"ai": {"deployment": "acme-repo"}})
        self.assertEqual(rb.ai_facts(effective["ai"])["model"], "acme-repo")
        effective, _ = rb.effective_policy({"ai": {"model": "acme-base"}}, {"gate": {}}, {"ai": {"deployment": "acme-repo"}})
        self.assertEqual(rb.ai_facts(effective["ai"])["model"], "acme-base")

    def test_sections_match_the_review_host(self):
        text = (ROOT / "review-host/src/ReviewHost.Core/PolicySchema.cs").read_text(encoding="utf-8")
        start = text.index('Root { get; } = Obj("",') + len('Root { get; } = Obj(')
        names, depth, i = [], 1, start
        while depth:
            ch = text[i]
            if ch == "(":
                depth += 1
                match = re.search(r'"([A-Za-z]+)"', text[i:i + 80]) if depth == 2 else None
                if match and text[i + 1:].lstrip().startswith('"'):
                    names.append(match.group(1))
            elif ch == ")":
                depth -= 1
            i += 1
        self.assertEqual(tuple(n for n in names if n != "schemaVersion"), rb.SECTIONS)

    def test_without_an_organisation_policy_a_section_is_replaced_whole(self):
        base = {"schemaVersion": "1", "gate": {"advisoryOnly": True, "failThreshold": "Major"}, "ai": {"enabled": False}}
        effective, locked = rb.effective_policy(base, None, {"gate": {"newFindingsOnly": True}, "ai": None, "extra": 1})
        self.assertEqual(effective["gate"], {"newFindingsOnly": True})  # the base keys of gate are gone
        self.assertEqual(effective["ai"], {"enabled": False})  # a null section keeps the base
        self.assertEqual((effective["schemaVersion"], effective["extra"], locked), ("1", 1, []))
        clean = ctl.clean_facts({"policy": rb.policy_facts(effective, locked, ".github/eip/policy.yml", {})})
        self.assertIn("gate.advisoryOnly", clean["policy"]["defaults"])  # shown as the host's default

    def test_empty_organisation_policy_and_unreadable_lock_violation_are_refused(self):
        for org in ({}, {"lockViolation": None}, {"lockViolation": "blok"}, {"lockViolation": ["block"]}):
            with self.assertRaises(rb.PolicyError):
                rb.effective_policy({}, org, {})
        for mode in (" Block ", "WARN"):
            self.assertEqual(rb.effective_policy({}, {"lockViolation": mode, "ai": {"enabled": True}}, {})[0],
                             {"ai": {"enabled": True}})

    def test_keys_no_layer_sets_stay_out_and_rates_need_both(self):
        facts = rb.ai_facts({"costPerMillionInputTokens": 1})
        self.assertEqual(facts, {"ratesSet": False, "baseUrlSet": False})
        self.assertTrue(rb.ai_facts({"baseUrl": "https://ai.acme-co.example"})["baseUrlSet"])
        self.assertFalse(rb.ai_facts({"baseUrl": "  "})["baseUrlSet"])
        self.assertNotIn("acme-co.example", str(rb.ai_facts({"baseUrl": "https://ai.acme-co.example"})))
        self.assertTrue(rb.ai_facts({"costPerMillionInputTokens": 0, "costPerMillionOutputTokens": 1.5})["ratesSet"])
        self.assertFalse(rb.ai_facts({"costPerMillionInputTokens": True, "costPerMillionOutputTokens": 1})["ratesSet"])
        self.assertEqual(rb.ai_facts(["not", "a", "map"]), ["not", "a", "map"])

    def test_yaml_that_is_not_a_map_or_over_the_host_budget_is_refused(self):
        with self.assertRaises(rb.PolicyError):
            rb.load_yaml_map("- a\n- b\n")
        with self.assertRaises(rb.PolicyError):
            rb.load_yaml_map("a: &x [*x]\n")  # an alias inside its own anchor

    @staticmethod
    def bomb(levels):
        """`a: &a [[], ... ten]`, then `levels` maps of ten aliases each to the level before."""
        text = "a: &a [" + ", ".join(["[]"] * 10) + "]\n"
        for i in range(levels):
            name, prev = chr(98 + i), chr(97 + i)
            text += "%s: &%s [%s]\n" % (name, name, ", ".join(["*" + prev] * 10))
        return text

    def test_empty_list_alias_bomb_counts_as_the_review_host_counts(self):
        # Five levels a to e. Nodes: the root map 1, each key 1, a = 11, b = 111, c = 1,111, d = 11,111, e = 111,111.
        self.assertEqual(len(rb.load_yaml_map(self.bomb(3))), 4)  # a to d: 1 + 4 + 12,344 = 12,349 nodes, passes
        with self.assertRaises(rb.PolicyError):
            rb.load_yaml_map(self.bomb(4))  # a to e: over 50,000 nodes once expanded

    def test_depth_counts_as_the_review_host_counts(self):
        def nested(lists):
            return "a: " + "[" * lists + "]" * lists + "\n"
        self.assertIn("a", rb.load_yaml_map(nested(rb.MAX_DEPTH - 1)))  # the root map and 63 lists: 64 levels
        with self.assertRaises(rb.PolicyError):
            rb.load_yaml_map(nested(rb.MAX_DEPTH))

    def test_scalars_keys_maps_and_lists_each_count_one_node(self):
        # The root map 1 + per entry: the key 1 and the value 1 = 1 + 2n nodes.
        entries = (rb.MAX_NODES - 1) // 2
        self.assertEqual(len(rb.load_yaml_map("".join("k%d: 1\n" % i for i in range(entries)))), entries)
        with self.assertRaises(rb.PolicyError):
            rb.load_yaml_map("".join("k%d: 1\n" % i for i in range(entries + 1)))
        self.assertEqual(len(rb.load_yaml_map("a: &a [1, 2]\nb: [*a, *a]\n")["b"]), 2)
        with self.assertRaises(rb.PolicyError):
            rb.load_yaml_map("a: !!python/object:os.system x\n")
        self.assertEqual(rb.load_yaml_map(""), {})


class CollectTests(unittest.TestCase):
    def test_facts_at_the_head_commit(self):
        gh = FakeGh()
        facts = rb.collect(gh, ENV, records())
        self.assertEqual(facts["head"], HEAD)
        self.assertTrue(all(c.endswith("?ref=" + HEAD) for c in gh.calls if REPO + "/contents/" in c))
        self.assertEqual(facts["actions"], {"acting": False, "reviewDispatch": True, "publishBaseline": True, "appToken": False,
                                            "latestRelease": "1.9.0", "pinnedRelease": "1.8.0"})
        self.assertEqual(facts["statusIssue"], 12)
        self.assertEqual(facts["secrets"], [{"name": "OPENAI_API_KEY", "present": False},
                                            {"name": "ACME_ANTHROPIC_KEY", "present": True}])
        policy = facts["policy"]
        self.assertTrue(policy["readable"])
        self.assertEqual((policy["source"], policy["advisoryOnlyInput"]), ("base", False))
        self.assertEqual(policy["ai"]["model"], "acme-model-small")
        self.assertIn("ai.allowedModels", policy["locked"])

    def test_acting_when_a_workflow_calls_the_act_workflow(self):
        doc = records()
        self.assertFalse(rb.collect(FakeGh(), ENV, doc)["actions"]["acting"])
        caller = dict(doc["setup"]["callers"][0], file=".github/workflows/eip-dashboard-controls.yml",
                      workflow="eip-dashboard-controls.yml", publishBaseline=None, useBaseline=None)
        doc["setup"]["callers"].append(caller)
        facts = rb.collect(FakeGh(), ENV, doc)
        self.assertTrue(facts["actions"]["acting"])
        self.assertNotIn("No workflow acts", ctl.render_body(ctl.clean_facts(facts)))
        self.assertFalse(rb.acting(None))  # the act workflow's own collect passes no records

    def test_the_act_workflows_facts_without_records_render_the_same_list(self):
        # The act workflow runs collect without --records; the list must match the rebuild's, or every tick is refused.
        # It does while appToken is false (part 4 must pass the release data when it sets it).
        for doc in (records(), records(latest="v2.0.0", pinned="v1.8.0"), None):
            with_records = ctl.render_block(ctl.clean_facts(rb.collect(FakeGh(), ENV, doc)))
            without = ctl.render_block(ctl.clean_facts(rb.collect(FakeGh(), ENV, None)))
            self.assertEqual(with_records, without)
        with tempfile.TemporaryDirectory() as tmp:
            out = os.path.join(tmp, "facts.json")
            rb.main(["collect", "--out", out], env=ENV, gh=FakeGh())
            with open(out, encoding="utf-8") as handle:
                self.assertEqual(ctl.render_block(ctl.clean_facts(json.load(handle))), without)

    def test_rendered_body_offers_only_what_the_policy_allows(self):
        clean = ctl.clean_facts(rb.collect(FakeGh(), ENV, records()))
        ids = [cid for cid, _ in ctl.controls(clean)]
        self.assertIn("refresh-baseline", ids)
        self.assertNotIn("upgrade", ids)  # needs the App token of part 4
        # two allowed providers: EIP cannot tell which serves which model, so no model box, and the issue says why
        self.assertFalse([cid for cid in ids if cid.startswith(("ai-model=", "ai-provider="))])
        self.assertIn("(model-provider-unchecked)", ctl.render_body(clean))
        self.assertIs(clean["policy"]["deploymentSecret"], False)
        self.assertFalse(any(cid.startswith(("gate-", "ai-max-cost", "dashboard-details")) for cid in ids))  # locked
        body = ctl.render_body(clean)
        self.assertIn("`ACME_ANTHROPIC_KEY`: present", body)
        self.assertNotIn("true", "\n".join(l for l in lines(body) if "ACME" in l))

    def test_a_secret_the_review_caller_does_not_pass_is_not_listed(self):
        caller = rb.parse_review_caller(CALLER, EIP)
        self.assertEqual([s["name"] for s in rb.secret_facts(caller, {})], ["OPENAI_API_KEY", "ACME_ANTHROPIC_KEY"])
        self.assertEqual([s["present"] for s in rb.secret_facts(caller, {})], [None, None])

    def test_unreadable_organisation_policy_offers_no_setting(self):
        facts = rb.collect(FakeGh(fail=("acme-co/eip-policy",)), ENV, records())
        self.assertFalse(facts["policy"]["readable"])
        self.assertEqual(ctl.config_controls(ctl.clean_facts(facts)), [])

    def test_missing_repository_policy_is_an_empty_layer_and_a_missing_branch_offers_no_setting(self):
        files = {(REPO, ".github/eip/policy.yml", HEAD): None}
        facts = rb.collect(FakeGh(files=files), ENV, None)
        self.assertTrue(facts["policy"]["readable"])
        self.assertEqual(facts["policy"]["ai"]["provider"], "anthropic")  # from the organisation layer
        facts = rb.collect(FakeGh(fail=("/contents/.github/eip/",), forbidden="gh: Forbidden (HTTP 403)"), ENV, None)
        self.assertFalse(facts["policy"]["readable"])  # a refusal other than not found is unreadable

    def test_a_404_inside_another_error_is_not_not_found(self):
        error = ("gh: Bad Gateway (HTTP 502) GET https://api.github.com/repos/acme-co/acme-orders-web/contents/"
                 ".github/eip/policy.yml?ref=404")
        facts = rb.collect(FakeGh(fail=("/contents/.github/eip/",), forbidden=error), ENV, None)
        self.assertFalse(facts["policy"]["readable"])
        self.assertFalse(rb._not_found(rb.status.agg.AggregateError("HTTP 404")))
        self.assertTrue(rb._not_found(rb.status.agg.AggregateError("gh: Not Found (HTTP 404)")))
        facts = rb.collect(FakeGh(fail=("/branches/",)), ENV, None)
        self.assertEqual(facts["policy"]["reason"], "review-caller-unreadable")
        self.assertEqual([cid for cid, _ in ctl.controls(ctl.clean_facts(facts))], ["rerun-health"])

    def test_base_policy_is_read_at_the_review_callers_pin(self):
        env = dict(ENV, EIP_REF="a" * 40)  # the dashboard runs another EIP commit than the review caller pins
        gh = FakeGh(files={(EIP, "review-host/policy/policy.yml", "e" * 40): "ai:\n  enabled: false\n  model: acme-pinned\n"})
        facts = rb.collect(gh, env, None)
        self.assertIn("repos/%s/contents/review-host/policy/policy.yml?ref=%s" % (EIP, "e" * 40), gh.calls)
        self.assertTrue(facts["policy"]["readable"])
        facts = rb.collect(FakeGh(), env, None)  # the base at the pin cannot be read
        self.assertFalse(facts["policy"]["readable"])
        caller = CALLER.replace("@" + "e" * 40, "@v1.8.0")
        facts = rb.collect(FakeGh(files={(REPO, ".github/workflows/eip-review.yml", HEAD): caller}), ENV, None)
        self.assertEqual(facts["policy"]["reason"], "review-pin-not-a-commit")

    def test_policy_path_outside_the_pattern_is_not_read(self):
        caller = CALLER.replace("policy-path: .github/eip/policy.yml", "policy-path: ../outside.yml")
        gh = FakeGh(files={(REPO, ".github/workflows/eip-review.yml", HEAD): caller})
        facts = rb.collect(gh, ENV, None)
        self.assertFalse(facts["policy"]["readable"])
        self.assertFalse(any("outside" in c for c in gh.calls))

    def test_organisation_policy_ref_must_be_a_commit_sha(self):
        caller = CALLER.replace(ORG_REF, "main")
        facts = rb.collect(FakeGh(files={(REPO, ".github/workflows/eip-review.yml", HEAD): caller}), ENV, None)
        self.assertEqual(facts["policy"]["reason"], "org-policy-inputs-unreadable")


class PublishTests(unittest.TestCase):
    def body(self, **changes):
        facts = rb.collect(FakeGh(), dict(ENV, **changes), records())
        return ctl.render_body(ctl.clean_facts(facts))

    def test_create_with_label_when_none(self):
        gh = FakeGitHub(label_exists=False)
        url, action = rb.publish(gh, REPO, self.body(), [])
        self.assertEqual(action, "created")
        self.assertEqual(gh.writes()[0][2]["name"], ctl.LABEL)
        self.assertEqual(gh.writes()[1][2]["title"], ctl.TITLE)
        self.assertTrue(url.endswith("/issues/99"))

    def test_a_tick_alone_makes_no_edit(self):
        body = self.body()
        ticked = body.replace("- [ ] Rebuild", "- [x] Rebuild").replace("\n", "\r\n")
        gh = FakeGitHub([issue(5, body=ticked)])
        self.assertEqual(rb.publish(gh, REPO, body, [])[1], "unchanged")
        self.assertEqual(gh.writes(), [])

    def test_edit_when_the_controls_change(self):
        old = self.body()
        new = self.body(SECRET_PRESENT_OPENAI_API_KEY="true")
        gh = FakeGitHub([issue(5, body=old)])
        self.assertEqual(rb.publish(gh, REPO, new, [])[1], "updated")
        self.assertEqual(gh.writes(), [("PATCH", "/repos/%s/issues/5" % REPO, {"body": new})])

    def test_only_the_bots_issue_with_the_marker_counts(self):
        body = self.body()
        forged = [issue(3, user=PERSON, body=body), issue(4, body="no marker\n" + body),
                  issue(6, user={"login": "acme-helper[bot]", "type": "Bot"}, body=body),
                  dict(issue(7, body=body), pull_request={})]
        self.assertEqual(rb.plan(forged, body), [("create", None)])

    def test_closed_issue_is_reopened_and_label_added_and_duplicates_commented_once(self):
        body = self.body()
        comments = {9: [{"user": BOT, "body": rb.DUPLICATE_MARKER + "\nseen"}]}
        gh = FakeGitHub([issue(5, body=body, state="closed", labels=()), issue(8, body=body), issue(9, body=body)],
                        comments=comments)
        notes = []
        self.assertEqual(rb.publish(gh, REPO, body, notes)[1], "reopened")
        writes = gh.writes()
        self.assertEqual(writes[0][2], {"state": "open", "state_reason": "reopened"})
        self.assertEqual(writes[1][2], {"labels": [ctl.LABEL]})
        self.assertEqual([w[1] for w in writes[2:]], ["/repos/%s/issues/8/comments" % REPO])
        self.assertEqual(len(notes), 2)

    def test_dry_run_writes_the_body_and_calls_nothing(self):
        with tempfile.TemporaryDirectory() as tmp:
            facts_path, body_path = os.path.join(tmp, "facts.json"), os.path.join(tmp, "controls.md")
            summary = os.path.join(tmp, "summary.md")
            with open(facts_path, "w", encoding="utf-8") as handle:
                json.dump(rb.collect(FakeGh(), ENV, records()), handle)
            gh = FakeGitHub()
            env = {"EIP_REPO": REPO, "EVENT_NAME": "pull_request", "DRY_RUN": "false", "GITHUB_STEP_SUMMARY": summary}
            rb.main(["publish", "--facts", facts_path, "--body", body_path], env=env, gh=gh)
            with open(body_path, encoding="utf-8") as handle:
                self.assertEqual(lines(handle.read())[0], ctl.MARKER)
            self.assertEqual(gh.calls, [])
            with open(summary, encoding="utf-8") as handle:
                self.assertIn("dry run", handle.read())

    def test_collect_command_writes_facts_outside_the_checkout(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = os.path.join(tmp, "facts.json")
            rb.main(["collect", "--records", os.path.join(tmp, "missing.json"), "--out", out], env=ENV, gh=FakeGh())
            with open(out, encoding="utf-8") as handle:
                self.assertTrue(json.load(handle)["policy"]["readable"])

    def test_output_files_are_new_and_never_links(self):
        with tempfile.TemporaryDirectory() as tmp:
            target, link = os.path.join(tmp, "target"), os.path.join(tmp, "link")
            rb.write_new(target, "x")
            with self.assertRaises(FileExistsError):
                rb.write_new(target, "y")
            os.symlink(target, link)
            with self.assertRaises(OSError):
                rb.write_new(link, "y")

    def test_script_never_uses_splitlines(self):
        text = (HERE.parent / "eip-dashboard-controls-issue.py").read_text(encoding="utf-8")
        self.assertNotIn(".splitlines(", text)


if __name__ == "__main__":
    unittest.main()
