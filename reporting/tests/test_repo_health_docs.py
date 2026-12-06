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


def load_generator():
    spec = importlib.util.spec_from_file_location("default_report", REPO_HEALTH / "default_report.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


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

    def test_the_sample_issue_matches_the_generator_on_the_fixture(self):
        module = load_generator()
        report = module.build(ROOT / "reporting" / "tests" / "fixtures" / "acme-orders-web")
        self.assertEqual(report, json.loads((REPO_HEALTH / "sample-report.json").read_text(encoding="utf-8")))
        blocks = fenced_blocks(section(README, "What the issue looks like"), "markdown")
        lines = module.markdown(report).splitlines()
        self.assertIn(f"**{lines[0][2:]}**", README)
        self.assertEqual(blocks[0].strip(), "\n".join(lines[1:]).strip())
        ci = next(c for c in report["categories"] if c["id"] == "ci")
        self.assertEqual(blocks[1].strip(), module.detail(ci).strip())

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
