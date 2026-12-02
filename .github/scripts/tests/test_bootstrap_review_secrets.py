"""The bootstrap review reads its secret patterns from the base policy, so it scans for the same 13 shapes as the Review Host."""
import importlib.util
import re
import tempfile
import time
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
POLICY = ROOT / "review-host/policy/policy.yml"

spec = importlib.util.spec_from_file_location("eip_bootstrap_review", ROOT / ".github/scripts/eip-bootstrap-review.py")
bootstrap = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bootstrap)


def policy_patterns():
    return yaml.safe_load(POLICY.read_text())["secretScan"]["patterns"]


class BootstrapSecretPatterns(unittest.TestCase):
    def test_loads_every_pattern_of_the_base_policy_with_its_id_as_the_label(self):
        loaded = bootstrap.load_secret_patterns()

        self.assertEqual([(p["regex"], p["id"]) for p in policy_patterns()], loaded)
        self.assertEqual(13, len(loaded))

    def test_every_loaded_expression_compiles(self):
        for regex, label in bootstrap.load_secret_patterns():
            with self.subTest(label):
                re.compile(regex)

    def test_a_sample_of_each_new_shape_is_found(self):
        patterns = bootstrap.load_secret_patterns()
        samples = {
            "aws-access-key": "ASIA" + "Q" * 16,
            "openai-api-key": "sk-svcacct-" + "a" * 60,
            "slack-token": "xapp-1-" + "A" * 11 + "-" + "2" * 13 + "-" + "a" * 20,
            "anthropic-api-key": "sk-ant-api03-" + "a" * 60,
        }
        for label, text in samples.items():
            with self.subTest(label):
                hits = [name for regex, name in patterns if re.search(regex, "+value = " + text)]
                self.assertEqual([label], hits)

    def test_a_missing_file_gives_no_patterns(self):
        with tempfile.TemporaryDirectory() as tmp:
            self.assertEqual([], bootstrap.load_secret_patterns(Path(tmp) / "missing.yml"))

    def test_a_policy_without_a_secret_scan_section_gives_no_patterns(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "policy.yml"
            path.write_text('gate:\n  advisoryOnly: true\nother:\n  - id: x\n    regex: "x+"\n')
            self.assertEqual([], bootstrap.load_secret_patterns(path))

    def test_a_degenerate_megabyte_line_is_scanned_quickly(self):
        line = "eyJ" * (1_000_000 // 3)
        started = time.perf_counter()
        for regex, _ in bootstrap.load_secret_patterns():
            re.search(regex, line)
        self.assertLess(time.perf_counter() - started, 1.0)


if __name__ == "__main__":
    unittest.main()
