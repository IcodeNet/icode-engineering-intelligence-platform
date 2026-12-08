"""Structure test for the ingest artefact downloads of the reusable review workflow.

Each ingest name is downloaded on its own, by name, into <runner temp>/eip-ingest/<name>, so the folder layout does not
depend on how many artefacts exist. The names come from the outputs name1 to name10 of the validate step.
"""
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = yaml.safe_load((ROOT / ".github/workflows/eip-pr-review.yml").read_text())
STEPS = WORKFLOW["jobs"]["review"]["steps"]
DOWNLOAD = "actions/download-artifact@9000827ccba6bdab643e8b6fd33ac0654aef8333"
MAX_NAMES = 10


def step(name):
    return next(s for s in STEPS if s.get("name") == name)


class IngestDownloadTests(unittest.TestCase):
    def test_there_is_one_download_step_per_possible_name(self):
        for k in range(1, MAX_NAMES + 1):
            s = step(f"Download ingest artefact {k}")
            self.assertEqual(s["id"], f"ingestdownload{k}")
            self.assertEqual(s["uses"], DOWNLOAD)
            self.assertIs(s["continue-on-error"], True, "a missing artefact fails only its own step")
            self.assertIn(f"steps.ingestnames.outputs.name{k} != ''", s["if"])
            self.assertIn("steps.ingestnames.outcome == 'success'", s["if"])
            self.assertEqual(s["with"]["name"], f"${{{{ steps.ingestnames.outputs.name{k} }}}}")
            self.assertEqual(s["with"]["path"], f"${{{{ runner.temp }}}}/eip-ingest/${{{{ steps.ingestnames.outputs.name{k} }}}}")
            self.assertNotIn("pattern", s["with"])
            self.assertNotIn("merge-multiple", s["with"])
            self.assertNotIn("run-id", s["with"], "only artefacts of the current run are read")
            self.assertNotIn("github-token", s["with"])

    def test_the_pin_has_its_version_comment(self):
        text = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
        self.assertEqual(text.count(DOWNLOAD + " # v8.0.2\n"), text.count(DOWNLOAD))

    def test_there_is_no_eleventh_download_step_and_no_pattern_download(self):
        names = [s.get("name", "") for s in STEPS]
        self.assertNotIn(f"Download ingest artefact {MAX_NAMES + 1}", names)
        self.assertNotIn("Download ingest artefacts", names)

    def test_the_downloads_run_between_validate_and_finish(self):
        names = [s.get("name") for s in STEPS]
        first, last = names.index("Download ingest artefact 1"), names.index("Download ingest artefact 10")
        self.assertLess(names.index("Validate ingest artefact names"), first)
        self.assertLess(last, names.index("Check ingest artefacts"))
        self.assertEqual(last - first, MAX_NAMES - 1)

    def test_the_finish_step_takes_names_through_the_environment(self):
        finish = step("Check ingest artefacts")
        self.assertEqual(finish["env"]["EIP_INGEST_NAMES"], "${{ steps.ingestnames.outputs.names }}")
        self.assertNotIn("EIP_INGEST_DOWNLOAD_OUTCOME", finish["env"])
        self.assertNotIn("${{", finish["run"])


if __name__ == "__main__":
    unittest.main()
