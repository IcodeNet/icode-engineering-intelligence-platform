"""Keeps reporting/repo-health/README.md in step with the caller template and the generator.

Run from the repository root:
    python3 -m unittest discover -s reporting/tests -v
"""
import importlib.util
import json
import pathlib
import re
import textwrap
import unittest

import yaml

ROOT = pathlib.Path(__file__).resolve().parents[2]
REPO_HEALTH = ROOT / "reporting" / "repo-health"
README = (REPO_HEALTH / "README.md").read_text(encoding="utf-8")
TEMPLATE = (ROOT / "docs" / "repo-health-template.yml").read_text(encoding="utf-8")
WORKFLOW = yaml.safe_load((ROOT / ".github" / "workflows" / "eip-repo-health.yml").read_text(encoding="utf-8"))


def load_module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def load_generator():
    return load_module("default_report", REPO_HEALTH / "default_report.py")


def fenced_blocks(text, lang):
    return [textwrap.dedent(m.group(1)) for m in re.finditer(r"^[ ]*```%s\n(.*?)^[ ]*```$" % lang, text, re.S | re.M)]


def section(text, heading):
    """The lines under a level-2 heading up to the next level-2 heading outside a code fence."""
    out, inside, fenced = [], False, False
    for line in text.splitlines():
        if line.lstrip().startswith("```"):
            fenced = not fenced
        if not fenced and line.startswith("## "):
            inside = line == f"## {heading}"
            continue
        if inside:
            out.append(line)
    return "\n".join(out) + "\n"


class ReadmeTests(unittest.TestCase):
    def test_the_first_section_is_the_two_minute_set_up(self):
        headings = re.findall(r"^## (.+)$", README, re.M)
        self.assertEqual(headings[0], "Set up in two minutes")

    def test_the_set_up_block_is_the_template_without_its_header_comment(self):
        body = "\n".join(line for line in TEMPLATE.splitlines() if not line.startswith("#")).strip() + "\n"
        self.assertEqual(fenced_blocks(section(README, "Set up in two minutes"), "yaml")[0].strip() + "\n", body)

    def test_the_sample_issue_matches_the_generator_on_the_fixtures(self):
        module = load_generator()
        report = module.build(ROOT / "reporting" / "tests" / "fixtures" / "acme-orders-web")
        self.assertEqual(report, json.loads((REPO_HEALTH / "sample-report.json").read_text(encoding="utf-8")))
        flow = load_module("delivery_flow", REPO_HEALTH / "delivery_flow.py")
        api = json.loads((ROOT / "reporting" / "tests" / "fixtures" / "repo-health-flow" / "api.json").read_text(encoding="utf-8"))
        reply = load_module("test_delivery_flow", ROOT / "reporting" / "tests" / "test_delivery_flow.py").reply
        snapshot = flow.collect("acme-co/acme-orders-web", flow.parse_time("2026-11-23T06:17:00Z"),
                                gh=lambda args: reply(api[args[-1]]), log=lambda _m: None)
        history = json.loads((ROOT / "reporting" / "tests" / "fixtures" / "repo-health-flow" / "history.json").read_text(encoding="utf-8"))
        report = module.build(ROOT / "reporting" / "tests" / "fixtures" / "acme-orders-web", "default", snapshot["private"])
        body, _ = module.flow_report(report, snapshot, flow.options_from(), history=history)
        head = body.split("\n## Delivery flow")[0].split("\n")
        blocks = fenced_blocks(section(README, "What the issue looks like"), "markdown")
        self.assertIn(f"**{head[0][2:]}**", README)
        self.assertEqual(blocks[0].strip(), "\n".join(head[2:]).strip())
        # The folded Repo hygiene section, shown for the same repository as if it were private.
        escape = load_module("eip_markdown", ROOT / ".github" / "scripts" / "eip_markdown.py").md_escape
        private = module.build(ROOT / "reporting" / "tests" / "fixtures" / "acme-orders-web", "default", True)
        section_text = module.hygiene_section(private, escape, flow.DEFAULT_DOCS_URL, flow.LIGHT_MARK)
        self.assertEqual(blocks[1].strip(), section_text.strip())
        self.assertIn('"{}"'.format(section_text.split("<summary>")[1].split(" (select")[0]), section(README, "What the issue looks like"))

    def test_the_not_applicable_tables_list_every_allowed_check_id(self):
        module = load_generator()
        table = section(README, "Not applicable checks")
        self.assertEqual(re.findall(r"^\| `([a-z-]+)` \| ", table, re.M)[-len(module.NOT_APPLICABLE_IDS):], list(module.NOT_APPLICABLE_IDS))
        for cid in module.PRIVATE_DEFAULT:
            self.assertIn("(`{}`)".format(cid), table)

    def test_the_score_rules_table_lists_every_rule_with_its_points(self):
        flow = load_module("delivery_flow", REPO_HEALTH / "delivery_flow.py")
        table = section(README, "How the scores are worked out")
        rows = re.findall(r"^\| (?!Rule|-)(.+?) \| (\d+)(?: each, at most (\d+))? \|$", table, re.M)
        self.assertEqual([(int(points), int(cap) if cap else None) for _, points, cap in rows],
                         [(points, flow.RULE_CAPS.get(rule)) for rule, (points, _) in flow.RULES.items()])

    def test_the_action_rules_table_lists_every_rule_in_priority_order(self):
        flow = load_module("delivery_flow", REPO_HEALTH / "delivery_flow.py")
        table = section(README, "Recommended actions")
        rows = re.findall(r"^\| (\d+) \| (.+?) \(`([a-z-]+)`\) \| (.+?) \| (.+?) \|$", table, re.M)
        self.assertEqual([(int(p), t, c, trig, what) for p, t, c, trig, what in rows],
                         [(i + 1, t, c, trig, what) for i, (c, t, trig, what) in enumerate(flow.ACTION_RULES)])
        self.assertIn(flow.ACTION_ORDER_REASON, table)

    def test_the_schema_and_the_week_document_list_every_action_code(self):
        flow = load_module("delivery_flow", REPO_HEALTH / "delivery_flow.py")
        codes = [code for code, _, _, _ in flow.ACTION_RULES]
        schema = json.loads((ROOT / "schemas" / "repo-health-week.schema.json").read_text(encoding="utf-8"))
        pattern = "^(" + "|".join(codes) + ")$"
        self.assertEqual(schema["properties"]["actions"]["items"]["properties"]["code"]["pattern"], pattern)
        self.assertEqual(schema["properties"]["actionsNotShown"]["items"]["pattern"], pattern)
        self.assertEqual(schema["properties"]["settings"]["properties"]["actionRules"]["properties"]["order"]["items"]["pattern"], pattern)
        week_doc = (ROOT / "docs" / "repo-health-week.md").read_text(encoding="utf-8")
        row = next(line for line in week_doc.splitlines() if line.startswith("| `code` |"))
        self.assertEqual(re.findall(r"`([a-z]+(?:-[a-z]+)+)`", row), codes)

    def test_every_stuck_reason_is_documented(self):
        flow = load_module("delivery_flow", REPO_HEALTH / "delivery_flow.py")
        table = section(README, "Why a pull request is stuck")
        self.assertEqual(sorted(re.findall(r"^\| `([a-z-]+)` \|", table, re.M)), sorted(flow.REASONS))

    def test_the_inputs_table_names_every_workflow_input(self):
        inputs = WORKFLOW.get("on", WORKFLOW.get(True))["workflow_call"]["inputs"]
        table = section(README, "Inputs")
        documented = re.findall(r"^\| `([a-z-]+)` \|", table, re.M)
        self.assertEqual(sorted(documented), sorted(inputs))

    def test_the_legacy_route_is_labelled(self):
        self.assertIn("## Legacy route: render a workflow from a template", README)
        self.assertLess(README.index("## Set up in two minutes"), README.index("## Legacy route"))


if __name__ == "__main__":
    unittest.main()
