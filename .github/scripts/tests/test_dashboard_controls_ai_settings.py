"""Tests for the AI provider, AI model and hard cost stop boxes of the EIP dashboard controls (step 4, part 4, of
docs/design/eip-dashboard-issue.md): only values from the policy's allow-lists and the provisional presets are
written, a model name becomes a deterministic, collision-safe branch slug and is written as a double-quoted scalar
that reads back exactly, a provider and model pair that EIP cannot check is refused in plain words, hostile model
names never reach a branch, a file or a reply, and the whole path from the tick to the pull request runs against the
fake GitHub client. Synthetic names only (acme-co/acme-orders-web)."""
import copy
import importlib.util
import json
import subprocess
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("controls_policy_pr_tests", HERE / "test_dashboard_controls_policy_pr.py")
base = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(base)
act, editor, ctl, load = base.act, base.editor, base.ctl, base.load
FakeGitHub, DAY, REPO, HEAD = base.FakeGitHub, base.DAY, base.REPO, base.HEAD

POLICY = """# Policy of acme-orders-web.
gate:
  advisoryOnly: true

ai:
  enabled: true
  provider: anthropic   # the approved provider
  model: 'acme-model-small'  # chosen by the platform team
  allowedProviders: [anthropic]
  allowedModels: [acme-model-small, "acme/model:v1.2", "1.0", "acme-*"]
  maxCostPerRun: 0.25
  costCurrency: EUR
  costPerMillionInputTokens: 3
  costPerMillionOutputTokens: 15
"""
LAYERS = {"base": {"gate": {"advisoryOnly": True}, "ai": {"enabled": False}}, "org": None}
FACTS = {
    "repository": REPO, "serverUrl": "https://github.com", "statusIssue": 12, "head": HEAD,
    "eipDocs": {"repository": "acme-co/eip", "ref": "e" * 40},
    "actions": {"acting": True, "reviewDispatch": False, "publishBaseline": False, "appToken": False},
    "policy": {"readable": True, "path": ".github/eip/policy.yml", "source": "base", "advisoryOnlyInput": True,
               "orgPolicy": False, "deploymentSecret": False, "locked": [],
               "ai": {"enabled": True, "provider": "anthropic", "model": "acme-model-small",
                      "allowedProviders": ["anthropic"],
                      "allowedModels": ["acme-model-small", "acme/model:v1.2", "1.0", "acme-*"],
                      "maxCostPerRun": 0.25, "costBudgetPerRun": 0.10, "ratesSet": True, "costCurrency": "EUR",
                      "baseUrlSet": False},
               "gate": {"advisoryOnly": True, "newFindingsOnly": False}, "dashboard": {"details": True},
               "layers": LAYERS},
    "secrets": []}
BODY = ctl.render_body(ctl.clean_facts(FACTS))
ENV = base.ENV
# Model names a hostile policy author could list; none has the strict form, so none is ever offered or written.
HOSTILE = ("x -->", "a\n- [x] b", 'a"b', "a\\b", "$(touch x)", "a b", "../x", "a..b/../c", "-a", "a--b", "a*", "*",
           "é", "a b", "a:b\r", "a" * 65, "", "a~1", "a^b", "a?b", "a[b", "a;b")


def tick(*cids):
    return base.tick(BODY, *cids)


def event(after):
    return {"action": "edited", "issue": {"number": 7, "user": base.BOT, "body": after}, "sender": base.PERSON,
            "changes": {"body": {"from": BODY}}}


def reply_for(gh, setting, facts=FACTS):
    return act.act(gh, ENV, event(tick(setting)), "act", "", [], setting, copy.deepcopy(facts), DAY)


def facts_with(**ai):
    facts = copy.deepcopy(FACTS)
    facts["policy"]["ai"].update(ai)
    return facts


class OfferTests(unittest.TestCase):
    def test_the_issue_offers_exact_models_and_the_presets_and_all_of_them_act(self):
        ids = [cid for cid, _ in ctl.controls(ctl.clean_facts(FACTS))]
        self.assertEqual([c for c in ids if c.startswith("ai-model=")], ["ai-model=acme/model:v1.2", "ai-model=1.0"])
        self.assertEqual([c for c in ids if c.startswith("ai-max-cost=")],
                         ["ai-max-cost=0.10", "ai-max-cost=0.50", "ai-max-cost=1.00"])
        self.assertNotIn("act yet", BODY)
        self.assertIn("Stop AI review at 0.50 EUR per run", BODY)

    def test_hostile_model_names_are_never_offered_or_written(self):
        clean = ctl.clean_facts(facts_with(allowedModels=list(HOSTILE)))
        self.assertEqual(clean["policy"]["ai"]["allowedModels"], [])
        for name in HOSTILE:
            self.assertIsNone(editor.change("ai-model=" + name), repr(name))
            with self.assertRaises(SystemExit, msg=repr(name)):
                act.checked_values({"OUTCOME": "act", "CODE": "", "CONTROLS": "", "SETTING": "ai-model=" + name})
            with self.assertRaises(ValueError, msg=repr(name)):
                editor.literal(name)


class SlugTests(unittest.TestCase):
    def test_branch_names_are_valid_deterministic_and_collision_safe(self):
        names = ["acme/model:v1.2", "acme.model:v1.2", "ACME/model:v1.2", "acme-model-v1-2", "1.0", "a" * 64,
                 "a" * 63 + "b", "acme-model-small"]
        branches = [act.branch_name("ai-model=" + n, DAY) for n in names]
        self.assertEqual(len(set(branches)), len(names))  # names that read the same still differ by the hash
        self.assertEqual(branches, [act.branch_name("ai-model=" + n, DAY) for n in names])  # deterministic
        self.assertEqual(branches[0], "eip-controls/ai-model-acme-model-v1-2-%s-%s"
                         % (act.hashlib.sha256(b"acme/model:v1.2").hexdigest()[:10], DAY))
        for branch in branches + [act.branch_name("ai-max-cost=0.25", DAY), act.branch_name("ai-provider=ollama", DAY)]:
            self.assertRegex(branch, r"^eip-controls/[a-z0-9-]+-\d{4}-\d{2}-\d{2}$")
            result = subprocess.run(["git", "check-ref-format", "refs/heads/" + branch], capture_output=True)
            self.assertEqual(result.returncode, 0, branch)
        self.assertEqual(act.branch_name("ai-max-cost=0.25", DAY), "eip-controls/ai-max-cost-0-25-%s" % DAY)
        # a replay match of one box never takes the branch of another
        self.assertTrue(act.is_branch_of("ai-model=" + names[0], branches[0]))
        self.assertFalse(act.is_branch_of("ai-model=" + names[0], branches[1]))

    def test_openai_never_matches_openai_compatible_and_a_crafted_name_never_matches_another_model(self):
        self.assertFalse(act.is_branch_of("ai-provider=openai", act.branch_name("ai-provider=openai-compatible", DAY)))
        self.assertTrue(act.is_branch_of("ai-provider=openai", act.branch_name("ai-provider=openai", DAY)))
        crafted = "foo-%s-x" % act.hashlib.sha256(b"foo").hexdigest()[:10]
        crafted_branch = act.branch_name("ai-model=" + crafted, DAY)
        self.assertTrue(crafted_branch.startswith(act._branch_prefix("ai-model=foo")))  # what a prefix match would take
        self.assertFalse(act.is_branch_of("ai-model=foo", crafted_branch))
        open_pull = {"number": 3, "state": "open", "html_url": "https://github.com/%s/pull/3" % REPO,
                     "head": {"ref": crafted_branch, "repo": {"full_name": REPO}}, "user": {"login": "github-actions[bot]"}}
        self.assertIsNone(act.existing_pull(FakeGitHub(pulls=[open_pull]), REPO, "ai-model=foo"))
        compatible = dict(open_pull, head={"ref": act.branch_name("ai-provider=openai-compatible", DAY),
                                           "repo": {"full_name": REPO}})
        self.assertIsNone(act.existing_pull(FakeGitHub(pulls=[compatible]), REPO, "ai-provider=openai"))
        self.assertFalse(act.is_branch_of("ai-provider=openai", act.branch_name("ai-provider=openai", DAY) + "-x"))


class EditTests(unittest.TestCase):
    def test_a_model_is_written_quoted_and_reads_back_exactly(self):
        for name in ("acme/model:v1.2", "1.0", "true", "null", "0x1F", "yes", "acme-model-large"):
            out = editor.set_value(POLICY, "ai", "model", name, False, load)
            self.assertIn("  model: \"%s\"  # chosen by the platform team\n" % name, out)
            self.assertEqual(load(out)["ai"]["model"], name)
            self.assertIsInstance(load(out)["ai"]["model"], str)

    def test_a_cost_and_a_provider_change_one_line(self):
        out = editor.set_value(POLICY, "ai", "maxCostPerRun", 0.5, False, load)
        self.assertEqual([(a, b) for a, b in zip(POLICY.split("\n"), out.split("\n")) if a != b],
                         [("  maxCostPerRun: 0.25", "  maxCostPerRun: 0.50")])
        out = editor.set_value(POLICY, "ai", "provider", "ollama", False, load)
        self.assertIn('  provider: "ollama"   # the approved provider\n', out)

    def test_a_quoted_current_cost_equal_to_the_preset_is_no_change(self):
        quoted = POLICY.replace("  maxCostPerRun: 0.25", '  maxCostPerRun: "0.10"')
        with self.assertRaises(editor.EditRefused) as caught:
            editor.set_value(quoted, "ai", "maxCostPerRun", 0.1, False, load)
        self.assertEqual(caught.exception.code, "no-change")
        self.assertEqual(load(editor.set_value(quoted, "ai", "maxCostPerRun", 0.5, False, load))["ai"]["maxCostPerRun"],
                         0.5)
        facts = facts_with(maxCostPerRun="0.10")
        gh = FakeGitHub(policy=quoted)
        self.assertIn("(setting-not-offered)", reply_for(gh, "ai-max-cost=0.10", facts))
        self.assertEqual(gh.commits, {})

    def test_no_change_and_a_value_that_is_not_one_word_are_refused(self):
        with self.assertRaises(editor.EditRefused) as caught:
            editor.set_value(POLICY, "ai", "maxCostPerRun", 0.25, False, load)
        self.assertEqual(caught.exception.code, "no-change")
        multi = POLICY.replace("  model: 'acme-model-small'  # chosen by the platform team",
                               "  model: >-\n    acme-model-small")
        with self.assertRaises(editor.EditRefused) as caught:
            editor.set_value(multi, "ai", "model", "1.0", False, load)
        self.assertEqual(caught.exception.code, "value-not-plain")


class PullTests(unittest.TestCase):
    def test_a_model_tick_opens_a_pull_request_with_a_slug_branch_and_the_exact_name(self):
        gh = FakeGitHub(policy=POLICY)
        reply = reply_for(gh, "ai-model=acme/model:v1.2")
        branch = act.branch_name("ai-model=acme/model:v1.2", DAY)
        self.assertIn(branch, gh.refs)
        files = gh.files()
        slug = act.target_slug("ai-model=acme/model:v1.2")
        self.assertEqual(sorted(files), [".github/eip/controls/ai-model-%s-5150.json" % slug, ".github/eip/policy.yml"])
        self.assertEqual(load(files[".github/eip/policy.yml"])["ai"]["model"], "acme/model:v1.2")
        record = json.loads(files[".github/eip/controls/ai-model-%s-5150.json" % slug])
        self.assertEqual((record["target"], record["value"], record["setting"]),
                         ("acme/model:v1.2", "acme/model:v1.2", "ai.model"))
        base.validate_record(self, record)

        pull = gh.pulls[0]
        self.assertEqual(pull["title"], 'EIP controls: use the AI model `acme/model:v1.2` (ai.model: "acme/model:v1.2")')
        self.assertIn("| `acme-model-small` | `acme/model:v1.2` (written as `\"acme/model:v1.2\"`) |", pull["body"])
        self.assertIn("Check that `anthropic` serves the model `acme/model:v1.2` before you merge.", pull["body"])
        self.assertIn("first 10 characters of a SHA-256 hash (a fingerprint) of the exact model name", pull["body"])
        self.assertIn("EIP opened [pull request #15]", reply)

    def test_the_record_schema_ties_the_value_type_to_the_setting(self):
        schema = json.loads((HERE.parents[2] / "schemas" / "controls-record.schema.json").read_text(encoding="utf-8"))
        record = {"schema": "eip-controls-record", "schemaVersion": "1.1", "control": "ai-max-cost", "target": "0.25",
                  "setting": "ai.maxCostPerRun", "value": 0.25, "policyFile": ".github/eip/policy.yml",
                  "tickedBy": "acme-dev", "issue": 7, "run": 5150, "baseCommit": HEAD, "date": DAY}
        cases = (("ai.maxCostPerRun", 0.25, "0.25"), ("ai.model", "1.0", 1.0), ("ai.provider", "openai", True),
                 ("ai.enabled", True, "true"), ("gate.advisoryOnly", False, 0), ("ai.maxCostPerRun", 1, True))
        # by hand first, so the rules hold even without jsonschema
        self.assertEqual(len(schema["allOf"]), 4)  # booleans, strings, a cost, and the templates-sync box
        for setting, good, bad in cases:
            self.assertEqual(base.value_type_problems(schema, dict(record, setting=setting, value=good)), [], setting)
            self.assertNotEqual(base.value_type_problems(schema, dict(record, setting=setting, value=bad)), [], setting)
        jsonschema = base.load_jsonschema(self)
        if jsonschema is None:
            return
        jsonschema.validate(record, schema)
        for setting, good, bad in cases:
            jsonschema.validate(dict(record, setting=setting, value=good), schema)
            with self.assertRaises(jsonschema.ValidationError, msg=setting):
                jsonschema.validate(dict(record, setting=setting, value=bad), schema)

    def test_a_cost_tick_names_the_currency_and_the_provisional_presets(self):
        gh = FakeGitHub(policy=POLICY)
        reply = reply_for(gh, "ai-max-cost=1.00")
        self.assertIn("**Stop AI review at 1.00 EUR per run**", reply)
        body = gh.pulls[0]["body"]
        self.assertIn("| 0.25 EUR | 1.00 EUR (written as `1.00`) |", body)
        self.assertIn("are provisional", body)
        self.assertEqual(load(gh.files()[".github/eip/policy.yml"])["ai"]["maxCostPerRun"], 1.0)
        self.assertIn("eip-controls/ai-max-cost-1-00-%s" % DAY, gh.refs)

    def test_a_provider_tick_without_a_named_model(self):
        policy = POLICY.replace("  model: 'acme-model-small'  # chosen by the platform team\n", "").replace(
            "allowedProviders: [anthropic]", "allowedProviders: [anthropic, openai]")
        facts = facts_with(model=None, allowedProviders=["anthropic", "openai"])
        gh = FakeGitHub(policy=policy)
        reply = reply_for(gh, "ai-provider=openai", facts)
        self.assertIn("EIP opened [pull request #15]", reply)
        self.assertEqual(load(gh.files()[".github/eip/policy.yml"])["ai"]["provider"], "openai")
        body = gh.pulls[0]["body"]
        self.assertIn("the policy names no model, so reviews use `gpt-4o`, the policy reader's default ([Default model]"
                      "(https://github.com/acme-co/eip/blob/%s/docs/ai-providers.md#azure-openai)); set `ai.model` if "
                      "`openai` does not serve it." % ("e" * 40), body)
        self.assertIn("docs/ai-providers.md#workflow-secrets", body)

    def test_providers_that_need_a_model_are_refused_without_one(self):
        for target in ("anthropic", "ollama", "openai-compatible"):
            facts = facts_with(provider="openai", model=None, allowedProviders=["openai", target])
            gh = FakeGitHub(policy=POLICY)
            reply = reply_for(gh, "ai-provider=" + target, facts)
            self.assertIn("(provider-needs-model)", reply, target)
            self.assertEqual([c for c in gh.calls if c[0] != "GET"], [], target)

    def test_pairs_that_cannot_be_checked_are_refused_in_plain_words(self):
        cases = (
            ("ai-provider=ollama", facts_with(allowedProviders=["anthropic", "ollama"]), "provider-model-unchecked"),
            ("ai-provider=ollama", facts_with(model=None, baseUrlSet=True, allowedProviders=["anthropic", "ollama"]),
             "provider-endpoint-unchecked"),
            ("ai-model=1.0", facts_with(allowedProviders=["anthropic", "openai"]), "model-provider-unchecked"),
            ("ai-model=1.0", facts_with(provider=None), "model-provider-unchecked"),
        )
        for setting, facts, code in cases:
            gh = FakeGitHub(policy=POLICY)
            reply = reply_for(gh, setting, facts)
            self.assertIn("EIP did nothing for this box: %s (%s)." % (ctl.PAIRING_WORDS[code], code), reply)
            self.assertEqual([c for c in gh.calls if c[0] != "GET"], [], setting)
        azure = copy.deepcopy(facts_with(provider="azure-openai", allowedProviders=["azure-openai"]))
        azure["policy"]["deploymentSecret"] = True
        self.assertIn("(model-deployment-secret)", reply_for(FakeGitHub(policy=POLICY), "ai-model=1.0", azure))

    def test_values_off_the_allow_lists_or_unpriced_costs_are_refused(self):
        gh = FakeGitHub(policy=POLICY)
        self.assertIn("(value-not-allowed)", reply_for(gh, "ai-model=acme-model-large"))
        self.assertIn("(value-not-allowed)", reply_for(gh, "ai-model=ACME/model:v1.2"))  # exact names only
        self.assertIn("(cost-unpriced)", reply_for(gh, "ai-max-cost=0.50", facts_with(ratesSet=False)))
        self.assertIn("(setting-not-offered)", reply_for(gh, "ai-max-cost=0.25"))  # already the value
        self.assertIn("(setting-locked)", reply_for(gh, "ai-model=1.0", copy.deepcopy(dict(
            FACTS, policy=dict(FACTS["policy"], locked=["ai.model"])))))
        self.assertEqual(gh.pulls, [])

    def test_end_to_end_from_the_tick_to_the_reply(self):
        gh = FakeGitHub(policy=POLICY)
        runner = base.EndToEndTests()
        original = base.FACTS, base.BODY
        base.FACTS, base.BODY = FACTS, BODY
        try:
            out = runner.run_all(event(tick("ai-model=acme/model:v1.2")), gh, act_facts=FACTS)
        finally:
            base.FACTS, base.BODY = original
        self.assertEqual(out["setting"], "ai-model=acme/model:v1.2")
        comment = [c for c in gh.calls if c[1].endswith("/comments")][0][2]["body"]
        self.assertIn("EIP opened [pull request #15]", comment)
        self.assertIn('`ai.model` in `.github/eip/policy.yml` (to `"acme/model:v1.2"`)', comment)


if __name__ == "__main__":
    unittest.main()
