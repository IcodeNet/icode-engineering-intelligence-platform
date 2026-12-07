"""Structure test for .github/workflows/eip-wiki-publish.yml.

The workflow pushes to the wiki repository, so its shape is pinned here. The test reads the file as text and fails when:
  - it starts from anything but a push to master that changes docs/wiki or the workflow file, or a manual run, or the job
    can publish from a branch other than master,
  - it does not run one publish at a time (concurrency: wiki),
  - the workflow grants a permission at the top level, or the job holds anything but contents: write,
  - an action is not pinned to a full commit SHA with its version, the checkout keeps credentials, or an expression is written
    inside a run script,
  - a failed clone of the wiki repository does not stop the run with an ::error that tells the owner how to create the first page,
  - the token reaches git other than through the GIT_CONFIG_* environment settings, unmasked, or in a URL,
  - it commits when nothing changed, or the commit message does not name the source commit,
  - it does not run .github/scripts/wiki-publish.py on docs/wiki.
"""

import re
import unittest
from pathlib import Path

from test_release_workflow import code_lines, job_block, permissions_of, run_script_lines, step_names

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = ROOT / ".github" / "workflows" / "eip-wiki-publish.yml"


class WikiPublishWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.lines = code_lines(WORKFLOW)
        self.text = "\n".join(self.lines) + "\n"
        self.publish = job_block(self.text, "publish")
        names = step_names(self.publish)
        self.steps = dict(zip(names, re.split(r"(?m)^      - name: ", self.publish)[1:]))
        self.names = names

    def test_triggers_are_a_docs_wiki_push_to_master_and_a_manual_run(self):
        match = re.search(r"^on:\n((?:[ \t]+.*\n|\n)+)", self.text, re.M)
        self.assertIsNotNone(match)
        self.assertEqual(re.findall(r"^  ([a-z_]+):", match.group(1), re.M), ["push", "workflow_dispatch"])
        self.assertIn("    branches: [master]\n", match.group(1))
        self.assertEqual(re.findall(r'^      - "([^"]+)"$', match.group(1), re.M),
                         ["docs/wiki/**", ".github/workflows/eip-wiki-publish.yml"])

    def test_only_master_is_published(self):
        self.assertIn("    if: github.ref == 'refs/heads/master'\n", self.publish)

    def test_one_publish_at_a_time(self):
        self.assertRegex(self.text, r"(?m)^concurrency: wiki$")

    def test_permissions_are_minimal(self):
        self.assertRegex(self.text, r"(?m)^permissions: \{\}$")
        jobs = re.findall(r"^  ([a-z][a-z-]*):\n", self.text.split("\njobs:\n", 1)[1], re.M)
        self.assertEqual(jobs, ["publish"])
        self.assertEqual(permissions_of(self.publish), {"contents": "write"})
        self.assertNotIn("secrets.", self.text)

    def test_actions_are_pinned_and_the_checkout_keeps_no_credentials(self):
        uses = [line for line in self.lines if re.match(r"^\s*(?:- )?uses:", line)]
        self.assertTrue(uses)
        for line in uses:
            self.assertRegex(line, r"@[0-9a-f]{40} # v\d+(\.\d+)*$", line)
        self.assertEqual(self.text.count("persist-credentials: false"), len(uses))

    def test_inputs_reach_scripts_through_the_environment_only(self):
        scripts = run_script_lines(self.lines)
        self.assertTrue(scripts)
        for line in scripts:
            self.assertNotIn("${{", line, line)

    def test_the_steps_clone_copy_then_commit(self):
        self.assertEqual(self.names, ["Checkout", "Clone the wiki repository", "Copy docs/wiki into the wiki",
                                      "Commit and push when something changed"])
        self.assertIn("python3 .github/scripts/wiki-publish.py --source docs/wiki", self.steps["Copy docs/wiki into the wiki"])

    def test_a_failed_clone_explains_how_to_create_the_wiki(self):
        clone = self.steps["Clone the wiki repository"]
        self.assertIn('.wiki.git"', clone)
        self.assertRegex(clone, r"if ! git .*clone ")
        self.assertIn("::error title=", clone)
        for words in ("probably has no repository yet", "Wikis is turned on in the repository's Settings, under Features",
                      "open the Wiki tab", 'click \\"Create the first page\\"', "save any text", "rerun this workflow"):
            self.assertIn(words, clone)
        self.assertIn("exit 1", clone)
        self.assertNotIn("continue-on-error", self.text)

    def test_it_commits_only_when_something_changed_and_names_the_source_commit(self):
        commit = self.steps["Commit and push when something changed"]
        self.assertIn("SOURCE_SHA: ${{ github.sha }}", commit)
        quiet = commit.index("git diff --cached --quiet")
        self.assertLess(quiet, commit.index("exit 0"))
        self.assertLess(commit.index("exit 0"), commit.index("commit --quiet"))
        self.assertIn('-m "Publish docs/wiki from ${SOURCE_SHA}"', commit)
        self.assertLess(commit.index("commit --quiet"), commit.index("push --quiet origin HEAD"))

    def test_the_token_is_masked_and_passed_through_the_git_environment_only(self):
        self.assertEqual(self.text.count('echo "::add-mask::${auth}"'), 2)
        setting = ('export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0="http.${SERVER_URL}/.extraheader" '
                   'GIT_CONFIG_VALUE_0="AUTHORIZATION: basic ${auth}"')
        for name in ("Clone the wiki repository", "Commit and push when something changed"):
            step = self.steps[name]
            self.assertIn(setting, step)
            self.assertLess(step.index("::add-mask::"), step.index(setting))
        self.assertNotRegex(self.text, r"-c \"?http")
        self.assertNotIn("extraheader=", self.text)
        self.assertNotRegex(self.text, r"https://[^\s\"]*@")


if __name__ == "__main__":
    unittest.main()
