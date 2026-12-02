"""Structure test for .github/workflows/eip-ai-eval.yml.

The live evaluation spends provider budget, so the workflow must never start by itself. The test reads the file as text (no YAML parser is needed) and fails when:
  - any trigger other than workflow_dispatch appears,
  - the permissions are anything but contents: read, at the workflow or at a job,
  - an action is not pinned to a full commit SHA,
  - a secret is used anywhere but as an environment variable of a step,
  - an expression is written inside a run script,
  - the live job does not run in the ai-eval environment (where the owner keeps the keys behind branch and reviewer protection),
and when the repository's own CI sets the variable that turns the live test on.
"""

import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = ROOT / ".github" / "workflows" / "eip-ai-eval.yml"
CI = ROOT / ".github" / "workflows" / "ci.yml"


def code_lines(path):
    """The lines of the file without comment lines."""
    return [line for line in path.read_text(encoding="utf-8").splitlines() if not line.lstrip().startswith("#")]


def run_script_lines(lines):
    """The lines of every `run:` value, whether on the same line or in a block."""
    found = []
    i = 0
    while i < len(lines):
        match = re.match(r"^(\s*)(?:- )?run:\s*(.*)$", lines[i])
        if not match:
            i += 1
            continue
        indent = len(match.group(1))
        rest = match.group(2).strip()
        if rest and rest not in ("|", ">", "|-", ">-"):
            found.append(rest)
            i += 1
            continue
        i += 1
        while i < len(lines) and (not lines[i].strip() or len(lines[i]) - len(lines[i].lstrip()) > indent):
            found.append(lines[i])
            i += 1
    return found


class AiEvalWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.lines = code_lines(WORKFLOW)
        self.text = "\n".join(self.lines)

    def test_the_only_trigger_is_workflow_dispatch(self):
        match = re.search(r"^on:\n((?:[ \t]+.*\n|\n)+)", self.text + "\n", re.M)
        self.assertIsNotNone(match, "no on: block")
        triggers = re.findall(r"^  ([a-z_]+):", match.group(1), re.M)
        self.assertEqual(triggers, ["workflow_dispatch"])
        for forbidden in ("pull_request", "push:", "schedule:", "workflow_call", "workflow_run", "issue_comment"):
            self.assertNotIn(forbidden, self.text)

    def test_permissions_are_contents_read_only(self):
        self.assertEqual(len(re.findall(r"^permissions:", self.text, re.M)), 1)
        self.assertRegex(self.text, r"(?m)^permissions:\n  contents: read\n(?!  )")
        self.assertNotRegex(self.text, r"(?m)^[ \t]+permissions:")
        self.assertNotRegex(self.text, r":\s*write\b")

    def test_the_live_job_runs_in_the_ai_eval_environment(self):
        self.assertRegex(self.text, r"(?m)^    environment: ai-eval$")
        self.assertEqual(len(re.findall(r"(?m)^\s+environment:", self.text)), 1)

    def test_every_pinned_action_names_its_version(self):
        for line in self.text.splitlines():
            if re.match(r"^\s*(?:- )?uses:", line):
                self.assertRegex(line, r"@[0-9a-f]{40} # v\d+(\.\d+)*$", line)

    def test_every_action_is_pinned_to_a_full_commit_sha(self):
        uses = re.findall(r"^\s*(?:- )?uses:\s*(\S+)", self.text, re.M)
        self.assertTrue(uses)
        for value in uses:
            self.assertRegex(value, r"^[A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+@[0-9a-f]{40}$", value)

    def test_secrets_are_only_environment_variables_of_a_step(self):
        for line in self.lines:
            if "secrets." in line:
                self.assertRegex(line, r"^\s+[A-Z][A-Z0-9_]*: \$\{\{ secrets\.[A-Z][A-Z0-9_]* \}\}$", line)

    def test_no_expression_is_written_inside_a_run_script(self):
        scripts = run_script_lines(self.lines)
        self.assertTrue(scripts)
        for line in scripts:
            self.assertNotIn("${{", line, line)

    def test_the_live_test_is_switched_on_only_by_this_workflow(self):
        self.assertIn('EIP_AI_EVAL_LIVE: "1"', self.text)
        self.assertNotIn("EIP_AI_EVAL_LIVE", CI.read_text(encoding="utf-8"))

    def test_the_job_does_nothing_without_a_key(self):
        self.assertIn("present=false", self.text)
        steps = re.split(r"(?m)^      - name: ", self.text)[1:]
        self.assertGreaterEqual(len(steps), 5)
        for step in steps:
            name = step.splitlines()[0]
            if name == "Check for provider keys":
                continue
            self.assertIn("steps.keys.outputs.present == 'true'", step, name + " does not wait for a key")

    def test_the_scorecard_is_printed_to_the_log_without_the_recordings(self):
        steps = re.split(r"(?m)^      - name: ", self.text)[1:]
        printing = [step for step in steps if step.startswith("Print the scorecard in the job log")]
        self.assertEqual(len(printing), 1)
        step = printing[0]
        self.assertIn('echo "::group::Scorecard"', step)
        self.assertIn('echo "::endgroup::"', step)
        self.assertIn("scorecard.md", step)
        self.assertIn("scorecard.json", step)
        self.assertNotIn("recording", step.replace("The recordings (the model replies) stay in the artefact.", ""))
        self.assertNotRegex(step, r"secrets\.|\bset -x\b|\benv\b\s*$|printenv")


if __name__ == "__main__":
    unittest.main()
